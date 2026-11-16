using System.Threading;
using PortKiller.Services;

namespace PortKiller.Features.Ports;

public partial class PortsViewModel
{
    private long _publishedScans, _changedPublishes, _mergeCount;

    /// <summary>UI 线程每五秒读取标量；不保存连接、详情、字体或可视树的历史引用。</summary>
    internal MemoryDiagnosticState CaptureMemoryDiagnosticState() => new(
        _allItems.Count, FilteredItems.Count, Inspector.InspChildren.Count, Inspector.InspPorts.Count, Hud.HudRows.Count, Kernel.KernelItems.Count,
        Settings.IsAutoRefresh, IsScanning, HasScanError, _listHoldCount, _mergePending, IsPortsViewVisible ? 0 : IsKernelViewVisible ? 1 : 2, Hud.IsHudVisible,
        false, false, 0, _scans.CompletedScans, _scans.LastScanMilliseconds, _publishedScans,
        _changedPublishes, _mergeCount, Inspector.Queries, Inspector.Pending);
}
