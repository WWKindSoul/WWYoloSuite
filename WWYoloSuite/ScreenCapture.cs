using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Threading;

namespace WWYoloSuite;

/// <summary>基于 GDI BitBlt 的屏幕/窗口截图。</summary>
internal static class ScreenCapture
{
    /// <summary>捕获整个虚拟屏幕（多显示器时包含全部显示器）。</summary>
    public static BitmapSource CaptureVirtualScreen()
    {
        int x = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        int y = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        int width = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
        int height = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);
        return CaptureRegion(x, y, width, height);
    }

    /// <summary>
    /// 仅捕获绑定窗口的区域。优先直接渲染窗口内容（被遮挡时也能截取），
    /// 若窗口使用硬件加速导致 PrintWindow 无内容，则退回到窗口区域的屏幕截取。
    /// </summary>
    public static BitmapSource CaptureWindow(IntPtr handle)
    {
        if (!NativeMethods.IsWindow(handle))
            throw new InvalidOperationException("绑定的窗口已关闭，请重新选择窗口");

        if (NativeMethods.IsIconic(handle))
            NativeMethods.ShowWindow(handle, NativeMethods.SW_RESTORE);

        if (!NativeMethods.GetWindowRect(handle, out var rect))
            throw new InvalidOperationException("无法获取绑定窗口的位置");

        // 窗口可能跨越屏幕边界或最大化时带有不可见边框，裁剪到虚拟屏幕范围内
        int vx = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        int vy = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        int vw = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
        int vh = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);

        int left = Math.Max(rect.Left, vx);
        int top = Math.Max(rect.Top, vy);
        int right = Math.Min(rect.Right, vx + vw);
        int bottom = Math.Min(rect.Bottom, vy + vh);

        if (right <= left || bottom <= top)
            throw new InvalidOperationException("绑定窗口不在可见屏幕范围内");

        int width = right - left;
        int height = bottom - top;

        IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) throw new InvalidOperationException("无法获取屏幕设备上下文");

        IntPtr memDc = IntPtr.Zero;
        IntPtr bitmap = IntPtr.Zero;
        IntPtr oldObject = IntPtr.Zero;

        try
        {
            memDc = NativeMethods.CreateCompatibleDC(screenDc);
            bitmap = NativeMethods.CreateCompatibleBitmap(screenDc, width, height);
            if (memDc == IntPtr.Zero || bitmap == IntPtr.Zero)
                throw new InvalidOperationException("无法创建截图位图");

            oldObject = NativeMethods.SelectObject(memDc, bitmap);

            // 优先直接渲染窗口本身，不受其他窗口遮挡影响
            if (NativeMethods.PrintWindow(handle, memDc, NativeMethods.PW_RENDERFULLCONTENT))
            {
                BitmapSource candidate = ToBitmapSource(bitmap);
                if (!IsBlank(candidate)) return candidate;
            }

            // 硬件加速窗口可能渲染为空白，此时把窗口置前并截取其屏幕区域
            NativeMethods.SetForegroundWindow(handle);
            Thread.Sleep(120);
            if (!NativeMethods.BitBlt(memDc, 0, 0, width, height, screenDc, left, top, NativeMethods.SRCCOPY))
                throw new InvalidOperationException("窗口内容复制失败");

            return ToBitmapSource(bitmap);
        }
        finally
        {
            if (oldObject != IntPtr.Zero) NativeMethods.SelectObject(memDc, oldObject);
            if (bitmap != IntPtr.Zero) NativeMethods.DeleteObject(bitmap);
            if (memDc != IntPtr.Zero) NativeMethods.DeleteDC(memDc);
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static BitmapSource ToBitmapSource(IntPtr bitmap)
    {
        // CreateBitmapSourceFromHBitmap 会复制位图数据，可安全释放 GDI 对象
        BitmapSource source = Imaging.CreateBitmapSourceFromHBitmap(
            bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        source.Freeze();
        return source;
    }

    /// <summary>检测 PrintWindow 是否渲染出了空白（全黑）图像。</summary>
    private static bool IsBlank(BitmapSource source)
    {
        try
        {
            const int size = 16;
            var gray = new FormatConvertedBitmap(source, PixelFormats.Gray8, null, 0);
            var scaled = new TransformedBitmap(gray,
                new ScaleTransform((double)size / gray.PixelWidth, (double)size / gray.PixelHeight));
            var pixels = new byte[size * size];
            scaled.CopyPixels(pixels, size, 0);
            return pixels.All(p => p < 8);
        }
        catch
        {
            return false;
        }
    }

    private static BitmapSource CaptureRegion(int x, int y, int width, int height)
    {
        IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) throw new InvalidOperationException("无法获取屏幕设备上下文");

        IntPtr memDc = IntPtr.Zero;
        IntPtr bitmap = IntPtr.Zero;
        IntPtr oldObject = IntPtr.Zero;

        try
        {
            memDc = NativeMethods.CreateCompatibleDC(screenDc);
            bitmap = NativeMethods.CreateCompatibleBitmap(screenDc, width, height);
            if (memDc == IntPtr.Zero || bitmap == IntPtr.Zero)
                throw new InvalidOperationException("无法创建截图位图");

            oldObject = NativeMethods.SelectObject(memDc, bitmap);
            if (!NativeMethods.BitBlt(memDc, 0, 0, width, height, screenDc, x, y, NativeMethods.SRCCOPY))
                throw new InvalidOperationException("屏幕内容复制失败");

            return ToBitmapSource(bitmap);
        }
        finally
        {
            if (oldObject != IntPtr.Zero) NativeMethods.SelectObject(memDc, oldObject);
            if (bitmap != IntPtr.Zero) NativeMethods.DeleteObject(bitmap);
            if (memDc != IntPtr.Zero) NativeMethods.DeleteDC(memDc);
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}
