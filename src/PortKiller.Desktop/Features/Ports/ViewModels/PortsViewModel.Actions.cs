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

/// <summary>PortsViewModel 分部类：终止动作与系统弹窗（拦截 / 退出确认 / 关停）。</summary>
public partial class PortsViewModel
{
    // ── 终止 / 释放动作 ─────────────────────────────────────────────────

    // ══════════════════════════════════════════════════════════════════
    //  系统保护拦截弹窗（设计稿「弹窗 · 系统保护拦截警告」720×432）
    // ══════════════════════════════════════════════════════════════════

    /// <summary>内核绝对保护由执行服务统一定义，界面额外提示特权服务风险。</summary>
    public static bool IsProtectedProcess(PortConnection item)
        => item.IsKernelHeld || ProcessManagerService.IsAbsolutelyProtected(item.Pid, item.ProcessName);

    [ObservableProperty] private bool _isInterceptVisible;
    [ObservableProperty] private bool _interceptRiskChecked;

    /// <summary>
    /// 拦截目标中是否存在「警告级」（可真实强制终止）的进程。
    /// 全部目标都是内核绝对保护级（PID≤4 / csrss 等蓝屏级）时为 false ——
    /// 此时隐藏风险勾选与「仍要终止」按钮：Windows 不允许任何权限终止它们，
    /// 给一个永远失败的确认选项是不诚实的交互。
    /// </summary>
    [ObservableProperty] private bool _interceptHasForceable;

    /// <summary>「本次被拦截的目标」chips（wrap 流式布局，主目标高亮玫瑰红）。</summary>
    public ObservableCollection<InterceptChip> InterceptChips { get; } = new();

    [ObservableProperty] private string _interceptDesc =
        "PID 4 (System) 属 Windows 内核保护进程，强制终止会立即触发蓝屏 (BSOD) 并可能导致未保存数据丢失。该指令已被 PortKiller 安全策略拦截，系统运行不受影响。";

    private void OpenIntercept(IEnumerable<PortConnection> targets, string mode)
    {
        var items = PortOperationWorkflow.Freeze(targets);
        PresentConfirmation(new InterceptOperationRequest(items.AsReadOnly(), mode));
        InterceptRiskChecked = false;

        // 区分「内核绝对保护级」（PID≤4 / csrss 等，强杀=蓝屏，任何权限都不可终止）
        // 与「警告级」（svchost 等特权服务，确认后允许真实强制终止）
        InterceptHasForceable = items.Any(t =>
            !ProcessManagerService.IsAbsolutelyProtected(t.Pid, t.ProcessName));

        InterceptChips.Clear();
        foreach (var t in items.Take(6))
            InterceptChips.Add(new InterceptChip($"PID {t.Pid} · {t.ProcessName}", IsProtectedProcess(t)));
        if (items.Count > 6) InterceptChips.Add(new InterceptChip($"… 等 {items.Count} 项", false));

        var first = items.FirstOrDefault();
        string desc;
        if (!InterceptHasForceable)
        {
            desc = first is null
                ? "目标属 Windows 内核绝对保护级，任何权限都无法终止。"
                : $"PID {first.Pid} ({first.ProcessName}) 属 Windows 内核绝对保护级进程，强制终止会立即触发蓝屏 (BSOD)。Windows 在内核层禁止任何用户（含 SYSTEM）终止它们，因此不提供强制选项。请改用「内核诊断」定位真实占用来源。";
        }
        else
        {
            desc = first is null
                ? "目标进程属系统保护范围，指令已被安全策略拦截。"
                : $"PID {first.Pid} ({first.ProcessName}) 属 Windows 特权服务进程，强制终止可能导致依赖它的功能异常甚至会话崩溃。该指令已被 PortKiller 安全策略拦截；确认风险后可真实强制执行（绝对保护级目标会被自动跳过）。";
        }
        InterceptDesc = desc;

        StatusMessage = $"[拦截] 已阻止对 {items.Count} 个受保护目标的终止指令。";
        IsInterceptVisible = true;
    }

    [RelayCommand]
    public void CancelIntercept(Guid? requestId = null)
    { if (CancelConfirmation(requestId)) IsInterceptVisible = false; }

    [RelayCommand]
    public Task ConfirmInterceptAsync(Guid? requestId = null)
     => _dependencies.Tasks.Run(() => ConfirmInterceptAsyncCore(requestId));
    private async Task ConfirmInterceptAsyncCore(Guid? requestId = null)
    {
        if (!InterceptRiskChecked || !InterceptHasForceable) return;
        var request = ContinueConfirmation<InterceptOperationRequest>(requestId);
        if (request == null) return;
        try
        {
            IsInterceptVisible = false;
            if (await TryHandleDockerRowsAsync(request.Targets)) return;
            var results = await _workflow.ExecuteInterceptAsync(request, _lifetime);
            var failures = results.SelectMany(x => x.Failures).ToList();
            await _workflow.VerifyOriginsAsync(request.Targets, failures, _lifetime);
            await RefreshCoreAsync(true);
            if (_shuttingDown) return;
            ShowToast(failures.Count > 0 ? "强制终止未全部成功" : "强制终止完成",
                failures.FirstOrDefault() ?? $"已确认退出 {results.Sum(x => x.AffectedCount)} 个进程。", failures.Count > 0);
            _lastOperationReport = string.Join("\n", results.Select(x => x.Message).Concat(failures));
        }
        catch (OperationCanceledException) when (_shuttingDown) { }
        catch (Exception ex) { ReportFailure("强制终止失败", ex); }
        finally { FinishOperationStep(); }
    }

    /// <summary>已确认风险的目标逐个执行，保留原始错误并检查退出取消信号。</summary>

    // ══════════════════════════════════════════════════════════════════
    //  退出二次确认（设计稿「窗口行为规则」：退出是唯一真正结束进程的入口）
    // ══════════════════════════════════════════════════════════════════

    [ObservableProperty] private bool _isExitConfirmVisible;
    [ObservableProperty] private string _exitConfirmText =
        "PortKiller 仍在后台运行实时监听。退出后端口变化将不再被追踪，确定要结束程序吗？";

    private readonly PortKiller.Desktop.Application.Coordination.ConfirmationCoordinator _exitConfirmation = new();
    public Guid? ExitConfirmationId => _exitConfirmation.Id;
    partial void OnIsExitConfirmVisibleChanged(bool value)
    {
        if (value) _exitConfirmation.Publish(new PortKiller.Desktop.Application.Coordination.ExitConfirmationRequest());
        else _exitConfirmation.Clear();
        OnPropertyChanged(nameof(ExitConfirmationId));
    }
    [RelayCommand] public void CancelExit(Guid? requestId = null)
    {
        if (_exitConfirmation.Cancel(requestId)) IsExitConfirmVisible = false;
    }

    [RelayCommand]
    public void ConfirmExit(Guid? requestId = null)
    {
        if (_shuttingDown || _exitConfirmation.Take<PortKiller.Desktop.Application.Coordination.ExitConfirmationRequest>(requestId) == null) return;
        IsExitConfirmVisible = false;
        RequestShutdown?.Invoke();
    }

    /// <summary>视图层订阅：真正结束进程（Application.Shutdown）。</summary>
    public event Action? RequestShutdown;

    /// <summary>退出进行中：在途扫描回到 UI 线程后直接丢弃，不再触碰可视化树。</summary>
    private bool _shuttingDown => _dependencies.Lifecycle.IsStopping;

    /// <summary>视图层在真正退出前调用：停实时监听 Timer，封闭在途扫描的 UI 延续。</summary>
    public Task StopAsync() => _dependencies.Lifecycle.StopAsync();
    public void PrepareShutdown() => _ = _dependencies.Lifecycle.StopAsync();

    /// <summary>仅解绑端口 VM 自有资源；模块服务及退出令牌由 Runtime 唯一释放。</summary>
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
        _dependencies.Notifications.TryCleanup("UpdatesShutdown", StopUpdates);
        _dependencies.Notifications.TryCleanup("PortQueriesShutdown", DisposeProcessMetadata);
        if (Shell != null) Shell.SelectionChanged -= OnToolSelected;
        _dependencies.Notifications.TryCleanup("UpdateUiShutdown", UpdateUi.Dispose);
        Settings.PropertyChanged -= OnSettingsChanged;
        _dependencies.Notifications.Published -= OnDesktopNotice;
        _dependencies.Notifications.HostRequested -= OnDesktopHostRequested;
        Settings.Dispose();
        Kernel.Dispose();
        Inspector.PropertyChanged -= OnInspectorChanged;
        Inspector.FilterRequested -= OnInspectorFilter;
        Inspector.KillRequested -= OnInspectorKill;
        Inspector.DiagnosisRequested -= OnInspectorDiagnosis;
        Inspector.Dispose();
        foreach (var item in FilteredItems) item.PropertyChanged -= OnItemPropertyChanged;
    }
}
