using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WWYoloSuite;

/// <summary>
/// 双指针滑块：一条轨道上挂两个指针。
///
/// 用途：视频抽帧的时间轴 —— 蓝色指针 = 当前（同时是抽帧起点 / 单帧抽取位置），
/// 灰色指针 = 终点（抽帧区间终点）。
///
/// 说明：
///   1. 不依赖任何主题字典，纯代码搭建视觉树，所以样式在所有系统上都一致；
///   2. 支持点击轨道跳转、拖动指针、拖动结束后回调；
///   3. 两个指针可以交叉（交叉后抽帧区间自动按从小到大取），与原双滑块行为一致。
/// </summary>
public class RangeSlider : Decorator
{
    /// <summary>指针占位宽度（轨道两端各留出这么多，避免指针被裁掉）。</summary>
    public const double ThumbWidth = 9.0;

    /// <summary>指针高度。</summary>
    public const double ThumbHeight = 18.0;

    /// <summary>轨道厚度。</summary>
    private const double TrackHeight = 4.0;

    // ------------------------------------------------------------------
    // 依赖属性
    // ------------------------------------------------------------------

    public static readonly DependencyProperty MinimumProperty =
        DependencyProperty.Register(nameof(Minimum), typeof(double), typeof(RangeSlider),
            new FrameworkPropertyMetadata(0.0,
                FrameworkPropertyMetadataOptions.AffectsRender,
                OnRangeBoundsChanged));

    public static readonly DependencyProperty MaximumProperty =
        DependencyProperty.Register(nameof(Maximum), typeof(double), typeof(RangeSlider),
            new FrameworkPropertyMetadata(0.0,
                FrameworkPropertyMetadataOptions.AffectsRender,
                OnRangeBoundsChanged));

    public static readonly DependencyProperty RangeStartProperty =
        DependencyProperty.Register(nameof(RangeStart), typeof(double), typeof(RangeSlider),
            new FrameworkPropertyMetadata(0.0,
                FrameworkPropertyMetadataOptions.AffectsRender,
                OnRangeStartChanged));

    public static readonly DependencyProperty RangeEndProperty =
        DependencyProperty.Register(nameof(RangeEnd), typeof(double), typeof(RangeSlider),
            new FrameworkPropertyMetadata(0.0,
                FrameworkPropertyMetadataOptions.AffectsRender,
                OnRangeEndChanged));

    // ------------------------------------------------------------------
    // 视觉元素
    // ------------------------------------------------------------------

    private readonly Canvas _root;
    private readonly Border _track;
    private readonly Border _rangeFill;
    private readonly Border _startThumb;
    private readonly Border _endThumb;

    private enum ActiveThumb
    {
        None,
        Start,
        End,
    }

    private ActiveThumb _active = ActiveThumb.None;

    // ------------------------------------------------------------------
    // 公开成员
    // ------------------------------------------------------------------

    /// <summary>轨道左端对应的值。</summary>
    public double Minimum
    {
        get => (double)GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    /// <summary>轨道右端对应的值。</summary>
    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    /// <summary>蓝色指针（当前 / 抽帧起点）的值。</summary>
    public double RangeStart
    {
        get => (double)GetValue(RangeStartProperty);
        set => SetValue(RangeStartProperty, value);
    }

    /// <summary>灰色指针（终点）的值。</summary>
    public double RangeEnd
    {
        get => (double)GetValue(RangeEndProperty);
        set => SetValue(RangeEndProperty, value);
    }

    /// <summary>当前是否正在拖动指针（抽帧过程中据此忽略推来的预览帧）。</summary>
    public bool IsDragging => _active != ActiveThumb.None;

    /// <summary>蓝色指针变化。</summary>
    public event RoutedPropertyChangedEventHandler<double>? RangeStartChanged;

    /// <summary>灰色指针变化。</summary>
    public event RoutedPropertyChangedEventHandler<double>? RangeEndChanged;

    // ------------------------------------------------------------------
    // 构造
    // ------------------------------------------------------------------

    public RangeSlider()
    {
        _root = new Canvas { Background = Brushes.Transparent };

        _track = new Border
        {
            Height = TrackHeight,
            CornerRadius = new CornerRadius(TrackHeight / 2),
            Background = new SolidColorBrush(Color.FromRgb(0xDD, 0xDD, 0xDD)),
        };

        _rangeFill = new Border
        {
            Height = TrackHeight,
            CornerRadius = new CornerRadius(TrackHeight / 2),
            Background = new SolidColorBrush(Color.FromRgb(0xBB, 0xDE, 0xFB)),
        };

        _startThumb = new Border
        {
            Width = ThumbWidth,
            Height = ThumbHeight,
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x88, 0xE5)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x15, 0x65, 0xC0)),
            BorderThickness = new Thickness(1),
            ToolTip = "当前指针（抽帧起点 / 单帧抽取位置）",
        };

        _endThumb = new Border
        {
            Width = ThumbWidth,
            Height = ThumbHeight,
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(Color.FromRgb(0x75, 0x75, 0x75)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x61, 0x61, 0x61)),
            BorderThickness = new Thickness(1),
            ToolTip = "终点指针（抽帧区间终点）",
        };

        _root.Children.Add(_track);
        _root.Children.Add(_rangeFill);
        _root.Children.Add(_startThumb);
        _root.Children.Add(_endThumb);

        Child = _root;

        Height = ThumbHeight + 8;
        IsEnabledChanged += (_, _) => _root.Opacity = IsEnabled ? 1.0 : 0.45;
    }

    // ------------------------------------------------------------------
    // 布局
    // ------------------------------------------------------------------

    protected override Size MeasureOverride(Size constraint)
    {
        _root.Measure(constraint);
        double w = double.IsInfinity(constraint.Width) ? 0 : constraint.Width;
        double h = Math.Max(ThumbHeight + 8, _root.DesiredSize.Height);
        return new Size(w, h);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        _root.Arrange(new Rect(arrangeSize));
        UpdateThumbPositions();
        return arrangeSize;
    }

    /// <summary>把值换算成像素坐标（指针中心）。</summary>
    public double PixelFromValue(double value)
    {
        double usable = Math.Max(1.0, ActualWidth - ThumbWidth);
        double ratio = Maximum > Minimum ? (value - Minimum) / (Maximum - Minimum) : 0;
        ratio = Math.Max(0, Math.Min(1, ratio));
        return ratio * usable + ThumbWidth / 2.0;
    }

    /// <summary>把像素坐标换算成值。</summary>
    public double ValueFromPixel(double pixelX)
    {
        double usable = Math.Max(1.0, ActualWidth - ThumbWidth);
        double ratio = (pixelX - ThumbWidth / 2.0) / usable;
        ratio = Math.Max(0, Math.Min(1, ratio));
        return Minimum + ratio * (Maximum - Minimum);
    }

    /// <summary>刷新轨道、区间高亮与两个指针的位置。</summary>
    private void UpdateThumbPositions()
    {
        if (!IsLoaded && ActualWidth <= 0) return;

        double usable = Math.Max(1.0, ActualWidth - ThumbWidth);
        double top = (ActualHeight - TrackHeight) / 2.0;
        double thumbTop = (ActualHeight - ThumbHeight) / 2.0;

        double x1 = PixelFromValue(RangeStart);
        double x2 = PixelFromValue(RangeEnd);

        Canvas.SetLeft(_track, ThumbWidth / 2.0);
        Canvas.SetTop(_track, top);
        _track.Width = usable;

        Canvas.SetLeft(_rangeFill, Math.Min(x1, x2));
        Canvas.SetTop(_rangeFill, top);
        _rangeFill.Width = Math.Abs(x2 - x1);

        Canvas.SetLeft(_startThumb, x1 - ThumbWidth / 2.0);
        Canvas.SetTop(_startThumb, thumbTop);

        Canvas.SetLeft(_endThumb, x2 - ThumbWidth / 2.0);
        Canvas.SetTop(_endThumb, thumbTop);
    }

    // ------------------------------------------------------------------
    // 交互
    // ------------------------------------------------------------------

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);

        if (!IsEnabled) return;

        BeginDragAt(e.GetPosition(this).X);

        try { CaptureMouse(); } catch { /* 自动化测试环境可能不允许捕获 */ }

        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (_active == ActiveThumb.None) return;

        DragToPixel(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);

        EndDrag();
        e.Handled = true;
    }

    /// <summary>在指定像素位置按下：命中指针则拖动该指针，否则移动到更近的那个指针。</summary>
    public void BeginDragAt(double pixelX)
    {
        if (!IsEnabled) return;

        double x = pixelX;
        double v = ValueFromPixel(x);

        if (Math.Abs(x - PixelFromValue(RangeStart)) <= ThumbWidth)
            _active = ActiveThumb.Start;
        else if (Math.Abs(x - PixelFromValue(RangeEnd)) <= ThumbWidth)
            _active = ActiveThumb.End;
        else if (Math.Abs(v - RangeStart) <= Math.Abs(v - RangeEnd))
        {
            _active = ActiveThumb.Start;
            RangeStart = v;
        }
        else
        {
            _active = ActiveThumb.End;
            RangeEnd = v;
        }
    }

    /// <summary>把正在拖动的指针移动到指定像素位置。</summary>
    public void DragToPixel(double pixelX)
    {
        if (_active == ActiveThumb.None) return;

        double v = ValueFromPixel(pixelX);
        if (_active == ActiveThumb.Start) RangeStart = v;
        else RangeEnd = v;
    }

    /// <summary>结束拖动。</summary>
    public void EndDrag()
    {
        if (_active == ActiveThumb.None) return;

        _active = ActiveThumb.None;
        try { if (IsMouseCaptured) ReleaseMouseCapture(); } catch { }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _active = ActiveThumb.None;
    }

    // ------------------------------------------------------------------
    // 属性回调
    // ------------------------------------------------------------------

    private static void OnRangeBoundsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var slider = (RangeSlider)d;

        slider.RangeStart = slider.Clamp(slider.RangeStart);
        slider.RangeEnd = slider.Clamp(slider.RangeEnd);
        slider.UpdateThumbPositions();
    }

    private static void OnRangeStartChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var slider = (RangeSlider)d;

        double v = slider.Clamp((double)e.NewValue);
        if (Math.Abs(v - (double)e.NewValue) > 1e-9)
        {
            slider.RangeStart = v;
            return;
        }

        slider.UpdateThumbPositions();
        slider.RangeStartChanged?.Invoke(slider,
            new RoutedPropertyChangedEventArgs<double>((double)e.OldValue, v));
    }

    private static void OnRangeEndChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var slider = (RangeSlider)d;

        double v = slider.Clamp((double)e.NewValue);
        if (Math.Abs(v - (double)e.NewValue) > 1e-9)
        {
            slider.RangeEnd = v;
            return;
        }

        slider.UpdateThumbPositions();
        slider.RangeEndChanged?.Invoke(slider,
            new RoutedPropertyChangedEventArgs<double>((double)e.OldValue, v));
    }

    /// <summary>把值限制在 [Minimum, Maximum] 内。</summary>
    private double Clamp(double value)
    {
        double min = Minimum;
        double max = Maximum;
        if (max < min) max = min;
        if (double.IsNaN(value)) return min;
        return Math.Max(min, Math.Min(max, value));
    }
}
