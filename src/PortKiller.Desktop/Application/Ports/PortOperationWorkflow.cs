using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PortKiller.Models;
using PortKiller.Modules.Ports;
using PortKiller.Services;
using PortKiller.Docker;

namespace PortKiller.Desktop.Application.Ports;

internal sealed record FamilyOperationRequest(IReadOnlyList<(int Pid, string Name)> Targets,
    IReadOnlyList<PortConnection> TimeWaits, int Skipped, IReadOnlyList<PortConnection> Origins, string? PreviousReport = null);
internal sealed record InterceptOperationRequest(IReadOnlyList<PortConnection> Targets, string Mode);
internal enum DockerConfirmationStep { Stop, ForceOrObserve, RestorePolicy }
internal sealed record DockerOperationRequest(DockerConfirmationStep Step, RestartPolicyChange? Policy = null);
internal sealed record BulkOperationReport(IReadOnlyList<string> Messages, IReadOnlyList<string> Failures)
{
    internal string Detail => string.Join("\n", Messages.Concat(Failures).Distinct());
}

/// <summary>操作和复检复用 Runtime 的模块服务；输入复制后不再依赖可变行或当前选择。</summary>
internal sealed class PortOperationWorkflow
{
    private readonly PortToolServices _services;
    internal PortOperationWorkflow(PortToolServices services) => _services = services;
    internal static List<PortConnection> Freeze(IEnumerable<PortConnection> items)
        => items.Select(PortSnapshots.Copy).ToList();
    internal FamilyOperationRequest PrepareFamily(IReadOnlyList<(int Pid, string Name)> targets,
        IEnumerable<PortConnection> timeWaits, int skipped, IEnumerable<PortConnection> origins, string? previousReport = null)
        => new(Array.AsReadOnly(targets.ToArray()), Freeze(timeWaits).AsReadOnly(), skipped, Freeze(origins).AsReadOnly(), previousReport);
    internal Task<List<(int Pid, string Name)>> CollectTargetsAsync(IReadOnlyList<PortConnection> roots, CancellationToken token)
    {
        var frozen = Freeze(roots);
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var snapshot = _services.Scanner.GetProcessSnapshotMap();
            return frozen.SelectMany(x => _services.Processes.CollectFamilyTargets(x.Pid, x.ProcessName, snapshot))
                .DistinctBy(x => x.Pid).ToList();
        }, token);
    }
    internal Task<OperationResult> KillTreeAsync(PortConnection origin, CancellationToken token)
        => Task.Run(() => _services.Processes.KillProcessTree(origin.Pid, origin.ProcessName, _services.Scanner, token), token);
    internal Task<ReleaseReport> ReleaseAsync(IReadOnlyList<PortConnection> origins, CancellationToken token)
        => _services.Release.ReleaseAsync(Freeze(origins), token);
    internal Task<List<OperationResult>> ExecuteInterceptAsync(InterceptOperationRequest request, CancellationToken token)
        => Task.Run(() =>
        {
            var results = new List<OperationResult>();
            foreach (var item in request.Targets.DistinctBy(x => x.Pid))
            {
                token.ThrowIfCancellationRequested();
                results.Add(request.Mode == "tree"
                    ? _services.Processes.KillProcessTree(item.Pid, item.ProcessName, _services.Scanner, token)
                    : _services.Processes.KillProcess(item.Pid, item.ProcessName, token));
            }
            return results;
        }, token);
    internal async Task<BulkOperationReport> ExecuteFamilyAsync(FamilyOperationRequest request, CancellationToken token)
    {
        var messages = new List<string>(); var failures = new List<string>();
        if (request.Targets.Count > 0)
        {
            var result = await Task.Run(() => _services.Processes.KillFamilyTargets(request.Targets.ToList(), token), token);
            messages.Add(result.Message); failures.AddRange(result.Failures);
            if (result.AffectedCount > 0) await VerifyOriginsAsync(request.Origins, failures, token);
        }
        if (request.TimeWaits.Count > 0)
        {
            var release = await ReleaseAsync(request.TimeWaits, token);
            messages.Add(release.Detail); failures.AddRange(release.Failures);
        }
        if (request.Skipped > 0) messages.Add($"跳过 {request.Skipped} 个受保护目标，请改用诊断。");
        return new(messages.AsReadOnly(), failures.AsReadOnly());
    }
    internal static bool PortStillOccupied(PortConnection origin, PortConnection current)
        => current.LocalPort == origin.LocalPort && current.Protocol == origin.Protocol
            && current.IpVersion == origin.IpVersion
            && (current.LocalAddress == origin.LocalAddress || current.LocalAddress is "0.0.0.0" or "::"
                || origin.LocalAddress is "0.0.0.0" or "::")
            && (current.Protocol == "UDP" || current.IsListening || current.IsEstablished);
    internal async Task VerifyOriginsAsync(IReadOnlyList<PortConnection>? origins, List<string> failures, CancellationToken token)
    {
        if (origins == null || origins.Count == 0) return;
        var snapshot = await _services.Scans.ScanAsync(0, token);
        foreach (var origin in origins.DistinctBy(x => (x.Protocol, x.IpVersion, x.LocalAddress, x.LocalPort)))
        {
            var remaining = snapshot.Items.FirstOrDefault(x => PortStillOccupied(origin, x));
            if (remaining != null) failures.Add($"{origin.Protocol}/{origin.IpVersion} {origin.LocalEndpoint} 仍存在占用："
                + $"{remaining.ProcessName} (PID {remaining.Pid})。"
                + (remaining.Pid == origin.Pid ? "原进程的端口尚未释放。" : "占用者已变化，可能是服务重启或其他实例绑定；请重新确认目标。"));
        }
    }
    internal Task<IReadOnlyList<ContainerStopPlan>> PrepareDockerAsync(IReadOnlyList<PortConnection> rows, CancellationToken token)
        => _services.ContainerStops.PrepareAsync(Freeze(rows), token);
    internal Task<ContainerStopSession> BeginDockerAsync(ContainerStopPlan plan, bool disableRestart, CancellationToken token)
        => _services.ContainerStops.BeginAsync(plan, disableRestart, token);
    internal Task<ContainerStopResult> ObserveDockerAsync(ContainerStopSession session, CancellationToken token)
        => _services.ContainerStops.ObserveAsync(session, token);
    internal Task<ContainerStopResult> ForceDockerAsync(ContainerStopSession session, CancellationToken token)
        => _services.ContainerStops.ForceAsync(session, userConfirmed: true, token);
    internal Task RestorePolicyAsync(RestartPolicyChange record, CancellationToken token)
        => _services.ContainerStops.RestorePolicyAsync(record, token);
}
