using PortKiller.Docker;
using PortKiller.Models;
using PortKiller.Modules.Ports;
using PortKiller.Services;

namespace PortKiller.Desktop.Application.Ports;

internal sealed record FamilyOperationRequest(IReadOnlyList<ProcessTerminationTarget> Targets,
    IReadOnlyList<PortConnection> TimeWaits, int Skipped, IReadOnlyList<PortConnection> Origins, string? PreviousReport = null);
internal sealed record InterceptOperationRequest(IReadOnlyList<PortConnection> Targets, string Mode);
internal enum DockerConfirmationStep { Stop, ForceOrObserve, RestorePolicy }
internal sealed record DockerOperationRequest(DockerConfirmationStep Step, RestartPolicyChange? Policy = null);
internal sealed record BulkOperationReport(IReadOnlyList<string> Messages, IReadOnlyList<string> Failures)
{ internal string Detail => string.Join("\n", Messages.Concat(Failures).Distinct()); }

/// <summary>操作与复检工作流；输入冻结后不再依赖可变行或当前选择。</summary>
internal sealed class PortOperationWorkflow(PortToolServices services)
{
    internal static List<PortConnection> Freeze(IEnumerable<PortConnection> items) => items.Select(PortSnapshots.Copy).ToList();

    internal FamilyOperationRequest PrepareFamily(IReadOnlyList<ProcessTerminationTarget> targets,
        IEnumerable<PortConnection> timeWaits, int skipped, IEnumerable<PortConnection> origins, string? previousReport = null)
        => new(Array.AsReadOnly(targets.ToArray()), Freeze(timeWaits).AsReadOnly(), skipped, Freeze(origins).AsReadOnly(), previousReport);

    internal Task<List<ProcessTerminationTarget>> CollectTargetsAsync(IReadOnlyList<PortConnection> roots, CancellationToken token, bool includeAncestors = true)
    {
        var selected = roots.Select(r => new ProcessTerminationTarget(r.ProcessIdentity, r.ProcessName)).Distinct().ToArray();
        return Task.Run(() => services.Processes.CollectTerminationTargets(selected, services.Scanner, includeAncestors, token), token);
    }

    internal async Task<OperationResult> RequestWindowCloseAsync(PortConnection origin, CancellationToken token)
    {
        var snapshot = await services.Scans.ScanAsync(0, token);
        var failures = FindChangedOrigins([origin], snapshot.Items);
        if (failures.Count != 0) return new() { Message = failures[0], Failures = { failures[0] } };
        return await Task.Run(() => services.Processes.RequestWindowClose(new(origin.ProcessIdentity, origin.ProcessName), token), token);
    }

    internal Task<ReleaseReport> ReleaseAsync(IReadOnlyList<PortConnection> origins, CancellationToken token)
        => services.Release.ReleaseAsync(Freeze(origins), token);

    internal async Task<List<OperationResult>> ExecuteInterceptAsync(InterceptOperationRequest request, CancellationToken token)
    {
        var targets = request.Targets.Where(r => CanConfirmIntercept(r, request.Mode)).ToArray();
        if (targets.Length == 0) return [new() { Message = "没有可核验的单进程目标，请刷新或打开诊断。", Failures = { "操作未执行。" } }];
        var snapshot = await services.Scans.ScanAsync(0, token);
        var unavailable = FindChangedOrigins(targets, snapshot.Items, allowPrivileged: true);
        if (unavailable.Count > 0) return [new() { Message = "目标已变化，操作未执行。", Failures = { unavailable[0] } }];

        return await Task.Run(() =>
        {
            var results = new List<OperationResult>();
            foreach (var item in targets.DistinctBy(x => x.ProcessIdentity))
            {
                token.ThrowIfCancellationRequested();
                results.Add(services.Processes.KillProcess(new(item.ProcessIdentity, item.ProcessName), token, allowPrivileged: true));
            }
            return results;
        }, token);
    }

    internal static bool CanConfirmIntercept(PortConnection row, string mode)
        => mode is "single" or "batch" && row.ProcessIdentity.IsVerified && row.IsSystemService && !row.RequiresDockerResolution
            && !row.IsHttpSys && !row.IsSystemProtected && row.Pid != Environment.ProcessId
            && !ProcessManagerService.IsAbsolutelyProtected(row.Pid, row.ProcessName);

    internal static List<string> FindChangedOrigins(IReadOnlyList<PortConnection> origins, IReadOnlyList<PortConnection> current, bool allowPrivileged = false)
    {
        var observed = current.Where(r => !r.IsTimeWait && !r.RequiresDockerResolution && r.ProcessIdentity.IsVerified
                && (allowPrivileged ? CanConfirmIntercept(r, "single") : !r.IsKernelHeld))
            .Select(r => (r.Identity, r.IsListening)).ToHashSet();
        var unverifiedSameEndpoint = current.Where(r => !r.IsTimeWait && !r.ProcessIdentity.IsVerified)
            .Select(r => (r.Protocol, r.IpVersion, r.LocalAddress, r.LocalPort, r.Pid)).ToHashSet();
        return origins.Where(r => !r.ProcessIdentity.IsVerified || !observed.Contains((r.Identity, r.IsListening)))
            .Select(r => !r.ProcessIdentity.IsVerified || unverifiedSameEndpoint.Contains((r.Protocol, r.IpVersion, r.LocalAddress, r.LocalPort, r.Pid))
                ? $"{r.Protocol}/{r.IpVersion} {r.LocalEndpoint}：进程实例未核验（可能权限不足，无法确认身份），操作未执行。"
                : $"{r.Protocol}/{r.IpVersion} {r.LocalEndpoint}：端点或进程实例已变化，请刷新后重新确认。")
            .Distinct().ToList();
    }

    internal async Task<BulkOperationReport> ExecuteFamilyAsync(FamilyOperationRequest request, CancellationToken token)
    {
        var messages = new List<string>(); var failures = new List<string>();
        if (request.Origins.Count > 0)
        {
            var snapshot = await services.Scans.ScanAsync(0, token);
            failures.AddRange(FindChangedOrigins(request.Origins, snapshot.Items));
            if (request.Targets.Count == 0 && failures.Count == 0) failures.Add("未找到可核验的原生进程目标，请刷新端口列表。");
        }
        if (request.Targets.Count > 0 && failures.Count == 0)
        {
            var result = await Task.Run(() => services.Processes.KillFamilyTargets(request.Targets, token), token);
            messages.Add(result.Message); failures.AddRange(result.Failures);
            if (result.RequestedCount > 0) await VerifyOriginsAsync(request.Origins, failures, token, messages, result.ConfirmedExitedIdentities);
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
        => HostEndpoint.TryParseAddress(origin, out _) && EndpointVerificationService.Conflicts(HostEndpoint.From(origin), current);

    internal async Task VerifyOriginsAsync(IReadOnlyList<PortConnection> origins, List<string> failures,
        CancellationToken token, List<string> messages, IReadOnlySet<ProcessIdentity>? confirmedExits = null)
    {
        foreach (var o in origins.Where(r => !HostEndpoint.TryParseAddress(r, out _)).DistinctBy(r => r.LocalEndpoint))
            failures.Add($"{o.LocalEndpoint} 的地址、协议或地址族无法核验（未确认）。");
        foreach (var r in await services.EndpointVerification.VerifyAsync(origins, token, confirmedExits, allowTransientSettle: true))
            (r.State == EndpointVerificationState.Available ? messages : failures).Add(r.ToString());
    }

    internal Task<IReadOnlyList<ContainerStopPlan>> PrepareDockerAsync(IReadOnlyList<PortConnection> rows, CancellationToken token) => services.ContainerStops.PrepareAsync(Freeze(rows), token);
    internal Task<ContainerStopSession> BeginDockerAsync(ContainerStopPlan plan, bool disableRestart, CancellationToken token) => services.ContainerStops.BeginAsync(plan, disableRestart, token);
    internal Task<ContainerStopResult> ObserveDockerAsync(ContainerStopSession session, CancellationToken token) => services.ContainerStops.ObserveAsync(session, token);
    internal Task<ContainerStopResult> ForceDockerAsync(ContainerStopSession session, CancellationToken token) => services.ContainerStops.ForceAsync(session, userConfirmed: true, token);
    internal Task RestorePolicyAsync(RestartPolicyChange record, CancellationToken token) => services.ContainerStops.RestorePolicyAsync(record, token);
}
