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

/// <summary>PortsViewModel 分部类：行选择与详情面板。</summary>
public partial class PortsViewModel
{
    // ── 行交互 ──────────────────────────────────────────────────────────
    /// <summary>点击勾选框：切换批量选择。</summary>
    public void ToggleCheck(PortConnectionItem item)
    {
        item.IsChecked = !item.IsChecked;
    }

    /// <summary>点击详情面板端口胶囊：以「:端口」语法筛选列表；再次点击同一胶囊清除筛选。</summary>
    [RelayCommand]
    private void FilterByPortChip(PortChipItem? chip)
    {
        if (chip == null || !int.TryParse(chip.Port, out _)) return;
        var target = $":{chip.Port}";
        SearchText = string.Equals(SearchText.Trim(), target, StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : target;
    }

    /// <summary>点击行：把该行设为详情面板焦点。</summary>
    public void FocusRow(PortConnectionItem item)
    {
        if (ReferenceEquals(_focusedItem, item)) return;
        if (_focusedItem != null && !ReferenceEquals(_focusedItem, item))
        {
            _focusedItem.IsFocused = false;
        }
        _focusedItem = item;
        item.IsFocused = true;
        RecomputeInspector();
    }

    /// <summary>当前焦点行（键盘导航与 Space 勾选用）。</summary>
    public PortConnectionItem? FocusedItem => _focusedItem;

    /// <summary>是否存在勾选的行（Esc 逐层关闭的最后一层）。</summary>
    public bool HasCheckedRows => IsAllChecked || IsPartialChecked;

    /// <summary>
    /// 键盘 ↑/↓：焦点在筛选结果中步进，返回新焦点在列表中的索引（-1 表示无可用行），
    /// 视图据此把该行滚入视口。
    /// </summary>
    public int MoveFocusIndex(int delta)
    {
        if (FilteredItems.Count == 0) return -1;
        int index = _focusedItem != null ? FilteredItems.IndexOf(_focusedItem) : -1;
        int next = index < 0
            ? (delta > 0 ? 0 : FilteredItems.Count - 1)
            : Math.Clamp(index + delta, 0, FilteredItems.Count - 1);
        var item = FilteredItems[next];
        if (!ReferenceEquals(item, _focusedItem)) FocusRow(item);
        return next;
    }

    /// <summary>清除焦点行并收起详情面板（Esc 逐层关闭的一环）。</summary>
    public void ClearFocus()
    {
        if (_focusedItem == null) return;
        _focusedItem.IsFocused = false;
        _focusedItem = null;
        RecomputeInspector();
    }

    [RelayCommand]
    public void ToggleCheckAll()
    {
        bool allChecked = FilteredItems.Count > 0 && FilteredItems.All(x => x.IsChecked);
        SetAllChecks(!allChecked);
    }

    [RelayCommand]
    public void ClearSelection()
    {
        SetAllChecks(false);
        StatusMessage = "已取消全部选择。";
    }

    private bool _updatingChecks;

    private void SetAllChecks(bool value)
    {
        _updatingChecks = true;
        try
        {
            foreach (var item in FilteredItems) item.IsChecked = value;
        }
        finally
        {
            _updatingChecks = false;
            RecomputeSelection();
        }
    }

    private void RecomputeSelection()
    {
        // 单遍统计（原先 ToList + All + Any 三次全表枚举）
        int count = 0;
        foreach (var x in FilteredItems)
        {
            if (x.IsChecked) count++;
        }

        SelectedCount = count;

        bool allChecked = FilteredItems.Count > 0 && count == FilteredItems.Count;
        IsAllChecked = allChecked;
        IsPartialChecked = count > 0 && !allChecked;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderCheckState))]
    private bool _isAllChecked;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderCheckState))]
    private bool _isPartialChecked;

    /// <summary>
    /// 表头全选复选框的三态值（框架 CheckBox 的 IsThreeState）：
    /// true = 全选 · false = 全不选 · null = 部分选中（横杠）。
    /// </summary>
    public bool? HeaderCheckState => IsAllChecked ? true : (IsPartialChecked ? null : false);

    // ── 详情面板装配 ────────────────────────────────────────────────────
    /// <summary>
    /// 详情面板装配，分两级：
    /// · full=false（实时归并且焦点行未换）：只刷新端口胶囊与徽章。
    /// · full=true（切换进程或手动刷新）：装配进程详情；同进程的其他端口复用已加载的数据。
    ///   子进程树可能变化，强制刷新会显式使这份按需快照失效。
    /// </summary>
    private void RecomputeInspector(bool full = true) => Inspector.Show(_focusedItem, _allItems, full);
}
