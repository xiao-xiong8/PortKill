using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace PortKiller.Services;

internal sealed record DiagnosticCommandResult(bool Success, string Output);

internal static class WindowsDiagnosticCommand
{
    private const int OutputLimit = 262144;

    internal static Task<DiagnosticCommandResult> NetshAsync(string[] args, CancellationToken token)
    {
        return RunAsync("netsh.exe", args, ConsoleEncoding(), token);
    }

    internal static Task<DiagnosticCommandResult> NetstatAsync(CancellationToken token)
        => RunAsync("netstat.exe", ["-qno"], ConsoleEncoding(), token);

    private static Encoding ConsoleEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
    }

    internal static Task<DiagnosticCommandResult> PowerShellAsync(string script, CancellationToken token)
        => RunAsync(@"WindowsPowerShell\v1.0\powershell.exe",
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command",
                "[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false); $ErrorActionPreference='Stop'; " + script],
            Encoding.UTF8, token);

    internal static Task<DiagnosticCommandResult> WslAsync(string[] args, CancellationToken token)
        => RunAsync("wsl.exe", args, Encoding.UTF8, token);

    private static async Task<DiagnosticCommandResult> RunAsync(string executable, string[] args, Encoding encoding, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string path = Path.Combine(Environment.SystemDirectory, executable);
        if (!File.Exists(path)) return new(false, $"{executable} 不可用。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var process = new Process { StartInfo = new(path)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = encoding,
            StandardErrorEncoding = encoding, UseShellExecute = false, CreateNoWindow = true
        }};
        foreach (string argument in args) process.StartInfo.ArgumentList.Add(argument);
        if (executable == "wsl.exe") process.StartInfo.Environment["WSL_UTF8"] = "1";

        try
        {
            if (!process.Start()) return new(false, "无法启动诊断命令。");
            var output = ReadAsync(process.StandardOutput, deadline.Token);
            var error = ReadAsync(process.StandardError, deadline.Token);
            try
            {
                await Task.WhenAll(process.WaitForExitAsync(deadline.Token), output, error).ConfigureAwait(false);
                var (stdout, truncated) = await output.ConfigureAwait(false);
                if (truncated) return new(false, "诊断输出超出读取上限。");
                if (process.ExitCode == 0) return new(true, stdout);
                var (stderr, _) = await error.ConfigureAwait(false);
                return new(false, $"退出码 {process.ExitCode}。{(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr).Trim()}");
            }
            finally
            {
                if (deadline.IsCancellationRequested)
                {
                    try { if (!process.HasExited) process.Kill(); }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                    { PortKiller.Diagnostics.DiagnosticLog.Write("DiagnosticStop", ex); }
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return new(false, $"{executable} 查询超时。"); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException)
        { return new(false, error.Message); }
    }

    private static async Task<(string Text, bool Truncated)> ReadAsync(StreamReader reader, CancellationToken token)
    {
        var output = new StringBuilder();
        var buffer = new char[4096];
        bool truncated = false;
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            int retained = Math.Min(OutputLimit - output.Length, read);
            output.Append(buffer, 0, retained);
            truncated |= retained < read;
        }
        return (output.ToString().Replace("\0", string.Empty).TrimStart('\uFEFF'), truncated);
    }
}
