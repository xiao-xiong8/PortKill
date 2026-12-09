using PortKiller.Desktop.Application.Coordination;
using PortKiller.Docker;
using PortKiller.Models;
using PortKiller.Modules.Ports;
using PortKiller.Services;

namespace PortKiller.Desktop.Application.Ports;

/// <summary>整容器批次、继续观察与累计报告的所有者。</summary>
internal sealed class DockerOperationWorkflow(PortToolServices services, PortOperationWorkflow workflow,
    PortWorkspaceSession workspace, DesktopNotifications notifications, Action<object> presentConfirmation, CancellationToken lifetime)
{
    private readonly List<ContainerStopPlan> _plans = new();
    private readonly List<string> _reports = new();
    private List<PortConnection> _nativeOrigins = new();
    private int _planIndex;
    private ContainerStopSession? _session;
    private RestartPolicyChange? _policyRestore;

    internal event Action? Changed;
    internal event Action<FamilyOperationRequest>? NativeConfirmationRequested;

    internal string Report { get; private set; } = "";
    internal List<RestartPolicyChange> DockerPolicyChoices { get; } = new();
    internal RestartPolicyChange? SelectedPolicy { get; private set; }
    internal bool IsDockerConfirmVisible { get; set; }
    internal string DockerDialogTitle { get; set; } = "停止 Docker 容器";
    internal string DockerConfirmDetails { get; set; } = "";
    internal bool DockerDisableRestart { get; set; }
    internal bool DockerCanForce { get; set; }
    internal bool DockerCanContinue { get; set; }
    internal bool HasPendingDockerStop { get; set; }
    internal bool HasSession => _session != null;
    internal bool IsDockerPolicyReview => _policyRestore != null;

    private bool IsStopping => lifetime.IsCancellationRequested;
    private static bool IsProtectedProcess(PortConnection item) => item.IsKernelHeld || ProcessManagerService.IsAbsolutelyProtected(item.Pid, item.ProcessName);
    private void Notify() => Changed?.Invoke();

    internal void SelectPolicy(RestartPolicyChange? record)
    {
        _policyRestore = record;
        if (record != null)
        {
            presentConfirmation(new DockerOperationRequest(DockerConfirmationStep.RestorePolicy, record));
            DockerConfirmDetails = $"容器：{record.ContainerName}\n完整 ID：{record.ContainerId}\nEngine：{record.EngineId}"
                + $"\n恢复为：{record.OriginalName} ({record.OriginalMaximumRetryCount})\n记录时间：{record.ChangedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
                + "\n仅在同一 Engine、同一容器且当前策略仍为 no 时执行；不会启动容器。";
        }
        Notify();
    }

    internal bool CanConfirm(DockerOperationRequest request) => !IsStopping && IsDockerConfirmVisible && (request.Step switch
    {
        DockerConfirmationStep.Stop => !HasSession && !IsDockerPolicyReview,
        DockerConfirmationStep.ForceOrObserve => HasSession && DockerCanForce && !IsDockerPolicyReview,
        DockerConfirmationStep.RestorePolicy => IsDockerPolicyReview && request.Policy == _policyRestore,
        _ => false
    });

    internal async Task<bool> PrepareAsync(IReadOnlyList<PortConnection> rows)
    {
        var index = EndpointOwnershipResolver.CreateIndex(workspace.Inventory, workspace.NativeSnapshot?.Items ?? rows);
        var dockerRows = rows.Where(r => !r.IsTimeWait && (r.RequiresDockerResolution || index.Resolve(r).Container != null)).ToArray();
        if (dockerRows.Length == 0) return false;
        if (_session != null) { IsDockerConfirmVisible = true; notifications.Show("已有容器操作", "请先继续观察现有操作；尚未扩大目标范围。", true); return true; }

        try
        {
            var plans = await workflow.PrepareDockerAsync(dockerRows, lifetime);
            if (IsStopping) return true;
            _plans.Clear(); _plans.AddRange(plans); _planIndex = 0; _reports.Clear(); Report = "";
            _nativeOrigins = PortOperationWorkflow.Freeze(rows.Except(dockerRows));
            SelectedPolicy = null; _policyRestore = null; DockerDisableRestart = DockerCanForce = DockerCanContinue = false;
            DockerDialogTitle = $"停止 {plans.Count} 个 Docker 容器";
            DockerConfirmDetails = string.Join("\n\n", plans.Select(p => p.Container.Description))
                + "\n\n将停止整个容器，容器内所有服务及其他发布端口都会同时停止。"
                + "\n默认保留重启策略；always 容器可能在 Docker daemon 重启后再次启动。"
                + (_nativeOrigins.Count > 0 ? $"\n另有 {_nativeOrigins.Count} 条原生记录，容器处理结束后将单独确认其范围。" : "");
            presentConfirmation(new DockerOperationRequest(DockerConfirmationStep.Stop));
            IsDockerConfirmVisible = true;
        }
        catch (OperationCanceledException) when (IsStopping) { }
        catch (Exception e) { notifications.Show("无法确认容器归属", e.Message, true); }
        finally { Notify(); }
        return true;
    }

    internal async Task ConfirmAsync(DockerOperationRequest confirmation)
    {
        if (!CanConfirm(confirmation)) return;
        Notify();
        try
        {
            if (confirmation.Policy is { } restore)
            {
                await workflow.RestorePolicyAsync(restore, lifetime);
                SelectedPolicy = null; _policyRestore = null; IsDockerConfirmVisible = false;
                notifications.Show("已恢复重启策略", $"{restore.ContainerName}：{restore.OriginalName}");
                return;
            }
            if (_session != null)
            {
                if (!DockerCanForce) return;
                if (!AcceptResult(await workflow.ForceDockerAsync(_session, lifetime))) return;
            }
            await RunPlansAsync();
        }
        catch (OperationCanceledException) when (IsStopping) { SaveBatchReport("Unknown", "应用已关闭，停止结果尚未确认。"); }
        catch (Exception e) { HandleFailure(e); }
        finally { Notify(); }
    }

    private async Task RunPlansAsync()
    {
        while (_planIndex < _plans.Count)
        {
            var plan = _plans[_planIndex];
            DockerDialogTitle = "正在优雅停止容器";
            DockerConfirmDetails = plan.Container.Description + "\n\n正在等待 Engine 停止；应用超时不会自动强制终止。";
            Notify();
            SaveBatchReport("InProgress", "正在核验目标，尚未确认停止结果。");
            _session = await workflow.BeginDockerAsync(plan, DockerDisableRestart, lifetime);
            HasPendingDockerStop = true;
            SaveBatchReport("Stopping", "停止操作已建立，正在观察结果。");
            if (!AcceptResult(await workflow.ObserveDockerAsync(_session, lifetime))) return;
        }
        IsDockerConfirmVisible = HasPendingDockerStop = false;
        notifications.Show("容器处理结果", _reports.LastOrDefault() ?? "没有执行目标。", _reports.Any(r => !r.Contains("[Released]", StringComparison.Ordinal)));
        SaveBatchReport();
        await workspace.RefreshAsync(true);
        if (_nativeOrigins.Count > 0)
        {
            var origins = _nativeOrigins.Where(r => !r.IsTimeWait && !IsProtectedProcess(r)).ToList();
            var timeWaits = _nativeOrigins.Where(r => r.IsTimeWait).ToList();
            var targets = await workflow.CollectTargetsAsync(origins, lifetime);
            int skipped = _nativeOrigins.Count - origins.Count - timeWaits.Count;
            _nativeOrigins.Clear();
            if (targets.Count > 0 || timeWaits.Count > 0)
                NativeConfirmationRequested?.Invoke(workflow.PrepareFamily(targets, timeWaits, skipped, origins, string.Join("\n\n", _reports)));
        }
        _plans.Clear(); _planIndex = 0;
    }

    private bool AcceptResult(ContainerStopResult result)
    {
        if (_session == null) return false;
        var plan = _session.Plan;
        if (result.State == ContainerStopState.AwaitingForceConfirmation || (result.State == ContainerStopState.Unknown && result.Pending))
        {
            DockerDialogTitle = result.State == ContainerStopState.AwaitingForceConfirmation ? "容器尚未停止：请选择后续操作" : "容器结果尚未确认";
            DockerConfirmDetails = plan.Container.Description + "\n\n" + result.Detail + "\n关闭面板仅结束前台观察，不撤回已发出的停止请求。";
            DockerCanForce = result.State == ContainerStopState.AwaitingForceConfirmation;
            DockerCanContinue = HasPendingDockerStop = true;
            presentConfirmation(new DockerOperationRequest(DockerConfirmationStep.ForceOrObserve));
            Notify();
            SaveBatchReport(result.State.ToString(), result.Detail);
            return false;
        }
        _reports.Add($"{plan.Container.Name} ({plan.Container.ShortId}) [{result.State}]\n{plan.Container.Description}\n"
            + (_session.DisabledRestart ? "本次已禁用重启策略，恢复记录已保存；未自动恢复。\n" : "本次保留重启策略。\n") + result.Detail);
        _session = null; _planIndex++;
        DockerCanForce = DockerCanContinue = HasPendingDockerStop = false;
        SaveBatchReport();
        return true;
    }

    private static string DescribePlan(ContainerStopPlan plan, string state, string detail)
        => $"{plan.Container.Name} ({plan.Container.ShortId}) [{state}]\n{plan.Container.Description}\n{detail}";

    private void SaveBatchReport(string? currentState = null, string? currentDetail = null)
    {
        var entries = new List<string>(_reports);
        for (int i = _planIndex; i < _plans.Count; i++)
            entries.Add(DescribePlan(_plans[i], i == _planIndex ? currentState ?? "NotExecuted" : "NotExecuted",
                i == _planIndex && currentDetail != null
                    ? (_session?.DisabledRestart == true ? "本次已禁用重启策略，恢复记录已保存；未自动恢复。\n" : "") + currentDetail
                    : "尚未执行，未向该目标发送停止或强制请求。"));
        foreach (var row in _nativeOrigins)
            entries.Add($"Windows [NotExecuted]\n{row.Protocol}/{row.IpVersion} {row.LocalEndpoint} · {row.ProcessName} (PID {row.Pid})\n尚未执行，需单独确认原生进程/连接范围。");
        if (entries.Count > 0) Report = string.Join("\n\n", entries);
    }

    private void HandleFailure(Exception error)
    {
        DockerConfirmDetails = "操作未完成：" + error.Message;
        notifications.Show("容器操作未完成", error.Message + (_policyRestore == null && _session == null
            ? "\n本批次已结束，其余目标未执行；请刷新后重新选择并确认。完整结果可复制操作报告。" : ""), true);
        if (_policyRestore != null) { presentConfirmation(new DockerOperationRequest(DockerConfirmationStep.RestorePolicy, _policyRestore)); return; }
        if (_session != null)
        {
            DockerCanContinue = HasPendingDockerStop = true;
            presentConfirmation(new DockerOperationRequest(DockerConfirmationStep.ForceOrObserve));
            SaveBatchReport("Unknown", "操作或观察失败，已发出的请求仍可能生效：" + error.Message);
            return;
        }
        if (_planIndex < _plans.Count)
            _reports.Add(DescribePlan(_plans[_planIndex++], "Failed", "未能建立停止会话：" + error.Message + "\n若策略已修改，其恢复记录会保留，请通过策略恢复入口核查。"));
        else _reports.Add("批次后续处理失败：" + error.Message);
        SaveBatchReport();
        DockerConfirmDetails = Report;
        _plans.Clear(); _nativeOrigins.Clear(); _planIndex = 0;
        DockerCanForce = DockerCanContinue = HasPendingDockerStop = IsDockerConfirmVisible = false;
    }

    internal async Task ContinueAsync()
    {
        if (IsStopping || _session == null) return;
        IsDockerConfirmVisible = true; Notify();
        try { if (AcceptResult(await workflow.ObserveDockerAsync(_session, lifetime))) await RunPlansAsync(); }
        catch (OperationCanceledException) when (IsStopping) { SaveBatchReport("Unknown", "应用已关闭，停止结果尚未确认。"); }
        catch (Exception e) { HandleFailure(e); }
        finally { Notify(); }
    }

    internal void CloseDialog()
    {
        IsDockerConfirmVisible = false;
        if (_session != null) return;
        if (_policyRestore == null && _plans.Count > 0) SaveBatchReport();
        _plans.Clear(); _nativeOrigins.Clear(); SelectedPolicy = null; _policyRestore = null;
    }

    internal async Task ReviewPolicyAsync()
    {
        if (_session != null) return;
        try
        {
            var records = await services.DockerPolicies.ReadAsync(lifetime);
            if (records.Count == 0) { notifications.Show("没有策略恢复记录", "本工具尚无待恢复的重启策略。"); return; }
            DockerPolicyChoices.Clear();
            foreach (var r in records) DockerPolicyChoices.Add(r);
            DockerDialogTitle = "恢复容器重启策略";
            SelectedPolicy = DockerPolicyChoices[0];
            SelectPolicy(SelectedPolicy);
            DockerCanForce = DockerCanContinue = false; IsDockerConfirmVisible = true;
        }
        catch (OperationCanceledException) when (IsStopping) { }
        catch (Exception e) { notifications.Show("无法读取策略记录", e.Message, true); }
        finally { Notify(); }
    }
}
