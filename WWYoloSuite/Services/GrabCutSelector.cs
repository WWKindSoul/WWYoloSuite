using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using OpenCvSharp;

namespace WWYoloSuite;

/// <summary>
/// M6.5d 智能抠图（GrabCut）：在目标外拖一个包围矩形，用 GrabCut 颜色模型 + 边缘迭代分割前景，
/// 输出简化后的外轮廓（图像像素坐标），供 UI 转成 polygon。纯本地 OpenCvSharp，离线可用。
/// 与颜色魔棒 <see cref="MagicWandSelector"/> 互补：魔棒适合颜色对比明确的连通区域，
/// GrabCut 适合平涂 + 清晰描边、背景复杂的卡通物体。
/// </summary>
public static class GrabCutSelector
{
    /// <summary>
    /// 用矩形初始化 GrabCut 并迭代分割。
    /// </summary>
    /// <param name="bgra">当前图 Bgra32 像素（stride = width*4）。</param>
    /// <param name="width">图像宽（像素）。</param>
    /// <param name="height">图像高（像素）。</param>
    /// <param name="x">初始化矩形左上 X（图像像素，自动 clamp）。</param>
    /// <param name="y">初始化矩形左上 Y。</param>
    /// <param name="w">矩形宽。</param>
    /// <param name="h">矩形高。</param>
    /// <param name="iterations">GrabCut 迭代次数（1–20，默认 5）。</param>
    public static GrabCutResult SegmentRect(
        byte[] bgra, int width, int height,
        int x, int y, int w, int h, int iterations = 5)
    {
        if (bgra == null || width <= 0 || height <= 0)
            return new GrabCutResult { Success = false, Error = "图像像素为空" };
        if (bgra.Length < width * height * 4)
            return new GrabCutResult { Success = false, Error = "像素长度与图像尺寸不符" };

        // 矩形 clamp 到图像范围，且至少 2px，避免 GrabCut 非法 ROI。
        x = Math.Clamp(x, 0, width - 1);
        y = Math.Clamp(y, 0, height - 1);
        int x2 = Math.Clamp(x + w, x + 2, width);
        int y2 = Math.Clamp(y + h, y + 2, height);
        w = x2 - x;
        h = y2 - y;
        if (w < 2 || h < 2)
            return new GrabCutResult { Success = false, Error = "选区矩形太小，请拖大一些" };

        try
        {
            using var image = new Mat(height, width, MatType.CV_8UC4);
            Marshal.Copy(bgra, 0, image.Data, bgra.Length);

            using var bgr = new Mat();
            Cv2.CvtColor(image, bgr, ColorConversionCodes.BGRA2BGR);

            using var mask = new Mat(height, width, MatType.CV_8UC1, new Scalar(0));
            using var bgdModel = new Mat();
            using var fgdModel = new Mat();
            var rect = new Rect(x, y, w, h);

            Cv2.GrabCut(
                bgr, mask, rect, bgdModel, fgdModel,
                Math.Clamp(iterations, 1, 20), GrabCutModes.InitWithRect);

            // 前景 = 确定前景 GC_FGD(1) 或可能前景 GC_PR_FGD(3)。
            using var mFgd = new Mat();
            using var mPrFgd = new Mat();
            using var fg = new Mat();
            Cv2.InRange(mask, new Scalar((int)GrabCutClasses.FGD), new Scalar((int)GrabCutClasses.FGD), mFgd);
            Cv2.InRange(mask, new Scalar((int)GrabCutClasses.PR_FGD), new Scalar((int)GrabCutClasses.PR_FGD), mPrFgd);
            Cv2.BitwiseOr(mFgd, mPrFgd, fg);

            int foregroundPixels = Cv2.CountNonZero(fg);

            Cv2.FindContours(
                fg, out Point[][] contours, out _,
                RetrievalModes.External, ContourApproximationModes.ApproxSimple);

            var polygons = new List<List<List<double>>>();
            foreach (Point[]? contour in contours)
            {
                if (contour == null || contour.Length < 3)
                    continue;

                double perimeter = Cv2.ArcLength(contour, true);
                double epsilon = Math.Clamp(perimeter * 0.004, 0.8, 3.0);
                Point[] approx = Cv2.ApproxPolyDP(contour, epsilon, true);
                if (approx.Length < 3)
                    continue;

                var poly = new List<List<double>>(approx.Length);
                foreach (Point p in approx)
                    poly.Add(new List<double> { p.X, p.Y });
                polygons.Add(poly);
            }

            return new GrabCutResult
            {
                Success = polygons.Count > 0,
                Error = polygons.Count == 0 ? "未在选区内分割出前景轮廓，请把矩形紧贴目标后重试" : null,
                Contours = polygons,
                ForegroundPixels = foregroundPixels
            };
        }
        catch (Exception ex)
        {
            return new GrabCutResult { Success = false, Error = ex.Message };
        }
    }
}

/// <summary>GrabCut 分割结果：成功时 <see cref="Contours"/> 为图像像素坐标的外轮廓多边形集合。</summary>
public sealed class GrabCutResult
{
    public bool Success { get; init; }

    public string? Error { get; init; }

    public List<List<List<double>>> Contours { get; init; } = new();

    public int ForegroundPixels { get; init; }
}
