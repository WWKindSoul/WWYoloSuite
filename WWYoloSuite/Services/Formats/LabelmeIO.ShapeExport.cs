using System.Collections.Generic;
using System.Linq;

namespace WWYoloSuite;

/// <summary>
/// M6.6 导出形状兼容：按目标格式能力对 <see cref="AnnotationShape"/> 分类，
/// 统一提供「是否保留顶点 / 分割通道顶点 / 轴对齐外接框四角 / 转换告警计数与文案」，
/// 供 YOLO、COCO、VOC 导出复用，避免各适配器重复判断导致行为不一致。
/// <para>统一规则（沿用历史默认决策）：</para>
/// <list type="bullet">
/// <item>rectangle：原生矩形，直接使用外接框，不告警。</item>
/// <item>polygon / quadrilateral：多边形类几何；YOLO-seg / COCO segmentation 保留真实顶点；
/// 仅矩形通道（YOLO 检测 / VOC / COCO bbox）转外接框并告警。</item>
/// <item>rotation：旋转矩形（含角度），所有格式统一转轴对齐外接框并告警（不保留角度与四点）。</item>
/// <item>circle：圆，所有格式统一转轴对齐外接正方形并告警（不保留圆形轮廓）。</item>
/// </list>
/// </summary>
internal static partial class LabelmeIO
{
    internal enum ShapeExportKind
    {
        Rectangle,
        Polygon,
        Quadrilateral,
        Rotation,
        Circle
    }

    /// <summary>按 ShapeType 与顶点有效性分类；未知/无效几何按外接矩形兼容（保持旧数据行为）。</summary>
    public static ShapeExportKind GetShapeExportKind(AnnotationShape? shape)
    {
        if (shape is null) return ShapeExportKind.Rectangle;
        if (shape.IsCircle) return ShapeExportKind.Circle;
        if (shape.IsRotation) return ShapeExportKind.Rotation;
        if (shape.IsQuadrilateral) return ShapeExportKind.Quadrilateral;
        if (shape.HasValidPolygon) return ShapeExportKind.Polygon;
        return ShapeExportKind.Rectangle;
    }

    /// <summary>多边形类几何（polygon / quadrilateral）：在支持顶点的通道（YOLO-seg、COCO segmentation）保留真实顶点。</summary>
    public static bool IsVertexPreservingGeometry(AnnotationShape shape)
        => GetShapeExportKind(shape) is ShapeExportKind.Polygon or ShapeExportKind.Quadrilateral;

    /// <summary>轴对齐外接框的 4 个角点（左上、右上、右下、左下），像素坐标。</summary>
    public static List<List<double>> GetAxisAlignedCorners(AnnotationShape shape)
        => new()
        {
            new() { shape.X, shape.Y },
            new() { shape.Right, shape.Y },
            new() { shape.Right, shape.Bottom },
            new() { shape.X, shape.Bottom }
        };

    /// <summary>
    /// 分割/多边形通道（YOLO-seg、COCO segmentation）写出的顶点：
    /// polygon / quadrilateral 用真实顶点；rotation / circle / rectangle 用轴对齐外接框四角，
    /// 保证 seg 行顶点数与 COCO 部件结构一致。
    /// </summary>
    public static List<List<double>> GetSegmentationPoints(AnnotationShape shape)
    {
        var kind = GetShapeExportKind(shape);
        if (kind is ShapeExportKind.Polygon or ShapeExportKind.Quadrilateral
            && shape.PolygonPoints is { Count: >= 3 })
        {
            return shape.PolygonPoints
                .Select(p => new List<double> { p[0], p[1] })
                .ToList();
        }
        return GetAxisAlignedCorners(shape);
    }

    /// <summary>形状类型的中文告警名。</summary>
    public static string ShapeKindDisplayName(ShapeExportKind kind) => kind switch
    {
        ShapeExportKind.Polygon => "多边形",
        ShapeExportKind.Quadrilateral => "四边形",
        ShapeExportKind.Rotation => "旋转框",
        ShapeExportKind.Circle => "圆形",
        _ => "矩形"
    };

    /// <summary>统计一组形状在「仅矩形通道」下被转成外接框的各类型数量（不含 rectangle）。</summary>
    public static Dictionary<ShapeExportKind, int> CountConvertedShapes(IEnumerable<AnnotationShape> shapes)
    {
        var counts = new Dictionary<ShapeExportKind, int>();
        foreach (var shape in shapes)
        {
            var kind = GetShapeExportKind(shape);
            if (kind == ShapeExportKind.Rectangle) continue;
            counts[kind] = counts.TryGetValue(kind, out int n) ? n + 1 : 1;
        }
        return counts;
    }

    /// <summary>把计数按固定顺序拼成中文汇总，如「3 个多边形、2 个旋转框」；无转换返回 null。</summary>
    public static string? FormatConvertedCounts(Dictionary<ShapeExportKind, int> counts)
    {
        if (counts is null || counts.Count == 0) return null;
        var order = new[]
        {
            ShapeExportKind.Polygon,
            ShapeExportKind.Quadrilateral,
            ShapeExportKind.Rotation,
            ShapeExportKind.Circle
        };
        var parts = order
            .Where(k => counts.ContainsKey(k))
            .Select(k => $"{counts[k]} 个{ShapeKindDisplayName(k)}")
            .ToList();
        return parts.Count == 0 ? null : string.Join("、", parts);
    }
}
