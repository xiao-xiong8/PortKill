using System;

namespace PortKiller.Features.Ports;

/// <summary>
/// 表格列布局共享快照（纯数值、零 Avalonia 依赖），供虚拟化行原地同步列宽、列序与可见性，
/// 彻底替代每行 24 个跨视觉树 $parent 绑定以及拖动列宽时销毁重建行容器的做法。
/// </summary>
public sealed class TableColumnLayout
{
    public const int ColumnCount = 8;

    /// <summary>按显示位置 0..7 排列的像素列宽；尾部隐藏列为 0。</summary>
    public double[] DisplayWidths { get; } = new double[ColumnCount];

    /// <summary>按逻辑列 0..7 映射的 Grid.Column 索引（1..8，第 0 列固定为勾选列）。</summary>
    public int[] LogicalToGridColumn { get; } = new int[ColumnCount];

    /// <summary>按逻辑列 0..7 的可见状态。</summary>
    public bool[] Visible { get; } = new bool[ColumnCount];

    /// <summary>列拓扑（列序 / 可见性）版本号。</summary>
    public int LayoutVersion { get; internal set; }

    /// <summary>列宽测量版本号（含拓扑与宽度变化）。</summary>
    public int MeasureVersion { get; internal set; }
}
