using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WWYoloSuite.Controls;

/// <summary>一条折线系列：名称、颜色、按 epoch 顺序的数值（null 表示断点）。</summary>
public sealed class ChartSeries
{
    public ChartSeries(string name, Brush color, IReadOnlyList<double?> values)
    {
        Name = name;
        Color = color;
        Values = values;
    }

    public string Name { get; }
    public Brush Color { get; }
    public IReadOnlyList<double?> Values { get; }
}

/// <summary>
/// 零依赖自绘折线图：多系列、网格/刻度/图例、固定或自动 Y 量程、hover 数值提示。
/// 用于训练评估页的 loss / mAP 曲线（M2.1）；不引入第三方图表库。
/// </summary>
public sealed class LineChartControl : Control
{
    private const double PadLeft = 52;
    private const double PadRight = 16;
    private const double PadTop = 34;
    private const double PadBottom = 30;

    private int _hoverIndex = -1;

    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(LineChartControl),
            new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SeriesProperty =
        DependencyProperty.Register(nameof(Series), typeof(IList<ChartSeries>), typeof(LineChartControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty YAxisTitleProperty =
        DependencyProperty.Register(nameof(YAxisTitle), typeof(string), typeof(LineChartControl),
            new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty XAxisTitleProperty =
        DependencyProperty.Register(nameof(XAxisTitle), typeof(string), typeof(LineChartControl),
            new FrameworkPropertyMetadata("Epoch", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty YMinProperty =
        DependencyProperty.Register(nameof(YMin), typeof(double?), typeof(LineChartControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty YMaxProperty =
        DependencyProperty.Register(nameof(YMax), typeof(double?), typeof(LineChartControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ValueFormatProperty =
        DependencyProperty.Register(nameof(ValueFormat), typeof(string), typeof(LineChartControl),
            new FrameworkPropertyMetadata("0.###", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowLegendProperty =
        DependencyProperty.Register(nameof(ShowLegend), typeof(bool), typeof(LineChartControl),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public IList<ChartSeries>? Series
    {
        get => (IList<ChartSeries>?)GetValue(SeriesProperty);
        set => SetValue(SeriesProperty, value);
    }

    public string YAxisTitle
    {
        get => (string)GetValue(YAxisTitleProperty);
        set => SetValue(YAxisTitleProperty, value);
    }

    public string XAxisTitle
    {
        get => (string)GetValue(XAxisTitleProperty);
        set => SetValue(XAxisTitleProperty, value);
    }

    public double? YMin
    {
        get => (double?)GetValue(YMinProperty);
        set => SetValue(YMinProperty, value);
    }

    public double? YMax
    {
        get => (double?)GetValue(YMaxProperty);
        set => SetValue(YMaxProperty, value);
    }

    public string ValueFormat
    {
        get => (string)GetValue(ValueFormatProperty);
        set => SetValue(ValueFormatProperty, value);
    }

    public bool ShowLegend
    {
        get => (bool)GetValue(ShowLegendProperty);
        set => SetValue(ShowLegendProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        DrawingContext dc = drawingContext;

        double w = RenderSize.Width;
        double h = RenderSize.Height;
        if (w <= 10 || h <= 10)
            return;

        dc.DrawRectangle(Background ?? Brushes.Transparent, null, new Rect(0, 0, w, h));

        var series = Series;
        if (series == null || series.Count == 0 || !series.Any(s => s.Values.Count > 0))
        {
            DrawCenteredHint(dc, w, h, "暂无曲线数据");
            return;
        }

        double plotX = PadLeft;
        double plotY = PadTop;
        double plotW = w - PadLeft - PadRight;
        double plotH = h - PadTop - PadBottom;
        if (plotW <= 10 || plotH <= 10)
            return;

        int n = series.Max(s => s.Values.Count);

        // Y 量程：显式固定（如 mAP 0..1）优先，否则按数据自动留 12% 边距
        double yMin, yMax;
        if (YMin.HasValue && YMax.HasValue && YMax.Value > YMin.Value)
        {
            yMin = YMin.Value;
            yMax = YMax.Value;
        }
        else
        {
            double lo = double.PositiveInfinity;
            double hi = double.NegativeInfinity;
            foreach (var s in series)
                foreach (double? v in s.Values)
                    if (v.HasValue)
                    {
                        if (v.Value < lo) lo = v.Value;
                        if (v.Value > hi) hi = v.Value;
                    }
            if (double.IsInfinity(lo))
            {
                lo = 0;
                hi = 1;
            }
            double pad = (hi - lo) * 0.12;
            if (pad <= 0) pad = 0.1;
            yMin = lo - pad;
            yMax = hi + pad;
            if (yMax <= yMin) yMax = yMin + 1;
        }

        double xMax = Math.Max(1, n - 1);
        double X(double idx) => plotX + (xMax <= 0 ? 0 : idx / xMax * plotW);
        double Y(double val) => plotY + plotH - (val - yMin) / (yMax - yMin) * plotH;

        var gridPen = new Pen(new SolidColorBrush(Color.FromRgb(0xE3, 0xE7, 0xED)), 1);
        gridPen.Freeze();
        var axisPen = new Pen(new SolidColorBrush(Color.FromRgb(0xC9, 0xD0, 0xDA)), 1);
        axisPen.Freeze();
        var labelBrush = new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA2));
        labelBrush.Freeze();
        var titleBrush = new SolidColorBrush(Color.FromRgb(0x1B, 0x23, 0x30));
        titleBrush.Freeze();
        var axisTitleBrush = new SolidColorBrush(Color.FromRgb(0x46, 0x50, 0x5E));
        axisTitleBrush.Freeze();

        // 标题
        if (!string.IsNullOrEmpty(Title))
            DrawText(dc, Title, plotX, 8, titleBrush, 13, TextAlignment.Left);

        // 图例（标题同行右侧）
        if (ShowLegend)
            DrawLegend(dc, series, plotX + plotW, 12, axisTitleBrush);

        // Y 网格 + 刻度
        const int yTicks = 5;
        for (int i = 0; i <= yTicks; i++)
        {
            double val = yMin + (yMax - yMin) * i / yTicks;
            double y = Y(val);
            dc.DrawLine(gridPen, new Point(plotX, y), new Point(plotX + plotW, y));
            DrawText(dc, FormatTick(val), plotX - 8, y, labelBrush, 10.5, TextAlignment.Right, verticalCenter: true);
        }

        // X 刻度
        const int xTicks = 6;
        for (int i = 0; i <= xTicks; i++)
        {
            int idx = (int)Math.Round(xMax * i / xTicks);
            if (idx < 0 || idx >= n) continue;
            double x = X(idx);
            dc.DrawLine(axisPen, new Point(x, plotY + plotH), new Point(x, plotY + plotH + 4));
            DrawText(dc, (idx + 1).ToString(CultureInfo.InvariantCulture), x, plotY + plotH + 6,
                labelBrush, 10.5, TextAlignment.Center);
        }

        // 坐标轴
        dc.DrawLine(axisPen, new Point(plotX, plotY), new Point(plotX, plotY + plotH));
        dc.DrawLine(axisPen, new Point(plotX, plotY + plotH), new Point(plotX + plotW, plotY + plotH));

        // 轴标题
        if (!string.IsNullOrEmpty(XAxisTitle))
            DrawText(dc, XAxisTitle, plotX + plotW / 2, h - 14, axisTitleBrush, 11, TextAlignment.Center);
        if (!string.IsNullOrEmpty(YAxisTitle))
        {
            var ft = MakeText(YAxisTitle, 11, axisTitleBrush);
            dc.PushTransform(new TranslateTransform(14, plotY + plotH / 2));
            dc.PushTransform(new RotateTransform(-90));
            dc.DrawText(ft, new Point(-ft.Width / 2, -ft.Height / 2));
            dc.Pop();
            dc.Pop();
        }

        // 折线（null 断点分段）
        foreach (var s in series)
        {
            if (s.Values.Count == 0) continue;
            var pen = new Pen(s.Color, 2.0);
            pen.Freeze();
            Point? last = null;
            for (int i = 0; i < s.Values.Count; i++)
            {
                double? v = s.Values[i];
                if (!v.HasValue)
                {
                    last = null;
                    continue;
                }
                var p = new Point(X(i), Y(v.Value));
                if (last.HasValue)
                    dc.DrawLine(pen, last.Value, p);
                last = p;
            }
        }

        // hover 辅助线 + 高亮点
        if (_hoverIndex >= 0 && _hoverIndex < n)
        {
            double hx = X(_hoverIndex);
            var dashPen = new Pen(new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA2)), 1)
            {
                DashStyle = DashStyles.Dash
            };
            dashPen.Freeze();
            dc.DrawLine(dashPen, new Point(hx, plotY), new Point(hx, plotY + plotH));

            foreach (var s in series)
            {
                if (_hoverIndex < s.Values.Count && s.Values[_hoverIndex].HasValue)
                {
                    var p = new Point(hx, Y(s.Values[_hoverIndex]!.Value));
                    dc.DrawEllipse(s.Color, new Pen(Brushes.White, 1.5), p, 3.5, 3.5);
                }
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        var series = Series;
        if (series == null || series.Count == 0)
        {
            ClearHover();
            return;
        }

        int n = series.Max(s => s.Values.Count);
        if (n <= 1) return;

        double plotW = RenderSize.Width - PadLeft - PadRight;
        double plotH = RenderSize.Height - PadTop - PadBottom;
        if (plotW <= 10 || plotH <= 10) return;

        Point pos = e.GetPosition(this);
        if (pos.X < PadLeft || pos.X > PadLeft + plotW || pos.Y < PadTop || pos.Y > PadTop + plotH)
        {
            ClearHover();
            return;
        }

        int idx = (int)Math.Round((pos.X - PadLeft) / plotW * (n - 1));
        idx = Math.Clamp(idx, 0, n - 1);
        if (idx == _hoverIndex) return;

        _hoverIndex = idx;
        ToolTip = BuildToolTip(series, idx);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        ClearHover();
    }

    private void ClearHover()
    {
        if (_hoverIndex == -1) return;
        _hoverIndex = -1;
        ToolTip = null;
        InvalidateVisual();
    }

    private string BuildToolTip(IList<ChartSeries> series, int idx)
    {
        var sb = new StringBuilder();
        sb.Append("Epoch ").Append(idx + 1);
        foreach (var s in series)
        {
            if (idx < s.Values.Count && s.Values[idx].HasValue)
                sb.Append('\n').Append(s.Name).Append(": ")
                  .Append(s.Values[idx]!.Value.ToString(ValueFormat, CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private void DrawLegend(DrawingContext dc, IList<ChartSeries> series, double rightX, double y, Brush brush)
    {
        var items = series.Where(s => s.Values.Count > 0).ToList();
        if (items.Count == 0) return;

        var texts = items.Select(s => MakeText(s.Name, 10.5, brush)).ToList();
        double total = 0;
        for (int i = 0; i < items.Count; i++)
            total += 14 + 6 + texts[i].Width + 16;

        double cx = rightX - total;
        for (int i = 0; i < items.Count; i++)
        {
            var pen = new Pen(items[i].Color, 2.0);
            pen.Freeze();
            dc.DrawLine(pen, new Point(cx, y + 6), new Point(cx + 14, y + 6));
            dc.DrawText(texts[i], new Point(cx + 18, y));
            cx += 14 + 6 + texts[i].Width + 16;
        }
    }

    private void DrawCenteredHint(DrawingContext dc, double w, double h, string text)
    {
        var brush = new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA2));
        brush.Freeze();
        DrawText(dc, text, w / 2, h / 2, brush, 12, TextAlignment.Center, verticalCenter: true);
    }

    private void DrawText(DrawingContext dc, string text, double x, double y, Brush brush,
        double emSize, TextAlignment align = TextAlignment.Left, bool verticalCenter = false)
    {
        var ft = MakeText(text, emSize, brush);
        double dx = align == TextAlignment.Right ? x - ft.Width
            : align == TextAlignment.Center ? x - ft.Width / 2
            : x;
        double dy = verticalCenter ? y - ft.Height / 2 : y;
        dc.DrawText(ft, new Point(dx, dy));
    }

    private FormattedText MakeText(string text, double emSize, Brush brush)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        return new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
            emSize,
            brush,
            dpi);
    }

    private static string FormatTick(double v)
    {
        if (Math.Abs(v) >= 100) return v.ToString("0", CultureInfo.InvariantCulture);
        if (Math.Abs(v) >= 10) return v.ToString("0.0", CultureInfo.InvariantCulture);
        if (v >= -0.0001 && v <= 1.0001) return v.ToString("0.00", CultureInfo.InvariantCulture);
        return v.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
