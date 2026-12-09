using System.Diagnostics;
using PortKiller.Models;
using PortKiller.Modules.Ports.Abstractions;

namespace PortKiller.Services;

/// <summary>处理 TIME_WAIT 连接释放，先核验再重置并复检。</summary>
public sealed class PortReleaseService(ITcpConnectionResetter processes, ScanCoordinator scans)
{
    private readonly record struct TcpKey(string Local, int LocalPort, string Remote, int RemotePort);
    private static TcpKey Key(PortConnection item) => new(item.LocalAddress, item.LocalPort, item.RemoteAddress, item.RemotePort);
    private static bool IsIpv4Tcp(PortConnection item) => item.Protocol == "TCP" && item.IpVersion == "IPv4";
    private static bool IsScanFailure(Exception e) => e is OperationCanceledException or System.ComponentModel.Win32Exception or InvalidOperationException or AggregateException;

    public static bool CanRelease(PortConnection item) => item.IsTimeWait && IsIpv4Tcp(item);
    public static string ConnectionKey(PortConnection item)
        => $"{item.Protocol}|{item.IpVersion}|{item.LocalAddress}|{item.LocalPort}|{item.RemoteAddress}|{item.RemotePort}";

    public async Task<ReleaseReport> ReleaseAsync(IReadOnlyList<PortConnection> requested, CancellationToken cancellationToken)
    {
        var report = new ReleaseReport();
        var selection = requested.Where(item => { if (CanRelease(item)) return true; report.Unsupported++; return false; }).DistinctBy(Key).ToArray();
        var accepted = await Task.Run(() => ResetTargetsAsync(selection, report, cancellationToken)).ConfigureAwait(false);
        if (accepted.Count == 0) return report;

        IReadOnlyList<PortConnection> after;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        try { after = await scans.ScanTcp4Async(budget.Token).ConfigureAwait(false); }
        catch (Exception error) when (IsScanFailure(error))
        {
            report.VerificationUnknown = accepted.Count;
            report.Failures.Add($"系统已接受 {accepted.Count} 条删除请求，复检未完成：{error.GetBaseException().Message}");
            return report;
        }
        var remaining = after.Where(IsIpv4Tcp).ToLookup(Key);
        foreach (var item in accepted)
        {
            var observed = remaining[Key(item)];
            if (!observed.Any()) report.Released++;
            else if (observed.Any(CanRelease)) report.Failures.Add($"{item.LocalEndpoint} → {item.RemoteEndpoint}：系统接受请求，复检仍有 TIME_WAIT 记录。");
            else { report.VerificationUnknown++; report.Failures.Add($"{item.LocalEndpoint} → {item.RemoteEndpoint}：复检时同一端点组合出现其他状态，无法确认原连接的释放结果。"); }
        }
        return report;
    }

    private async Task<List<PortConnection>> ResetTargetsAsync(IReadOnlyList<PortConnection> requested, ReleaseReport report, CancellationToken cancellationToken)
    {
        var accepted = new List<PortConnection>();
        ILookup<TcpKey, PortConnection>? current = null;
        long sampledAt = 0;
        var maxAge = TimeSpan.FromMilliseconds(50);

        for (int index = 0; index < requested.Count; index++)
        {
            if (cancellationToken.IsCancellationRequested)
            { report.NotExecuted = requested.Count - index; report.Failures.Add("操作已取消，剩余连接未处理。"); break; }

            if (current == null || Stopwatch.GetElapsedTime(sampledAt) >= maxAge)
            {
                try
                {
                    var scan = await scans.ScanTcp4Async(cancellationToken).ConfigureAwait(false);
                    sampledAt = Stopwatch.GetTimestamp();
                    current = scan.Where(IsIpv4Tcp).ToLookup(Key);
                }
                catch (Exception error) when (IsScanFailure(error))
                { report.NotExecuted += requested.Count - index; report.Failures.Add($"剩余连接未处理，无法重新核验 TCP 状态：{error.GetBaseException().Message}"); break; }
                if (cancellationToken.IsCancellationRequested)
                { report.NotExecuted += requested.Count - index; report.Failures.Add("操作已取消，剩余连接未处理。"); break; }
            }

            var item = requested[index];
            using var e = current[Key(item)].GetEnumerator();
            var obs = e.MoveNext() ? e.Current : null;
            bool ambiguous = e.MoveNext();
            if (obs == null || ambiguous || !CanRelease(obs))
            {
                if (obs == null) report.AlreadyGone++;
                else { report.NotExecuted++; report.Failures.Add($"{item.LocalEndpoint} → {item.RemoteEndpoint}：当前状态已变化或记录不唯一，已跳过。"); }
                continue;
            }
            var result = processes.ResetTcpConnection(obs);
            if (result.Success) accepted.Add(item);
            else report.Failures.Add($"{item.LocalEndpoint} → {item.RemoteEndpoint}：{result.Message}");
        }
        return accepted;
    }
}
