using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PortKiller.Models;

namespace PortKiller.Desktop.Application.Ports;

internal sealed record PortReportRow(string Protocol, string AddressFamily, string Address, int Port, int Pid, string Process, string State)
{
    internal static PortReportRow From(PortConnection r) => new(r.Protocol, r.IpVersion, r.LocalAddress, r.LocalPort, r.Pid, r.ProcessName, r.State);
}

internal sealed record PortReport(DateTimeOffset CreatedAt, DateTimeOffset? ObservedAt, string Scope, string Status, PortReportRow[] Rows, string Evidence = "");

[JsonSerializable(typeof(PortReport))]
internal sealed partial class PortReportJsonContext : JsonSerializerContext;

internal static class PortReportExport
{
    internal static async Task WriteAsync(string path, PortReport report, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".csv" or ".json" or ".txt")) throw new IOException("请选择 CSV、JSON 或 TXT 扩展名。");

        string temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".portkiller-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                if (ext == ".json") await JsonSerializer.SerializeAsync(stream, report, PortReportJsonContext.Default.PortReport, token).ConfigureAwait(false);
                else await WriteTextAsync(stream, report, ext == ".csv", token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static async Task WriteTextAsync(Stream stream, PortReport report, bool csv, CancellationToken token)
    {
        await using var writer = new StreamWriter(stream, new UTF8Encoding(csv), 65536, leaveOpen: true);
        string before = report.ObservedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "";
        string created = report.CreatedAt.ToString("O", CultureInfo.InvariantCulture);
        if (csv)
        {
            await writer.WriteLineAsync("导出时间,观察时间,范围,查询状态,协议,地址族,地址,端口,PID,进程,连接状态,诊断证据".AsMemory(), token);
            string meta = string.Join(',', Csv(created), Csv(before), Csv(report.Scope), Csv(report.Status));
            foreach (var r in report.Rows)
            {
                token.ThrowIfCancellationRequested();
                await writer.WriteLineAsync(FormattableString.Invariant($"{meta},{Csv(r.Protocol)},{Csv(r.AddressFamily)},{Csv(r.Address)},{r.Port},{r.Pid},{Csv(r.Process)},{Csv(r.State)},").AsMemory(), token);
            }
            if (report.Rows.Length == 0 || report.Evidence.Length != 0)
                await writer.WriteLineAsync($"{meta},,,,,,,,{Csv(report.Evidence)}".AsMemory(), token);
            return;
        }
        await writer.WriteLineAsync($"导出时间 {created}\n观察时间 {before}\n范围 {report.Scope}\n查询状态 {report.Status}".AsMemory(), token);
        foreach (var r in report.Rows)
        {
            token.ThrowIfCancellationRequested();
            await writer.WriteLineAsync($"{r.Protocol}/{r.AddressFamily}\t{r.Address}\t{r.Port}\tPID {r.Pid}\t{r.Process}\t{r.State}".AsMemory(), token);
        }
        if (report.Evidence.Length != 0) await writer.WriteLineAsync(report.Evidence.AsMemory(), token);
    }

    internal static string Csv(string value)
    {
        ReadOnlySpan<char> trimmed = value.AsSpan().TrimStart();
        if (value.Length != 0 && (value[0] is '\t' or '\r' or '\n' || (!trimmed.IsEmpty && trimmed[0] is '=' or '+' or '-' or '@')))
            value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
