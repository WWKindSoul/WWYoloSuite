using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace WWYoloSuite;

/// <summary>
/// M2.4 错例框对比窗：在原图上叠加模型预测框（红，PredBox）与标注真值框（绿，GtBox），
/// 帮助用户把表格里的「误检/漏检/分类错误」与画面位置对应起来；可直接跳转标注页。
/// </summary>
public partial class ErrorDetailWindow : Window
{
    private readonly TrainingErrorCase _error;
    private readonly Action<TrainingErrorCase>? _openInAnnotation;

    public ErrorDetailWindow(TrainingErrorCase error, Action<TrainingErrorCase>? openInAnnotation)
    {
        InitializeComponent();
        _error = error;
        _openInAnnotation = openInAnnotation;
        Build();
    }

    private void Build()
    {
        AddInfo("类型", _error.ErrorType ?? "—");
        AddInfo("图片", _error.ImageName ?? "—");
        AddInfo("预测类别", _error.PredClassName ?? "—");
        AddInfo("真实类别", _error.GtClassName ?? "—");
        AddInfo("置信度", _error.Confidence.HasValue ? _error.Confidence.Value.ToString("0.000") : "—");
        string iouLabel = _error.IoUType switch
        {
            "mask" => "Mask IoU",
            "obb" => "OBB IoU",
            _ => "IoU"
        };
        AddInfo(iouLabel, _error.IoU.HasValue ? _error.IoU.Value.ToString("0.000") : "—");
        AddInfo("尺寸", $"{_error.ImageWidth}×{_error.ImageHeight}");

        int w = _error.ImageWidth;
        int h = _error.ImageHeight;

        try
        {
            if (!string.IsNullOrEmpty(_error.ImagePath) && File.Exists(_error.ImagePath))
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(_error.ImagePath, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                DetailImage.Source = bmp;
                if (w <= 0) w = bmp.PixelWidth;
                if (h <= 0) h = bmp.PixelHeight;
            }
        }
        catch
        {
            // 图片加载失败时仍按记录尺寸画框
        }

        if (w <= 0) w = 1290;
        if (h <= 0) h = 623;
        BoxGrid.Width = w;
        BoxGrid.Height = h;

        if (_error.PredPolygon is { Length: >= 3 })
            DrawPolygon(_error.PredPolygon, "#E5484D",
                $"预测 {_error.PredClassName} {(_error.Confidence?.ToString("0.00") ?? "")}");
        else if (_error.PredBox is { Length: >= 4 })
            DrawBox(_error.PredBox, "#E5484D",
                $"预测 {_error.PredClassName} {(_error.Confidence?.ToString("0.00") ?? "")}");

        if (_error.GtPolygon is { Length: >= 3 })
            DrawPolygon(_error.GtPolygon, "#30A46C", $"GT {_error.GtClassName}");
        else if (_error.GtBox is { Length: >= 4 })
            DrawBox(_error.GtBox, "#30A46C", $"GT {_error.GtClassName}");
    }

    private void AddInfo(string key, string value)
    {
        var tb = new TextBlock
        {
            FontSize = 12,
            Margin = new Thickness(0, 0, 20, 4),
            VerticalAlignment = VerticalAlignment.Center
        };
        tb.Inlines.Add(new Run(key + "：") { Foreground = (Brush)FindResource("TextTertiaryBrush") });
        tb.Inlines.Add(new Run(value)
        {
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            FontWeight = FontWeights.SemiBold
        });
        InfoPanel.Children.Add(tb);
    }

    private void DrawBox(double[] b, string hex, string label)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        double x1 = b[0], y1 = b[1], x2 = b[2], y2 = b[3];
        double bw = Math.Max(1, x2 - x1);
        double bh = Math.Max(1, y2 - y1);

        var rect = new Rectangle
        {
            Width = bw,
            Height = bh,
            Stroke = brush,
            StrokeThickness = 3,
            Fill = new SolidColorBrush(Color.FromArgb(40, brush.Color.R, brush.Color.G, brush.Color.B)),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(rect, x1);
        Canvas.SetTop(rect, y1);
        BoxCanvas.Children.Add(rect);

        var tag = new Border
        {
            Background = brush,
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(6, 2, 6, 2),
            IsHitTestVisible = false
        };
        tag.Child = new TextBlock
        {
            Text = label,
            Foreground = Brushes.White,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold
        };
        Canvas.SetLeft(tag, x1);
        Canvas.SetTop(tag, y1 >= 24 ? y1 - 24 : y1 + 2);
        BoxCanvas.Children.Add(tag);
    }

    /// <summary>按多边形/旋转框顶点叠加描边（seg 多边形与 obb 四点统一走点集 Polygon）；标签定位在其外接框左上角。</summary>
    private void DrawPolygon(double[][] pts, string hex, string label)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        var points = new PointCollection(pts.Length);
        double minX = double.MaxValue, minY = double.MaxValue;
        foreach (var p in pts)
        {
            if (p.Length < 2) continue;
            double x = p[0], y = p[1];
            points.Add(new Point(x, y));
            if (x < minX) minX = x;
            if (y < minY) minY = y;
        }
        if (points.Count < 3) return;

        var poly = new Polygon
        {
            Points = points,
            Stroke = brush,
            StrokeThickness = 3,
            Fill = new SolidColorBrush(Color.FromArgb(40, brush.Color.R, brush.Color.G, brush.Color.B)),
            IsHitTestVisible = false
        };
        BoxCanvas.Children.Add(poly);

        var tag = new Border
        {
            Background = brush,
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(6, 2, 6, 2),
            IsHitTestVisible = false
        };
        tag.Child = new TextBlock
        {
            Text = label,
            Foreground = Brushes.White,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold
        };
        Canvas.SetLeft(tag, minX);
        Canvas.SetTop(tag, minY >= 24 ? minY - 24 : minY + 2);
        BoxCanvas.Children.Add(tag);
    }

    private void OpenInAnnotation_Click(object sender, RoutedEventArgs e)
    {
        // 评估窗注入的动作会执行主窗跳转并关闭评估窗（Owner 关闭会连带关闭本窗）；
        // 若未注入回调，则仅关闭本窗。
        if (_openInAnnotation != null)
            _openInAnnotation.Invoke(_error);
        else
            Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
