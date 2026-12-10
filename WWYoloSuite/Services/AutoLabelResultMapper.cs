namespace WWYoloSuite;

/// <summary>
/// 把自动标注 Python 事件返回的 <see cref="AutoLabelShape"/> 映射为画布 <see cref="AnnotationShape"/>。
/// rect→轴对齐矩形；polygon→多边形（Segment mask 轮廓）；rotation→旋转框（OBB 四角点）。
/// 几何不足时按外接框降级为矩形；连外接框与顶点都无法构成时返回 null（调用方跳过）。
/// </summary>
internal static class AutoLabelResultMapper
{
    /// <summary>批量映射，自动跳过空标签与无法构成的形状。</summary>
    public static List<AnnotationShape> ToAnnotationShapes(IEnumerable<AutoLabelShape> shapes)
    {
        var result = new List<AnnotationShape>();
        foreach (var shape in shapes)
        {
            if (shape is null || string.IsNullOrWhiteSpace(shape.Label))
                continue;
            var mapped = MapOne(shape);
            if (mapped is not null)
                result.Add(mapped);
        }
        return result;
    }

    /// <summary>映射单个推理结果；无法构成有效标注时返回 null。</summary>
    public static AnnotationShape? MapOne(AutoLabelShape shape)
    {
        string kind = (shape.Kind ?? "rect").Trim().ToLowerInvariant();
        var points = NormalizePoints(shape.Points);

        // Segment：mask 轮廓 → 多边形
        if (kind == "polygon" && points is { Count: >= 3 })
        {
            return AnnotationShape.FromLabelmePoints(
                shape.Label, points, shape.Score, "polygon");
        }

        // OBB：四角点 → 旋转框（角度由对角线推导）
        if (kind == "rotation" && points is { Count: >= 4 })
        {
            return AnnotationShape.FromLabelmePoints(
                shape.Label, points.Take(4).ToList(), shape.Score, "rotation");
        }

        // rect，或 polygon/rotation 顶点不足：优先用 Python 给出的外接框降级为矩形
        if (shape.Width > 0 && shape.Height > 0)
        {
            return new AnnotationShape
            {
                Label = shape.Label,
                Score = shape.Score,
                ShapeType = "rectangle",
                X = shape.X,
                Y = shape.Y,
                Width = shape.Width,
                Height = shape.Height,
            };
        }

        // 兜底：仅有顶点时按点集外接框构造矩形
        if (points is { Count: >= 2 })
        {
            var fallback = AnnotationShape.FromLabelmePoints(
                shape.Label, points, shape.Score, "rectangle");
            if (fallback.Width > 0 && fallback.Height > 0)
                return fallback;
        }

        return null;
    }

    /// <summary>过滤掉坐标不足 2 个分量的非法顶点，并复制为独立列表。</summary>
    private static List<List<double>>? NormalizePoints(List<List<double>>? points)
    {
        if (points is null || points.Count == 0)
            return null;

        var result = new List<List<double>>(points.Count);
        foreach (var p in points)
        {
            if (p is { Count: >= 2 })
                result.Add(new List<double> { p[0], p[1] });
        }
        return result.Count > 0 ? result : null;
    }
}
