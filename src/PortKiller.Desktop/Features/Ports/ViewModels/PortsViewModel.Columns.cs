using System.Globalization;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PortKiller.Services;

namespace PortKiller.Features.Ports;

/// <summary>PortsViewModel 分部类：表格列系统（列宽 / 列序 / 可见性 / 排序）。</summary>
public partial class PortsViewModel
{
    public static readonly string[] ColTitles = ["端口", "状态", "服务分类", "进程名", "PID", "本地地址", "操作", "应用名称"];
    public static readonly double[] ColMinWidths = [88, 120, 118, 140, 72, 150, 116, 104];
    private const double SelectionColumnWidth = 44, TableTrailingGap = 16;

    [ObservableProperty] private bool _isColumnMenuOpen;

    private double[] _colWidths = [96, 132, 132, 220, 78, 180, 132, 144];
    private int[] _colOrder = [0, 1, 2, 7, 3, 4, 5, 6];
    private bool[] _colVisible = [true, true, true, true, true, true, true, true];
    private int[] _displayOrder = [0, 1, 2, 7, 3, 4, 5, 6];
    private readonly TableColumnLayout _columnLayout = new();
    private int _columnLayoutVersion, _columnMeasureVersion, _sortCol;
    private bool _columnLayoutInitialized, _sortAsc = true;

    public TableColumnLayout ColumnLayout { get { if (!_columnLayoutInitialized) SyncColumnLayoutSnapshot(); return _columnLayout; } }
    public int ColumnLayoutVersion => _columnLayoutVersion;
    public int ColumnMeasureVersion => _columnMeasureVersion;
    public double TableMinWidth => SelectionColumnWidth + TableTrailingGap + _displayOrder.Sum(MinimumColumnWidth);

    public GridLength ColWidth0 => ColWidthAt(0); public GridLength ColWidth1 => ColWidthAt(1);
    public GridLength ColWidth2 => ColWidthAt(2); public GridLength ColWidth3 => ColWidthAt(3);
    public GridLength ColWidth4 => ColWidthAt(4); public GridLength ColWidth5 => ColWidthAt(5);
    public GridLength ColWidth6 => ColWidthAt(6); public GridLength ColWidth7 => ColWidthAt(7);

    public int ColIdx0 => 1 + PositionOf(0); public int ColIdx1 => 1 + PositionOf(1);
    public int ColIdx2 => 1 + PositionOf(2); public int ColIdx3 => 1 + PositionOf(3);
    public int ColIdx4 => 1 + PositionOf(4); public int ColIdx5 => 1 + PositionOf(5);
    public int ColIdx6 => 1 + PositionOf(6); public int ColIdx7 => 1 + PositionOf(7);

    public bool IsColVisible0 => _colVisible[0]; public bool IsColVisible1 => _colVisible[1];
    public bool IsColVisible2 => _colVisible[2]; public bool IsColVisible3 => _colVisible[3];
    public bool IsColVisible4 => _colVisible[4]; public bool IsColVisible5 => _colVisible[5];
    public bool IsColVisible6 => _colVisible[6]; public bool IsColVisible7 => _colVisible[7];

    public bool IsSort0None => _sortCol != 0; public bool IsSort0Asc => _sortCol == 0 && _sortAsc; public bool IsSort0Desc => _sortCol == 0 && !_sortAsc;
    public bool IsSort1None => _sortCol != 1; public bool IsSort1Asc => _sortCol == 1 && _sortAsc; public bool IsSort1Desc => _sortCol == 1 && !_sortAsc;
    public bool IsSort2None => _sortCol != 2; public bool IsSort2Asc => _sortCol == 2 && _sortAsc; public bool IsSort2Desc => _sortCol == 2 && !_sortAsc;
    public bool IsSort3None => _sortCol != 3; public bool IsSort3Asc => _sortCol == 3 && _sortAsc; public bool IsSort3Desc => _sortCol == 3 && !_sortAsc;
    public bool IsSort4None => _sortCol != 4; public bool IsSort4Asc => _sortCol == 4 && _sortAsc; public bool IsSort4Desc => _sortCol == 4 && !_sortAsc;
    public bool IsSort5None => _sortCol != 5; public bool IsSort5Asc => _sortCol == 5 && _sortAsc; public bool IsSort5Desc => _sortCol == 5 && !_sortAsc;
    public bool IsSort6None => _sortCol != 6; public bool IsSort6Asc => _sortCol == 6 && _sortAsc; public bool IsSort6Desc => _sortCol == 6 && !_sortAsc;
    public bool IsSort7None => _sortCol != 7; public bool IsSort7Asc => _sortCol == 7 && _sortAsc; public bool IsSort7Desc => _sortCol == 7 && !_sortAsc;

    public double GetColWidth(int logical) => _colWidths[logical];
    public double GetColMin(int logical) => ColMinWidths[logical];
    public bool IsColVisible(int logical) => _colVisible[logical];
    public bool IsColAtMin(int logical) => _colWidths[logical] <= ColMinWidths[logical] + 0.5;
    public void SaveColumnState() => UpdateSettings(CaptureColumnChange());

    internal void RestoreColumnPreferences(AppSettings settings)
    {
        _suppressSettingsSave = true;
        try
        {
            ColumnSettingsMigrator.Migrate(settings);
            _colWidths = settings.ColWidths.Split(',').Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray();
            _colOrder = settings.ColOrder.Split(',').Select(int.Parse).ToArray();
            _colVisible = settings.ColVisible.Split(',').Select(bool.Parse).ToArray();
            for (int i = 0; i < _colWidths.Length; i++) _colWidths[i] = Math.Max(ColMinWidths[i], _colWidths[i]);
            RebuildColumns();
            NotifyColVisible();
        }
        finally { _suppressSettingsSave = false; }
        StageSettings(CaptureColumnChange());
    }

    private double MinimumColumnWidth(int logical) => Math.Max(ColMinWidths[logical], _colWidths[logical]);
    private GridLength ColWidthAt(int pos) => pos >= 0 && pos < _displayOrder.Length ? new GridLength(MinimumColumnWidth(_displayOrder[pos])) : new GridLength(0);

    private int PositionOf(int logical)
    {
        int i = Array.IndexOf(_displayOrder, logical);
        return i >= 0 ? i : Math.Max(0, Array.IndexOf(_colOrder, logical));
    }

    private void SyncColumnLayoutSnapshot()
    {
        _columnLayoutInitialized = true;
        for (int pos = 0; pos < TableColumnLayout.ColumnCount; pos++)
            _columnLayout.DisplayWidths[pos] = pos < _displayOrder.Length ? MinimumColumnWidth(_displayOrder[pos]) : 0;
        for (int logical = 0; logical < TableColumnLayout.ColumnCount; logical++)
        {
            _columnLayout.LogicalToGridColumn[logical] = 1 + PositionOf(logical);
            _columnLayout.Visible[logical] = _colVisible[logical];
        }
        _columnLayout.LayoutVersion = _columnLayoutVersion;
        _columnLayout.MeasureVersion = _columnMeasureVersion;
    }

    private void RebuildColumns()
    {
        var next = _colOrder.Where(i => i >= 0 && i < _colVisible.Length && _colVisible[i]).ToArray();
        bool topologyChanged = !_displayOrder.SequenceEqual(next);
        _displayOrder = next;
        if (topologyChanged) { _columnLayoutVersion++; _columnMeasureVersion++; }
        SyncColumnLayoutSnapshot();
        if (topologyChanged) { OnPropertyChanged(nameof(ColumnLayoutVersion)); OnPropertyChanged(nameof(ColumnMeasureVersion)); }
        for (int i = 0; i < ColumnSettingsMigrator.Count; i++) { OnPropertyChanged($"ColWidth{i}"); OnPropertyChanged($"ColIdx{i}"); }
        OnPropertyChanged(nameof(TableMinWidth));
    }

    private Action<AppSettings> CaptureColumnChange()
    {
        string widths = string.Join(",", _colWidths.Select(x => x.ToString(CultureInfo.InvariantCulture)));
        string order = string.Join(",", _colOrder);
        string visible = string.Join(",", _colVisible);
        return s => { s.ColWidths = widths; s.ColOrder = order; s.ColVisible = visible; };
    }

    private void NotifyColVisible() { for (int i = 0; i < ColumnSettingsMigrator.Count; i++) OnPropertyChanged($"IsColVisible{i}"); }

    public void SetColumnWidth(int logical, double width)
    {
        if (logical < 0 || logical >= ColumnSettingsMigrator.Count || !double.IsFinite(width)) return;
        double next = Math.Clamp(Math.Round(width), ColMinWidths[logical], ColumnSettingsMigrator.MaximumWidth);
        if (Math.Abs(_colWidths[logical] - next) < 0.1) return;

        _colWidths[logical] = next;
        StageSettings(CaptureColumnChange());
        int position = Array.IndexOf(_displayOrder, logical);
        _columnMeasureVersion++;
        if (!_columnLayoutInitialized) SyncColumnLayoutSnapshot();
        else
        {
            if (position >= 0) _columnLayout.DisplayWidths[position] = MinimumColumnWidth(logical);
            _columnLayout.MeasureVersion = _columnMeasureVersion;
        }
        if (position >= 0) OnPropertyChanged($"ColWidth{position}");
        OnPropertyChanged(nameof(ColumnMeasureVersion));
        OnPropertyChanged(nameof(TableMinWidth));
    }

    public void ReorderColumn(int logical, int targetPos)
    {
        if (logical < 0 || logical >= ColumnSettingsMigrator.Count || !_colVisible[logical]) return;
        var list = _colOrder.ToList();
        list.Remove(logical);
        int visibleTarget = Math.Clamp(targetPos, 0, list.Count(i => _colVisible[i]));
        int insertAt = list.Count, seen = 0;
        for (int i = 0; i < list.Count; i++)
            if (_colVisible[list[i]] && seen++ >= visibleTarget) { insertAt = i; break; }
        list.Insert(insertAt, logical);
        _colOrder = list.ToArray();
        RebuildColumns();
        SaveColumnState();
    }

    public void ToggleSort(int logical)
    {
        if (logical == 6) return;
        if (_sortCol == logical) _sortAsc = !_sortAsc;
        else { _sortCol = logical; _sortAsc = true; }
        for (int i = 0; i < ColumnSettingsMigrator.Count; i++)
        { OnPropertyChanged($"IsSort{i}Asc"); OnPropertyChanged($"IsSort{i}Desc"); OnPropertyChanged($"IsSort{i}None"); }
        ApplyFilter();
    }

    [RelayCommand]
    public void ToggleColVisible(string index)
    { if (int.TryParse(index, out int i)) ToggleColumnVisibility(i, persist: true); }

    internal void ToggleColumnVisibility(int i, bool persist)
    {
        if (i < 0 || i >= ColumnSettingsMigrator.Count) return;
        _colVisible[i] = !_colVisible[i];
        StageSettings(CaptureColumnChange());
        RebuildColumns();
        NotifyColVisible();
        if (persist) SaveColumnState();
    }

    [RelayCommand]
    public void ResetColumns()
    {
        _colWidths = [96, 132, 132, 220, 78, 180, 132, 144];
        _colOrder = [0, 1, 2, 7, 3, 4, 5, 6];
        _colVisible = [true, true, true, true, true, true, true, true];
        RebuildColumns();
        NotifyColVisible();
        SaveColumnState();
        ShowToast("已重置列布局", "列宽与顺序已恢复设计稿默认值");
    }

    [RelayCommand]
    public void ToggleColumnMode()
    {
        bool target = !(_colVisible[2] && _colVisible[5]);
        _colVisible[2] = _colVisible[5] = target;
        RebuildColumns();
        NotifyColVisible();
        SaveColumnState();
        ShowToast(target ? "已切换为完整列" : "已切换为精简列",
            target ? "已展开服务分类与本地地址列" : "已折叠「服务分类」与「本地地址」，为进程名让出更多宽度");
    }
}
