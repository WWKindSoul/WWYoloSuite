using System.Globalization;

namespace WWYoloSuite;

/// <summary>
/// 标注坐标体系换算（M3.1）。
/// 内部统一使用「图片原始像素坐标 + 左上角原点」（见 <see cref="AnnotationShape"/>），
/// 本类负责与 YOLO 归一化、COCO [x,y,w,h]、Pascal VOC [xmin,ymin,xmax,ymax] 之间的换算。
/// 各格式适配器只允许通过本类做坐标变换，避免在多处重复乘除图片宽高导致不一致。
/// </summary>
internal static class AnnotationFormatConverter
{
    /// <summary>像素坐标 / COCO / VOC 文本保留的小数位。</summary>
    public const int PixelDecimals = 2;

    public static double Clamp(double value, double min, double max)
        => value < min ? min : value > max ? max : value;

    /// <summary>像素矩形 → YOLO 归一化中心宽高（cx, cy, w, h，均为 0~1）。</summary>
    public static void ToYoloBox(AnnotationShape shape, int imageWidth, int imageHeight,
                                 out double cx, out double cy, out double w, out double h)
    {
        double iw = imageWidth > 0 ? imageWidth : 1;
        double ih = imageHeight > 0 ? imageHeight : 1;
        cx = (shape.X + shape.Width / 2.0) / iw;
        cy = (shape.Y + shape.Height / 2.0) / ih;
        w = shape.Width / iw;
        h = shape.Height / ih;
    }

    /// <summary>YOLO 归一化中心宽高 → 像素矩形（X, Y, Width, Height）。</summary>
    public static (double X, double Y, double Width, double Height) FromYoloBox(
        double cx, double cy, double w, double h, int imageWidth, int imageHeight)
    {
        double bw = w * imageWidth;
        double bh = h * imageHeight;
        double x = cx * imageWidth - bw / 2.0;
        double y = cy * imageHeight - bh / 2.0;
        return (x, y, bw, bh);
    }

    /// <summary>像素矩形 → COCO bbox [x, y, w, h]（左上角 + 宽高，像素，裁剪到图像范围）。</summary>
    public static double[] ToCocoBbox(AnnotationShape shape, int imageWidth, int imageHeight)
    {
        double x = Clamp(shape.X, 0, imageWidth);
        double y = Clamp(shape.Y, 0, imageHeight);
        double right = Clamp(shape.Right, 0, imageWidth);
        double bottom = Clamp(shape.Bottom, 0, imageHeight);
        return new[] { Round(x), Round(y), Round(right - x), Round(bottom - y) };
    }

    /// <summary>COCO bbox [x, y, w, h] → 像素矩形。</summary>
    public static (double X, double Y, double Width, double Height) FromCocoBbox(double[] bbox)
    {
        if (bbox is null || bbox.Length < 4) return (0, 0, 0, 0);
        return (bbox[0], bbox[1], bbox[2], bbox[3]);
    }

    /// <summary>像素矩形 → VOC bndbox [xmin, ymin, xmax, ymax]（像素，裁剪到图像范围）。</summary>
    public static double[] ToVocBndbox(AnnotationShape shape, int imageWidth, int imageHeight)
    {
        double xmin = Clamp(shape.X, 0, imageWidth);
        double ymin = Clamp(shape.Y, 0, imageHeight);
        double xmax = Clamp(shape.Right, 0, imageWidth);
        double ymax = Clamp(shape.Bottom, 0, imageHeight);
        return new[] { Round(xmin), Round(ymin), Round(xmax), Round(ymax) };
    }

    /// <summary>VOC bndbox [xmin, ymin, xmax, ymax] → 像素矩形。</summary>
    public static (double X, double Y, double Width, double Height) FromVocBndbox(double[] bndbox)
    {
        if (bndbox is null || bndbox.Length < 4) return (0, 0, 0, 0);
        double xmin = bndbox[0];
        double ymin = bndbox[1];
        double xmax = bndbox[2];
        double ymax = bndbox[3];
        return (xmin, ymin, Math.Max(0, xmax - xmin), Math.Max(0, ymax - ymin));
    }

    public static double Round(double value)
        => Math.Round(value, PixelDecimals, MidpointRounding.AwayFromZero);

    /// <summary>不变文化格式化，避免不同区域设置写出逗号小数点。</summary>
    public static string Fmt(double value, int decimals = 6)
        => value.ToString("F" + decimals, CultureInfo.InvariantCulture);
}
