using PortKiller.Desktop.Application.Ports;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PortKiller.Models;
using PortKiller.Native;
using PortKiller.Services;

namespace PortKiller.Features.Ports;

/// <summary>PortsViewModel 分部类：智能家族杀与终止确认。</summary>
public partial class PortsViewModel
{
    /// <summary>
    /// 行级「终止」= 智能家族杀：先收集真实父子树与守护包装器。
    /// nginx 类 master/worker 守护软件只杀单 PID 会被立即重生（或孤儿 worker
    /// 继续持有继承的监听套接字），操作前列出真实关联进程，结果以退出确认和端点复检为准。
    /// 目标唯一时保持旧的无感直杀；多目标弹确认框防 chrome 等多实例软件误杀。
    /// </summary>
    [RelayCommand]
    public Task KillFocusedAsync()
     => _dependencies.Tasks.Run(() => KillFocusedAsyncCore());
    private async Task KillFocusedAsyncCore()
    {
        if (!TryBeginOperation()) return;
        try
        {
        var item = _focusedItem == null ? null : PortSnapshots.Copy(_focusedItem);

        if (item == null) { ShowToast("未选中目标", "请先选择需要处理的记录。", true); return; }
        if (await TryHandleDockerRowsAsync(new[] { item })) return;
        if (item.IsKernelHeld) { OpenIntercept(new[] { item }, "single"); return; }

        try
        {
            var targets = await _workflow.CollectTargetsAsync(new[] { item }, _lifetime);
            if (_shuttingDown) return;
            if (targets.Count == 0) { ShowToast("没有可终止的目标", "目标已退出或属于保护范围。", true); return; }
            if (targets.Count > 1)
                OpenFamilyConfirm(targets, item.Pid, $"根据父子关系找到 {targets.Count} 个关联进程；请确认本次终止范围。",
                    origins: new List<PortConnection> { item });
            else await ExecuteBulkCoreAsync(targets, new(), 0, new() { item });
        }
        catch (OperationCanceledException) when (_shuttingDown) { }
        catch (Exception ex) { ReportFailure("终止失败", ex); }

        }
        finally { FinishOperationStep(); }
    }

    /// <summary>相同绑定地址与通配地址存在冲突；IPv4 和 IPv6 不混为同一个端点。</summary>
    public static bool PortStillOccupied(PortConnection origin, PortConnection current) => PortOperationWorkflow.PortStillOccupied(origin, current);

    /// <summary>只陈述复检证据；端口易主不能直接断言套接字继承或自动杀新进程。</summary>

    // ══════════════════════════════════════════════════════════════════
    //  家族终止确认弹窗（多目标守护软件：列清单确认后一网打尽）
    // ══════════════════════════════════════════════════════════════════

    [ObservableProperty] private bool _isFamilyConfirmVisible;
    [ObservableProperty] private string _familyConfirmDesc = string.Empty;

    /// <summary>将被终止的目标 chips（主目标高亮，复用拦截弹窗的 InterceptChip）。</summary>
    public ObservableCollection<InterceptChip> FamilyConfirmChips { get; } = new();

    private void OpenFamilyConfirm(
        List<(int Pid, string Name)> targets, int primaryPid, string desc,
        List<PortConnection>? pendingTimeWaits = null, int skippedProtected = 0,
        List<PortConnection>? origins = null, string? previousReport = null)
    {
        var request = _workflow.PrepareFamily(targets, pendingTimeWaits ?? new(), skippedProtected, origins ?? new(), previousReport);
        PresentConfirmation(request);
        if (request.TimeWaits.Count > 0)
            desc += $" 另有 {request.TimeWaits.Count} 个 TIME_WAIT 孤儿连接将同时注入 RST 释放。";
        FamilyConfirmDesc = desc;

        FamilyConfirmChips.Clear();
        foreach (var t in targets.Take(8))
            FamilyConfirmChips.Add(new InterceptChip($"PID {t.Pid} · {t.Name}", t.Pid == primaryPid));
        if (targets.Count > 8)
            FamilyConfirmChips.Add(new InterceptChip($"… 共 {targets.Count} 个目标", false));

        StatusMessage = $"[家族终止] 待确认：{targets.Count} 个关联进程将被一并终止。";
        IsFamilyConfirmVisible = true;
    }

    [RelayCommand]
    public void CancelFamilyKill(Guid? requestId = null)
    { if (CancelConfirmation(requestId)) IsFamilyConfirmVisible = false; }

    [RelayCommand]
    public Task ConfirmFamilyKillAsync(Guid? requestId = null)
     => _dependencies.Tasks.Run(() => ConfirmFamilyKillAsyncCore(requestId));
    private async Task ConfirmFamilyKillAsyncCore(Guid? requestId = null)
    {
        var request = ContinueConfirmation<FamilyOperationRequest>(requestId);
        if (request == null) return;
        try
        {
            IsFamilyConfirmVisible = false;
            await ExecuteBulkCoreAsync(request.Targets.ToList(), request.TimeWaits.ToList(), request.Skipped, request.Origins.ToList(), request.PreviousReport);
        }
        finally { FinishOperationStep(); }
    }

    [RelayCommand]
    public Task KillFocusedTreeAsync()
     => _dependencies.Tasks.Run(() => KillFocusedTreeAsyncCore());
    private async Task KillFocusedTreeAsyncCore()
    {
        if (!TryBeginOperation()) return;
        try
        {
        var item = _focusedItem == null ? null : PortSnapshots.Copy(_focusedItem);

        if (item == null) { ShowToast("未选中目标", "请选择需要终止的进程树。", true); return; }
        if (await TryHandleDockerRowsAsync(new[] { item })) return;
        if (item.IsKernelHeld) { OpenIntercept(new[] { item }, "tree"); return; }

        try
        {
            var result = await _workflow.KillTreeAsync(item, _lifetime);
            var failures = new List<string>(result.Failures);
            if (result.AffectedCount > 0) await VerifyOriginsAsync(new() { item }, failures);
            await RefreshCoreAsync(true);
            ShowToast(failures.Count > 0 || !result.Success ? "进程树终止未全部成功" : "进程树终止完成",
                failures.FirstOrDefault() ?? result.Message, failures.Count > 0 || !result.Success);
            _lastOperationReport = result.Message + "\n" + string.Join("\n", failures);
        }
        catch (OperationCanceledException) when (_shuttingDown) { }
        catch (Exception ex) { ReportFailure("进程树终止失败", ex); }

        }
        finally { FinishOperationStep(); }
    }

    [RelayCommand]
    public async Task ReleaseFocusedTcpAsync()
    {
        if (_focusedItem == null) { ShowToast("未选中连接", "请选择 IPv4 TCP TIME_WAIT 记录。", true); return; }
        await ReleaseConnectionsAsync(new[] { _focusedItem });
    }

    [RelayCommand]
    public Task ReleaseAllTimeWaitAsync()
     => _dependencies.Tasks.Run(() => ReleaseAllTimeWaitAsyncCore());
    private async Task ReleaseAllTimeWaitAsyncCore()
    {
        if (!TryBeginOperation()) return;
        try
        {
        if (!EnsureReleasePermission()) return;

        try
        {
            await RefreshCoreAsync(true);
            if (_shuttingDown || HasScanError) return;
            var targets = _allItems.Where(x => x.IsTimeWait).ToList();
            if (targets.Count == 0)
            {
                ShowToast("没有 TIME_WAIT 连接", "一键释放仅清理关闭后的 IPv4 TCP 连接；监听端口请使用终止或诊断。");
                return;
            }
            await ReleaseConnectionsCoreAsync(targets);
        }
        catch (OperationCanceledException) when (_shuttingDown) { }
        catch (Exception ex) { ReportFailure("释放失败", ex); }

        }
        finally { FinishOperationStep(); }
    }

    /// <summary>权限不足在操作前说明原因，不发送数百次必定失败的调用。</summary>
    private bool EnsureReleasePermission()
    {
        if (_shuttingDown) return false;
        Settings.IsAdmin = _system.IsAdministrator();
        if (Settings.IsAdmin) return true;
        ShowToast("释放需要管理员权限", "请使用「以管理员身份重启」后重试；尚未执行释放操作 [Win32 317]。", true);
        return false;
    }

    /// <summary>行级、工具栏和托盘入口共享释放流程及失败展示。</summary>
    private Task ReleaseConnectionsAsync(IReadOnlyList<PortConnection> targets)
     => _dependencies.Tasks.Run(() => ReleaseConnectionsAsyncCore(targets));
    private async Task ReleaseConnectionsAsyncCore(IReadOnlyList<PortConnection> targets)
    {
        if (!TryBeginOperation()) return;
        try
        {
        if (!EnsureReleasePermission()) return;

        await ReleaseConnectionsCoreAsync(targets);

        }
        finally { FinishOperationStep(); }
    }

    /// <summary>入口已持有操作状态，包括一键释放前的最新快照采集阶段。</summary>
    private async Task ReleaseConnectionsCoreAsync(IReadOnlyList<PortConnection> targets)
    {
        try
        {
            var report = await _workflow.ReleaseAsync(targets, _lifetime);
            if (_shuttingDown) return;
            await RefreshCoreAsync(true);
            ShowReleaseReport(report);
        }
        catch (OperationCanceledException) when (_shuttingDown) { }
        catch (Exception ex) { ReportFailure("释放失败", ex); }
    }

    /// <summary>简短原因留在现有提示区，完整明细交给复制报告。</summary>
    private void ShowReleaseReport(ReleaseReport report)
    {
        string title = report.Failures.Count > 0 ? "释放未全部成功" : report.Unsupported > 0 ? "部分连接不支持释放" : $"已确认释放 {report.Released} 条连接";
        string reason = report.Failures.FirstOrDefault() ?? report.Summary;
        ShowToast(title, reason, report.Failures.Count > 0 || report.Unsupported > 0);
        _lastOperationReport = report.Detail;
        StatusMessage = report.Summary;
    }

    /// <summary>
    /// 批量终止 = 智能分流：
    /// · TIME_WAIT 孤儿连接 → RST 释放（没有存活进程可杀，PID 常为 0/4，
    ///   旧实现把它们当「受保护进程」弹拦截窗，完全误导）；
    /// · 内核占用 / 系统保护 → 唯一动作对象时才弹拦截窗，否则跳过并如实汇报；
    /// · 存活进程 → 家族杀（守护模型展开需确认）。
    /// </summary>
    [RelayCommand]
    public Task KillCheckedAsync()
     => _dependencies.Tasks.Run(() => KillCheckedAsyncCore());
    private async Task KillCheckedAsyncCore()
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
        var roots = origins.DistinctBy(x => x.Pid).ToList();
        if (roots.Count == 0 && timeWaits.Count == 0)
        {
            if (protectedRows.Count > 0) OpenIntercept(protectedRows, "batch");
            else ShowToast("没有可执行的目标", "目标已退出或不支持此操作。", true);
            return;
        }

        try
        {
            var targets = await _workflow.CollectTargetsAsync(roots, _lifetime);
            if (_shuttingDown) return;
            if (targets.Count > roots.Count)
                OpenFamilyConfirm(targets, roots.Count == 1 ? roots[0].Pid : -1,
                    $"根据父子关系展开为 {targets.Count} 个目标，请确认关联进程的终止范围。", timeWaits, protectedRows.Count, origins);
            else await ExecuteBulkCoreAsync(targets, timeWaits, protectedRows.Count, origins);
        }
        catch (OperationCanceledException) when (_shuttingDown) { }
        catch (Exception ex) { ReportFailure("批量目标查询失败", ex); }

        }
        finally { FinishOperationStep(); }
    }

    /// <summary>一份进程快照展开全部选中根，跨家族去重。</summary>

    /// <summary>调用方已占用操作入口；不能再次用 busy 拦掉自己的执行阶段。</summary>
    private async Task ExecuteBulkCoreAsync(List<(int Pid, string Name)> familyTargets,
        List<PortConnection> timeWaits, int skippedProtected, List<PortConnection>? killOrigins, string? previousReport = null)
    {
        try
        {
            var request = _workflow.PrepareFamily(familyTargets, timeWaits, skippedProtected, killOrigins ?? new());
            var report = await _workflow.ExecuteFamilyAsync(request, _lifetime);
            await RefreshCoreAsync(true);
            if (_shuttingDown) return;
            ShowToast(report.Failures.Count > 0 ? "批量操作未全部成功" : "批量处理完成",
                report.Failures.FirstOrDefault() ?? report.Messages.FirstOrDefault() ?? "没有目标", report.Failures.Count > 0);
            _lastOperationReport = string.IsNullOrEmpty(previousReport) ? report.Detail : previousReport + "\n\nWindows 原生目标：\n" + report.Detail;
        }
        catch (OperationCanceledException) when (_shuttingDown) { }
        catch (Exception ex) { ReportFailure("批量操作失败", ex); }
    }

    /// <summary>逐绑定端点复检，不再只验证前三个端口。</summary>
    private Task VerifyOriginsAsync(List<PortConnection>? origins, List<string> failures)
        => _workflow.VerifyOriginsAsync(origins, failures, _lifetime);

    [RelayCommand]
    public async Task DiagnoseFocusedAsync()
    {
        if (_focusedItem == null) { ShowToast("未选中目标", "请选择需要诊断的端口。", true); return; }
        int port = _focusedItem.LocalPort;
        Shell.Select("kernel-diagnostics");
        await DiagnosePortAsync(port);
    }

    // ── 复制与系统操作 ──────────────────────────────────────────────────
    [RelayCommand]
    public async Task CopyFocusedRowAsync()
    {
        var item = _focusedItem ?? FilteredItems.FirstOrDefault(x => x.IsChecked);
        if (item == null)
        {
            ShowToast("没有可复制的内容", "请先选中一行或勾选任意记录。", isError: true);
            return;
        }

        string text = item.CopySummary;
        await SetClipboardTextAsync(text);
        ShowToast("已复制当前行数据", "制表符分隔，可直接粘贴到 Excel");
    }

    [RelayCommand]
    public async Task CopyEndpointAsync()
    {
        if (_focusedItem == null) return;
        await SetClipboardTextAsync(_focusedItem.LocalEndpoint);
        ShowToast("已复制端点", _focusedItem.LocalEndpoint);
    }

    [RelayCommand]
    public async Task CopyEndpointOwnerAsync()
    {
        if (_focusedItem == null) return;
        await SetClipboardTextAsync(_focusedItem.EndpointOwnerSummary);
        ShowToast("已复制端点与对象标识", _focusedItem.LocalEndpoint);
    }

    [RelayCommand] public Task CopyInspectorAsync() => Inspector.CopyInspectorAsync();

    /// <summary>一键复制详情面板中的可执行文件路径；占位/错误提示串不复制。</summary>
    [RelayCommand] public Task CopyExePathAsync() => Inspector.CopyExePathAsync();

    /// <summary>复制内核诊断报告全文到剪贴板。</summary>
    public Task CopyDiagnosticReportAsync() => Kernel.CopyReportAsync();

    [RelayCommand]
    public void OpenProcessLocation()
    {
        if (_focusedItem == null)
        {
            // 原静默 return：连接已消失（TIME_WAIT 等短生命周期行）时点了像「没反应」
            ShowToast("无法定位文件", "该连接已不存在，请刷新后重试。", isError: true);
            return;
        }

        if (_focusedItem.IsDockerPublication)
        {
            ShowToast("容器没有宿主可执行文件", "请通过容器详情中的镜像及 Compose 信息定位服务。", true);
            return;
        }

        bool ok = _system.OpenProcessLocation(_focusedItem.Pid);
        if (!ok)
        {
            ShowToast("无法定位文件", $"PID {_focusedItem.Pid} 无权限访问或进程已退出。", isError: true);
        }
    }

    [RelayCommand]
    public void OpenServicesManager()
    {
        Kernel.OpenServicesManager();
    }

    [RelayCommand]
    public void RestartAsAdmin()
    {
        if (Settings.IsAdmin || _shuttingDown) return;
        // 明确保存下次启动偏好；UAC 令牌由 Windows 决定，不能序列化。
        if (!Settings.PrepareAdministratorRestart()) return;
        if (_system.RestartAsAdministrator()) RequestShutdown?.Invoke();
        else ShowToast("未完成管理员授权", "授权已取消或启动失败；当前窗口继续运行，管理员启动偏好已保存。", true);
    }

    /// <summary>复制操作报告，不依赖当前选中行，也不覆盖原报告。</summary>
    [RelayCommand]
    public async Task CopyOperationReportAsync()
    {
        if (string.IsNullOrWhiteSpace(_lastOperationReport)) return;
        await SetClipboardTextAsync(_lastOperationReport);
        StatusMessage = "已复制完整操作报告。";
    }

    // ── Toast 控制 ──────────────────────────────────────────────────────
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
        _toastCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        var token = _toastCancellation.Token;
        _ = _dependencies.Tasks.Run(async () =>
        {
            try { await Task.Delay(TimeSpan.FromSeconds(6), token); if (!_shuttingDown) IsToastVisible = false; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        });
    }

    [RelayCommand]
    public void DismissToast()
    {
        IsToastVisible = false;
        _toastCancellation?.Cancel();
    }

    // ── 工具 ────────────────────────────────────────────────────────────
    private Task SetClipboardTextAsync(string text) => _clipboard.SetTextAsync(text);
}
