using System;
using System.Collections.Generic;
using System.Linq;

namespace WWYoloSuite;

/// <summary>
/// M6.5 魔棒（连续颜色区域选择）纯 C# 实现：加权颜色距离 + 4 邻域洪水填充 + Moore 外轮廓追踪 + Douglas-Peucker 简化。
/// 零第三方依赖；产物为图像像素坐标多边形点，可直接交给多边形标注链路。
/// 参考 X-AnyLabeling magic_wand（LAB 距离 + floodFill + findContours），此处用加权 RGB 亮度/色度距离做等价近似。
/// </summary>
public static class MagicWandSelector
{
    /// <summary>对种子颜色计算每个像素的加权距离：亮度分量权重 <paramref name="luminanceWeight"/>，色度分量全权重。</summary>
    public static double[] ComputeDistance(
        byte[] pixels, int width, int height, int bpp, bool bgra,
        int seedX, int seedY, double luminanceWeight)
    {
        var dist = new double[width * height];
        if (seedX < 0 || seedX >= width || seedY < 0 || seedY >= height)
            return dist;

        int seedIdx = (seedY * width + seedX) * bpp;
        byte sr = GetR(pixels, seedIdx, bpp, bgra);
        byte sg = GetG(pixels, seedIdx);
        byte sb = GetB(pixels, seedIdx, bpp, bgra);
        double w = Math.Clamp(luminanceWeight, 0.0, 1.0);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * bpp;
                double dr = GetR(pixels, i, bpp, bgra) - sr;
                double dg = GetG(pixels, i) - sg;
                double db = GetB(pixels, i, bpp, bgra) - sb;

                // RGB 向量在亮度方向（Rec.601）的投影，以及垂直于亮度方向的色度残差
                double dl = 0.299 * dr + 0.587 * dg + 0.114 * db;
                double d2 = dr * dr + dg * dg + db * db;
                double dc2 = Math.Max(0.0, d2 - dl * dl);

                dist[y * width + x] = Math.Sqrt((w * dl) * (w * dl) + dc2);
            }
        }
        return dist;
    }

    /// <summary>4 邻域洪水填充：纳入 distance &lt;= threshold 的种子连通像素（等价参考 FLOODFILL_FIXED_RANGE）。</summary>
    public static byte[] FloodFill(double[] distance, int width, int height, int seedX, int seedY, int threshold)
    {
        var mask = new byte[width * height];
        if (seedX < 0 || seedX >= width || seedY < 0 || seedY >= height)
            return mask;

        int t = Math.Clamp(threshold, 0, 255);
        int seed = seedY * width + seedX;
        if (distance[seed] > t)
            return mask;

        var stack = new Stack<int>();
        stack.Push(seed);
        mask[seed] = 1;

        while (stack.Count > 0)
        {
            int idx = stack.Pop();
            int x = idx % width;
            int y = idx / width;

            if (x > 0)
            {
                int n = idx - 1;
                if (mask[n] == 0 && distance[n] <= t) { mask[n] = 1; stack.Push(n); }
            }
            if (x < width - 1)
            {
                int n = idx + 1;
                if (mask[n] == 0 && distance[n] <= t) { mask[n] = 1; stack.Push(n); }
            }
            if (y > 0)
            {
                int n = idx - width;
                if (mask[n] == 0 && distance[n] <= t) { mask[n] = 1; stack.Push(n); }
            }
            if (y < height - 1)
            {
                int n = idx + width;
                if (mask[n] == 0 && distance[n] <= t) { mask[n] = 1; stack.Push(n); }
            }
        }
        return mask;
    }

    /// <summary>Moore 邻域追踪提取 mask 外轮廓（有序像素坐标）；无前景返回空列表。</summary>
    public static List<(int X, int Y)> ExtractExternalContour(byte[] mask, int width, int height)
    {
        int sx = -1, sy = -1;
        for (int y = 0; y < height && sx < 0; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (mask[y * width + x] == 1) { sx = x; sy = y; break; }
            }
        }
        if (sx < 0)
            return new List<(int, int)>();

        var contour = new List<(int X, int Y)> { (sx, sy) };
        int cx = sx, cy = sy;
        int incomingDir = 0; // 虚拟从左侧进入起点（prev→cur 向右）

        // 8 邻域顺时针：右、右下、下、左下、左、左上、上、右上（y 向下坐标系）
        int[] dx = { 1, 1, 0, -1, -1, -1, 0, 1 };
        int[] dy = { 0, 1, 1, 1, 0, -1, -1, -1 };

        int maxSteps = width * height * 4 + 16;
        int steps = 0;
        while (steps++ < maxSteps)
        {
            int startDir = (incomingDir + 5) % 8; // 跳过指向上一点的方向，顺时针扫描
            int chosen = -1, nx = 0, ny = 0;
            for (int k = 0; k < 8; k++)
            {
                int d = (startDir + k) % 8;
                int tx = cx + dx[d];
                int ty = cy + dy[d];
                if (tx < 0 || tx >= width || ty < 0 || ty >= height)
                    continue;
                if (mask[ty * width + tx] == 1)
                {
                    chosen = d;
                    nx = tx;
                    ny = ty;
                    break;
                }
            }

            if (chosen < 0)
                break; // 孤立点
            if (nx == sx && ny == sy)
                break; // 回到起点，轮廓闭合

            cx = nx;
            cy = ny;
            incomingDir = chosen;
            contour.Add((cx, cy));
        }
        return contour;
    }

    /// <summary>Douglas-Peucker 简化开放折线（闭合轮廓首尾由 Polygon 自动闭合）。</summary>
    public static List<(double X, double Y)> SimplifyDouglasPeucker(IReadOnlyList<(int X, int Y)> points, double epsilon)
    {
        if (points.Count < 3 || epsilon <= 0)
            return points.Select(p => ((double)p.X, (double)p.Y)).ToList();

        var keep = new bool[points.Count];
        keep[0] = true;
        keep[points.Count - 1] = true;

        var stack = new Stack<(int A, int B)>();
        stack.Push((0, points.Count - 1));

        while (stack.Count > 0)
        {
            var (a, b) = stack.Pop();
            double maxDist = 0;
            int idx = -1;
            for (int i = a + 1; i < b; i++)
            {
                double d = PerpDistance(points[i], points[a], points[b]);
                if (d > maxDist) { maxDist = d; idx = i; }
            }
            if (idx >= 0 && maxDist > epsilon)
            {
                keep[idx] = true;
                stack.Push((a, idx));
                stack.Push((idx, b));
            }
        }

        var result = new List<(double X, double Y)>();
        for (int i = 0; i < points.Count; i++)
            if (keep[i])
                result.Add((points[i].X, points[i].Y));
        return result;
    }

    private static double PerpDistance((int X, int Y) p, (int X, int Y) a, (int X, int Y) b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-9)
            return Math.Sqrt((p.X - a.X) * (p.X - a.X) + (p.Y - a.Y) * (p.Y - a.Y));
        return Math.Abs(dy * p.X - dx * p.Y + b.X * a.Y - b.Y * a.X) / len;
    }

    /// <summary>一站式：像素 → 种子连通区域 → 简化多边形（图像像素坐标）；无有效区域返回 null。</summary>
    public static List<List<double>>? Select(
        byte[] pixels, int width, int height, int bpp, bool bgra,
        int seedX, int seedY, int threshold, double luminanceWeight, double simplifyEpsilon)
    {
        if (pixels == null || width <= 0 || height <= 0 || bpp < 3)
            return null;
        if (seedX < 0 || seedX >= width || seedY < 0 || seedY >= height)
            return null;

        double[] dist = ComputeDistance(pixels, width, height, bpp, bgra, seedX, seedY, luminanceWeight);
        byte[] mask = FloodFill(dist, width, height, seedX, seedY, threshold);
        List<(int X, int Y)> contour = ExtractExternalContour(mask, width, height);
        if (contour.Count < 3)
            return null;

        List<(double X, double Y)> simplified = SimplifyDouglasPeucker(contour, simplifyEpsilon);
        if (simplified.Count < 3)
            simplified = contour.Select(p => ((double)p.X, (double)p.Y)).ToList();

        return simplified
            .Select(p => new List<double> { Math.Round(p.X, 3), Math.Round(p.Y, 3) })
            .ToList();
    }

    private static byte GetR(byte[] p, int i, int bpp, bool bgra)
        => bpp == 4 && bgra ? p[i + 2] : p[i];

    private static byte GetG(byte[] p, int i) => p[i + 1];

    private static byte GetB(byte[] p, int i, int bpp, bool bgra)
        => bpp == 4 && bgra ? p[i] : p[i + 2];
}
