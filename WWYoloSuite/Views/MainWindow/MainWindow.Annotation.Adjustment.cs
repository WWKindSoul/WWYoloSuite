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
/// 参考 X-AnyLabeling canvas_adjustment.py；所有视觉调整仅作用于标注画布的显示源，不修改磁盘原图。
/// M10：填充/亮度/对比度/网格为「每张图片临时生效」，切换图片即恢复默认，不持久化；
/// 审核状态三态按图片 JSON 持久化（由 Review.cs 同步），面板折叠态作为界面偏好持久化。
/// </summary>
public partial class MainWindow
{
    private bool _adjustmentReady;

    /// <summary>程序化重置滑块期间抑制 ValueChanged 事件，避免重复处理/写设置。</summary>
    private bool _resettingAdjustments;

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
        // 视觉调整为每张图片临时状态，启动时一律默认；仅折叠态从设置恢复。
        _fillOpacityFactor = 1.0;
        FillOpacitySlider.Value = 100;
        FillOpacityValueText.Text = "100%";

        BrightnessSlider.Value = 50;
        BrightnessValueText.Text = "1.00";
        ContrastSlider.Value = 50;
        ContrastValueText.Text = "1.00";

        _gridOpacity = 0;
        GridOpacitySlider.Value = 0;
        GridOpacityValueText.Text = "0%";
        _gridSpacing = 50;
        GridSpacingSlider.Value = 50;
        GridSpacingValueText.Text = "50px";
        _gridColor = "#FFFFFF";
        SelectGridColorCombo(_gridColor);
        _gridShowLabels = false;
        GridLabelsCheckBox.IsChecked = false;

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

    /// <summary>
    /// 切换图片时把画布视觉调整恢复为默认（仅当前图片临时生效）。
    /// 审核状态三态与面板折叠/展开不受影响：前者由 UpdateReviewApproveButton 按本图 JSON 同步，后者是界面偏好。
    /// </summary>
    private void ResetCanvasAdjustmentsForNewImage()
    {
        if (!_adjustmentReady) return;

        _resettingAdjustments = true;
        try
        {
            _fillOpacityFactor = 1.0;
            FillOpacitySlider.Value = 100;
            FillOpacityValueText.Text = "100%";

            BrightnessSlider.Value = 50;
            BrightnessValueText.Text = "1.00";
            ContrastSlider.Value = 50;
            ContrastValueText.Text = "1.00";

            _gridOpacity = 0;
            GridOpacitySlider.Value = 0;
            GridOpacityValueText.Text = "0%";
            _gridSpacing = 50;
            GridSpacingSlider.Value = 50;
            GridSpacingValueText.Text = "50px";
            _gridColor = "#FFFFFF";
            SelectGridColorCombo(_gridColor);
            _gridShowLabels = false;
            GridLabelsCheckBox.IsChecked = false;

            // 中性亮度/对比度：把显示源恢复为新图原始位图；网格关闭并清空。
            ApplyCanvasColorAdjustment();
            RenderGrid();
        }
        finally
        {
            _resettingAdjustments = false;
        }
    }

    // ---------------- 填充不透明度（相对默认填充浓度，仅当前图片） ----------------

    private void FillOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_adjustmentReady || _resettingAdjustments) return;
        _fillOpacityFactor = e.NewValue / 100.0;
        FillOpacityValueText.Text = $"{e.NewValue:0}%";
        RenderAnnotations();
    }

    private void FillOpacityResetButton_Click(object sender, RoutedEventArgs e) => FillOpacitySlider.Value = 100;

    // ---------------- 亮度 / 对比度（仅显示层，仅当前图片） ----------------

    private void BrightnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_adjustmentReady || _resettingAdjustments) return;
        BrightnessValueText.Text = (e.NewValue / 50.0).ToString("0.00");
        ScheduleColorAdjust();
    }

    private void BrightnessResetButton_Click(object sender, RoutedEventArgs e) => BrightnessSlider.Value = 50;

    private void ContrastSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_adjustmentReady || _resettingAdjustments) return;
        ContrastValueText.Text = (e.NewValue / 50.0).ToString("0.00");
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

    // ---------------- 图像网格（仅当前图片） ----------------

    private void GridOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_adjustmentReady || _resettingAdjustments) return;
        _gridOpacity = (int)Math.Round(e.NewValue);
        GridOpacityValueText.Text = $"{_gridOpacity}%";
        RenderGrid();
    }

    private void GridOpacityResetButton_Click(object sender, RoutedEventArgs e) => GridOpacitySlider.Value = 0;

    private void GridSpacingSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_adjustmentReady || _resettingAdjustments) return;
        _gridSpacing = (int)Math.Round(e.NewValue);
        GridSpacingValueText.Text = $"{_gridSpacing}px";
        RenderGrid();
    }

    private void GridColorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_adjustmentReady || _resettingAdjustments) return;
        if (GridColorComboBox.SelectedItem is ComboBoxItem item && item.Tag is string hex)
        {
            _gridColor = hex;
            RenderGrid();
        }
    }

    private void GridLabelsCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!_adjustmentReady || _resettingAdjustments) return;
        _gridShowLabels = GridLabelsCheckBox.IsChecked == true;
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
