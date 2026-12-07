using System.Windows;
using System.Windows.Interop;

namespace WWYoloSuite;

/// <summary>拖拽拾取时框住当前悬停窗口的透明高亮层。</summary>
public partial class WindowHighlightWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    public WindowHighlightWindow()
    {
        InitializeComponent();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // 鼠标事件穿透高亮层，保证 WindowFromPoint 命中的是下面的目标窗口
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        int style = NativeMethods.GetWindowLong(hwnd, GWL_EXSTYLE);
        NativeMethods.SetWindowLong(hwnd, GWL_EXSTYLE, style | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE);
    }

    internal void ShowAt(IntPtr targetHandle, NativeMethods.RECT rect)
    {
        uint dpi = 0;
        try { dpi = NativeMethods.GetDpiForWindow(targetHandle); }
        catch { /* 老系统不支持时使用 96 DPI */ }
        if (dpi == 0) dpi = 96;

        // GetWindowRect 返回物理像素，WPF 窗口属性使用设备无关像素
        double scale = 96.0 / dpi;
        Left = rect.Left * scale;
        Top = rect.Top * scale;
        Width = Math.Max(2, (rect.Right - rect.Left) * scale);
        Height = Math.Max(2, (rect.Bottom - rect.Top) * scale);

        if (!IsVisible) Show();
    }
}
