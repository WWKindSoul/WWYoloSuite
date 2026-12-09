using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using OpenCvSharp;

namespace WWYoloSuite;

/// <summary>
/// M9 画布调整浮层：填充不透明度、亮度、对比度、图像网格，以及审核状态三态的左下角胶囊。
/// 参考 X-AnyLabeling canvas_adjustment.py；所有调整仅作用于标注画布的显示源，不修改磁盘原图。
/// </summary>
public partial class MainWindow
{
    private bool _adjustmentReady;
    private double _fillOpacityFactor = 1.0;
    private int _gridOpacity;
    private int _gridSpacing = 50;
    private string _gridColor = "#FFFFFF";
    private bool _gridShowLabels;

    /// <summary>当前图片的原始显示源（亮度/对比度处理始终从它重新计算，避免累积）。</summary>
    private BitmapSource? _originalPreviewSource;
    private DateTime _lastColorApply = DateTime.MinValue;
    private DispatcherTimer? _colorAdjustTimer;

    // ---------------- 初始化 / 折叠 ----------------

    private void InitAdjustmentPanel()
    {
        _fillOpacityFactor = Math.Clamp(_settings.CanvasFillOpacity, 0.0, 1.0);
        FillOpacitySlider.Value = _fillOpacityFactor * 100.0;
        FillOpacityValueText.Text = $"{FillOpacitySlider.Value:0}%";

        BrightnessSlider.Value = Math.Clamp(_settings.CanvasBrightness, 0, 150);
        BrightnessValueText.Text = (BrightnessSlider.Value / 50.0).ToString("0.00");
        ContrastSlider.Value = Math.Clamp(_settings.CanvasContrast, 0, 150);
        ContrastValueText.Text = (ContrastSlider.Value / 50.0).ToString("0.00");

        _gridOpacity = Math.Clamp(_settings.GridOpacity, 0, 100);
        GridOpacitySlider.Value = _gridOpacity;
        GridOpacityValueText.Text = $"{_gridOpacity}%";
        _gridSpacing = Math.Clamp(_settings.GridSpacing, 20, 200);
        GridSpacingSlider.Value = _gridSpacing;
        GridSpacingValueText.Text = $"{_gridSpacing}px";
        _gridColor = string.IsNullOrWhiteSpace(_settings.GridColor) ? "#FFFFFF" : _settings.GridColor;
        SelectGridColorCombo(_gridColor);
        _gridShowLabels = _settings.GridShowLabels;
        GridLabelsCheckBox.IsChecked = _gridShowLabels;

        bool collapsed = _settings.AdjustmentPanelCollapsed;
        AdjustmentPanel.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        AdjustmentChip.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;

        _adjustmentReady = true;
    }

    private void SelectGridColorCombo(string hex)
    {
        foreach (var item in GridColorComboBox.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag?.ToString(), hex, StringComparison.OrdinalIgnoreCase))
            {
                GridColorComboBox.SelectedItem = item;
                return;
            }
        }
        GridColorComboBox.SelectedIndex = 0;
    }

    private void SetAdjustmentCollapsed(bool collapsed)
    {
        _settings.AdjustmentPanelCollapsed = collapsed;
        _settings.Save();
        AdjustmentPanel.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        AdjustmentChip.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AdjustmentCollapseButton_Click(object sender, RoutedEventArgs e) => SetAdjustmentCollapsed(true);

    private void AdjustmentChip_Click(object sender, RoutedEventArgs e) => SetAdjustmentCollapsed(false);

    // ---------------- 填充不透明度（相对默认填充浓度） ----------------

    private void FillOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_adjustmentReady) return;
        _fillOpacityFactor = e.NewValue / 100.0;
        FillOpacityValueText.Text = $"{e.NewValue:0}%";
        _settings.CanvasFillOpacity = _fillOpacityFactor;
        _settings.Save();
        RenderAnnotations();
    }

    private void FillOpacityResetButton_Click(object sender, RoutedEventArgs e) => FillOpacitySlider.Value = 100;

    // ---------------- 亮度 / 对比度（仅显示层） ----------------

    private void BrightnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_adjustmentReady) return;
        BrightnessValueText.Text = (e.NewValue / 50.0).ToString("0.00");
        _settings.CanvasBrightness = (int)Math.Round(e.NewValue);
        _settings.Save();
        ScheduleColorAdjust();
    }

    private void BrightnessResetButton_Click(object sender, RoutedEventArgs e) => BrightnessSlider.Value = 50;

    private void ContrastSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_adjustmentReady) return;
        ContrastValueText.Text = (e.NewValue / 50.0).ToString("0.00");
        _settings.CanvasContrast = (int)Math.Round(e.NewValue);
        _settings.Save();
        ScheduleColorAdjust();
    }

    private void ContrastResetButton_Click(object sender, RoutedEventArgs e) => ContrastSlider.Value = 50;

    /// <summary>拖动滑块时节流（约 33ms），尾部再补一次，避免大图逐像素卡顿。</summary>
    private void ScheduleColorAdjust()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastColorApply).TotalMilliseconds >= 33)
        {
            _lastColorApply = now;
            ApplyCanvasColorAdjustment();
            return;
        }

        _colorAdjustTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _colorAdjustTimer.Stop();
        _colorAdjustTimer.Tick -= ColorAdjustTimer_Tick;
        _colorAdjustTimer.Tick += ColorAdjustTimer_Tick;
        _colorAdjustTimer.Start();
    }

    private void ColorAdjustTimer_Tick(object? sender, EventArgs e)
    {
        _colorAdjustTimer!.Stop();
        _lastColorApply = DateTime.UtcNow;
        ApplyCanvasColorAdjustment();
    }

    /// <summary>按当前亮度/对比度处理标注画布显示源；中性值直通原图，不修改磁盘文件。</summary>
    private void ApplyCanvasColorAdjustment()
    {
        if (PreviewImage == null) return;

        if (_originalPreviewSource == null)
        {
            if (PreviewImage.Source is BitmapSource bs)
                _originalPreviewSource = bs;
            else
                return;
        }

        int brightness = (int)BrightnessSlider.Value;
        int contrast = (int)ContrastSlider.Value;
        if (brightness == 50 && contrast == 50)
        {
            PreviewImage.Source = _originalPreviewSource;
            return;
        }

        try
        {
            using var mat = BitmapSourceToBgrMat(_originalPreviewSource);
            double alpha = contrast / 50.0;
            double beta = (brightness - 50) / 50.0 * 128.0;
            using var dst = new Mat();
            mat.ConvertTo(dst, MatType.CV_8UC3, alpha, beta);
            PreviewImage.Source = MatToBitmapSourceBgr(dst);
        }
        catch (Exception ex)
        {
            App.LogError("ApplyCanvasColorAdjustment", ex);
            PreviewImage.Source = _originalPreviewSource;
        }
    }

    private static Mat BitmapSourceToBgrMat(BitmapSource source)
    {
        BitmapSource converted = source.Format == PixelFormats.Bgr24
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgr24, null, 0);
        converted.Freeze();

        int w = converted.PixelWidth;
        int h = converted.PixelHeight;
        int stride = w * 3;
        byte[] pixels = new byte[h * stride];
        converted.CopyPixels(pixels, stride, 0);

        var mat = new Mat(h, w, MatType.CV_8UC3);
        Marshal.Copy(pixels, 0, mat.Data, pixels.Length);
        return mat;
    }

    private static BitmapSource MatToBitmapSourceBgr(Mat mat)
    {
        int w = mat.Width;
        int h = mat.Height;
        int stride = (int)mat.Step();
        byte[] pixels = new byte[h * stride];
        Marshal.Copy(mat.Data, pixels, 0, pixels.Length);

        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr24, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }

    // ---------------- 图像网格 ----------------

    private void GridOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_adjustmentReady) return;
        _gridOpacity = (int)Math.Round(e.NewValue);
        GridOpacityValueText.Text = $"{_gridOpacity}%";
        _settings.GridOpacity = _gridOpacity;
        _settings.Save();
        RenderGrid();
    }

    private void GridOpacityResetButton_Click(object sender, RoutedEventArgs e) => GridOpacitySlider.Value = 0;

    private void GridSpacingSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_adjustmentReady) return;
        _gridSpacing = (int)Math.Round(e.NewValue);
        GridSpacingValueText.Text = $"{_gridSpacing}px";
        _settings.GridSpacing = _gridSpacing;
        _settings.Save();
        RenderGrid();
    }

    private void GridColorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_adjustmentReady) return;
        if (GridColorComboBox.SelectedItem is ComboBoxItem item && item.Tag is string hex)
        {
            _gridColor = hex;
            _settings.GridColor = hex;
            _settings.Save();
            RenderGrid();
        }
    }

    private void GridLabelsCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!_adjustmentReady) return;
        _gridShowLabels = GridLabelsCheckBox.IsChecked == true;
        _settings.GridShowLabels = _gridShowLabels;
        _settings.Save();
        RenderGrid();
    }

    /// <summary>在 GridCanvas 上按当前缩放绘制图像网格（显示坐标，随 ApplyZoom 重绘）。</summary>
    private void RenderGrid()
    {
        if (GridCanvas == null) return;
        GridCanvas.Children.Clear();

        if (_gridOpacity <= 0 || _imagePixelWidth <= 0 || _imagePixelHeight <= 0) return;

        double scale = _displayScale;
        double w = _imagePixelWidth * scale;
        double h = _imagePixelHeight * scale;
        double spacing = Math.Max(8, _gridSpacing * scale);

        byte alpha = (byte)Math.Clamp(_gridOpacity / 100.0 * 255.0, 0, 255);
        Color color;
        try
        {
            color = (Color)ColorConverter.ConvertFromString(_gridColor);
        }
        catch
        {
            color = Colors.White;
        }

        var brush = new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
        brush.Freeze();
        var labelBrush = new SolidColorBrush(Color.FromArgb(220, color.R, color.G, color.B));
        labelBrush.Freeze();
        var labelBg = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0));
        labelBg.Freeze();

        const int maxLines = 48;
        bool showLabels = _gridShowLabels && spacing >= 36;

        int vCount = 0;
        for (double x = spacing; x < w && vCount < maxLines; x += spacing, vCount++)
        {
            GridCanvas.Children.Add(new Line
            {
                X1 = x, Y1 = 0, X2 = x, Y2 = h,
                Stroke = brush, StrokeThickness = 1, IsHitTestVisible = false
            });
            if (showLabels)
            {
                var label = new TextBlock
                {
                    Text = Math.Round(x / scale).ToString(),
                    FontSize = 10, Foreground = labelBrush, Background = labelBg,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(label, x + 2);
                Canvas.SetTop(label, 2);
                GridCanvas.Children.Add(label);
            }
        }

        int hCount = 0;
        for (double y = spacing; y < h && hCount < maxLines; y += spacing, hCount++)
        {
            GridCanvas.Children.Add(new Line
            {
                X1 = 0, Y1 = y, X2 = w, Y2 = y,
                Stroke = brush, StrokeThickness = 1, IsHitTestVisible = false
            });
            if (showLabels)
            {
                var label = new TextBlock
                {
                    Text = Math.Round(y / scale).ToString(),
                    FontSize = 10, Foreground = labelBrush, Background = labelBg,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(label, 2);
                Canvas.SetTop(label, y + 1);
                GridCanvas.Children.Add(label);
            }
        }
    }

    // ---------------- 折叠胶囊上的审核状态 ----------------

    /// <summary>同步左下角折叠胶囊的状态色点与文案；status 为 null（无图）时显示未验收。</summary>
    private void UpdateAdjustmentChip(string? status)
    {
        if (AdjustmentChipText == null) return;

        string text;
        string hex;
        if (status == LabelmeIO.ReviewApproved)
        {
            text = "合格";
            hex = "#1E8E3E";
        }
        else if (status == LabelmeIO.ReviewFailed)
        {
            text = "不合格";
            hex = "#D13438";
        }
        else
        {
            text = "未验收";
            hex = "#B76E00";
        }

        AdjustmentChipText.Text = text;
        try
        {
            AdjustmentChipDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        }
        catch
        {
            AdjustmentChipDot.Fill = Brushes.Gray;
        }
    }
}
