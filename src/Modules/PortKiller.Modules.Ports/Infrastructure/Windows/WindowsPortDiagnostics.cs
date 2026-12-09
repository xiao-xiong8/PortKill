using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using PortKiller.Models;

namespace PortKiller.Services;

internal sealed class WindowsPortDiagnostics(ScanCoordinator scans, ProcessDetailService processDetails, NetworkScannerService? scanner = null)
{
    private readonly SemaphoreSlim _queries = new(1, 1);

    internal async Task<string> DiagnoseAsync(int port, HttpSysDiagnosticResult http, CancellationToken token)
    {
        await _queries.WaitAsync(token).ConfigureAwait(false);
        try { return await CollectEvidenceAsync(port, http, token).ConfigureAwait(false); }
        finally { _queries.Release(); }
    }

    private async Task<string> CollectEvidenceAsync(int port, HttpSysDiagnosticResult http, CancellationToken token)
    {
        var snapshotTask = Task.Run(() => { try { return scanner?.GetProcessSnapshotMap(); } catch { return null; } }, token);
        var network = ReadPortRowsAsync(port, token);
        var bound = WindowsDiagnosticCommand.NetstatAsync(token);
        var rules = ReadWindowsRulesAsync(port, token);
        var wsl = ReadWslAsync(port, snapshotTask, token);
        var forwarded = ReadForwardingAsync([port], token);
        var services = ReadServiceEvidenceAsync(port, http.RegisteredQueues, network, token);
        await Task.WhenAll(snapshotTask, network, bound, rules, wsl, forwarded, services).ConfigureAwait(false);

        var (rows, observedAt, error) = await network;
        string[] queues = http.RegisteredQueues.Select(q =>
            $"{q.Name} · PID {(q.ProcessIds.Count == 0 ? "未识别" : string.Join(", ", q.ProcessIds))} · {string.Join(" / ", q.MatchedUrls)}").ToArray();
        PortDiagnosticEvidence[] evidence =
        [
            error == null ? DescribePortRows(port, rows, observedAt) : Unavailable("Windows 网络表", port, error),
            FromCommand("Windows TCP BOUND", port, await bound, ParseBoundTcp),
            http.RequestQueueQuerySucceeded == true ? Evidence("HTTP.sys 请求队列", port, queues) : Unavailable("HTTP.sys 请求队列", port, "实际注册状态查询失败，详见原始报告。"),
            await services
        ];
        var kubernetes = error == null
            ? KubernetesPortForwardDiagnostics.ReadNativeEvidence(port, rows, processDetails, await snapshotTask, token)
            : Unavailable("Kubernetes 本地端口转发", port, "无法使用 Windows 网络表核验转发。");
        return http.Summary + "\n\n" + string.Join("\n\n", evidence.Concat(await rules).Concat(await wsl).Concat(await forwarded).Append(kubernetes));
    }

    private async Task<(PortConnection[] Rows, DateTimeOffset ObservedAt, string? Error)> ReadPortRowsAsync(int port, CancellationToken token)
    {
        try
        {
            var snapshot = await scans.ScanAsync(0, token).ConfigureAwait(false);
            return (snapshot.Items.Where(r => r.LocalPort == port).ToArray(), snapshot.CapturedAt, null);
        }
        catch (Exception failure) when (failure is System.ComponentModel.Win32Exception or InvalidOperationException or AggregateException)
        { return ([], DateTimeOffset.Now, failure.GetBaseException().Message); }
    }

    internal static PortDiagnosticEvidence DescribePortRows(int port, IReadOnlyList<PortConnection> rows, DateTimeOffset observedAt)
    {
        var details = rows.Where(r => r.LocalPort == port).Select(r =>
            $"{r.Protocol}/{r.IpVersion} {r.LocalEndpoint} · {r.State} · {r.ProcessName} (PID {r.Pid}) · {(r.ProcessIdentity.IsVerified ? "已核验进程实例" : "进程实例未核验")}").Distinct().ToArray();
        return new("Windows 网络表", port, observedAt, details.Length == 0 ? PortDiagnosticState.NoneObserved : PortDiagnosticState.Observed, details);
    }

    private async Task<PortDiagnosticEvidence> ReadServiceEvidenceAsync(int port, IReadOnlyList<RegisteredHttpQueue> queues,
        Task<(PortConnection[] Rows, DateTimeOffset ObservedAt, string? Error)> network, CancellationToken token)
    {
        var (rows, _, _) = await network.ConfigureAwait(false);
        var owners = rows.Where(r => r.IsListening || r.Protocol == "UDP").Select(r => r.ProcessIdentity).Where(id => id.IsVerified).Distinct().ToLookup(x => x.Pid);
        var pids = owners.Select(x => x.Key).Concat(queues.SelectMany(q => q.ProcessIds)).ToHashSet();
        if (pids.Count == 0) return Unavailable("Windows 服务", port, "当前缺少可核验的监听进程或队列 PID。");

        var (ok, records, error) = await Task.Run(() => WindowsNativeInspection.ReadServicesByPids(pids, includeDependencies: true), token).ConfigureAwait(false);
        if (!ok) return Unavailable("Windows 服务", port, error);

        var details = new List<string>(records.Count);
        foreach (var item in records)
        {
            token.ThrowIfCancellationRequested();
            long? start = processDetails.GetStartTime(item.ProcessId)?.ToFileTimeUtc();
            string confidence = owners[item.ProcessId].Any(id => id.CreationTime == start) ? "与网络表采样的进程实例一致，服务归属仍可能共享" : "来自队列或未能复核进程实例";
            string deps = item.Dependencies.Count == 0 ? "无" : string.Join(", ", item.Dependencies);
            string dependents = item.Dependents.Count == 0 ? "无" : string.Join(", ", item.Dependents);
            details.Add($"{item.Name} ({item.DisplayName}) · PID {item.ProcessId} · {item.State} · {confidence} · 依赖 {deps} · 被依赖 {dependents}");
        }
        return Evidence("Windows 服务", port, details.Distinct().ToArray(), candidate: true);
    }

    internal static string[] ParseBoundTcp(string output, int port) => Lines(output)
        .Select(l => l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        .Where(p => p.Length == 5 && p[0].Equals("TCP", StringComparison.OrdinalIgnoreCase) && p[3].Equals("BOUND", StringComparison.OrdinalIgnoreCase)
            && IPEndPoint.TryParse(p[1], out var ep) && ep.Port == port && int.TryParse(p[4], out int pid) && pid >= 0)
        .Select(p => $"{p[1]} · 已绑定，尚未监听 · 采样 PID {p[4]}").Distinct().ToArray();

    private static async Task<PortDiagnosticEvidence[]> ReadWindowsRulesAsync(int port, CancellationToken token)
    {
        var proxy = WindowsDiagnosticCommand.NetshAsync(["interface", "portproxy", "show", "all"], token);
        var tasks = (from family in new[] { "ipv4", "ipv6" }
                     from protocol in new[] { "tcp", "udp" }
                     select ReadExcludedAsync(family, protocol, port, token)).ToArray();
        var result = await proxy.ConfigureAwait(false);
        return [FromCommand("PortProxy TCP 配置", port, result, ParseProxyRules, candidate: true), .. await Task.WhenAll(tasks).ConfigureAwait(false)];
    }

    private static async Task<PortDiagnosticEvidence> ReadExcludedAsync(string family, string protocol, int port, CancellationToken token)
        => FromCommand($"系统排除范围 {family}/{protocol}", port,
            await WindowsDiagnosticCommand.NetshAsync(["interface", family, "show", "excludedportrange", "protocol=" + protocol], token).ConfigureAwait(false), ParseExcludedRanges);

    internal static string[] ParseProxyRules(string output, int port) => Lines(output)
        .Select(l => l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        .Where(p => p.Length == 4 && int.TryParse(p[1], out int lPort) && lPort == port && int.TryParse(p[3], out int dPort) && dPort is >= 1 and <= 65535)
        .Select(p => $"{p[0]}:{p[1]} → {p[2]}:{p[3]} · 已配置的转发规则").Distinct().ToArray();

    internal static string[] ParseExcludedRanges(string output, int port) => Lines(output)
        .Select(l => Regex.Match(l, @"^(?<start>\d+)\s+(?<end>\d+)\s*\*?$"))
        .Where(m => m.Success && int.TryParse(m.Groups["start"].Value, out var s) && int.TryParse(m.Groups["end"].Value, out var e) && s <= port && port <= e && e <= 65535)
        .Select(m => m.Value).Distinct().ToArray();

    private static async Task<PortDiagnosticEvidence[]> ReadWslAsync(int port, Task<Dictionary<int, ProcessSnapshotItem>?> snapshotTask, CancellationToken token)
    {
        var snapshot = await snapshotTask.ConfigureAwait(false);
        bool hasWslHost = snapshot == null || snapshot.Values.Any(p =>
            p.ProcessName.Equals("vmmem", StringComparison.OrdinalIgnoreCase) || p.ProcessName.Equals("vmmemWSL", StringComparison.OrdinalIgnoreCase)
            || p.ProcessName.Equals("wslhost.exe", StringComparison.OrdinalIgnoreCase) || p.ProcessName.Equals("wslservice.exe", StringComparison.OrdinalIgnoreCase));
        if (!hasWslHost && WindowsNativeInspection.IsServiceRunning("WslService") == false) return [Evidence("WSL", port, [])];

        var running = await WindowsDiagnosticCommand.WslAsync(["--list", "--running", "--quiet"], token).ConfigureAwait(false);
        if (!running.Success) return [Unavailable("WSL", port, running.Output)];
        var distributions = Lines(running.Output).Distinct().Take(9).ToArray();
        if (distributions.Length == 0) return [Evidence("WSL", port, [])];

        var result = new List<PortDiagnosticEvidence>();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            const string marker = "__PK_WSL_SOCKETS__";
            foreach (string name in distributions.Take(8))
            {
                var combined = await WindowsDiagnosticCommand.WslAsync(
                    ["--distribution", name, "--exec", "sh", "-c", $"wslinfo --networking-mode 2>/dev/null; echo {marker}; ss -H -ltnu"], budget.Token).ConfigureAwait(false);
                if (!combined.Success) { result.Add(Unavailable($"WSL / {name}", port, combined.Output)); continue; }
                int sep = combined.Output.IndexOf(marker, StringComparison.Ordinal);
                string mode = sep >= 0 ? combined.Output[..sep].Trim() : string.Empty;
                string sockets = sep >= 0 ? combined.Output[(sep + marker.Length)..] : combined.Output;
                result.Add(Evidence($"WSL / {name} / {(string.IsNullOrEmpty(mode) ? "网络模式未知" : mode)}", port, ParseWslSockets(sockets, port), candidate: true));
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { result.Add(Unavailable("WSL", port, "查询达到总体时限，部分发行版未完成。")); }
        if (distributions.Length > 8) result.Add(Unavailable("WSL", port, "仅查询前 8 个运行中的发行版。"));
        return result.ToArray();
    }

    internal static string[] ParseWslSockets(string output, int port) => Lines(output)
        .Select(l => l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        .Where(p => p.Length >= 6 && p[0] is "tcp" or "udp" && int.TryParse(p[4].AsSpan(p[4].LastIndexOf(':') + 1), out int obs) && obs == port)
        .Select(p => $"{p[0].ToUpperInvariant()} {p[4]} · Linux 监听，宿主暴露需独立核对").Distinct().ToArray();

    internal static async Task<PortDiagnosticEvidence[]> ReadForwardingAsync(IReadOnlyList<int> ports, CancellationToken token)
    {
        bool needNat = WindowsNativeInspection.IsServiceRunning("winnat") != false;
        bool needHns = WindowsNativeInspection.IsServiceRunning("hns") != false;
        DiagnosticCommandResult natResult = new(true, string.Empty), hnsResult = new(true, string.Empty);

        if (needNat && needHns)
        {
            var combined = await WindowsDiagnosticCommand.PowerShellAsync(
                "$n=$null;$ne=$null;try{$n=@(Get-NetNatStaticMapping|Select-Object NatName,Protocol,ExternalIPAddress,ExternalPort,InternalIPAddress,InternalPort)}catch{$ne=$_.Exception.Message};" +
                "$h=$null;$he=$null;try{$h=@(Get-HnsEndpoint|Select-Object Name,IPAddress,Policies)}catch{$he=$_.Exception.Message};" +
                "[pscustomobject]@{Nat=$n;NatErr=$ne;Hns=$h;HnsErr=$he}|ConvertTo-Json -Depth 10 -Compress", token).ConfigureAwait(false);
            (natResult, hnsResult) = SplitForwardingPayload(combined);
        }
        else if (needNat)
            natResult = await WindowsDiagnosticCommand.PowerShellAsync("Get-NetNatStaticMapping | Select-Object NatName,Protocol,ExternalIPAddress,ExternalPort,InternalIPAddress,InternalPort | ConvertTo-Json -Compress", token).ConfigureAwait(false);
        else if (needHns)
            hnsResult = await WindowsDiagnosticCommand.PowerShellAsync("Get-HnsEndpoint | Select-Object Name,IPAddress,Policies | ConvertTo-Json -Depth 10 -Compress", token).ConfigureAwait(false);

        return ports.SelectMany(port => new[]
        {
            ParseJsonEvidence("WinNAT 静态映射", port, natResult, item => Number(item, "ExternalPort") == port
                ? $"{Value(item, "Protocol")} {Value(item, "ExternalIPAddress")}:{port} → {Value(item, "InternalIPAddress")}:{Value(item, "InternalPort")} · {Value(item, "NatName")}" : null, candidate: true),
            ParseJsonEvidence("HNS 端点策略", port, hnsResult, item =>
            {
                if (!item.TryGetProperty("Policies", out var policies) || policies.ValueKind != JsonValueKind.Array) return null;
                bool matched = policies.EnumerateArray().Select(p => p.ValueKind == JsonValueKind.Object && p.TryGetProperty("Settings", out var s) ? s : p)
                    .Any(p => Number(p, "ExternalPort") == port);
                return matched ? $"{Value(item, "Name")} · {Value(item, "IPAddress")} · 外部端口 {port}" : null;
            }, candidate: true)
        }).ToArray();
    }

    private static (DiagnosticCommandResult Nat, DiagnosticCommandResult Hns) SplitForwardingPayload(DiagnosticCommandResult combined)
    {
        if (!combined.Success) return (combined, combined);
        try
        {
            using var doc = JsonDocument.Parse(combined.Output);
            static DiagnosticCommandResult Extract(JsonElement obj, string dataKey, string errKey) =>
                obj.TryGetProperty(errKey, out var err) && err.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(err.GetString())
                    ? new(false, err.GetString()!)
                    : !obj.TryGetProperty(dataKey, out var data) || data.ValueKind == JsonValueKind.Null ? new(true, string.Empty) : new(true, data.GetRawText());
            return (Extract(doc.RootElement, "Nat", "NatErr"), Extract(doc.RootElement, "Hns", "HnsErr"));
        }
        catch (JsonException) { return (new(false, "无法解析合并的系统转发结果。"), new(false, "无法解析合并的系统转发结果。")); }
    }

    internal static PortDiagnosticEvidence ParseJsonEvidence(string source, int port, DiagnosticCommandResult result, Func<JsonElement, string?> match, bool candidate = false)
    {
        if (!result.Success) return Unavailable(source, port, result.Output);
        if (string.IsNullOrWhiteSpace(result.Output)) return Evidence(source, port, []);
        try
        {
            using var document = JsonDocument.Parse(result.Output);
            var root = document.RootElement;
            if (root.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) return Unavailable(source, port, "返回了未知的数据格式。");
            JsonElement[] items = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToArray() : [root];
            if (items.Any(item => item.ValueKind != JsonValueKind.Object)) return Unavailable(source, port, "结果包含无法识别的记录。");
            return Evidence(source, port, items.Select(match).OfType<string>().Distinct().ToArray(), candidate);
        }
        catch (JsonException) { return Unavailable(source, port, "无法解析系统查询结果。"); }
    }

    private static IEnumerable<string> Lines(string output) => output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    private static int? Number(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var v) && int.TryParse(v.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : null;
    private static string Value(JsonElement item, string key) => item.TryGetProperty(key, out var v) ? v.ToString() : "未知";
    private static PortDiagnosticEvidence FromCommand(string source, int port, DiagnosticCommandResult r, Func<string, int, string[]> parse, bool candidate = false)
        => r.Success ? Evidence(source, port, parse(r.Output, port), candidate) : Unavailable(source, port, r.Output);
    private static PortDiagnosticEvidence Evidence(string source, int port, IReadOnlyList<string> details, bool candidate = false)
        => new(source, port, DateTimeOffset.Now, details.Count == 0 ? PortDiagnosticState.NoneObserved : candidate ? PortDiagnosticState.Candidate : PortDiagnosticState.Observed, details);
    private static PortDiagnosticEvidence Unavailable(string source, int port, string error)
        => new(source, port, DateTimeOffset.Now, PortDiagnosticState.Unavailable, [error[..Math.Min(600, error.Length)]]);
}
