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

    // ===== M6.5c-1 增强：LAB 感知距离 / 全局相似 / mask 运算 / 多轮廓 =====

    private static double LinearizeSrgb(double c)
        => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

    private static double LabF(double t)
        => t > 0.008856 ? Math.Cbrt(t) : 7.787 * t + 16.0 / 116.0;

    /// <summary>sRGB 字节转 LAB（D65，L∈0..100，a/b≈-128..127）。</summary>
    private static (double L, double A, double B) RgbToLab(byte r, byte g, byte b)
    {
        double R = LinearizeSrgb(r / 255.0);
        double G = LinearizeSrgb(g / 255.0);
        double B = LinearizeSrgb(b / 255.0);

        double x = (0.4124564 * R + 0.3575761 * G + 0.1804375 * B) / 0.95047;
        double y = (0.2126729 * R + 0.7151522 * G + 0.0721750 * B) / 1.00000;
        double z = (0.0193339 * R + 0.1191920 * G + 0.9503041 * B) / 1.08883;

        double fx = LabF(x), fy = LabF(y), fz = LabF(z);
        return (116.0 * fy - 16.0, 500.0 * (fx - fy), 200.0 * (fy - fz));
    }

    /// <summary>LAB 感知颜色距离：亮度分量权重 <paramref name="luminanceWeight"/>，色度 a/b 全权重（等价参考 LAB 距离）。</summary>
    public static double[] ComputeLabDistance(
        byte[] pixels, int width, int height, int bpp, bool bgra,
        int seedX, int seedY, double luminanceWeight)
    {
        var dist = new double[width * height];
        if (seedX < 0 || seedX >= width || seedY < 0 || seedY >= height)
            return dist;

        int seedIdx = (seedY * width + seedX) * bpp;
        var seed = RgbToLab(
            GetR(pixels, seedIdx, bpp, bgra),
            GetG(pixels, seedIdx),
            GetB(pixels, seedIdx, bpp, bgra));
        double w = Math.Clamp(luminanceWeight, 0.0, 1.0);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * bpp;
                var lab = RgbToLab(
                    GetR(pixels, i, bpp, bgra),
                    GetG(pixels, i),
                    GetB(pixels, i, bpp, bgra));

                double dl = lab.L - seed.L;
                double da = lab.A - seed.A;
                double db = lab.B - seed.B;
                dist[y * width + x] = Math.Sqrt((w * dl) * (w * dl) + da * da + db * db);
            }
        }
        return dist;
    }

    /// <summary>全局相似 mask：所有 distance &lt;= threshold 的像素（不要求与种子连通，对应 PS 色彩范围）。</summary>
    public static byte[] SelectGlobalMask(double[] distance, int threshold)
    {
        var mask = new byte[distance.Length];
        int t = Math.Clamp(threshold, 0, 255);
        for (int i = 0; i < distance.Length; i++)
            if (distance[i] <= t)
                mask[i] = 1;
        return mask;
    }

    /// <summary>mask 并集（Shift 加选）。</summary>
    public static byte[] UnionMasks(byte[] a, byte[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        var r = new byte[a.Length];
        for (int i = 0; i < n; i++)
            r[i] = (byte)(a[i] | b[i]);
        return r;
    }

    /// <summary>mask 差集（Alt 减选）：base 中去掉 remove 覆盖的像素。</summary>
    public static byte[] SubtractMask(byte[] baseMask, byte[] remove)
    {
        int n = Math.Min(baseMask.Length, remove.Length);
        var r = (byte[])baseMask.Clone();
        for (int i = 0; i < n; i++)
            if (remove[i] == 1)
                r[i] = 0;
        return r;
    }

    /// <summary>提取 mask 中所有前景连通域的外轮廓（4 邻域分域，每域 Moore 追踪）。</summary>
    public static List<List<(int X, int Y)>> ExtractAllExternalContours(byte[] mask, int width, int height)
    {
        var result = new List<List<(int X, int Y)>>();
        var visited = new bool[width * height];

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int idx = y * width + x;
                if (mask[idx] != 1 || visited[idx])
                    continue;

                // BFS 标记该 4 邻域连通域，并构造仅含该域的局部 mask
                var domain = new byte[width * height];
                var stack = new Stack<int>();
                stack.Push(idx);
                visited[idx] = true;
                domain[idx] = 1;

                while (stack.Count > 0)
                {
                    int cur = stack.Pop();
                    int cx = cur % width;
                    int cy = cur / width;

                    if (cx > 0) { int n = cur - 1; if (mask[n] == 1 && !visited[n]) { visited[n] = true; domain[n] = 1; stack.Push(n); } }
                    if (cx < width - 1) { int n = cur + 1; if (mask[n] == 1 && !visited[n]) { visited[n] = true; domain[n] = 1; stack.Push(n); } }
                    if (cy > 0) { int n = cur - width; if (mask[n] == 1 && !visited[n]) { visited[n] = true; domain[n] = 1; stack.Push(n); } }
                    if (cy < height - 1) { int n = cur + width; if (mask[n] == 1 && !visited[n]) { visited[n] = true; domain[n] = 1; stack.Push(n); } }
                }

                var contour = ExtractExternalContour(domain, width, height);
                if (contour.Count >= 3)
                    result.Add(contour);
            }
        }
        return result;
    }

    /// <summary>批量 Douglas-Peucker 简化轮廓并转为图像像素坐标多边形列表。</summary>
    public static List<List<List<double>>> SimplifyContours(
        IEnumerable<List<(int X, int Y)>> contours, double epsilon)
    {
        var result = new List<List<List<double>>>();
        foreach (var contour in contours)
        {
            var simplified = SimplifyDouglasPeucker(contour, epsilon);
            if (simplified.Count < 3)
                simplified = contour.Select(p => ((double)p.X, (double)p.Y)).ToList();
            if (simplified.Count < 3)
                continue;

            result.Add(simplified
                .Select(p => new List<double> { Math.Round(p.X, 3), Math.Round(p.Y, 3) })
                .ToList());
        }
        return result;
    }

    /// <summary>一站式选区：LAB/RGB 距离 + 连通/全局 mask + 多轮廓简化；返回 0..N 个多边形。</summary>
    public static List<List<List<double>>> SelectRegions(
        byte[] pixels, int width, int height, int bpp, bool bgra,
        int seedX, int seedY, int threshold, double luminanceWeight, double simplifyEpsilon,
        bool useLab, bool globalSimilar)
    {
        if (pixels == null || width <= 0 || height <= 0 || bpp < 3)
            return new List<List<List<double>>>();
        if (seedX < 0 || seedX >= width || seedY < 0 || seedY >= height)
            return new List<List<List<double>>>();

        double[] dist = useLab
            ? ComputeLabDistance(pixels, width, height, bpp, bgra, seedX, seedY, luminanceWeight)
            : ComputeDistance(pixels, width, height, bpp, bgra, seedX, seedY, luminanceWeight);

        byte[] mask = globalSimilar
            ? SelectGlobalMask(dist, threshold)
            : FloodFill(dist, width, height, seedX, seedY, threshold);

        List<List<(int X, int Y)>> contours = ExtractAllExternalContours(mask, width, height);
        return SimplifyContours(contours, simplifyEpsilon);
    }

    // ===== M6.5e 手感优化：拖动容差死区/缓增/上限 + 选区占比检测 =====

    /// <summary>鼠标拖动调容差的单击死区（画布 DIP）：位移小于该值视为单击，不改变容差。</summary>
    public const double DragDeadZoneDip = 5.0;

    /// <summary>拖动灵敏度：每移动约 6 DIP 容差 +1（比初版 /3 更钝，避免轻微抖动暴涨）。</summary>
    public const double DragSensitivityDip = 6.0;

    /// <summary>魔棒容差的统一上限（滑块 / 滚轮 / 拖动微调均不超过此值）；底层 LAB 距离算法仍接受 0..255。</summary>
    public const int MaxThreshold = 45;

    /// <summary>
    /// 按鼠标拖动距离计算本次容差：死区内保持基准（单击不涨）；超出死区后按灵敏度缓增，
    /// 且不超过 max(拖动上限, 基准)（高基准不被压低）。纯函数便于自检。
    /// </summary>
    public static int ComputeDragThreshold(int baseThreshold, double dragDistanceDip)
    {
        int baseT = Math.Clamp(baseThreshold, 0, MaxThreshold);
        double effective = Math.Max(0.0, dragDistanceDip - DragDeadZoneDip);
        int raw = (int)Math.Round(baseT + effective / DragSensitivityDip);
        int upper = Math.Max(MaxThreshold, baseT);
        return Math.Clamp(raw, baseT, upper);
    }

    /// <summary>mask 前景像素占比（0..1），用于检测选区是否蔓延到整图。</summary>
    public static double ForegroundRatio(byte[] mask)
    {
        if (mask == null || mask.Length == 0) return 0.0;
        int count = 0;
        for (int i = 0; i < mask.Length; i++)
            if (mask[i] == 1) count++;
        return (double)count / mask.Length;
    }

    /// <summary>魔棒滚轮调容差的普通步长（每格）。</summary>
    public const int WheelStepNormal = 5;

    /// <summary>按住 Shift 时的滚轮步长（加速）。</summary>
    public const int WheelStepShift = 10;

    /// <summary>按滚轮增量计算新容差：上滚（Delta&gt;0）增大、下滚减小；Shift 加速；结果钳制在 0..MaxThreshold。</summary>
    public static int ComputeWheelThreshold(int current, int wheelDelta, bool shift)
    {
        int step = shift ? WheelStepShift : WheelStepNormal;
        int direction = wheelDelta > 0 ? 1 : -1;
        return Math.Clamp(current + direction * step, 0, MaxThreshold);
    }
}
