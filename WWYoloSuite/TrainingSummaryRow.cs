namespace WWYoloSuite;

/// <summary>训练页「数据集概要」表格的一行（演示用静态数据）。</summary>
internal sealed class TrainingSummaryRow
{
    public string Label { get; set; } = "";
    public int Polygon { get; set; }
    public int Rectangle { get; set; }
    public int Rotation { get; set; }
    public int Quadrilateral { get; set; }
    public int Point { get; set; }
    public int Line { get; set; }
    public int Circle { get; set; }
    public int Linestrip { get; set; }
    public int Cuboid { get; set; }
    public int Total { get; set; }

    /// <summary>是否为合计行（用于加粗显示）。</summary>
    public bool IsTotal { get; set; }
}
