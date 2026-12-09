using System.Net.Sockets;
using PortKiller.Docker;
using PortKiller.Models;
using PortKiller.Native;

namespace PortKiller.Services;

internal enum EndpointVerificationState { Available, Held, Reoccupied, BindDenied, Unknown }
internal enum ProcessExitVerdict { ConfirmedExited, StillRunning, Unverified }
internal enum ConnectionVerdict { Disappeared, HeldByOrigin, Reoccupied, UnverifiedHolder, Unverified }
internal enum PortBindVerdict { Bindable, BindDenied, NotProbed, Unverified }

internal sealed record EndpointVerification(
    HostEndpoint Endpoint, EndpointVerificationState State, string Evidence,
    ProcessExitVerdict ProcessExit = ProcessExitVerdict.Unverified,
    ConnectionVerdict Connection = ConnectionVerdict.Unverified,
    PortBindVerdict PortBind = PortBindVerdict.Unverified)
{
    public override string ToString()
    {
        string exitText = ProcessExit switch
        { ProcessExitVerdict.ConfirmedExited => "进程已退出", ProcessExitVerdict.StillRunning => "原进程仍运行", _ => "进程退出未确认" };
        string summary = State switch
        {
            EndpointVerificationState.Available => $"{exitText} · 连接已消失 · 端口可独占绑定",
            EndpointVerificationState.Held => ProcessExit == ProcessExitVerdict.ConfirmedExited
                ? $"{exitText} · 连接仍滞留（可能句柄被继承或内核释放延迟）" : $"{exitText} · 连接仍由原实例持有",
            EndpointVerificationState.Reoccupied => $"{exitText} · 端口已被其他实例重新占用",
            EndpointVerificationState.BindDenied => $"{exitText} · 连接已消失 · 端口不可绑定（系统拒绝）",
            _ => Connection == ConnectionVerdict.UnverifiedHolder ? $"{exitText} · 连接仍存在 · 占用进程实例未确认" : $"{exitText} · 可用性未确认"
        };
        return $"{Endpoint} · {summary}。{Evidence}";
    }
}

internal sealed class EndpointVerificationService(ScanCoordinator scans, IEndpointAvailabilityProbe probe)
{
    private static readonly int[] SettleDelaysMs = [40, 80, 160];

    internal static bool Conflicts(HostEndpoint target, PortConnection row)
        => !row.IsTimeWait && (row.Protocol == "UDP"
            || (row.RawState is not (MibTcpState.Closed or MibTcpState.DeleteTcb) && (row.RawState != 0 || row.IsListening || row.IsEstablished)))
            && HostEndpoint.TryParseAddress(row, out var addr)
            && target.Overlaps(new(addr, row.LocalPort, row.Protocol == "TCP" ? PortTransport.Tcp : PortTransport.Udp));

    internal async Task<IReadOnlyList<EndpointVerification>> VerifyAsync(
        IReadOnlyList<PortConnection> origins, CancellationToken cancellationToken,
        IReadOnlySet<ProcessIdentity>? confirmedExits = null, bool allowTransientSettle = false)
    {
        var targets = origins.Where(r => HostEndpoint.TryParseAddress(r, out _)).GroupBy(HostEndpoint.From).ToArray();
        if (targets.Length == 0) return [];

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        var results = new List<EndpointVerification>(targets.Length);
        try
        {
            var token = budget.Token;
            var ports = targets.Select(t => t.Key.Port).ToHashSet();
            var rows = (await scans.ScanAsync(0, token).ConfigureAwait(false)).Items.Where(r => ports.Contains(r.LocalPort)).ToLookup(r => r.LocalPort);

            if (allowTransientSettle && confirmedExits is { Count: > 0 })
            {
                for (int i = 0; i < SettleDelaysMs.Length && HasTransientResidue(targets, rows, confirmedExits); i++)
                {
                    await Task.Delay(SettleDelaysMs[i], token).ConfigureAwait(false);
                    rows = (await scans.ScanAsync(0, token).ConfigureAwait(false)).Items.Where(r => ports.Contains(r.LocalPort)).ToLookup(r => r.LocalPort);
                }
            }

            foreach (var target in targets)
            {
                token.ThrowIfCancellationRequested();
                var originals = target.Select(o => o.ProcessIdentity).ToHashSet();
                bool allExited = confirmedExits != null && originals.Count > 0 && originals.All(id => id.IsVerified && confirmedExits.Contains(id));
                var holders = rows[target.Key.Port].Where(r => Conflicts(target.Key, r)).ToArray();

                if (holders.Length > 0)
                {
                    bool originPresent = holders.Any(r => r.ProcessIdentity.IsVerified && originals.Contains(r.ProcessIdentity));
                    bool allDifferent = originals.All(id => id.IsVerified) && holders.All(r => r.ProcessIdentity.IsVerified && !originals.Contains(r.ProcessIdentity));
                    string holderText = "扫描发现 " + string.Join("、", holders.Select(r => $"{r.ProcessName} (PID {r.Pid}) {r.State}{(r.ProcessIdentity.IsVerified ? "" : " [实例未核验]")}").Distinct()) + "。";

                    if (originPresent)
                        results.Add(new(target.Key, EndpointVerificationState.Held, holderText,
                            allExited ? ProcessExitVerdict.ConfirmedExited : ProcessExitVerdict.StillRunning, ConnectionVerdict.HeldByOrigin, PortBindVerdict.NotProbed));
                    else if (allDifferent)
                        results.Add(new(target.Key, EndpointVerificationState.Reoccupied, holderText,
                            allExited ? ProcessExitVerdict.ConfirmedExited : ProcessExitVerdict.Unverified, ConnectionVerdict.Reoccupied, PortBindVerdict.NotProbed));
                    else
                        results.Add(new(target.Key, EndpointVerificationState.Unknown, holderText + "缺少可核验的进程创建时间，无法确认是否为原实例或已易主。",
                            allExited ? ProcessExitVerdict.ConfirmedExited : ProcessExitVerdict.Unverified, ConnectionVerdict.UnverifiedHolder, PortBindVerdict.NotProbed));
                    continue;
                }

                var binding = await probe.ProbeAsync(target.Key, token).ConfigureAwait(false);
                var (state, bindVerdict) = binding.Available switch
                {
                    true => (EndpointVerificationState.Available, PortBindVerdict.Bindable),
                    false => (EndpointVerificationState.BindDenied, PortBindVerdict.BindDenied),
                    _ => (EndpointVerificationState.Unknown, PortBindVerdict.Unverified)
                };
                results.Add(new(target.Key, state, binding.Evidence,
                    allExited ? ProcessExitVerdict.ConfirmedExited : ProcessExitVerdict.Unverified, ConnectionVerdict.Disappeared, bindVerdict));
            }
        }
        catch (Exception error) when (error is OperationCanceledException or System.ComponentModel.Win32Exception
            or InvalidOperationException or AggregateException or SocketException)
        {
            string reason = cancellationToken.IsCancellationRequested ? "操作已取消，已发出的请求无法撤回。"
                : budget.IsCancellationRequested ? "复检超时。" : $"复检失败：{error.GetBaseException().Message}";
            foreach (var target in targets.Skip(results.Count))
            {
                bool exited = confirmedExits != null && target.All(o => o.ProcessIdentity.IsVerified && confirmedExits.Contains(o.ProcessIdentity));
                results.Add(new(target.Key, EndpointVerificationState.Unknown, reason,
                    exited ? ProcessExitVerdict.ConfirmedExited : ProcessExitVerdict.Unverified, ConnectionVerdict.Unverified, PortBindVerdict.Unverified));
            }
        }
        return results;
    }

    private static bool HasTransientResidue(IGrouping<HostEndpoint, PortConnection>[] targets,
        ILookup<int, PortConnection> rows, IReadOnlySet<ProcessIdentity> confirmedExits)
    {
        foreach (var t in targets)
        {
            var originals = t.Select(o => o.ProcessIdentity).ToHashSet();
            if (!originals.All(id => id.IsVerified && confirmedExits.Contains(id))) continue;
            if (rows[t.Key.Port].Any(r => Conflicts(t.Key, r) && r.ProcessIdentity.IsVerified && originals.Contains(r.ProcessIdentity)))
                return true;
        }
        return false;
    }
}
