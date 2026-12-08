using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia;

namespace PortKiller.Features.Ports;

public partial class PortsView : UserControl
{
    public PortsView() { InitializeComponent(); InitializeInteractions(); }
    private bool _compactToolbar;

    private void OnToolbarSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid toolbar || e.NewSize.Width <= 0) return;
        bool compact = e.NewSize.Width < 920;
        if (compact == _compactToolbar) return;
        _compactToolbar = compact;
        toolbar.ColumnDefinitions = new ColumnDefinitions(compact ? "Auto,Auto,*,Auto,Auto,Auto,Auto" : "Auto,Auto,Auto,*,Auto,Auto,Auto,Auto");
        toolbar.RowDefinitions = new RowDefinitions(compact ? "Auto,Auto" : "Auto");
        toolbar.ColumnSpacing = compact ? 6 : 8;
        // 搜索独占第一行，筛选与操作按钮进入第二行，避免窄窗（含展开详情栏）时右侧按钮溢出。
        SearchField.Width = compact ? double.NaN : 280;
        CategoryFilter.Width = compact ? 100 : 120;
        StateFilter.Width = compact ? 96 : 116;
        Grid.SetColumnSpan(SearchField, compact ? 7 : 1);
        Grid.SetRow(CategoryFilter, compact ? 1 : 0);
        Grid.SetColumn(CategoryFilter, compact ? 0 : 1);
        Grid.SetRow(StateFilter, compact ? 1 : 0);
        Grid.SetColumn(StateFilter, compact ? 1 : 2);
        Grid.SetRow(ToolbarFilterButton, compact ? 1 : 0);
        Grid.SetColumn(ToolbarFilterButton, compact ? 3 : 4);
        Grid.SetRow(ToolbarRefreshButton, compact ? 1 : 0);
        Grid.SetColumn(ToolbarRefreshButton, compact ? 4 : 5);
        Grid.SetRow(ToolbarColumnsButton, compact ? 1 : 0);
        Grid.SetColumn(ToolbarColumnsButton, compact ? 5 : 6);
        Grid.SetRow(ToolbarReleaseButton, compact ? 1 : 0);
        Grid.SetColumn(ToolbarReleaseButton, compact ? 6 : 7);
    }

    private void OnPortListScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is ScrollViewer body && this.FindControl<ScrollViewer>("PortHeaderScroller") is { } header)
        {
            if (this.FindControl<Panel>("PortHeaderContent") is { } content && body.Extent.Width > 0)
                content.Width = body.Extent.Width;
            if (header.Offset.X != body.Offset.X) header.Offset = new Vector(body.Offset.X, 0);
        }
    }
    private void OnPortHeaderScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is ScrollViewer header && this.FindControl<ScrollViewer>("PortListScroller") is { } body
            && body.Offset.X != header.Offset.X)
            body.Offset = new Vector(header.Offset.X, body.Offset.Y);
    }

}
