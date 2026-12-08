using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.VisualTree;
using PortKiller.Features.Ports;

namespace PortKiller.Views;

/// <summary>
/// 固定行高的连接列表虚拟化。槽位留在可视树中循环换绑，滚动不反复卸载样式/绑定树。
/// 列宽、列序与可见性通过共享 TableColumnLayout 快照直接原地同步到已实现行的 9 列 Grid，
/// 彻底消除拖动列宽时销毁重建全部行容器引起的严重卡顿，并省去每行 24 条跨树 $parent 绑定。
/// </summary>
public sealed class ConnectionViewportPanel : VirtualizingPanel
{
    public static readonly StyledProperty<TableColumnLayout?> ColumnLayoutProperty =
        AvaloniaProperty.Register<ConnectionViewportPanel, TableColumnLayout?>(nameof(ColumnLayout));

    public static readonly StyledProperty<int> ColumnLayoutVersionProperty =
        AvaloniaProperty.Register<ConnectionViewportPanel, int>(nameof(ColumnLayoutVersion));

    public static readonly StyledProperty<int> ColumnMeasureVersionProperty =
        AvaloniaProperty.Register<ConnectionViewportPanel, int>(nameof(ColumnMeasureVersion));

    public TableColumnLayout? ColumnLayout
    {
        get => GetValue(ColumnLayoutProperty);
        set => SetValue(ColumnLayoutProperty, value);
    }

    public int ColumnLayoutVersion
    {
        get => GetValue(ColumnLayoutVersionProperty);
        set => SetValue(ColumnLayoutVersionProperty, value);
    }

    public int ColumnMeasureVersion
    {
        get => GetValue(ColumnMeasureVersionProperty);
        set => SetValue(ColumnMeasureVersionProperty, value);
    }

    internal const double RowHeight = 40;
    private const double BufferScreens = 0.5;
    // 与 PortsView.axaml 中 RowGrid.Children[1..8] 顺序一一对应的逻辑列索引
    private static readonly int[] CellLogicalColumns = { 0, 1, 2, 7, 3, 4, 5, 6 };

    private sealed class RowState
    {
        public Grid? Grid;
        public int AppliedLayoutVersion = -1;
        public int AppliedMeasureVersion = -1;
    }

    private readonly Dictionary<Control, int> _indices = new();
    private readonly Dictionary<int, Control> _containers = new();
    private readonly Dictionary<Control, RowState> _rowStates = new();
    private readonly List<Control> _free = new();
    private Rect _viewport;

    static ConnectionViewportPanel()
    {
        ColumnLayoutProperty.Changed.AddClassHandler<ConnectionViewportPanel>((panel, _) => panel.InvalidateMeasure());
        ColumnLayoutVersionProperty.Changed.AddClassHandler<ConnectionViewportPanel>((panel, _) => panel.InvalidateMeasure());
        ColumnMeasureVersionProperty.Changed.AddClassHandler<ConnectionViewportPanel>((panel, _) => panel.InvalidateMeasure());
    }

    public ConnectionViewportPanel()
        => EffectiveViewportChanged += (_, e) =>
        {
            _viewport = e.EffectiveViewport;
            InvalidateMeasure();
        };

    protected override Size MeasureOverride(Size availableSize)
    {

        double width = double.IsFinite(availableSize.Width) ? availableSize.Width
            : Math.Max(MinWidth, double.IsFinite(_viewport.Width) ? _viewport.Width : 0);
        int itemCount = Items.Count;
        double viewHeight = double.IsFinite(_viewport.Height) && _viewport.Height > 0
            ? _viewport.Height : 600;
        double top = double.IsFinite(_viewport.Y) ? Math.Max(0, _viewport.Y) : 0;
        double extent = itemCount * RowHeight;
        top = Math.Min(top, Math.Max(0, extent - viewHeight));
        int first = Math.Clamp((int)Math.Floor((top - viewHeight * BufferScreens) / RowHeight), 0, itemCount);
        int end = Math.Clamp((int)Math.Ceiling((top + viewHeight * (1 + BufferScreens)) / RowHeight), first, itemCount);
        int wanted = end - first;
        var generator = ItemContainerGenerator!;

        _free.Clear();
        foreach (var child in Children)
        {
            if (!_indices.TryGetValue(child, out int index) || index < first || index >= end)
            {
                if (_indices.Remove(child, out int previousIndex)) _containers.Remove(previousIndex);
                _free.Add(child);
            }
        }
        int freeIndex = 0;
        for (int index = first; index < end; index++)
        {
            var container = ContainerFromIndex(index);
            if (container is null)
            {
                bool created = false;
                if (freeIndex < _free.Count) container = _free[freeIndex++];
                else
                {
                    generator.NeedsContainer(Items[index], index, out var key);
                    container = generator.CreateContainer(Items[index], index, key);
                    generator.PrepareItemContainer(container, Items[index], index);
                    AddInternalChild(container);
                    created = true;
                }
                _indices[container] = index;
                _containers[index] = container;
                // 回收槽位保持挂载，只更新数据；新槽位已由 generator 准备。
                if (!created) generator.PrepareItemContainer(container, Items[index], index);
                generator.ItemContainerPrepared(container, Items[index], index);
            }
            else if (!ReferenceEquals(container.DataContext, Items[index]))
                generator.PrepareItemContainer(container, Items[index], index);

            container.IsHitTestVisible = true;
            container.IsVisible = true;
            SyncRowLayout(container);
            container.Measure(new Size(width, RowHeight));
        }

        // 仅在视口缩小或数据缩短时卸载，持续滚动的槽位数量稳定。
        int capacity = Math.Max(wanted, Math.Min(itemCount, (int)Math.Ceiling(viewHeight * 2 / RowHeight) + 2));
        for (int i = freeIndex; i < _free.Count; i++)
        {
            generator.ClearItemContainer(_free[i]);
            _free[i].IsVisible = false;
        }
        for (int i = _free.Count - 1; i >= freeIndex && Children.Count > capacity; i--)
        {
            var removed = _free[i];
            _rowStates.Remove(removed);
            RemoveInternalChild(removed);
        }

        // 首次布局预建两屏以内的槽位，避免开始滚动时才在输入线程上创建模板。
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
        var layout = ColumnLayout;
        if (layout is null) return;

        if (!_rowStates.TryGetValue(container, out var state))
        {
            state = new RowState();
            _rowStates[container] = state;
        }

        if (state.Grid is null)
        {
            if (container is ContentPresenter presenter && presenter.Child is null)
                presenter.UpdateChild();
            state.Grid = FindRowGrid(container);
            if (state.Grid is null) return;
        }

        var rowGrid = state.Grid;
        bool needTopology = state.AppliedLayoutVersion != layout.LayoutVersion;
        bool needMeasure = needTopology || state.AppliedMeasureVersion != layout.MeasureVersion;
        if (!needMeasure) return;

        var cols = rowGrid.ColumnDefinitions;
        if (cols.Count == 9)
        {
            var widths = layout.DisplayWidths;
            for (int pos = 0; pos < TableColumnLayout.ColumnCount; pos++)
            {
                double w = widths[pos];
                var current = cols[pos + 1].Width;
                if (!current.IsAbsolute || Math.Abs(current.Value - w) > 0.01)
                    cols[pos + 1].Width = new GridLength(w);
            }
        }

        if (needTopology && rowGrid.Children.Count >= 9)
        {
            var mapping = layout.LogicalToGridColumn;
            var visible = layout.Visible;
            for (int i = 0; i < CellLogicalColumns.Length; i++)
            {
                int logical = CellLogicalColumns[i];
                var cell = rowGrid.Children[i + 1];
                int targetCol = mapping[logical];
                if (Grid.GetColumn(cell) != targetCol)
                    Grid.SetColumn(cell, targetCol);
                bool isVis = visible[logical];
                if (cell.IsVisible != isVis)
                    cell.IsVisible = isVis;
            }
        }

        state.AppliedLayoutVersion = layout.LayoutVersion;
        state.AppliedMeasureVersion = layout.MeasureVersion;

        // 沿视觉父链（绕开 DataTemplate 逻辑父跳级）直达行容器逐级失效测量，
        // 确保紧随其后的 container.Measure(...) 必然重建 Grid._structure。
        for (Visual? v = rowGrid; v is not null; v = v.GetVisualParent())
        {
            if (v is Layoutable layoutable) layoutable.InvalidateMeasure();
            if (ReferenceEquals(v, container)) break;
        }
        container.InvalidateMeasure();
    }

    private static Grid? FindRowGrid(Control root)
    {
        if (root is ContentPresenter { Child: Control child })
            return FindRowGrid(child);
        if (root is Border { Child: Control inner })
            return FindRowGrid(inner);
        if (root is Grid grid && grid.ColumnDefinitions.Count == 9)
            return grid;
        if (root is Panel panel)
            foreach (var c in panel.Children)
                if (c is Grid nested && nested.ColumnDefinitions.Count == 9)
                    return nested;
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
        // 索引槽位固定；立即校验引用，新增/删除后不能显示或命中旧连接。
        foreach (var pair in _indices)
            if (pair.Value < items.Count)
            {
                if (!ReferenceEquals(pair.Key.DataContext, items[pair.Value]))
                    ItemContainerGenerator!.PrepareItemContainer(pair.Key, items[pair.Value], pair.Value);
                pair.Key.IsVisible = true;
            }
            else
            {
                ItemContainerGenerator!.ClearItemContainer(pair.Key);
                pair.Key.IsVisible = false;
            }
        InvalidateMeasure();
    }

    protected override void OnItemsControlChanged(ItemsControl? oldValue)
    {
        base.OnItemsControlChanged(oldValue);
        _indices.Clear();
        _containers.Clear();
        _rowStates.Clear();
        _free.Clear();
    }

    protected override Control? ContainerFromIndex(int index)
        => index >= 0 && index < Items.Count ? _containers.GetValueOrDefault(index) : null;

    protected override int IndexFromContainer(Control container) => _indices.GetValueOrDefault(container, -1);
    protected override IEnumerable<Control>? GetRealizedContainers() => _indices.Keys;
    protected override Control? ScrollIntoView(int index)
    {
        if (index < 0 || index >= Items.Count) return null;
        var owner = this.Parent;
        while (owner is not null && owner is not ScrollViewer) owner = owner.Parent;
        if (owner is ScrollViewer scroll)
        {
            double top = index * RowHeight;
            if (top < scroll.Offset.Y) scroll.Offset = new Vector(0, top);
            else if (top + RowHeight > scroll.Offset.Y + scroll.Viewport.Height)
                scroll.Offset = new Vector(0, top + RowHeight - scroll.Viewport.Height);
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
            NavigationDirection.First => 0,
            NavigationDirection.Last => Items.Count - 1,
            NavigationDirection.Up or NavigationDirection.Previous => index < 0 ? Items.Count - 1 : index - 1,
            NavigationDirection.Down or NavigationDirection.Next => index + 1,
            _ => index
        };
        if (wrap && Items.Count > 0) next = (next + Items.Count) % Items.Count;
        return ScrollIntoView(next);
    }
}
