using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PortKiller.Models;
using PortKiller.Services;
using PortKiller.Views;
namespace PortKiller.Features.Ports;
public partial class PortsView
{
    private PortsViewModel? Vm => DataContext as PortsViewModel;
    private PortsViewModel? _menuOwner;
    private PortsViewModel? _contextOwner;
    private IPointer? _capturedPointer;
    private Border? _capturedControl;
    private bool _detached;
    private void InitializeInteractions()
    {
        PortListScroller.PointerMoved += OnPortListPointerMoved;
        PortListScroller.ScrollChanged += OnListInteractionScrollChanged;
        PortListScroller.AddHandler(PointerWheelChangedEvent, (_, _) => PokeListInteraction(), RoutingStrategies.Tunnel, handledEventsToo: true);
        AttachedToVisualTree += (_, _) => _detached = false;
        DetachedFromVisualTree += (_, _) => { _detached = true; StopInteractions(); };
        PropertyChanged += (_, args) => { if (args.Property == IsVisibleProperty && !IsVisible) StopInteractions(); };
        DataContextChanged += (_, _) => { StopInteractions(); _contextOwner = Vm; };
    }
    internal void FocusSearch() { SearchBox.Focus(); SearchBox.SelectAll(); }
    internal bool IsSearchFocused(object? focused) => ReferenceEquals(focused, SearchBox);
    internal int CaptureRetainedContainerCount()
        => PortListScroller.GetVisualDescendants().OfType<ConnectionViewportPanel>().FirstOrDefault()?.Children.Count ?? 0;
    internal void StopInteractions()
    {
        _listIdleTimer?.Stop();
        if (_listPokeHoldActive) { _listPokeHoldActive = false; var owner = _interactionVm; _interactionVm = null; owner?.SetListInteractionHold(false); }
        _rowMenu?.Close();
        if (_menuOwner is { } menuOwner) { _menuOwner = null; menuOwner.SetListInteractionHold(false); }
        if (_capturedControl is { } control)
        {
            control.PointerCaptureLost -= OnColumnCaptureLost;
            control.PointerMoved -= OnHandleMoved; control.PointerReleased -= OnHandleReleased;
            control.PointerMoved -= OnHeaderCellMoved; control.PointerReleased -= OnHeaderCellReleased;
            control.Classes.Remove("dragging"); control.Classes.Remove("locked");
        }
        _capturedControl = null;
        _resizeHandle = null;
        _reorderStarted = false;
        var pointer = _capturedPointer; _capturedPointer = null;
        pointer?.Capture(null);
        _resizeLogical = _sortLogical = _pendingResizeLogical = -1;
        WidthTip.IsVisible = DragChip.IsVisible = InsertLine.IsVisible = false;
        if (_contextOwner != null) _contextOwner.IsColumnMenuOpen = false;
    }
    private void OnColumnCaptureLost(object? sender, PointerCaptureLostEventArgs e) => StopInteractions();
    private void ReleaseColumnCapture()
    {
        if (_capturedControl is { } control) control.PointerCaptureLost -= OnColumnCaptureLost;
        _capturedControl = null;
        var pointer = _capturedPointer; _capturedPointer = null;
        pointer?.Capture(null);
    }
    internal void HandleWorkspaceKey(KeyEventArgs e)
    {
        var vm = Vm; if (vm == null) return;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (e.Key is Key.Up or Key.Down)
        {
            if (focused is TextBox or ComboBox) return;
            int index = vm.MoveFocusIndex(e.Key == Key.Down ? 1 : -1);
            if (index >= 0) ScrollRowIntoView(index); e.Handled = true;
        }
        else if (e.Key == Key.Delete && focused is not TextBox) { vm.KillFocusedCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.C && e.KeyModifiers.HasFlag(KeyModifiers.Control) && focused is not TextBox)
        { vm.CopyFocusedRowCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.Space && focused is not TextBox && vm.FocusedItem != null) { vm.ToggleCheck(vm.FocusedItem); e.Handled = true; }
        else if (e.Key == Key.Escape)
        {
            if (focused is TextBox && !IsSearchFocused(focused)) return;
            if (vm.IsColumnMenuOpen) vm.IsColumnMenuOpen = false;
            else if (vm.SearchText.Length > 0) vm.SearchText = "";
            else if (vm.FocusedItem != null) vm.ClearFocus();
            else if (vm.HasCheckedRows) vm.ClearSelectionCommand.Execute(null);
            e.Handled = true;
        }
    }
    private const int ListIdleReleaseMs = 700;

    private DispatcherTimer? _listIdleTimer;

    private bool _listPokeHoldActive;

    private PortsViewModel? _interactionVm;

    private long _lastListInteraction;

    internal void PokeListInteraction()
    {
        if (_detached || Vm is not { } vm) return;
        _lastListInteraction = Environment.TickCount64;
        if (_listPokeHoldActive && !ReferenceEquals(_interactionVm, vm))
        {
            _interactionVm?.SetListInteractionHold(false);
            _listPokeHoldActive = false;
        }
        if (!_listPokeHoldActive)
        {
            _listPokeHoldActive = true;
            _interactionVm = vm;
            vm.SetListInteractionHold(true);
        }

        if (_listIdleTimer == null)
        {
            _listIdleTimer = new DispatcherTimer(DispatcherPriority.Background)
                { Interval = TimeSpan.FromMilliseconds(100) };
            _listIdleTimer.Tick += (_, _) =>
            {
                if (Environment.TickCount64 - _lastListInteraction < ListIdleReleaseMs) return;
                _listIdleTimer.Stop();
                _listPokeHoldActive = false;
                var owner = _interactionVm;
                _interactionVm = null;
                owner?.SetListInteractionHold(false);
            };
        }
        if (!_listIdleTimer.IsEnabled) _listIdleTimer.Start();
    }

    private void OnPortListPointerMoved(object? sender, PointerEventArgs e) => PokeListInteraction();

    private void OnListInteractionScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        // 只响应位移（用户滚轮/拖滑块）；归并引起的 Extent 变化不开闸
        if (Math.Abs(e.OffsetDelta.X) < 0.1 && Math.Abs(e.OffsetDelta.Y) < 0.1) return;
        PokeListInteraction();
    }

    internal void OnStatCardPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (sender is Control { Tag: string kind })
            Vm?.FilterByStatCommand.Execute(kind);
    }

    internal void ScrollRowIntoView(int index)
    {
        const double rowHeight = ConnectionViewportPanel.RowHeight;
        double top = index * rowHeight;
        double bottom = top + rowHeight;
        double viewTop = PortListScroller.Offset.Y;
        double viewHeight = PortListScroller.Viewport.Height;
        if (top < viewTop)
            PortListScroller.Offset = new Vector(PortListScroller.Offset.X, top);
        else if (bottom > viewTop + viewHeight)
            PortListScroller.Offset = new Vector(PortListScroller.Offset.X, bottom - viewHeight);
    }

    private static PortConnectionItem? ResolveItem(object? sender)
        => (sender as Control)?.DataContext as PortConnectionItem;

    private const double CheckColumnWidth = 44;

    internal void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        var item = ResolveItem(sender);
        if (item == null || sender is not Control row) return;

        var point = e.GetCurrentPoint(row);

        // 右键：打开全表共享的单实例上下文菜单（菜单已从行模板移出，
        // 虚拟化滚动不再为每行实例化整套 MenuItem 控件树）
        if (point.Properties.IsRightButtonPressed)
        {
            OpenRowMenu(row, item);
            e.Handled = true;
            return;
        }

        if (!point.Properties.IsLeftButtonPressed) return;

        double x = e.GetPosition(row).X;
        if (x <= CheckColumnWidth)
        {
            Vm?.ToggleCheck(item);
            e.Handled = true;
            return;
        }

        Vm?.FocusRow(item);
    }

    private ContextMenu? _rowMenu;

    private bool _rowMenuHooked;

    private void OpenRowMenu(Control anchor, PortConnectionItem item)
    {
        _rowMenu ??= this.FindResource("RowCtxMenu") as ContextMenu;
        if (_rowMenu == null) return;

        // 菜单存续期间挂归并闸口：防止后台刷新把 anchor 行容器回收
        // （菜单莫名消失）或把焦点行清掉（菜单动作静默无效）。
        // 菜单是共享单例，Closed 只挂一次。
        if (!_rowMenuHooked)
        {
            _rowMenu.Closed += (_, _) =>
            { var owner = _menuOwner; _menuOwner = null; owner?.SetListInteractionHold(false); };
            _rowMenuHooked = true;
        }

        Vm?.FocusRow(item);          // 菜单动作全部作用于焦点行
        _rowMenu.DataContext = item;     // MenuItem 的 DataContext 由此继承（CtxItem 解析依赖它）
        if (_menuOwner == null) { _menuOwner = Vm; _menuOwner?.SetListInteractionHold(true); }
        _rowMenu.Open(anchor);
    }

    internal void OnHeaderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control header) return;
        if (!e.GetCurrentPoint(header).Properties.IsLeftButtonPressed) return;
        if (e.GetPosition(header).X > CheckColumnWidth) return;

        Vm?.ToggleCheckAllCommand.Execute(null);
        e.Handled = true;
    }

    internal void OnRowActionClick(object? sender, RoutedEventArgs e)
    {
        var item = ResolveItem(sender);
        if (item == null) return;
        if (item.ShowKillAction) OnKillRowClick(sender, e);
        else if (item.ShowReleaseAction) OnReleaseRowClick(sender, e);
        else if (item.ShowDiagnoseAction) OnDiagnoseRowClick(sender, e);
    }

    internal void OnKillRowClick(object? sender, RoutedEventArgs e) => FocusAndRun(sender, static vm => vm.KillFocusedCommand);

    internal void OnReleaseRowClick(object? sender, RoutedEventArgs e) => FocusAndRun(sender, static vm => vm.ReleaseFocusedTcpCommand);

    internal void OnDiagnoseRowClick(object? sender, RoutedEventArgs e) => FocusAndRun(sender, static vm => vm.DiagnoseFocusedCommand);

    private void FocusAndRun(object? sender, Func<PortsViewModel, System.Windows.Input.ICommand> pick)
    {
        var item = ResolveItem(sender);
        if (item == null || Vm == null) return;

        Vm.FocusRow(item);
        var command = pick(Vm);
        if (command.CanExecute(null)) command.Execute(null);
    }

    internal void OnClearSearch(object? sender, RoutedEventArgs e)
    {
        if (Vm != null) Vm.SearchText = string.Empty;
    }

    internal void OnClearAllFilters(object? sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        Vm.SearchText = string.Empty;
        Vm.SelectedCategory = "全部分类";
        Vm.SelectedState = "全部状态";
        Vm.ClearExactFiltersCommand.Execute(null);
        Vm.ShowToast("已清除全部筛选条件", "列表已恢复为全量端口视图");
    }

    internal void OnColumnSettingsClick(object? sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        Vm.IsColumnMenuOpen = !Vm.IsColumnMenuOpen;
        if (Vm.IsColumnMenuOpen) PositionColumnMenu(sender as Control);
    }

    private void PositionColumnMenu(Control? anchor)
    {
        if (anchor == null || ColumnMenuPanel == null || ColumnMenuOverlay == null) return;
        var origin = anchor.TranslatePoint(new Point(0, 0), this);
        if (origin is not { } p) return;

        double right = Bounds.Width - (p.X + anchor.Bounds.Width);
        ColumnMenuPanel.Margin = new Thickness(0, p.Y + anchor.Bounds.Height + 8, Math.Max(0, right), 0);
    }

    private void OnDismissColumnMenu(object? sender, PointerPressedEventArgs e)
    {
        if (Vm != null) Vm.IsColumnMenuOpen = false;
        e.Handled = true;
    }


    internal async void OnRetryScan(object? sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        await Vm.RetryScanAsync();
    }

    private static PortConnectionItem? CtxItem(object? sender)
        => (sender as Control)?.DataContext as PortConnectionItem;

    private void OnCtxCopyRow(object? sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var item = CtxItem(sender);
        if (item != null) Vm.FocusRow(item);
        Vm.CopyFocusedRowCommand.Execute(null);
    }

    private void OnCtxCopyPort(object? sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var item = CtxItem(sender);
        if (item != null) Vm.FocusRow(item);
        Vm.CopyEndpointOwnerCommand.Execute(null);
    }

    private void OnCtxKill(object? sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var item = CtxItem(sender);
        if (item != null) Vm.FocusRow(item);
        Vm.KillFocusedCommand.Execute(null);
    }

    private void OnCtxKillTree(object? sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var item = CtxItem(sender);
        if (item != null) Vm.FocusRow(item);
        Vm.KillFocusedTreeCommand.Execute(null);
    }

    private void OnCtxReveal(object? sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var item = CtxItem(sender);
        if (item != null) Vm.FocusRow(item);
        Vm.OpenProcessLocationCommand.Execute(null);
    }

    private void OnToggleColMenuItem(object? sender, PointerPressedEventArgs e)
    {
        if (Vm == null || sender is not Border b || b.Tag is not string tag) return;
        Vm.ToggleColVisibleCommand.Execute(tag);
        e.Handled = true;
    }

    private void OnResetColumns(object? sender, PointerPressedEventArgs e)
    {
        if (Vm != null) Vm.IsColumnMenuOpen = false;
        Vm?.ResetColumnsCommand.Execute(null);
        e.Handled = true;
    }

    private int _sortLogical = -1;

    private bool _reorderStarted;

    private Point _sortPressPoint;

    private int _resizeLogical = -1;

    private double _resizeStartWidth;

    private double _resizeStartX;

    private Border? _resizeHandle;

    private bool _resizeFrameQueued;

    private int _pendingResizeLogical = -1;

    private double _pendingResizeWidth;

    private static int ParseTag(object? tag)
        => int.TryParse(tag as string, out int i) ? i : -1;

    internal static double ComputeColumnWidth(double startWidth, double startPointerX,
        double currentPointerX, double minWidth, double maxWidth)
        => Math.Clamp(Math.Round(startWidth + currentPointerX - startPointerX), minWidth, maxWidth);

    internal void OnHeaderSortPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border cell || Vm == null) return;
        if (!e.GetCurrentPoint(cell).Properties.IsLeftButtonPressed) return;

        _sortLogical = ParseTag(cell.Tag);
        _reorderStarted = false;
        _sortPressPoint = e.GetPosition(cell);

        cell.PointerCaptureLost += OnColumnCaptureLost;
        cell.PointerMoved += OnHeaderCellMoved;
        cell.PointerReleased += OnHeaderCellReleased;
        _capturedPointer = e.Pointer; _capturedControl = cell;
        e.Pointer.Capture(cell);
        e.Handled = true;
    }

    private void OnHeaderCellMoved(object? sender, PointerEventArgs e)
    {
        if (sender is not Border cell || Vm == null || _sortLogical < 0) return;

        var pos = e.GetPosition(cell);
        if (!_reorderStarted)
        {
            if (Math.Abs(pos.X - _sortPressPoint.X) <= 4) return;
            if (_sortLogical == 6) return; // 操作列不参与顺序调整
            _reorderStarted = true;

            if (this.FindControl<TextBlock>("DragChipText") is { } chipText)
                chipText.Text = PortsViewModel.ColTitles[_sortLogical];
            if (this.FindControl<Border>("DragChip") is { } chip) chip.IsVisible = true;
            if (this.FindControl<Border>("InsertLine") is { } line) line.IsVisible = true;
        }

        // chip 跟随光标
        var overlayPos = e.GetPosition(HeaderOverlay);
        if (this.FindControl<Border>("DragChip") is { } dragChip)
        {
            Canvas.SetLeft(dragChip, overlayPos.X + 14);
            Canvas.SetTop(dragChip, overlayPos.Y - 17);
        }

        // 落位线：吸附到最近的数据列边界
        if (HeaderGrid is { } grid && this.FindControl<Border>("InsertLine") is { } line2)
        {
            double gx = e.GetPosition(grid).X;
            double bestX = -1;
            foreach (var child in grid.Children.OfType<Border>()
                .Where(c => c.IsEffectivelyVisible && Grid.GetColumn(c) >= 1)
                .OrderBy(c => c.Bounds.X))
            {
                double right = child.Bounds.Right;
                if (Math.Abs(right - bestX) > 0.5 && (bestX < 0 || Math.Abs(gx - right) < Math.Abs(gx - bestX)))
                    bestX = right;
            }
            if (bestX >= 0)
            {
                Canvas.SetLeft(line2, bestX - 1);
                Canvas.SetTop(line2, 3);
            }
        }
    }

    private void OnHeaderCellReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is not Border cell) return;
        cell.PointerMoved -= OnHeaderCellMoved;
        cell.PointerReleased -= OnHeaderCellReleased;

        if (Vm != null)
        {
            if (_reorderStarted && _sortLogical >= 0)
            {
                // 计算落位：以数据列边界判定插入位（先摘除被拖列，再回填位置）
                int insertAt = 0;
                if (HeaderGrid is { } grid)
                {
                    double gx = e.GetPosition(grid).X;
                    var cells = grid.Children.OfType<Border>()
                        .Where(c => c.IsEffectivelyVisible && Grid.GetColumn(c) >= 1)
                        .OrderBy(c => c.Bounds.X).ToList();
                    var otherCells = cells.Where(c => !ReferenceEquals(c, cell)).ToList();
                    int boundaries = 0;
                    foreach (var c in otherCells)
                    {
                        if (gx > c.Bounds.X + c.Bounds.Width / 2) boundaries++;
                    }
                    // insertAt 以“拖动列移除后”的可见列序号计算，隐藏列不参与落位。
                    insertAt = boundaries;
                }
                Vm.ReorderColumn(_sortLogical, insertAt);
            }
            else if (_sortLogical >= 0)
            {
                Vm.ToggleSort(_sortLogical);
            }
        }

        if (this.FindControl<Border>("DragChip") is { } chip) chip.IsVisible = false;
        if (this.FindControl<Border>("InsertLine") is { } line) line.IsVisible = false;
        _reorderStarted = false;
        _sortLogical = -1;
        ReleaseColumnCapture();
        e.Handled = true;
    }

    internal void OnColHandlePressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border handle || Vm == null) return;
        if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;

        _resizeLogical = ParseTag(handle.Tag);
        if (_resizeLogical < 0 || _resizeLogical >= PortsViewModel.ColTitles.Length) return;

        _resizeHandle = handle;
        handle.Classes.Add("dragging");
        // 页面原点不会因为列宽重排或水平滚动而移动。
        _resizeStartX = e.GetPosition(this).X;
        _resizeStartWidth = Vm.GetColWidth(_resizeLogical);

        handle.PointerCaptureLost += OnColumnCaptureLost;
        handle.PointerMoved += OnHandleMoved;
        handle.PointerReleased += OnHandleReleased;
        _capturedPointer = e.Pointer; _capturedControl = handle;
        e.Pointer.Capture(handle);
        e.Handled = true;
    }

    private void OnHandleMoved(object? sender, PointerEventArgs e)
    {
        if (Vm == null || _resizeLogical < 0) return;

        double currentX = e.GetPosition(this).X;
        double min = Vm.GetColMin(_resizeLogical);
        double newW = ComputeColumnWidth(_resizeStartWidth, _resizeStartX, currentX, min,
            PortKiller.Services.ColumnSettingsMigrator.MaximumWidth);
        bool locked = newW <= min + 0.5;

        if (_resizeHandle is { } h)
        {
            if (locked) h.Classes.Add("locked");
            else h.Classes.Remove("locked");
        }

        // PointerMoved 可以远快于屏幕刷新。把列宽提交合并到下一帧，避免每个
        // 原始鼠标事件都触发表头、内容网格和 ScrollViewer 的完整布局。
        _pendingResizeLogical = _resizeLogical;
        _pendingResizeWidth = newW;
        if (!_resizeFrameQueued)
        {
            _resizeFrameQueued = true;
            Dispatcher.UIThread.Post(ApplyPendingResize, DispatcherPriority.Render);
        }

        // 实时宽度提示
        if (HeaderOverlay is { } overlay)
        {
            var pos = e.GetPosition(overlay);
            if (this.FindControl<Border>("WidthTip") is { } tip)
            {
                if (this.FindControl<TextBlock>("WidthTipText") is { } txt)
                    txt.Text = $"{(int)Math.Max(min, newW)} px";
                tip.IsVisible = true;
                Canvas.SetLeft(tip, pos.X + 10);
                Canvas.SetTop(tip, 7);
            }
        }
        e.Handled = true;
    }

    private void OnHandleReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is not Border handle) return;
        ApplyPendingResize();
        handle.PointerMoved -= OnHandleMoved;
        handle.PointerReleased -= OnHandleReleased;
        handle.Classes.Remove("dragging");
        handle.Classes.Remove("locked");

        if (this.FindControl<Border>("WidthTip") is { } tip) tip.IsVisible = false;

        Vm?.SaveColumnState();
        _resizeLogical = -1;
        _pendingResizeLogical = -1;
        _resizeHandle = null;
        ReleaseColumnCapture();
        e.Handled = true;
    }

    private void ApplyPendingResize()
    {
        _resizeFrameQueued = false;
        if (_resizeLogical < 0 || _pendingResizeLogical != _resizeLogical || Vm == null) return;
        Vm.SetColumnWidth(_resizeLogical, _pendingResizeWidth);
    }
}
