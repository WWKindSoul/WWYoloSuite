using System.Collections.Generic;

namespace WWYoloSuite;

/// <summary>
/// 标注画布几何判定纯函数（无 WPF 依赖，便于单元自检）。
/// 坐标均为图片原始像素坐标系。
/// </summary>
internal static class GeometryHelper
{
    /// <summary>
    /// 射线法判断点是否在多边形内部（含边界附近的常规命中）。
    /// polygon 每个元素为 [x, y]；顶点数少于 3 时返回 false。
    /// </summary>
    public static bool PointInPolygon(double x, double y, IList<List<double>>? polygon)
    {
        if (polygon is null || polygon.Count < 3) return false;

        bool inside = false;
        int n = polygon.Count;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            double xi = polygon[i][0], yi = polygon[i][1];
            double xj = polygon[j][0], yj = polygon[j][1];

            // 边跨越水平射线时求交；yi == yj 时条件短路，不会除零
            if ((yi > y) != (yj > y) &&
                x < (xj - xi) * (y - yi) / (yj - yi) + xi)
            {
                inside = !inside;
            }
        }

        return inside;
    }

    /// <summary>返回多边形顶点整体平移 (dx, dy) 后的新列表（不修改原列表）。</summary>
    public static List<List<double>> TranslatePoints(IList<List<double>> original, double dx, double dy)
    {
        var result = new List<List<double>>(original.Count);
        foreach (var p in original)
            result.Add(new List<double> { p[0] + dx, p[1] + dy });
        return result;
    }

    /// <summary>鞋带公式计算多边形面积（像素平方）；顶点少于 3 时返回 0。</summary>
    public static double PolygonArea(IList<List<double>> polygon)
    {
        if (polygon is null || polygon.Count < 3) return 0;
        double sum = 0;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
            sum += polygon[j][0] * polygon[i][1] - polygon[i][0] * polygon[j][1];
        return Math.Abs(sum) / 2.0;
    }
}
