using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PortKiller.Docker;
using PortKiller.Models;
using PortKiller.Modules.Ports;
using PortKiller.Services;
using PortKiller.Desktop.Application.Coordination;
namespace PortKiller.Desktop.Application.Ports;

/// <summary>整容器批次、继续观察和累计报告的唯一所有者；关闭面板保留已发出的会话。</summary>
internal sealed class DockerOperationWorkflow
{
    private readonly PortToolServices _services;
    private readonly PortOperationWorkflow _workflow;
    private readonly PortWorkspaceSession _workspace;
    private readonly CancellationToken _lifetime;
    private readonly DesktopNotifications _notifications;
    private readonly Action<object> PresentConfirmation;
    internal DockerOperationWorkflow(PortToolServices services, PortOperationWorkflow workflow,
        PortWorkspaceSession workspace, DesktopNotifications notifications, Action<object> confirmation, CancellationToken lifetime)
    { _services = services; _workflow = workflow; _workspace = workspace; _notifications = notifications; PresentConfirmation = confirmation; _lifetime = lifetime; }
    internal event Action? Changed;
    internal event Action<FamilyOperationRequest>? NativeConfirmationRequested;
    internal string Report { get; private set; } = "";
    internal List<RestartPolicyChange> DockerPolicyChoices { get; } = new();
    internal RestartPolicyChange? SelectedPolicy { get; private set; }
    private bool _shuttingDown => _lifetime.IsCancellationRequested;
    private static bool IsProtectedProcess(PortConnection item) => item.IsKernelHeld || ProcessManagerService.IsAbsolutelyProtected(item.Pid, item.ProcessName);
    private void ShowToast(string title, string description, bool error = false) => _notifications.Show(title, description, error);
    internal bool IsDockerConfirmVisible { get; set; }
    internal string DockerDialogTitle { get; set; } = "停止 Docker 容器";
    internal string DockerConfirmDetails { get; set; } = "";
    internal bool DockerDisableRestart { get; set; }
    internal bool DockerCanForce { get; set; }
    internal bool DockerCanContinue { get; set; }
    internal bool HasPendingDockerStop { get; set; }
    private readonly List<ContainerStopPlan> _dockerPlans = new();
    private readonly List<string> _dockerReports = new();
    private List<PortConnection> _dockerNativeOrigins = new();
    private int _dockerPlanIndex;
    private ContainerStopSession? _dockerSession;
    private RestartPolicyChange? _dockerPolicyRestore;
    internal void SelectPolicy(RestartPolicyChange? record)
    {
        _dockerPolicyRestore = record;
        if (record != null)
        {
            PresentConfirmation(new DockerOperationRequest(DockerConfirmationStep.RestorePolicy, record));
            DockerConfirmDetails = $"容器：{record.ContainerName}\n完整 ID：{record.ContainerId}\nEngine：{record.EngineId}"
                + $"\n恢复为：{record.OriginalName} ({record.OriginalMaximumRetryCount})\n记录时间：{record.ChangedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
                + "\n仅在同一 Engine、同一容器且当前策略仍为 no 时执行；不会启动容器。";
        }
        NotifyDockerDialog();
    }
    internal bool CanConfirm(DockerOperationRequest request) => !_shuttingDown && IsDockerConfirmVisible && (request.Step switch
    {
        DockerConfirmationStep.Stop => !HasSession && !IsDockerPolicyReview,
        DockerConfirmationStep.ForceOrObserve => HasSession && DockerCanForce && !IsDockerPolicyReview,
        DockerConfirmationStep.RestorePolicy => IsDockerPolicyReview && request.Policy == _dockerPolicyRestore,
        _ => false
    });
    private bool DockerCanConfirm => IsDockerPolicyReview || !HasSession || DockerCanForce;
    internal bool HasSession => _dockerSession != null;
    internal bool IsDockerPolicyReview => _dockerPolicyRestore != null;
    private void NotifyDockerDialog() => Changed?.Invoke();

    internal async Task<bool> PrepareAsync(IReadOnlyList<PortConnection> rows)
    {
        var inventory = _workspace.Inventory;
        var index = EndpointOwnershipResolver.CreateIndex(inventory, _workspace.NativeSnapshot?.Items ?? rows);
        var dockerRows = rows.Where(r => !r.IsTimeWait && (r.RequiresDockerResolution
            || index.Resolve(r).Container != null)).ToArray();
        if (dockerRows.Length == 0) return false;
        if (_dockerSession != null)
        { IsDockerConfirmVisible = true; ShowToast("已有容器操作", "请先继续观察现有操作；尚未扩大目标范围。", true); return true; }

        try
        {
            var plans = await _workflow.PrepareDockerAsync(dockerRows, _lifetime);
            if (_shuttingDown) return true;
            _dockerPlans.Clear(); _dockerPlans.AddRange(plans); _dockerPlanIndex = 0; _dockerReports.Clear(); Report = "";
            _dockerNativeOrigins = PortOperationWorkflow.Freeze(rows.Except(dockerRows));
            SelectedPolicy = null; _dockerPolicyRestore = null; DockerDisableRestart = false; DockerCanForce = DockerCanContinue = false;
            DockerDialogTitle = $"停止 {plans.Count} 个 Docker 容器";
            DockerConfirmDetails = string.Join("\n\n", plans.Select(p => p.Container.Description))
                + "\n\n将停止整个容器，容器内所有服务及其他发布端口都会同时停止。"
                + "\n默认保留重启策略；always 容器可能在 Docker daemon 重启后再次启动。"
                + (_dockerNativeOrigins.Count > 0 ? $"\n另有 {_dockerNativeOrigins.Count} 条原生记录，容器处理结束后将单独确认其范围。" : "");
            PresentConfirmation(new DockerOperationRequest(DockerConfirmationStep.Stop));
            IsDockerConfirmVisible = true;
        }
        catch (OperationCanceledException) when (_shuttingDown) { }
        catch (Exception e) { ShowToast("无法确认容器归属", e.Message, true); }
        finally { NotifyDockerDialog(); }
        return true;
    }

    internal async Task ConfirmAsync(DockerOperationRequest confirmation)
    {
        if (!CanConfirm(confirmation)) return;
        NotifyDockerDialog();
        try
        {
            if (confirmation.Policy is { } restore)
            {
                await _workflow.RestorePolicyAsync(restore, _lifetime);
                SelectedPolicy = null; _dockerPolicyRestore = null; IsDockerConfirmVisible = false;
                ShowToast("已恢复重启策略", $"{restore.ContainerName}：{restore.OriginalName}");
                return;
            }
            if (_dockerSession != null)
            {
                if (!DockerCanForce) return;
                var result = await _workflow.ForceDockerAsync(_dockerSession, _lifetime);
                if (!AcceptDockerResult(result)) return;
            }
            await RunDockerPlansAsync();
        }
        catch (OperationCanceledException) when (_shuttingDown) { SaveDockerBatchReport("Unknown", "应用已关闭，停止结果尚未确认。"); }
        catch (Exception e) { HandleDockerOperationFailure(e); }
        finally { NotifyDockerDialog(); }

    }

    private async Task RunDockerPlansAsync()
    {
        while (_dockerPlanIndex < _dockerPlans.Count)
        {
            var plan = _dockerPlans[_dockerPlanIndex];
            DockerDialogTitle = "正在优雅停止容器";
            DockerConfirmDetails = plan.Container.Description + "\n\n正在等待 Engine 停止；应用超时不会自动强制终止。";
            NotifyDockerDialog();
            SaveDockerBatchReport("InProgress", "正在核验目标，尚未确认停止结果。");
            _dockerSession = await _workflow.BeginDockerAsync(plan, DockerDisableRestart, _lifetime);
            HasPendingDockerStop = true;
            SaveDockerBatchReport("Stopping", "停止操作已建立，正在观察结果。");
            var result = await _workflow.ObserveDockerAsync(_dockerSession, _lifetime);
            if (!AcceptDockerResult(result)) return;
        }
        IsDockerConfirmVisible = false; HasPendingDockerStop = false;
        ShowToast("容器处理结果", _dockerReports.LastOrDefault() ?? "没有执行目标。", _dockerReports.Any(r => !r.Contains("[Released]", StringComparison.Ordinal)));
        SaveDockerBatchReport();
        await _workspace.RefreshAsync(true);
        if (_dockerNativeOrigins.Count > 0)
        {
            var origins = _dockerNativeOrigins.Where(r => !r.IsTimeWait && !IsProtectedProcess(r)).ToList();
            var timeWaits = _dockerNativeOrigins.Where(r => r.IsTimeWait).ToList();
            var targets = await _workflow.CollectTargetsAsync(origins, _lifetime);
            int skipped = _dockerNativeOrigins.Count - origins.Count - timeWaits.Count;
            _dockerNativeOrigins.Clear();
            if (targets.Count > 0 || timeWaits.Count > 0)
                NativeConfirmationRequested?.Invoke(_workflow.PrepareFamily(targets, timeWaits, skipped, origins, string.Join("\n\n", _dockerReports)));
        }
        _dockerPlans.Clear(); _dockerPlanIndex = 0;
    }
    private bool AcceptDockerResult(ContainerStopResult result)
    {
        if (_dockerSession == null) return false;
        var plan = _dockerSession.Plan;
        if (result.State == ContainerStopState.AwaitingForceConfirmation || result.State == ContainerStopState.Unknown && result.Pending)
        {
            DockerDialogTitle = result.State == ContainerStopState.AwaitingForceConfirmation ? "容器尚未停止：请选择后续操作" : "容器结果尚未确认";
            DockerConfirmDetails = plan.Container.Description + "\n\n" + result.Detail + "\n关闭面板仅结束前台观察，不撤回已发出的停止请求。";
            DockerCanForce = result.State == ContainerStopState.AwaitingForceConfirmation;
            DockerCanContinue = true; HasPendingDockerStop = true;
            PresentConfirmation(new DockerOperationRequest(DockerConfirmationStep.ForceOrObserve)); NotifyDockerDialog();
            SaveDockerBatchReport(result.State.ToString(), result.Detail);
            return false;
        }
        _dockerReports.Add($"{plan.Container.Name} ({plan.Container.ShortId}) [{result.State}]\n{plan.Container.Description}\n"
            + (_dockerSession.DisabledRestart ? "本次已禁用重启策略，恢复记录已保存；未自动恢复。\n" : "本次保留重启策略。\n") + result.Detail);
        _dockerSession = null; _dockerPlanIndex++;
        DockerCanForce = DockerCanContinue = false; HasPendingDockerStop = false;
        SaveDockerBatchReport();
        return true;
    }

    private static string DescribeDockerPlan(ContainerStopPlan plan, string state, string detail)
        => $"{plan.Container.Name} ({plan.Container.ShortId}) [{state}]\n{plan.Container.Description}\n{detail}";

    private void SaveDockerBatchReport(string? currentState = null, string? currentDetail = null)
    {
        var entries = new List<string>(_dockerReports);
        for (int i = _dockerPlanIndex; i < _dockerPlans.Count; i++)
            entries.Add(DescribeDockerPlan(_dockerPlans[i], i == _dockerPlanIndex ? currentState ?? "NotExecuted" : "NotExecuted",
                i == _dockerPlanIndex && currentDetail != null
                    ? (_dockerSession?.DisabledRestart == true ? "本次已禁用重启策略，恢复记录已保存；未自动恢复。\n" : "") + currentDetail
                    : "尚未执行，未向该目标发送停止或强制请求。"));
        foreach (var row in _dockerNativeOrigins)
            entries.Add($"Windows [NotExecuted]\n{row.Protocol}/{row.IpVersion} {row.LocalEndpoint} · {row.ProcessName} (PID {row.Pid})\n尚未执行，需单独确认原生进程/连接范围。");
        if (entries.Count > 0) Report = string.Join("\n\n", entries);
    }

    private void HandleDockerOperationFailure(Exception error)
    {
        DockerConfirmDetails = "操作未完成：" + error.Message;
        ShowToast("容器操作未完成", error.Message + (_dockerPolicyRestore == null && _dockerSession == null
            ? "\n本批次已结束，其余目标未执行；请刷新后重新选择并确认。完整结果可复制操作报告。" : ""), true);
        // 策略恢复有独立的重试流程；已发出停止请求的会话必须保留供继续观察。
        if (_dockerPolicyRestore != null) { PresentConfirmation(new DockerOperationRequest(DockerConfirmationStep.RestorePolicy, _dockerPolicyRestore)); return; }
        if (_dockerSession != null)
        {
            DockerCanContinue = true; HasPendingDockerStop = true;
            PresentConfirmation(new DockerOperationRequest(DockerConfirmationStep.ForceOrObserve));
            SaveDockerBatchReport("Unknown", "操作或观察失败，已发出的请求仍可能生效：" + error.Message);
            return;
        }
        if (_dockerPlanIndex < _dockerPlans.Count)
        {
            _dockerReports.Add(DescribeDockerPlan(_dockerPlans[_dockerPlanIndex], "Failed",
                "未能建立停止会话：" + error.Message + "\n若策略已修改，其恢复记录会保留，请通过策略恢复入口核查。"));
            _dockerPlanIndex++;
        }
        else _dockerReports.Add("批次后续处理失败：" + error.Message);
        SaveDockerBatchReport();
        DockerConfirmDetails = Report;
        _dockerPlans.Clear(); _dockerNativeOrigins.Clear(); _dockerPlanIndex = 0;
        DockerCanForce = DockerCanContinue = HasPendingDockerStop = IsDockerConfirmVisible = false;
    }

    internal async Task ContinueAsync()
    {
        if (_shuttingDown || _dockerSession == null) return;
        IsDockerConfirmVisible = true; NotifyDockerDialog();
        try
        {
            var result = await _workflow.ObserveDockerAsync(_dockerSession, _lifetime);
            if (AcceptDockerResult(result)) await RunDockerPlansAsync();
        }
        catch (OperationCanceledException) when (_shuttingDown) { SaveDockerBatchReport("Unknown", "应用已关闭，停止结果尚未确认。"); }
        catch (Exception e) { HandleDockerOperationFailure(e); }
        finally { NotifyDockerDialog(); }

    }
    internal void CloseDialog()
    {
        IsDockerConfirmVisible = false;
        if (_dockerSession == null)
        {
            if (_dockerPolicyRestore == null && _dockerPlans.Count > 0) SaveDockerBatchReport();
            _dockerPlans.Clear(); _dockerNativeOrigins.Clear(); SelectedPolicy = null; _dockerPolicyRestore = null;

        }
    }

    internal async Task ReviewPolicyAsync()
    {
        if (_dockerSession != null) return;

        try
        {
            var records = await _services.DockerPolicies.ReadAsync(_lifetime);
            if (records.Count == 0) { ShowToast("没有策略恢复记录", "本工具尚无待恢复的重启策略。"); return; }
            DockerPolicyChoices.Clear();
            foreach (var record in records) DockerPolicyChoices.Add(record);
            DockerDialogTitle = "恢复容器重启策略";
            SelectedPolicy = DockerPolicyChoices[0]; SelectPolicy(SelectedPolicy);
            DockerCanForce = DockerCanContinue = false; IsDockerConfirmVisible = true;
        }
        catch (OperationCanceledException) when (_shuttingDown) { }
        catch (Exception e) { ShowToast("无法读取策略记录", e.Message, true); }
        finally { NotifyDockerDialog(); }

    }
}
