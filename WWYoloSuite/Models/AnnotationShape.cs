using System.Globalization;
using System.Text.Json.Serialization;

namespace WWYoloSuite;

/// <summary>
/// 一个标注形状。坐标均为「图片原始像素」坐标系，与图片左上角为原点。
/// 矩形用 X/Y/Width/Height；polygon/rotation/quadrilateral 用 PolygonPoints 顶点 + 外接框；
/// circle 用 PolygonPoints=[圆心, 圆周点] + 外接正方形。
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
        string text = showScores && ScoreText != null ? $"{Label} {ScoreText}" : Label;
        // 旋转框始终在标签条末尾显示角度（对齐 X-AnyLabeling 框上方角度）
        if (IsRotation && AngleDegrees.HasValue)
            text += $"  {AngleDegrees.Value:F0}°";
        return text;
    }

    /// <summary>
    /// 绕中心 (cx,cy) 把轴对齐矩形（半宽 hw、半高 hh）旋转 angleDeg 度，返回 4 个角点（像素坐标，y 向下、顺时针为正）。
    /// 角点顺序：左上、右上、右下、左下（与 LabelMe rotation 四点顺序一致）。
    /// </summary>
    public static List<List<double>> RotatedRectangleCorners(double cx, double cy, double hw, double hh, double angleDeg)
    {
        double rad = angleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        var local = new (double Lx, double Ly)[]
        {
            (-hw, -hh), (hw, -hh), (hw, hh), (-hw, hh)
        };

        var pts = new List<List<double>>(4);
        foreach (var (lx, ly) in local)
        {
            double x = cx + lx * cos - ly * sin;
            double y = cy + lx * sin + ly * cos;
            pts.Add(new List<double> { Math.Round(x, 3), Math.Round(y, 3) });
        }
        return pts;
    }

    /// <summary>
    /// 旋转框手柄位置：手柄位于「上边中点」沿当前角度法线向外 offsetPx 处。
    /// 返回 (手柄x, 手柄y, 上边中点x, 上边中点y)，均为像素坐标。
    /// </summary>
    public static (double Hx, double Hy, double Ax, double Ay) RotationHandlePosition(
        double cx, double cy, double halfHeight, double angleDeg, double offsetPx)
    {
        double rad = angleDeg * Math.PI / 180.0;
        double sin = Math.Sin(rad), cos = Math.Cos(rad);
        // 局部上边中点 (0,-hh) 经旋转后方向为 (sinθ, -cosθ)
        double ax = cx + halfHeight * sin;
        double ay = cy - halfHeight * cos;
        double hx = cx + (halfHeight + offsetPx) * sin;
        double hy = cy - (halfHeight + offsetPx) * cos;
        return (hx, hy, ax, ay);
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
    /// 标注形状类型，与 LabelMe 的 shape_type 对齐：
    /// "rectangle"（默认）/ "polygon" / "rotation" / "quadrilateral" / "circle"。
    /// </summary>
    public string ShapeType { get; set; } = "rectangle";

    /// <summary>
    /// 通用几何顶点（图片原始像素，每个元素为 [x, y]）：
    /// polygon=全部顶点；rotation/quadrilateral=4 个角点；circle=[圆心, 圆周点]；矩形为 null。
    /// X/Y/Width/Height 始终保存外接框，供命中、导出、体检等矩形消费者复用。
    /// </summary>
    public List<List<double>>? PolygonPoints { get; set; }

    /// <summary>旋转框角度（度，0~360）；仅 rotation 有效，其余类型为 null；缺省时由 4 角点对角线推导。</summary>
    public double? AngleDegrees { get; set; }

    /// <summary>是否为有效多边形（shape_type=polygon 且至少 3 个顶点）。</summary>
    [JsonIgnore]
    public bool HasValidPolygon =>
        string.Equals(ShapeType, "polygon", StringComparison.OrdinalIgnoreCase)
        && PolygonPoints is { Count: >= 3 };

    /// <summary>是否为多边形类几何（polygon 或 quadrilateral）；UI 渲染、命中、平移与顶点编辑共用。</summary>
    [JsonIgnore]
    public bool HasPolygonGeometry =>
        (string.Equals(ShapeType, "polygon", StringComparison.OrdinalIgnoreCase) && PolygonPoints is { Count: >= 3 })
        || (string.Equals(ShapeType, "quadrilateral", StringComparison.OrdinalIgnoreCase) && PolygonPoints is { Count: >= 4 });

    /// <summary>是否为旋转框（shape_type=rotation，4 角点 + direction）。</summary>
    [JsonIgnore]
    public bool IsRotation => string.Equals(ShapeType, "rotation", StringComparison.OrdinalIgnoreCase);

    /// <summary>是否为任意四边形（shape_type=quadrilateral，4 点自动闭合）。</summary>
    [JsonIgnore]
    public bool IsQuadrilateral => string.Equals(ShapeType, "quadrilateral", StringComparison.OrdinalIgnoreCase);

    /// <summary>是否为圆形（shape_type=circle，圆心 + 圆周点）。</summary>
    [JsonIgnore]
    public bool IsCircle => string.Equals(ShapeType, "circle", StringComparison.OrdinalIgnoreCase);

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
    /// 输出 LabelMe points：按形状类型返回对应顶点；矩形返回四角点（左上、右上、右下、左下）。
    /// </summary>
    public List<List<double>> ToLabelmePoints()
    {
        if (HasValidPolygon)
        {
            return PolygonPoints!
                .Select(p => new List<double> { Round(p[0]), Round(p[1]) })
                .ToList();
        }

        if (IsCircle && PolygonPoints is { Count: >= 2 })
        {
            return new List<List<double>>
            {
                new() { Round(PolygonPoints[0][0]), Round(PolygonPoints[0][1]) },
                new() { Round(PolygonPoints[1][0]), Round(PolygonPoints[1][1]) }
            };
        }

        if ((IsRotation || IsQuadrilateral) && PolygonPoints is { Count: >= 4 })
        {
            return PolygonPoints
                .Take(4)
                .Select(p => new List<double> { Round(p[0]), Round(p[1]) })
                .ToList();
        }

        return new List<List<double>>
        {
            new() { Round(X), Round(Y) },
            new() { Round(Right), Round(Y) },
            new() { Round(Right), Round(Bottom) },
            new() { Round(X), Round(Bottom) }
        };
    }

    /// <summary>
    /// 由 LabelMe points 还原标注：显式 shape_type 识别 polygon/circle/rotation/quadrilateral；
    /// 其余情况（rectangle、旧文件缺失 shape_type、2 点、未知类型）一律按外接矩形还原，保证旧数据兼容。
    /// directionRadians 为 rotation 的 LabelMe direction（弧度），缺省时由角点对角线推导。
    /// </summary>
    public static AnnotationShape FromLabelmePoints(string label, IReadOnlyList<List<double>> points,
                                                    double? score = null, string? shapeType = null,
                                                    double? directionRadians = null)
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
            polyShape.EnsureBoundsFromPoints();
            return polyShape;
        }

        if (string.Equals(shapeType, "circle", StringComparison.OrdinalIgnoreCase) && points.Count >= 2)
        {
            double cx = points[0][0], cy = points[0][1];
            double ex = points[1][0], ey = points[1][1];
            double radius = Math.Sqrt((ex - cx) * (ex - cx) + (ey - cy) * (ey - cy));
            var circle = new AnnotationShape
            {
                Label = label,
                Score = score,
                ShapeType = "circle",
                PolygonPoints = new List<List<double>>
                {
                    new() { cx, cy },
                    new() { ex, ey }
                }
            };
            circle.EnsureBoundsFromCircle(cx, cy, radius);
            return circle;
        }

        if (string.Equals(shapeType, "rotation", StringComparison.OrdinalIgnoreCase) && points.Count >= 4)
        {
            var corners = points.Take(4)
                .Select(p => new List<double> { p[0], p[1] })
                .ToList();
            double angleDeg = directionRadians.HasValue
                ? directionRadians.Value * 180.0 / Math.PI
                : CalculateRotationAngleDegrees(corners);
            var rotation = new AnnotationShape
            {
                Label = label,
                Score = score,
                ShapeType = "rotation",
                PolygonPoints = corners,
                AngleDegrees = NormalizeAngleDegrees(angleDeg)
            };
            rotation.EnsureBoundsFromPoints();
            return rotation;
        }

        if (string.Equals(shapeType, "quadrilateral", StringComparison.OrdinalIgnoreCase) && points.Count >= 4)
        {
            var quad = points.Take(4)
                .Select(p => new List<double> { p[0], p[1] })
                .ToList();
            var quadShape = new AnnotationShape
            {
                Label = label,
                Score = score,
                ShapeType = "quadrilateral",
                PolygonPoints = quad
            };
            quadShape.EnsureBoundsFromPoints();
            return quadShape;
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

    /// <summary>由通用顶点集计算轴对齐外接框并回填 X/Y/Width/Height（polygon/rotation/quadrilateral 共用）。</summary>
    public void EnsureBoundsFromPoints()
    {
        if (PolygonPoints is null || PolygonPoints.Count == 0) return;
        X = PolygonPoints.Min(p => p[0]);
        Y = PolygonPoints.Min(p => p[1]);
        Width = PolygonPoints.Max(p => p[0]) - X;
        Height = PolygonPoints.Max(p => p[1]) - Y;
    }

    /// <summary>多边形顶点外接框（M4.1 旧入口，等价于 EnsureBoundsFromPoints）。</summary>
    public void EnsureBoundsFromPolygon() => EnsureBoundsFromPoints();

    /// <summary>圆形外接框：圆心 ± 半径（圆的轴对齐外接正方形）。</summary>
    public void EnsureBoundsFromCircle(double cx, double cy, double radius)
    {
        X = cx - radius;
        Y = cy - radius;
        Width = radius * 2;
        Height = radius * 2;
    }

    /// <summary>由旋转框 4 角点的对角线（p0→p2）推导角度（度，0~360），与 X-AnyLabeling calculate_rotation_theta 一致。</summary>
    public static double CalculateRotationAngleDegrees(IReadOnlyList<List<double>> points)
    {
        if (points is null || points.Count < 4) return 0;
        double dx = points[2][0] - points[0][0];
        double dy = points[2][1] - points[0][1];
        return NormalizeAngleDegrees(Math.Atan2(dy, dx) * 180.0 / Math.PI);
    }

    /// <summary>把角度归一化到 [0,360)。</summary>
    public static double NormalizeAngleDegrees(double degrees)
    {
        degrees %= 360.0;
        if (degrees < 0) degrees += 360.0;
        return degrees;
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
