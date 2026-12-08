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

    /// <summary>左上角 X（图片像素）。</summary>
    public double X { get; set; }

    /// <summary>左上角 Y（图片像素）。</summary>
    public double Y { get; set; }

    /// <summary>宽度（图片像素）。</summary>
    public double Width { get; set; }

    /// <summary>高度（图片像素）。</summary>
    public double Height { get; set; }

    /// <summary>
    /// 是否在画布上显示（仅用于界面上的显示/隐藏开关，不写入标注文件）。
    /// </summary>
    [JsonIgnore]
    public bool Visible { get; set; } = true;

    [JsonIgnore]
    public double Right => X + Width;

    [JsonIgnore]
    public double Bottom => Y + Height;

    /// <summary>Labelme 使用的四角点顺序：左上、右上、右下、左下。</summary>
    public List<List<double>> ToLabelmePoints() => new()
    {
        new List<double> { Round(X), Round(Y) },
        new List<double> { Round(Right), Round(Y) },
        new List<double> { Round(Right), Round(Bottom) },
        new List<double> { Round(X), Round(Bottom) }
    };

    /// <summary>由 Labelme 的四角点还原为矩形。</summary>
    public static AnnotationShape FromLabelmePoints(string label, IReadOnlyList<List<double>> points,
                                                    double? score = null)
    {
        if (points.Count < 2) return new AnnotationShape { Label = label };

        double minX = points.Min(p => p[0]);
        double minY = points.Min(p => p[1]);
        double maxX = points.Max(p => p[0]);
        double maxY = points.Max(p => p[1]);

        return new AnnotationShape
        {
            Label = label,
            Score = score,
            X = minX,
            Y = minY,
            Width = maxX - minX,
            Height = maxY - minY
        };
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
