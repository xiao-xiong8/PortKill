using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.VisualTree;
using PortKiller.Features.Ports;

namespace PortKiller.Views;

/// <summary>固定行高虚拟化面板：循环换绑行槽位并原地同步 9 列 Grid 宽度/列序，避免列宽拖拽与数据刷新时重建可视树。</summary>
public sealed class ConnectionViewportPanel : VirtualizingPanel
{
    public static readonly StyledProperty<TableColumnLayout?> ColumnLayoutProperty =
        AvaloniaProperty.Register<ConnectionViewportPanel, TableColumnLayout?>(nameof(ColumnLayout));
    public static readonly StyledProperty<int> ColumnLayoutVersionProperty =
        AvaloniaProperty.Register<ConnectionViewportPanel, int>(nameof(ColumnLayoutVersion));
    public static readonly StyledProperty<int> ColumnMeasureVersionProperty =
        AvaloniaProperty.Register<ConnectionViewportPanel, int>(nameof(ColumnMeasureVersion));

    public TableColumnLayout? ColumnLayout { get => GetValue(ColumnLayoutProperty); set => SetValue(ColumnLayoutProperty, value); }
    public int ColumnLayoutVersion { get => GetValue(ColumnLayoutVersionProperty); set => SetValue(ColumnLayoutVersionProperty, value); }
    public int ColumnMeasureVersion { get => GetValue(ColumnMeasureVersionProperty); set => SetValue(ColumnMeasureVersionProperty, value); }

    internal const double RowHeight = 40;
    private const double BufferScreens = 0.5;
    private static readonly int[] CellLogicalColumns = [0, 1, 2, 7, 3, 4, 5, 6];

    private sealed class RowState { public Grid? Grid; public int AppliedLayoutVersion = -1, AppliedMeasureVersion = -1; }

    private readonly Dictionary<Control, int> _indices = new();
    private readonly Dictionary<int, Control> _containers = new();
    private readonly Dictionary<Control, RowState> _rowStates = new();
    private readonly List<Control> _free = new();
    private readonly Dictionary<object, Control> _rebindByData = new(ReferenceEqualityComparer.Instance);
    private readonly List<Control> _rebindSpare = new();
    private readonly List<int> _rebindMissing = new();
    private Rect _viewport;

    static ConnectionViewportPanel()
    {
        ColumnLayoutProperty.Changed.AddClassHandler<ConnectionViewportPanel>((p, _) => p.InvalidateMeasure());
        ColumnLayoutVersionProperty.Changed.AddClassHandler<ConnectionViewportPanel>((p, _) => p.InvalidateMeasure());
        ColumnMeasureVersionProperty.Changed.AddClassHandler<ConnectionViewportPanel>((p, _) => p.InvalidateMeasure());
    }

    public ConnectionViewportPanel()
        => EffectiveViewportChanged += (_, e) => { _viewport = e.EffectiveViewport; InvalidateMeasure(); };

    private static void SetActive(Control c, bool active) { c.IsVisible = active; c.IsHitTestVisible = active; }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsFinite(availableSize.Width) ? availableSize.Width
            : Math.Max(MinWidth, double.IsFinite(_viewport.Width) ? _viewport.Width : 0);
        int itemCount = Items.Count;
        double viewHeight = double.IsFinite(_viewport.Height) && _viewport.Height > 0 ? _viewport.Height : 600;
        double extent = itemCount * RowHeight;
        double top = Math.Min(double.IsFinite(_viewport.Y) ? Math.Max(0, _viewport.Y) : 0, Math.Max(0, extent - viewHeight));
        int first = Math.Clamp((int)Math.Floor((top - viewHeight * BufferScreens) / RowHeight), 0, itemCount);
        int end = Math.Clamp((int)Math.Ceiling((top + viewHeight * (1 + BufferScreens)) / RowHeight), first, itemCount);
        var generator = ItemContainerGenerator!;

        _free.Clear();
        _rebindByData.Clear();
        foreach (var child in Children)
        {
            if (!_indices.TryGetValue(child, out int idx) || idx < first || idx >= end)
            {
                if (_indices.Remove(child, out int prev)) _containers.Remove(prev);
                if (child.DataContext is { } dc && !_rebindByData.ContainsKey(dc)) _rebindByData[dc] = child;
                _free.Add(child);
            }
        }

        int freeIndex = 0;
        for (int index = first; index < end; index++)
        {
            var container = ContainerFromIndex(index);
            if (container is null)
            {
                var item = Items[index];
                bool created = false, reusedSameData = false;
                if (item != null && _rebindByData.Remove(item, out var matched)) { container = matched; reusedSameData = true; }
                else
                {
                    while (freeIndex < _free.Count && _indices.ContainsKey(_free[freeIndex])) freeIndex++;
                    if (freeIndex < _free.Count) container = _free[freeIndex++];
                    else
                    {
                        generator.NeedsContainer(item, index, out var key);
                        container = generator.CreateContainer(item, index, key);
                        generator.PrepareItemContainer(container, item, index);
                        AddInternalChild(container);
                        created = true;
                    }
                }
                _indices[container] = index;
                _containers[index] = container;
                if (!created && !reusedSameData) generator.PrepareItemContainer(container, item, index);
                if (!reusedSameData) generator.ItemContainerPrepared(container, item, index);
            }
            else if (!ReferenceEquals(container.DataContext, Items[index]))
                generator.PrepareItemContainer(container, Items[index], index);

            SetActive(container, true);
            SyncRowLayout(container);
            container.Measure(new Size(width, RowHeight));
        }

        int capacity = Math.Max(end - first, Math.Min(itemCount, (int)Math.Ceiling(viewHeight * 2 / RowHeight) + 2));
        for (int i = _free.Count - 1; i >= 0; i--)
        {
            var spare = _free[i];
            if (_indices.ContainsKey(spare)) continue;
            generator.ClearItemContainer(spare);
            if (Children.Count > capacity) { _rowStates.Remove(spare); RemoveInternalChild(spare); }
            else SetActive(spare, false);
        }
        _rebindByData.Clear();

        while (Children.Count < capacity)
        {
            generator.NeedsContainer(null, -1, out var key);
            var spare = generator.CreateContainer(null, -1, key);
            generator.PrepareItemContainer(spare, null, -1);
            spare.IsVisible = false;
            AddInternalChild(spare);
        }
        _free.Clear();
        return new Size(width, extent);
    }

    private void SyncRowLayout(Control container)
    {
        if (ColumnLayout is not { } layout) return;
        if (!_rowStates.TryGetValue(container, out var state)) _rowStates[container] = state = new RowState();
        if (state.Grid is null)
        {
            if (container is ContentPresenter { Child: null } p) p.UpdateChild();
            if ((state.Grid = FindRowGrid(container)) is null) return;
        }

        var rowGrid = state.Grid;
        bool needTopology = state.AppliedLayoutVersion != layout.LayoutVersion;
        if (!needTopology && state.AppliedMeasureVersion == layout.MeasureVersion) return;

        var cols = rowGrid.ColumnDefinitions;
        if (cols.Count == 9)
        {
            var widths = layout.DisplayWidths;
            for (int pos = 0; pos < TableColumnLayout.ColumnCount; pos++)
            {
                double w = widths[pos];
                var cur = cols[pos + 1].Width;
                if (!cur.IsAbsolute || Math.Abs(cur.Value - w) > 0.01) cols[pos + 1].Width = new GridLength(w);
            }
        }
        if (needTopology && rowGrid.Children.Count >= 9)
        {
            for (int i = 0; i < CellLogicalColumns.Length; i++)
            {
                int logical = CellLogicalColumns[i];
                var cell = rowGrid.Children[i + 1];
                int targetCol = layout.LogicalToGridColumn[logical];
                if (Grid.GetColumn(cell) != targetCol) Grid.SetColumn(cell, targetCol);
                bool vis = layout.Visible[logical];
                if (cell.IsVisible != vis) cell.IsVisible = vis;
            }
        }
        state.AppliedLayoutVersion = layout.LayoutVersion;
        state.AppliedMeasureVersion = layout.MeasureVersion;
        for (Visual? v = rowGrid; v is not null; v = v.GetVisualParent())
        {
            if (v is Layoutable l) l.InvalidateMeasure();
            if (ReferenceEquals(v, container)) break;
        }
        container.InvalidateMeasure();
    }

    private static Grid? FindRowGrid(Control root) => root switch
    {
        ContentPresenter { Child: Control child } => FindRowGrid(child),
        Border { Child: Control inner } => FindRowGrid(inner),
        Grid { ColumnDefinitions.Count: 9 } grid => grid,
        Panel panel => FindNestedGrid(panel),
        _ => null
    };

    private static Grid? FindNestedGrid(Panel panel)
    {
        foreach (var c in panel.Children) if (c is Grid { ColumnDefinitions.Count: 9 } g) return g;
        return null;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var child in Children)
            if (_indices.TryGetValue(child, out int index))
                child.Arrange(new Rect(0, index * RowHeight, finalSize.Width, RowHeight));
        return finalSize;
    }

    protected override void OnItemsChanged(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
    {
        if (items.Count == 0)
        {
            foreach (var child in _indices.Keys) SetActive(child, false);
            _indices.Clear(); _containers.Clear(); InvalidateMeasure();
            return;
        }
        if (_indices.Count == 0) { InvalidateMeasure(); return; }

        int minIndex = int.MaxValue, maxIndex = -1;
        _rebindByData.Clear(); _rebindSpare.Clear();
        foreach (var pair in _indices)
        {
            if (pair.Value < minIndex) minIndex = pair.Value;
            if (pair.Value > maxIndex) maxIndex = pair.Value;
            if (pair.Key.DataContext is { } dc && !_rebindByData.ContainsKey(dc)) _rebindByData[dc] = pair.Key;
            else _rebindSpare.Add(pair.Key);
        }

        int limit = Math.Min(maxIndex + 1, items.Count);
        _indices.Clear(); _containers.Clear(); _rebindMissing.Clear();
        for (int idx = minIndex; idx < limit; idx++)
        {
            if (items[idx] is { } item && _rebindByData.Remove(item, out var existing))
            { _indices[existing] = idx; _containers[idx] = existing; SetActive(existing, true); }
            else _rebindMissing.Add(idx);
        }
        foreach (var leftover in _rebindByData.Values) _rebindSpare.Add(leftover);
        _rebindByData.Clear();

        int spareCursor = 0;
        var generator = ItemContainerGenerator!;
        for (int i = 0; i < _rebindMissing.Count && spareCursor < _rebindSpare.Count; i++)
        {
            int idx = _rebindMissing[i];
            var container = _rebindSpare[spareCursor++];
            if (!ReferenceEquals(container.DataContext, items[idx])) generator.PrepareItemContainer(container, items[idx], idx);
            _indices[container] = idx; _containers[idx] = container; SetActive(container, true);
        }
        for (; spareCursor < _rebindSpare.Count; spareCursor++) SetActive(_rebindSpare[spareCursor], false);
        _rebindSpare.Clear(); _rebindMissing.Clear();
        InvalidateMeasure();
    }

    protected override void OnItemsControlChanged(ItemsControl? oldValue)
    {
        base.OnItemsControlChanged(oldValue);
        _indices.Clear(); _containers.Clear(); _rowStates.Clear(); _free.Clear();
    }

    protected override Control? ContainerFromIndex(int index) => index >= 0 && index < Items.Count ? _containers.GetValueOrDefault(index) : null;
    protected override int IndexFromContainer(Control container) => _indices.GetValueOrDefault(container, -1);
    protected override IEnumerable<Control>? GetRealizedContainers() => _indices.Keys;

    protected override Control? ScrollIntoView(int index)
    {
        if (index < 0 || index >= Items.Count) return null;
        var owner = Parent;
        while (owner is not null and not ScrollViewer) owner = owner.Parent;
        if (owner is ScrollViewer scroll)
        {
            double top = index * RowHeight;
            if (top < scroll.Offset.Y) scroll.Offset = new Vector(0, top);
            else if (top + RowHeight > scroll.Offset.Y + scroll.Viewport.Height) scroll.Offset = new Vector(0, top + RowHeight - scroll.Viewport.Height);
            scroll.UpdateLayout();
        }
        return ContainerFromIndex(index);
    }

    protected override IInputElement? GetControl(NavigationDirection direction, IInputElement? from, bool wrap)
    {
        var container = from as Control;
        while (container is not null && !_indices.ContainsKey(container)) container = container.Parent as Control;
        int index = container is null ? -1 : IndexFromContainer(container);
        int next = direction switch
        {
            NavigationDirection.First => 0, NavigationDirection.Last => Items.Count - 1,
            NavigationDirection.Up or NavigationDirection.Previous => index < 0 ? Items.Count - 1 : index - 1,
            NavigationDirection.Down or NavigationDirection.Next => index + 1, _ => index
        };
        if (wrap && Items.Count > 0) next = (next + Items.Count) % Items.Count;
        return ScrollIntoView(next);
    }
}
