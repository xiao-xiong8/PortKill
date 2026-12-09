using System.Windows.Input;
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
    private const int ListIdleReleaseMs = 700;
    private const double CheckColumnWidth = 44;

    private PortsViewModel? Vm => DataContext as PortsViewModel;
    private PortsViewModel? _menuOwner, _contextOwner, _interactionVm;
    private IPointer? _capturedPointer;
    private Border? _capturedControl, _resizeHandle;
    private ContextMenu? _rowMenu;
    private DispatcherTimer? _listIdleTimer;
    private Point _sortPressPoint;
    private long _lastListInteraction;
    private double _resizeStartWidth, _resizeStartX, _pendingResizeWidth;
    private int _sortLogical = -1, _resizeLogical = -1, _pendingResizeLogical = -1;
    private bool _detached, _listPokeHoldActive, _rowMenuHooked, _reorderStarted, _resizeFrameQueued;

    private void InitializeInteractions()
    {
        PortListScroller.PointerMoved += (_, _) => PokeListInteraction();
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
        ReleaseHold(ref _interactionVm, ref _listPokeHoldActive);
        _rowMenu?.Close();
        if (_menuOwner is { } menuOwner) { _menuOwner = null; menuOwner.SetListInteractionHold(false); }
        if (_capturedControl is { } control)
        {
            control.PointerMoved -= OnHandleMoved;
            control.PointerReleased -= OnHandleReleased;
            control.PointerMoved -= OnHeaderCellMoved;
            control.PointerReleased -= OnHeaderCellReleased;
            control.Classes.Remove("dragging");
            control.Classes.Remove("locked");
        }
        ReleaseColumnCapture();
        _resizeHandle = null;
        _reorderStarted = false;
        _resizeLogical = _sortLogical = _pendingResizeLogical = -1;
        WidthTip.IsVisible = DragChip.IsVisible = InsertLine.IsVisible = false;
        if (_contextOwner != null) _contextOwner.IsColumnMenuOpen = false;
    }

    private static void ReleaseHold(ref PortsViewModel? owner, ref bool active)
    {
        if (!active) return;
        active = false;
        var vm = owner;
        owner = null;
        vm?.SetListInteractionHold(false);
    }

    private void OnColumnCaptureLost(object? sender, PointerCaptureLostEventArgs e) => StopInteractions();

    private void ReleaseColumnCapture()
    {
        if (_capturedControl is { } control) control.PointerCaptureLost -= OnColumnCaptureLost;
        _capturedControl = null;
        var pointer = _capturedPointer;
        _capturedPointer = null;
        pointer?.Capture(null);
    }

    internal void HandleWorkspaceKey(KeyEventArgs e)
    {
        var vm = Vm;
        if (vm == null) return;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (e.Key is Key.Up or Key.Down)
        {
            if (focused is TextBox or ComboBox) return;
            int index = vm.MoveFocusIndex(e.Key == Key.Down ? 1 : -1);
            if (index >= 0) ScrollRowIntoView(index);
            e.Handled = true;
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

    internal void PokeListInteraction()
    {
        if (_detached || Vm is not { } vm) return;
        _lastListInteraction = Environment.TickCount64;
        if (_listPokeHoldActive && !ReferenceEquals(_interactionVm, vm))
            ReleaseHold(ref _interactionVm, ref _listPokeHoldActive);
        if (!_listPokeHoldActive)
        {
            _listPokeHoldActive = true;
            _interactionVm = vm;
            vm.SetListInteractionHold(true);
        }
        if (_listIdleTimer == null)
        {
            _listIdleTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
            _listIdleTimer.Tick += (_, _) =>
            {
                if (Environment.TickCount64 - _lastListInteraction < ListIdleReleaseMs) return;
                _listIdleTimer.Stop();
                ReleaseHold(ref _interactionVm, ref _listPokeHoldActive);
            };
        }
        if (!_listIdleTimer.IsEnabled) _listIdleTimer.Start();
    }

    private void OnListInteractionScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.OffsetDelta.X) >= 0.1 || Math.Abs(e.OffsetDelta.Y) >= 0.1)
            PokeListInteraction();
    }

    internal void OnStatCardPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && sender is Control { Tag: string kind })
            Vm?.FilterByStatCommand.Execute(kind);
    }

    internal void ScrollRowIntoView(int index)
    {
        double top = index * ConnectionViewportPanel.RowHeight;
        double bottom = top + ConnectionViewportPanel.RowHeight;
        double viewTop = PortListScroller.Offset.Y, viewHeight = PortListScroller.Viewport.Height;
        if (top < viewTop) PortListScroller.Offset = new Vector(PortListScroller.Offset.X, top);
        else if (bottom > viewTop + viewHeight) PortListScroller.Offset = new Vector(PortListScroller.Offset.X, bottom - viewHeight);
    }

    private static PortConnectionItem? ResolveItem(object? sender) => (sender as Control)?.DataContext as PortConnectionItem;

    internal void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ResolveItem(sender) is not { } item || sender is not Control row) return;
        var props = e.GetCurrentPoint(row).Properties;
        if (props.IsRightButtonPressed) { OpenRowMenu(row, item); e.Handled = true; return; }
        if (!props.IsLeftButtonPressed) return;
        if (e.GetPosition(row).X <= CheckColumnWidth) { Vm?.ToggleCheck(item); e.Handled = true; return; }
        Vm?.FocusRow(item);
    }

    private void OpenRowMenu(Control anchor, PortConnectionItem item)
    {
        _rowMenu ??= this.FindResource("RowCtxMenu") as ContextMenu;
        if (_rowMenu == null) return;
        if (!_rowMenuHooked)
        {
            _rowMenu.Closed += (_, _) => { var owner = _menuOwner; _menuOwner = null; owner?.SetListInteractionHold(false); };
            _rowMenuHooked = true;
        }
        Vm?.FocusRow(item);
        _rowMenu.DataContext = item;
        if (_menuOwner == null) { _menuOwner = Vm; _menuOwner?.SetListInteractionHold(true); }
        _rowMenu.Open(anchor);
    }

    internal void OnHeaderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control header && e.GetCurrentPoint(header).Properties.IsLeftButtonPressed && e.GetPosition(header).X <= CheckColumnWidth)
        { Vm?.ToggleCheckAllCommand.Execute(null); e.Handled = true; }
    }

    internal void OnRowActionClick(object? sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is not { } item) return;
        if (item.ShowKillAction) OnKillRowClick(sender, e);
        else if (item.ShowReleaseAction) OnReleaseRowClick(sender, e);
        else if (item.ShowDiagnoseAction) OnDiagnoseRowClick(sender, e);
    }

    internal void OnKillRowClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && ResolveItem(sender) is { } row) { vm.FocusRow(row); _ = vm.KillRowAsync(row); }
    }

    internal void OnReleaseRowClick(object? sender, RoutedEventArgs e) => FocusAndRun(sender, static vm => vm.ReleaseFocusedTcpCommand, true);
    internal void OnDiagnoseRowClick(object? sender, RoutedEventArgs e) => FocusAndRun(sender, static vm => vm.DiagnoseFocusedCommand, true);

    private void FocusAndRun(object? sender, Func<PortsViewModel, ICommand> pick, bool requireItem = false)
    {
        if (Vm is not { } vm) return;
        var item = ResolveItem(sender);
        if (requireItem && item == null) return;
        if (item != null) vm.FocusRow(item);
        var command = pick(vm);
        if (command.CanExecute(null)) command.Execute(null);
    }

    internal void OnClearSearch(object? sender, RoutedEventArgs e) { if (Vm != null) Vm.SearchText = string.Empty; }

    internal void OnClearAllFilters(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        vm.SearchText = string.Empty;
        vm.SelectedCategory = "全部分类";
        vm.SelectedState = "全部状态";
        vm.ClearExactFiltersCommand.Execute(null);
        vm.ShowToast("已清除全部筛选条件", "列表已恢复为全量端口视图");
    }

    internal void OnColumnSettingsClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        vm.IsColumnMenuOpen = !vm.IsColumnMenuOpen;
        if (vm.IsColumnMenuOpen && sender is Control anchor && anchor.TranslatePoint(new Point(0, 0), this) is { } p)
            ColumnMenuPanel.Margin = new Thickness(0, p.Y + anchor.Bounds.Height + 8, Math.Max(0, Bounds.Width - (p.X + anchor.Bounds.Width)), 0);
    }

    private void OnDismissColumnMenu(object? sender, PointerPressedEventArgs e)
    { if (Vm != null) Vm.IsColumnMenuOpen = false; e.Handled = true; }

    internal async void OnRetryScan(object? sender, RoutedEventArgs e) { if (Vm != null) await Vm.RetryScanAsync(); }

    private async void OnExportPorts(object? sender, RoutedEventArgs e)
    { if (Vm is { } model) await PortReportPicker.SaveAsync(this, model.CaptureFilteredReport(), model.ExportToken, model.NotifyExport); }

    private async void OnCtxExport(object? sender, RoutedEventArgs e)
    { if (Vm is { } model && ResolveItem(sender) is { } row) await PortReportPicker.SaveAsync(this, model.CaptureEndpointReport(row), model.ExportToken, model.NotifyExport); }

    private void OnCtxFavorite(object? sender, RoutedEventArgs e) { if (ResolveItem(sender) is { } item) Vm?.PrepareFavorite(item); }
    private void OnCtxCopyRow(object? sender, RoutedEventArgs e) => FocusAndRun(sender, static vm => vm.CopyFocusedRowCommand);
    private void OnCtxCopyPort(object? sender, RoutedEventArgs e) => FocusAndRun(sender, static vm => vm.CopyEndpointOwnerCommand);
    private void OnCtxReveal(object? sender, RoutedEventArgs e) => FocusAndRun(sender, static vm => vm.OpenProcessLocationCommand);
    private void OnCtxKill(object? sender, RoutedEventArgs e) { if (Vm is { } vm && ResolveItem(sender) is { } row) _ = vm.KillRowAsync(row); }
    private void OnCtxCloseWindow(object? sender, RoutedEventArgs e) { if (Vm is { } vm && ResolveItem(sender) is { } row) _ = vm.CloseRowWindowAsync(row); }
    private void OnCtxKillTree(object? sender, RoutedEventArgs e) { if (Vm is { } vm && ResolveItem(sender) is { } row) _ = vm.KillRowAsync(row, includeAncestors: false); }

    private void OnToggleColMenuItem(object? sender, PointerPressedEventArgs e)
    { if (Vm is { } vm && sender is Border { Tag: string tag }) { vm.ToggleColVisibleCommand.Execute(tag); e.Handled = true; } }

    private void OnResetColumns(object? sender, PointerPressedEventArgs e)
    { if (Vm is { } vm) { vm.IsColumnMenuOpen = false; vm.ResetColumnsCommand.Execute(null); } e.Handled = true; }

    private static int ParseTag(object? tag) => int.TryParse(tag as string, out int i) ? i : -1;

    internal static double ComputeColumnWidth(double startWidth, double startPointerX,
        double currentPointerX, double minWidth, double maxWidth)
        => Math.Clamp(Math.Round(startWidth + currentPointerX - startPointerX), minWidth, maxWidth);

    private IEnumerable<Border> VisibleHeaderCells()
        => HeaderGrid.Children.OfType<Border>().Where(c => c.IsEffectivelyVisible && Grid.GetColumn(c) >= 1).OrderBy(c => c.Bounds.X);

    internal void OnHeaderSortPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border cell || Vm == null || !e.GetCurrentPoint(cell).Properties.IsLeftButtonPressed) return;
        _sortLogical = ParseTag(cell.Tag);
        _reorderStarted = false;
        _sortPressPoint = e.GetPosition(cell);
        cell.PointerCaptureLost += OnColumnCaptureLost;
        cell.PointerMoved += OnHeaderCellMoved;
        cell.PointerReleased += OnHeaderCellReleased;
        _capturedPointer = e.Pointer;
        _capturedControl = cell;
        e.Pointer.Capture(cell);
        e.Handled = true;
    }

    private void OnHeaderCellMoved(object? sender, PointerEventArgs e)
    {
        if (sender is not Border cell || Vm == null || _sortLogical < 0) return;
        if (!_reorderStarted)
        {
            if (Math.Abs(e.GetPosition(cell).X - _sortPressPoint.X) <= 4 || _sortLogical == 6) return;
            _reorderStarted = true;
            DragChipText.Text = PortsViewModel.ColTitles[_sortLogical];
            DragChip.IsVisible = InsertLine.IsVisible = true;
        }
        var overlayPos = e.GetPosition(HeaderOverlay);
        Canvas.SetLeft(DragChip, overlayPos.X + 14);
        Canvas.SetTop(DragChip, overlayPos.Y - 17);

        double gx = e.GetPosition(HeaderGrid).X, bestX = -1;
        foreach (var child in VisibleHeaderCells())
        {
            double right = child.Bounds.Right;
            if (Math.Abs(right - bestX) > 0.5 && (bestX < 0 || Math.Abs(gx - right) < Math.Abs(gx - bestX)))
                bestX = right;
        }
        if (bestX >= 0) { Canvas.SetLeft(InsertLine, bestX - 1); Canvas.SetTop(InsertLine, 3); }
    }

    private void OnHeaderCellReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is not Border cell) return;
        cell.PointerMoved -= OnHeaderCellMoved;
        cell.PointerReleased -= OnHeaderCellReleased;
        if (Vm != null && _sortLogical >= 0)
        {
            if (_reorderStarted)
            {
                double gx = e.GetPosition(HeaderGrid).X;
                int insertAt = VisibleHeaderCells().Count(c => !ReferenceEquals(c, cell) && gx > c.Bounds.X + c.Bounds.Width / 2);
                Vm.ReorderColumn(_sortLogical, insertAt);
            }
            else Vm.ToggleSort(_sortLogical);
        }
        DragChip.IsVisible = InsertLine.IsVisible = false;
        _reorderStarted = false;
        _sortLogical = -1;
        ReleaseColumnCapture();
        e.Handled = true;
    }

    internal void OnColHandlePressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border handle || Vm == null || !e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
        _resizeLogical = ParseTag(handle.Tag);
        if (_resizeLogical < 0 || _resizeLogical >= PortsViewModel.ColTitles.Length) return;
        _resizeHandle = handle;
        handle.Classes.Add("dragging");
        _resizeStartX = e.GetPosition(this).X;
        _resizeStartWidth = Vm.GetColWidth(_resizeLogical);
        handle.PointerCaptureLost += OnColumnCaptureLost;
        handle.PointerMoved += OnHandleMoved;
        handle.PointerReleased += OnHandleReleased;
        _capturedPointer = e.Pointer;
        _capturedControl = handle;
        e.Pointer.Capture(handle);
        e.Handled = true;
    }

    private void OnHandleMoved(object? sender, PointerEventArgs e)
    {
        if (Vm == null || _resizeLogical < 0) return;
        double min = Vm.GetColMin(_resizeLogical);
        double newW = ComputeColumnWidth(_resizeStartWidth, _resizeStartX, e.GetPosition(this).X, min, ColumnSettingsMigrator.MaximumWidth);
        if (_resizeHandle is { } h) h.Classes.Set("locked", newW <= min + 0.5);

        _pendingResizeLogical = _resizeLogical;
        _pendingResizeWidth = newW;
        if (!_resizeFrameQueued)
        {
            _resizeFrameQueued = true;
            Dispatcher.UIThread.Post(ApplyPendingResize, DispatcherPriority.Render);
        }
        WidthTipText.Text = $"{(int)Math.Max(min, newW)} px";
        WidthTip.IsVisible = true;
        Canvas.SetLeft(WidthTip, e.GetPosition(HeaderOverlay).X + 10);
        Canvas.SetTop(WidthTip, 7);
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
        WidthTip.IsVisible = false;
        Vm?.SaveColumnState();
        _resizeLogical = _pendingResizeLogical = -1;
        _resizeHandle = null;
        ReleaseColumnCapture();
        e.Handled = true;
    }

    private void ApplyPendingResize()
    {
        _resizeFrameQueued = false;
        if (_resizeLogical >= 0 && _pendingResizeLogical == _resizeLogical)
            Vm?.SetColumnWidth(_resizeLogical, _pendingResizeWidth);
    }
}
