using System.Runtime.InteropServices;
using System.Text.Json;
using PortKiller.Models;

namespace PortKiller.Services;

internal static class KubernetesPortForwardDiagnostics
{
    private const string SourceName = "Kubernetes 本地端口转发";

    internal static PortDiagnosticEvidence ReadNativeEvidence(int port, IReadOnlyList<PortConnection> rows,
        ProcessDetailService details, Dictionary<int, ProcessSnapshotItem>? processSnapshot, CancellationToken token)
    {
        var pids = processSnapshot != null
            ? processSnapshot.Values.Where(e => e.ProcessName.Equals("kubectl.exe", StringComparison.OrdinalIgnoreCase)).Select(e => e.Pid).ToList()
            : rows.Where(r => r.ProcessName.Equals("kubectl.exe", StringComparison.OrdinalIgnoreCase)).Select(r => r.Pid).Distinct().ToList();

        var candidates = new List<(int Pid, long? Created, string? Args)>(pids.Count);
        foreach (int pid in pids)
        {
            token.ThrowIfCancellationRequested();
            long? created = details.GetStartTime(pid)?.ToFileTimeUtc();
            string? line = created != null && WindowsNativeInspection.TryReadProcessCommandLine(pid, out var cmd) ? cmd : null;
            candidates.Add((pid, created, line));
        }
        return EvaluateCandidates(port, candidates, rows, pids.Count > 0 || WindowsNativeInspection.IsExecutableInPath("kubectl.exe"));
    }

    internal static PortDiagnosticEvidence BuildEvidence(int port, DiagnosticCommandResult processes, IReadOnlyList<PortConnection> rows)
    {
        if (!processes.Success) return new(SourceName, port, DateTimeOffset.Now, PortDiagnosticState.Unavailable, [processes.Output]);
        try
        {
            using var document = JsonDocument.Parse(processes.Output);
            var snapshot = document.RootElement;
            var candidates = new List<(int Pid, long? Created, string? Args)>();
            foreach (var proc in snapshot.GetProperty("Processes").EnumerateArray())
            {
                int pid = proc.GetProperty("Id").GetInt32();
                string? line = proc.GetProperty("Args").GetString();
                long? created = long.TryParse(proc.GetProperty("Start").GetString(), out long parsed) ? parsed : null;
                candidates.Add((pid, created, line));
            }
            return EvaluateCandidates(port, candidates, rows, snapshot.GetProperty("Tool").GetBoolean() || candidates.Count > 0);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return new(SourceName, port, DateTimeOffset.Now, PortDiagnosticState.Unavailable, ["本机进程查询结果无法解析。"]); }
    }

    private static PortDiagnosticEvidence EvaluateCandidates(int port, List<(int Pid, long? Created, string? Args)> candidates,
        IReadOnlyList<PortConnection> rows, bool toolPresent)
    {
        var now = DateTimeOffset.Now;
        var details = new List<string>();
        bool unreadable = false;
        foreach (var (pid, created, line) in candidates)
        {
            if (created == null || string.IsNullOrEmpty(line)) { unreadable = true; continue; }
            if (Describe(SplitArguments(line)) is not { } session) continue;
            var listeners = rows.Where(r => r.Pid == pid && r.ProcessCreationTime / 10 == created.Value / 10
                && r.ProcessIdentity.IsVerified && r.LocalPort == port && r.Protocol == "TCP" && r.IsListening)
                .Select(r => r.LocalEndpoint).Distinct().ToArray();
            if (listeners.Length != 0) details.Add($"PID {pid} · {string.Join(", ", listeners)} · {session}");
        }
        if (unreadable) details.Add("部分 kubectl 进程信息无法读取。");
        if (details.Count > (unreadable ? 1 : 0)) return new(SourceName, port, now, PortDiagnosticState.Candidate, details);
        if (unreadable) return new(SourceName, port, now, PortDiagnosticState.Unavailable, details);
        if (!toolPresent && candidates.Count == 0)
            return new(SourceName, port, now, PortDiagnosticState.Unavailable, ["当前 PATH 未找到 kubectl，且未观察到 kubectl 进程。"]);
        return new(SourceName, port, now, PortDiagnosticState.NoneObserved, ["未观察到此端口上与 kubectl port-forward 实例匹配的监听。"]);
    }

    internal static string? Describe(IReadOnlyList<string> arguments)
    {
        string? resource = null, ns = null;
        bool forwarding = false;
        for (int i = 1; i < arguments.Count; i++)
        {
            var arg = arguments[i];
            if (arg is "-n" or "--namespace") { if (i + 1 < arguments.Count) ns = arguments[++i]; continue; }
            if (arg.StartsWith("--namespace=", StringComparison.Ordinal) || arg.StartsWith("-n=", StringComparison.Ordinal))
            { ns = arg[(arg.IndexOf('=') + 1)..]; continue; }
            if (arg is "--context" or "--kubeconfig" or "--address" or "--pod-running-timeout" or "--request-timeout"
                or "--server" or "--user" or "--cluster" or "--token" or "--as" or "--as-group" or "--as-uid"
                or "--password" or "--username" or "--client-certificate" or "--client-key" or "--certificate-authority" or "-v")
            { i++; continue; }
            if (arg.StartsWith('-')) continue;
            if (!forwarding) { if (arg != "port-forward") return null; forwarding = true; continue; }
            if (resource == null && IsName(arg, allowSlash: true)) resource = arg;
        }
        return forwarding ? $"工作负载 {resource ?? "未读到"} · 命名空间 {(IsName(ns, false) ? ns : "由当前 kubeconfig 决定")} · 本机进程参数" : null;
    }

    private static bool IsName(string? value, bool allowSlash)
        => value is { Length: > 0 and <= 253 } && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '.' || (allowSlash && ch == '/'));

    private static string[] SplitArguments(string line)
    {
        nint argv = CommandLineToArgvW(line, out int count);
        if (argv == 0) return [];
        try
        {
            var result = new string[count];
            for (int i = 0; i < count; i++) result[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) ?? "";
            return result;
        }
        finally { LocalFree(argv); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint CommandLineToArgvW(string commandLine, out int count);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern nint LocalFree(nint memory);
}
