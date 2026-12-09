using System.Globalization;
using System.Text.Json.Serialization;

namespace WWYoloSuite;

/// <summary>
/// 一个标注框（矩形）。坐标均为「图片原始像素」坐标系，与图片左上角为原点。
/// </summary>
internal sealed class AnnotationShape
{
    /// <summary>标签名（类别名）。</summary>
    public string Label { get; set; } = "";

    /// <summary>
    /// 模型置信度（Labelme 的 score 字段）。
    /// 读取已有标注时保留原值，写回时原样输出，避免破坏数据集里原有的分数。
    /// </summary>
    public double? Score { get; set; }

    /// <summary>画布上显示的置信度文本（两位小数、固定区域性格式）；无分数时为 null。</summary>
    [JsonIgnore]
    public string? ScoreText => Score.HasValue
        ? Score.Value.ToString("0.00", CultureInfo.InvariantCulture)
        : null;

    /// <summary>画布标签文本：开启置信度且有分数时，在类别名后追加两位小数分数（对齐 X-AnyLabeling 标签条）。</summary>
    public string FormatLabelText(bool showScores)
    {
        if (showScores && ScoreText != null)
            return $"{Label} {ScoreText}";
        return Label;
    }

    /// <summary>左上角 X（图片像素）。</summary>
    public double X { get; set; }

    /// <summary>左上角 Y（图片像素）。</summary>
    public double Y { get; set; }

    /// <summary>宽度（图片像素）。</summary>
    public double Width { get; set; }

    /// <summary>高度（图片像素）。</summary>
    public double Height { get; set; }

    /// <summary>
    /// 标注形状类型，与 LabelMe 的 shape_type 对齐："rectangle"（默认矩形）或 "polygon"（多边形）。
    /// </summary>
    public string ShapeType { get; set; } = "rectangle";

    /// <summary>
    /// 多边形顶点（图片原始像素，每个元素为 [x, y]）；仅 <see cref="ShapeType"/> 为 polygon 时有效，矩形为 null。
    /// 多边形的 X/Y/Width/Height 保存其外接框，供矩形消费者（命中、YOLO/COCO/VOC 导出、体检越界）复用。
    /// </summary>
    public List<List<double>>? PolygonPoints { get; set; }

    /// <summary>是否为有效多边形（shape_type=polygon 且至少 3 个顶点）。</summary>
    [JsonIgnore]
    public bool HasValidPolygon =>
        string.Equals(ShapeType, "polygon", StringComparison.OrdinalIgnoreCase)
        && PolygonPoints is { Count: >= 3 };

    /// <summary>
    /// 是否在画布上显示（仅用于界面上的显示/隐藏开关，不写入标注文件）。
    /// </summary>
    [JsonIgnore]
    public bool Visible { get; set; } = true;

    [JsonIgnore]
    public double Right => X + Width;

    [JsonIgnore]
    public double Bottom => Y + Height;

    /// <summary>
    /// 输出 LabelMe points：有效多边形返回原始顶点；矩形返回四角点（左上、右上、右下、左下）。
    /// </summary>
    public List<List<double>> ToLabelmePoints()
    {
        if (HasValidPolygon)
        {
            return PolygonPoints!
                .Select(p => new List<double> { Round(p[0]), Round(p[1]) })
                .ToList();
        }

        return new List<List<double>>
        {
            new List<double> { Round(X), Round(Y) },
            new List<double> { Round(Right), Round(Y) },
            new List<double> { Round(Right), Round(Bottom) },
            new List<double> { Round(X), Round(Bottom) }
        };
    }

    /// <summary>
    /// 由 LabelMe points 还原标注：显式 shape_type=polygon 且 ≥3 点时还原为多边形；
    /// 其余情况（rectangle、旧文件缺失 shape_type、2 点矩形）一律按外接矩形还原，保证旧数据兼容。
    /// </summary>
    public static AnnotationShape FromLabelmePoints(string label, IReadOnlyList<List<double>> points,
                                                    double? score = null, string? shapeType = null)
    {
        if (points.Count < 2) return new AnnotationShape { Label = label };

        if (string.Equals(shapeType, "polygon", StringComparison.OrdinalIgnoreCase) && points.Count >= 3)
        {
            var polygon = points
                .Select(p => new List<double> { p[0], p[1] })
                .ToList();
            var polyShape = new AnnotationShape
            {
                Label = label,
                Score = score,
                ShapeType = "polygon",
                PolygonPoints = polygon
            };
            polyShape.EnsureBoundsFromPolygon();
            return polyShape;
        }

        double minX = points.Min(p => p[0]);
        double minY = points.Min(p => p[1]);
        double maxX = points.Max(p => p[0]);
        double maxY = points.Max(p => p[1]);

        return new AnnotationShape
        {
            Label = label,
            Score = score,
            ShapeType = "rectangle",
            X = minX,
            Y = minY,
            Width = maxX - minX,
            Height = maxY - minY
        };
    }

    /// <summary>由多边形顶点计算外接框并回填 X/Y/Width/Height，供矩形消费者与命中/导出复用。</summary>
    public void EnsureBoundsFromPolygon()
    {
        if (PolygonPoints is null || PolygonPoints.Count == 0) return;
        X = PolygonPoints.Min(p => p[0]);
        Y = PolygonPoints.Min(p => p[1]);
        Width = PolygonPoints.Max(p => p[0]) - X;
        Height = PolygonPoints.Max(p => p[1]) - Y;
    }

    private static double Round(double v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
}

/// <summary>一张图片的全部标注。</summary>
internal sealed class AnnotationDocument
{
    /// <summary>所属图片的完整路径。</summary>
    public string ImagePath { get; set; } = "";

    /// <summary>图片宽（原始像素）。</summary>
    public int ImageWidth { get; set; }

    /// <summary>图片高（原始像素）。</summary>
    public int ImageHeight { get; set; }

    /// <summary>全部标注框。</summary>
    public List<AnnotationShape> Shapes { get; set; } = new();
}
