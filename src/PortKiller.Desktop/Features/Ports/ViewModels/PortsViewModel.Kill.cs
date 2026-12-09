using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PortKiller.Desktop.Application.Coordination;
using PortKiller.Desktop.Application.Ports;
using PortKiller.Models;
using PortKiller.Services;

namespace PortKiller.Features.Ports;

/// <summary>PortsViewModel 分部类：终止、释放、拦截/退出二次确认与复制/Toast 反馈。</summary>
public partial class PortsViewModel
{
    private readonly ConfirmationCoordinator _exitConfirmation = new();

    public ObservableCollection<InterceptChip> FamilyConfirmChips { get; } = new();
    public ObservableCollection<InterceptChip> InterceptChips { get; } = new();
    public Guid? ExitConfirmationId => _exitConfirmation.Id;

    [ObservableProperty] private bool _isFamilyConfirmVisible;
    [ObservableProperty] private string _familyConfirmDesc = string.Empty;
    [ObservableProperty] private bool _isInterceptVisible;
    [ObservableProperty] private bool _interceptRiskChecked;
    [ObservableProperty] private bool _interceptHasForceable;
    [ObservableProperty] private string _interceptDesc =
        "PID 4 (System) 属 Windows 内核保护进程，强制终止会立即触发蓝屏 (BSOD) 并可能导致未保存数据丢失。该指令已被 PortKiller 安全策略拦截，系统运行不受影响。";
    [ObservableProperty] private bool _isExitConfirmVisible;
    [ObservableProperty] private string _exitConfirmText =
        "PortKiller 仍在后台运行实时监听。退出后端口变化将不再被追踪，确定要结束程序吗？";

    public static bool PortStillOccupied(PortConnection origin, PortConnection current) => PortOperationWorkflow.PortStillOccupied(origin, current);
    public static bool IsProtectedProcess(PortConnection item) => item.IsKernelHeld || ProcessManagerService.IsAbsolutelyProtected(item.Pid, item.ProcessName);

    // ── 单行 / 批量终止与正常关闭 ───────────────────────────────────────
    [RelayCommand] public Task KillFocusedAsync() => KillRowAsync(_focusedItem);
    [RelayCommand] public Task KillFocusedTreeAsync() => KillRowAsync(_focusedItem, includeAncestors: false);
    [RelayCommand] private Task CloseFocusedWindowAsync() => CloseRowWindowAsync(_focusedItem);

    internal Task KillRowAsync(PortConnection? row, bool includeAncestors = true)
    {
        var target = row == null ? null : PortSnapshots.Copy(row);
        return _dependencies.Tasks.Run(async () =>
        {
            if (!TryBeginOperation()) return;
            try
            {
                if (target == null) { ShowToast("未选中目标", "请先选择需要处理的记录。", true); return; }
                if (await TryHandleDockerRowsAsync([target])) return;
                if (target.IsKernelHeld) { OpenIntercept([target], includeAncestors ? "single" : "tree"); return; }

                var targets = await _workflow.CollectTargetsAsync([target], _lifetime, includeAncestors);
                if (_shuttingDown) return;
                if (targets.Count == 0) { ShowToast("没有可终止的目标", "目标已退出、受保护或身份无法核验，请刷新后重新确认。", true); return; }
                if (targets.Count > 1)
                    OpenFamilyConfirm(targets, target.Pid, $"请确认本次终止的 {targets.Count} 个关联进程。", origins: [target]);
                else
                    await ExecuteBulkCoreAsync(_workflow.PrepareFamily(targets, [], 0, [target]));
            }
            catch (OperationCanceledException) when (_shuttingDown) { }
            catch (Exception error) { ReportFailure("终止失败", error); }
            finally { FinishOperationStep(); }
        });
    }

    internal Task CloseRowWindowAsync(PortConnection? row)
    {
        var item = row == null ? null : PortSnapshots.Copy(row);
        return _dependencies.Tasks.Run(async () =>
        {
            if (item == null || !item.ProcessIdentity.IsVerified || item.IsKernelHeld || item.IsTimeWait || item.RequiresDockerResolution)
            { ShowToast("无法请求正常关闭", "请选择身份已核验的普通桌面应用。", true); return; }
            if (!TryBeginOperation()) return;
            try
            {
                var result = await _workflow.RequestWindowCloseAsync(item, _lifetime);
                var messages = new List<string> { result.Message };
                var failures = new List<string>(result.Failures);
                if (result.RequestedCount > 0)
                    await _workflow.VerifyOriginsAsync([item], failures, _lifetime, messages, result.ConfirmedExitedIdentities);
                await RefreshCoreAsync(true);
                _lastOperationReport = string.Join("\n", messages.Concat(failures).Distinct());
                ShowToast("正常关闭结果", result.Message, failures.Count > 0, recordReport: false);
            }
            catch (OperationCanceledException) when (_shuttingDown) { }
            catch (Exception error) { ReportFailure("请求正常关闭失败", error); }
            finally { FinishOperationStep(); }
        });
    }

    [RelayCommand]
    public Task KillCheckedAsync() => _dependencies.Tasks.Run(async () =>
    {
        if (!TryBeginOperation()) return;
        try
        {
            var checkedRows = PortOperationWorkflow.Freeze(FilteredItems.Where(x => x.IsChecked));
            if (checkedRows.Count == 0) { ShowToast("未勾选记录", "请先勾选需要处理的端口。", true); return; }
            if (await TryHandleDockerRowsAsync(checkedRows)) return;

            var timeWaits = checkedRows.Where(x => x.IsTimeWait).ToList();
            var protectedRows = checkedRows.Where(x => !x.IsTimeWait && IsProtectedProcess(x)).DistinctBy(x => x.Pid).ToList();
            var origins = checkedRows.Where(x => !x.IsTimeWait && !IsProtectedProcess(x) && x.Pid > 0).ToList();
            var roots = origins.DistinctBy(x => x.ProcessIdentity).ToList();
            if (roots.Count == 0 && timeWaits.Count == 0)
            {
                if (protectedRows.Count > 0) OpenIntercept(protectedRows, "batch");
                else ShowToast("没有可执行的目标", "目标已退出或不支持此操作。", true);
                return;
            }

            var targets = await _workflow.CollectTargetsAsync(roots, _lifetime);
            if (_shuttingDown) return;
            if (targets.Any(t => roots.All(r => r.ProcessIdentity != t.Identity)))
                OpenFamilyConfirm(targets, roots.Count == 1 ? roots[0].Pid : -1,
                    $"根据父子关系展开为 {targets.Count} 个目标，请确认关联进程的终止范围。", timeWaits, protectedRows.Count, origins);
            else await ExecuteBulkCoreAsync(_workflow.PrepareFamily(targets, timeWaits, protectedRows.Count, origins));
        }
        catch (OperationCanceledException) when (_shuttingDown) { }
        catch (Exception ex) { ReportFailure("批量目标查询失败", ex); }
        finally { FinishOperationStep(); }
    });

    private async Task ExecuteBulkCoreAsync(FamilyOperationRequest request)
    {
        try
        {
            var report = await _workflow.ExecuteFamilyAsync(request, _lifetime);
            await RefreshCoreAsync(true);
            _lastOperationReport = string.IsNullOrEmpty(request.PreviousReport)
                ? report.Detail : request.PreviousReport + "\n\nWindows 原生目标：\n" + report.Detail;
            if (_shuttingDown) return;
            ShowToast(report.Failures.Count > 0 ? "批量操作未全部成功" : "批量处理完成",
                report.Failures.FirstOrDefault() ?? report.Messages.FirstOrDefault() ?? "没有目标",
                report.Failures.Count > 0, recordReport: false);
        }
        catch (OperationCanceledException) when (_shuttingDown) { }
        catch (Exception ex) { ReportFailure("批量操作失败", ex); }
    }

    // ── 家族确认 / 系统保护拦截 / 退出确认 ──────────────────────────────
    private void OpenFamilyConfirm(List<ProcessTerminationTarget> targets, int primaryPid, string desc,
        List<PortConnection>? pendingTimeWaits = null, int skippedProtected = 0,
        List<PortConnection>? origins = null, string? previousReport = null)
    {
        var request = _workflow.PrepareFamily(targets, pendingTimeWaits ?? new(), skippedProtected, origins ?? new(), previousReport);
        PresentConfirmation(request, ProcessConfirmationLifetime);
        if (request.TimeWaits.Count > 0) desc += $" 另有 {request.TimeWaits.Count} 个 TIME_WAIT 孤儿连接将同时注入 RST 释放。";
        FamilyConfirmDesc = desc;
        FamilyConfirmChips.Clear();
        foreach (var target in targets)
        {
            string started = DateTime.FromFileTimeUtc(target.Identity.CreationTime).ToLocalTime().ToString("HH:mm:ss.fff");
            FamilyConfirmChips.Add(new InterceptChip($"PID {target.Pid} · {target.Name} · {started}", target.Pid == primaryPid));
        }
        StatusMessage = $"[家族终止] 待确认：{targets.Count} 个关联进程将被一并终止。";
        IsFamilyConfirmVisible = true;
    }

    [RelayCommand] public void CancelFamilyKill(Guid? requestId = null) { if (CancelConfirmation(requestId)) IsFamilyConfirmVisible = false; }

    [RelayCommand]
    public Task ConfirmFamilyKillAsync(Guid? requestId = null) => _dependencies.Tasks.Run(async () =>
    {
        if (ContinueConfirmation<FamilyOperationRequest>(requestId) is not { } request) return;
        try { IsFamilyConfirmVisible = false; await ExecuteBulkCoreAsync(request); }
        finally { FinishOperationStep(); }
    });

    private void OpenIntercept(IEnumerable<PortConnection> targets, string mode)
    {
        var items = PortOperationWorkflow.Freeze(targets);
        PresentConfirmation(new InterceptOperationRequest(items.AsReadOnly(), mode), ProcessConfirmationLifetime);
        InterceptRiskChecked = false;
        InterceptHasForceable = items.Any(item => PortOperationWorkflow.CanConfirmIntercept(item, mode));
        InterceptChips.Clear();
        foreach (var t in items) InterceptChips.Add(new InterceptChip($"PID {t.Pid} · {t.ProcessName}", IsProtectedProcess(t)));

        var first = items.FirstOrDefault();
        InterceptDesc = !InterceptHasForceable
            ? (first is null ? "没有可核验的进程目标，请刷新后重试。"
                : $"PID {first.Pid} ({first.ProcessName}) 的关闭请求已拦截。请打开「内核诊断」查看占用来源与影响范围。")
            : (first is null ? "目标进程属系统保护范围，指令已被安全策略拦截。"
                : $"PID {first.Pid} ({first.ProcessName}) 属 Windows 特权服务进程，强制终止可能导致依赖它的功能异常甚至会话崩溃。该指令已被 PortKiller 安全策略拦截；确认风险后可真实强制执行（绝对保护级目标会被自动跳过）。");
        StatusMessage = $"[拦截] 已阻止对 {items.Count} 个受保护目标的终止指令。";
        IsInterceptVisible = true;
    }

    [RelayCommand] public void CancelIntercept(Guid? requestId = null) { if (CancelConfirmation(requestId)) IsInterceptVisible = false; }

    [RelayCommand]
    private async Task OpenKernelFromInterceptAsync()
    {
        int? port = _focusedItem?.LocalPort;
        CancelIntercept(ConfirmationId);
        if (port is { } value && DiagnosisRequested is { } diagnose) await diagnose(value);
    }

    [RelayCommand]
    public Task ConfirmInterceptAsync(Guid? requestId = null) => _dependencies.Tasks.Run(async () =>
    {
        if (!InterceptRiskChecked || !InterceptHasForceable) return;
        if (ContinueConfirmation<InterceptOperationRequest>(requestId) is not { } request) return;
        try
        {
            IsInterceptVisible = false;
            if (await TryHandleDockerRowsAsync(request.Targets)) return;
            var results = await _workflow.ExecuteInterceptAsync(request, _lifetime);
            var failures = results.SelectMany(x => x.Failures).ToList();
            var messages = results.Select(x => x.Message).ToList();
            if (results.Any(x => x.RequestedCount > 0))
            {
                var exited = results.SelectMany(x => x.ConfirmedExitedIdentities).ToHashSet();
                var confirmed = request.Targets.Where(row => PortOperationWorkflow.CanConfirmIntercept(row, request.Mode)).ToArray();
                await _workflow.VerifyOriginsAsync(confirmed, failures, _lifetime, messages, exited);
            }
            await RefreshCoreAsync(true);
            _lastOperationReport = string.Join("\n", messages.Concat(failures));
            if (_shuttingDown) return;
            ShowToast(failures.Count > 0 ? "强制终止未全部成功" : "强制终止完成",
                failures.FirstOrDefault() ?? $"已确认退出 {results.Sum(x => x.AffectedCount)} 个进程。",
                failures.Count > 0, recordReport: false);
        }
        catch (OperationCanceledException) when (_shuttingDown) { }
        catch (Exception ex) { ReportFailure("强制终止失败", ex); }
        finally { FinishOperationStep(); }
    });

    partial void OnIsExitConfirmVisibleChanged(bool value)
    {
        if (value) _exitConfirmation.Publish(new ExitConfirmationRequest());
        else _exitConfirmation.Clear();
        OnPropertyChanged(nameof(ExitConfirmationId));
    }

    [RelayCommand] public void CancelExit(Guid? requestId = null) { if (_exitConfirmation.Cancel(requestId)) IsExitConfirmVisible = false; }

    [RelayCommand]
    public void ConfirmExit(Guid? requestId = null)
    {
        if (_shuttingDown || _exitConfirmation.Take<ExitConfirmationRequest>(requestId) == null) return;
        IsExitConfirmVisible = false;
        RequestShutdown?.Invoke();
    }

    // ── TIME_WAIT 释放 ──────────────────────────────────────────────────
    [RelayCommand]
    public Task ReleaseFocusedTcpAsync()
    {
        if (_focusedItem == null) { ShowToast("未选中连接", "请选择 IPv4 TCP TIME_WAIT 记录。", true); return Task.CompletedTask; }
        PortConnection[] targets = [_focusedItem];
        return _dependencies.Tasks.Run(async () =>
        {
            if (!TryBeginOperation()) return;
            try { if (EnsureReleasePermission()) await ReleaseConnectionsCoreAsync(targets); }
            finally { FinishOperationStep(); }
        });
    }

    [RelayCommand]
    public Task ReleaseAllTimeWaitAsync() => _dependencies.Tasks.Run(async () =>
    {
        if (!TryBeginOperation()) return;
        try
        {
            if (!EnsureReleasePermission()) return;
            await RefreshCoreAsync(true);
            if (_shuttingDown || HasScanError) return;
            var targets = _allItems.Where(x => x.IsTimeWait).ToList();
            if (targets.Count == 0)
            { ShowToast("没有 TIME_WAIT 连接", "一键释放仅清理关闭后的 IPv4 TCP 连接；监听端口请使用终止或诊断。"); return; }
            await ReleaseConnectionsCoreAsync(targets);
        }
        catch (OperationCanceledException) when (_shuttingDown) { }
        catch (Exception ex) { ReportFailure("释放失败", ex); }
        finally { FinishOperationStep(); }
    });

    private bool EnsureReleasePermission()
    {
        if (_shuttingDown) return false;
        bool isAdmin = _system.IsAdministrator();
        AdministratorStatusChanged?.Invoke(isAdmin);
        if (isAdmin) return true;
        ShowToast("释放需要管理员权限", "请使用「以管理员身份重启」后重试；尚未执行释放操作 [Win32 317]。", true);
        return false;
    }

    private async Task ReleaseConnectionsCoreAsync(IReadOnlyList<PortConnection> targets)
    {
        try
        {
            var report = await _workflow.ReleaseAsync(targets, _lifetime);
            _lastOperationReport = report.Detail;
            if (_shuttingDown) return;
            await RefreshCoreAsync(true);
            string title = report.Failures.Count > 0 ? "释放未全部成功"
                : report.Unsupported > 0 ? "部分连接不支持释放" : $"已确认 {report.Released} 条连接消失";
            ShowToast(title, report.Failures.FirstOrDefault() ?? report.Summary, report.Failures.Count > 0 || report.Unsupported > 0);
            _lastOperationReport = report.Detail;
            StatusMessage = report.Summary;
        }
        catch (OperationCanceledException) when (_shuttingDown) { }
        catch (Exception ex) { ReportFailure("释放失败", ex); }
    }

    // ── 诊断、复制、文件定位、Toast 与关停 ──────────────────────────────
    [RelayCommand]
    public async Task DiagnoseFocusedAsync()
    {
        if (_focusedItem == null) { ShowToast("未选中目标", "请选择需要诊断的端口。", true); return; }
        if (DiagnosisRequested is { } diagnose) await diagnose(_focusedItem.LocalPort);
    }

    [RelayCommand]
    public async Task CopyFocusedRowAsync()
    {
        var item = _focusedItem ?? FilteredItems.FirstOrDefault(x => x.IsChecked);
        if (item == null) { ShowToast("没有可复制的内容", "请先选中一行或勾选任意记录。", isError: true); return; }
        await _clipboard.SetTextAsync(item.CopySummary);
        ShowToast("已复制当前行数据", "制表符分隔，可直接粘贴到 Excel");
    }

    [RelayCommand]
    public async Task CopyEndpointAsync()
    {
        if (_focusedItem == null) return;
        await _clipboard.SetTextAsync(_focusedItem.LocalEndpoint);
        ShowToast("已复制端点", _focusedItem.LocalEndpoint);
    }

    [RelayCommand]
    public async Task CopyEndpointOwnerAsync()
    {
        if (_focusedItem == null) return;
        await _clipboard.SetTextAsync(_focusedItem.EndpointOwnerSummary);
        ShowToast("已复制端点与对象标识", _focusedItem.LocalEndpoint);
    }

    [RelayCommand] public Task CopyInspectorAsync() => Inspector.CopyInspectorAsync();
    [RelayCommand] public Task CopyExePathAsync() => Inspector.CopyExePathAsync();
    [RelayCommand] public void OpenServicesManager() => _system.OpenServicesManager();

    [RelayCommand]
    public void OpenProcessLocation()
    {
        if (_focusedItem == null) { ShowToast("无法定位文件", "该连接已不存在，请刷新后重试。", isError: true); return; }
        if (_focusedItem.IsDockerPublication) { ShowToast("容器没有宿主可执行文件", "请通过容器详情中的镜像及 Compose 信息定位服务。", true); return; }
        if (!_system.OpenProcessLocation(_focusedItem.Pid))
            ShowToast("无法定位文件", $"PID {_focusedItem.Pid} 无权限访问或进程已退出。", isError: true);
    }

    [RelayCommand]
    public async Task CopyOperationReportAsync()
    {
        if (string.IsNullOrWhiteSpace(_lastOperationReport)) return;
        await _clipboard.SetTextAsync(_lastOperationReport);
        StatusMessage = "已复制完整操作报告。";
    }

    public void ShowToast(string title, string description, bool isError = false, bool recordReport = true)
    {
        if (_shuttingDown) return;
        if (recordReport) _lastOperationReport = $"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}\n{title}\n{description}";
        ToastTitle = title;
        ToastDescription = description;
        ToastIsError = isError;
        IsUpdateToast = false;
        ToastHasDetailAction = true;
        IsToastVisible = true;

        _toastCancellation?.Cancel();
        _toastCancellation?.Dispose();
        var cts = _toastCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _ = _dependencies.Tasks.Run(async () =>
        {
            try { await Task.Delay(TimeSpan.FromSeconds(6), cts.Token); if (!_shuttingDown) IsToastVisible = false; }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        });
    }

    [RelayCommand] public void DismissToast() { IsToastVisible = false; _toastCancellation?.Cancel(); }

    internal void StopCore()
    {
        _exitConfirmation.Clear();
        _confirmations.Changed -= OnConfirmationChanged;
        _confirmations.Clear();
        _dockerWorkflow.Changed -= SynchronizeDocker;
        _dockerWorkflow.NativeConfirmationRequested -= OpenDockerNativeConfirmation;
        _dependencies.Workspace.ScanPublished -= ApplyPublishedScan;
        _dependencies.Workspace.ScanningChanged -= OnWorkspaceScanning;
        _dependencies.Workspace.ScanFailed -= OnWorkspaceScanFailed;
        _dependencies.Notifications.TryCleanup("ToastShutdown", () => { _toastCancellation?.Cancel(); _toastCancellation?.Dispose(); _toastCancellation = null; });
        _dependencies.Notifications.TryCleanup("SearchShutdown", () => { _searchDebounceCts?.Cancel(); _searchDebounceCts?.Dispose(); _searchDebounceCts = null; });
        _dependencies.Notifications.TryCleanup("PortQueriesShutdown", DisposeProcessMetadata);
        _dependencies.Notifications.Published -= OnDesktopNotice;
        Inspector.FilterRequested -= OnInspectorFilter;
        Inspector.KillRequested -= OnInspectorKill;
        Inspector.DiagnosisRequested -= OnInspectorDiagnosis;
        foreach (var item in FilteredItems) item.PropertyChanged -= OnItemPropertyChanged;
    }
}
