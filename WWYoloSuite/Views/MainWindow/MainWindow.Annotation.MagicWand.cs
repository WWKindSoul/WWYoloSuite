using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace WWYoloSuite;

/// <summary>
/// M6.5 魔棒（连续颜色区域选择）：在目标颜色上按下左键播种，拖动调整容差（默认 15，灵敏度 3.0），
/// 松开把选区简化为多边形并走标准多边形提交链路（弹类别框 → polygon shape → 自动保存）；Esc 取消。
/// 像素与算法在 <see cref="MagicWandSelector"/>（纯 C# 零依赖），本文件只负责画布交互与预览。
/// </summary>
public partial class MainWindow
{
    /// <summary>魔棒选区预览（OverlayCanvas 上的青色半透明多边形）。</summary>
    private Polygon? _magicWandPreview;

    /// <summary>是否正在魔棒拖拽（按下到松开之间）。</summary>
    private bool _magicWandActive;

    /// <summary>种子点（图像像素坐标）。</summary>
    private Point? _magicWandSeedPixel;

    /// <summary>按下时的画布坐标，用于按拖动距离调整容差。</summary>
    private Point _magicWandStartCanvas;

    /// <summary>种子颜色到全图的加权距离缓存；拖动调容差时只重算洪水填充，不重复算距离。</summary>
    private double[]? _magicWandDistance;

    /// <summary>当前容差（0–255）。</summary>
    private int _magicWandThreshold = 15;

    /// <summary>最近一次预览的简化多边形（图像像素坐标），松开时提交。</summary>
    private List<List<double>>? _magicWandCurrentPixel;

    /// <summary>当前图片的像素缓存（Bgra32），同图重复播种不重复解码。</summary>
    private byte[]? _magicWandCachePixels;
    private string? _magicWandCachePath;
    private int _magicWandCacheW;
    private int _magicWandCacheH;

    /// <summary>工具栏「魔棒(M)」切换按钮。</summary>
    private void MagicWandToolToggle_Click(object sender, RoutedEventArgs e)
    {
        bool wantMagic = MagicWandToolToggle.IsChecked == true;

        if (wantMagic && _currentImagePath == null)
        {
            StatusTextBlock.Text = "请先在左侧文件列表中选择一张图片";
            MagicWandToolToggle.IsChecked = false;
            RectangleToolToggle.IsChecked = true;
            return;
        }

        if (wantMagic)
        {
            if (!_annotationMode)
                ToggleAnnotationMode();

            _annotationTool = AnnotationTool.MagicWand;
            RectangleToolToggle.IsChecked = false;
            PolygonToolToggle.IsChecked = false;
            QuadToolToggle.IsChecked = false;
            CircleToolToggle.IsChecked = false;
            RotationToolToggle.IsChecked = false;
            CancelPolygonDrawing(silent: true);
            CancelCircleDrawing(silent: true);
            CancelRotationDrag(silent: true);
            EnsureMagicWandPreview();
            ImageCanvas.Cursor = Cursors.Cross;
            StatusTextBlock.Text = "魔棒工具：在目标颜色区域按下左键，拖动调整容差，松开生成多边形；Esc 取消（M 键切换）";
        }
        else
        {
            SelectRectangleTool();
        }
    }

    private void EnsureMagicWandPreview()
    {
        if (_magicWandPreview != null) return;

        _magicWandPreview = new Polygon
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0, 200, 255)),
            StrokeThickness = 2,
            Fill = new SolidColorBrush(Color.FromArgb(70, 0, 200, 255)),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        OverlayCanvas.Children.Add(_magicWandPreview);
    }

    /// <summary>读取当前显示图片的 Bgra32 像素（同图缓存）；失败返回 false。</summary>
    private bool TryGetMagicWandPixels(out byte[] pixels, out int width, out int height)
    {
        pixels = Array.Empty<byte>();
        width = 0;
        height = 0;

        if (_currentImagePath == null || PreviewImage?.Source is not BitmapSource source)
            return false;

        if (_magicWandCachePixels != null &&
            string.Equals(_magicWandCachePath, _currentImagePath, StringComparison.OrdinalIgnoreCase) &&
            _magicWandCacheW == source.PixelWidth && _magicWandCacheH == source.PixelHeight)
        {
            pixels = _magicWandCachePixels;
            width = _magicWandCacheW;
            height = _magicWandCacheH;
            return true;
        }

        try
        {
            BitmapSource bmp = source;
            if (bmp.Format != PixelFormats.Bgra32)
            {
                var converted = new FormatConvertedBitmap();
                converted.BeginInit();
                converted.Source = bmp;
                converted.DestinationFormat = PixelFormats.Bgra32;
                converted.EndInit();
                converted.Freeze();
                bmp = converted;
            }

            int w = bmp.PixelWidth;
            int h = bmp.PixelHeight;
            int stride = w * 4;
            var buffer = new byte[stride * h];
            bmp.CopyPixels(buffer, stride, 0);

            _magicWandCachePixels = buffer;
            _magicWandCachePath = _currentImagePath;
            _magicWandCacheW = w;
            _magicWandCacheH = h;

            pixels = buffer;
            width = w;
            height = h;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>魔棒工具下鼠标按下：播种并开始拖拽调容差。</summary>
    private void StartMagicWandDrawing(Point canvasP)
    {
        if (!TryGetMagicWandPixels(out byte[] pixels, out int w, out int h))
        {
            StatusTextBlock.Text = "魔棒：无法读取当前图片像素，请重新打开图片";
            return;
        }

        double scale = _displayScale <= 0 ? 1.0 : _displayScale;
        int sx = (int)Math.Clamp(canvasP.X / scale, 0, w - 1);
        int sy = (int)Math.Clamp(canvasP.Y / scale, 0, h - 1);

        // 清除旧选中框，避免手柄干扰魔棒预览
        _selectedShape = null;
        RenderAnnotations();

        _magicWandSeedPixel = new Point(sx, sy);
        _magicWandStartCanvas = canvasP;
        _magicWandThreshold = 15;
        _magicWandDistance = MagicWandSelector.ComputeDistance(pixels, w, h, 4, true, sx, sy, 0.5);
        _magicWandCurrentPixel = null;
        _magicWandActive = true;

        EnsureMagicWandPreview();
        _dragMode = DragMode.MagicWand;
        AnnotationCanvas.CaptureMouse();

        UpdateMagicWandPreview(_magicWandThreshold);
        StatusTextBlock.Text = $"魔棒：容差 {_magicWandThreshold}，拖动调整容差，松开生成多边形，Esc 取消";
    }

    /// <summary>拖拽中按位移调整容差（图像像素位移 × 灵敏度 3.0），仅在阈值变化时重算。</summary>
    private void UpdateMagicWandDrag(Point canvasP)
    {
        if (!_magicWandActive || _magicWandDistance == null || _magicWandSeedPixel == null)
            return;

        double scale = _displayScale <= 0 ? 1.0 : _displayScale;
        double imageDrag = (canvasP - _magicWandStartCanvas).Length / scale;
        int threshold = Math.Clamp((int)Math.Round(15 + imageDrag * 3.0), 0, 255);

        if (threshold != _magicWandThreshold)
        {
            _magicWandThreshold = threshold;
            UpdateMagicWandPreview(threshold);
        }

        StatusTextBlock.Text = $"魔棒：容差 {_magicWandThreshold}，松开生成多边形，Esc 取消";
    }

    /// <summary>按当前容差做洪水填充 + 外轮廓 + DP 简化，刷新 Overlay 预览。</summary>
    private void UpdateMagicWandPreview(int threshold)
    {
        if (_magicWandDistance == null || _magicWandSeedPixel == null || _magicWandCacheW <= 0)
            return;

        int sx = (int)_magicWandSeedPixel.Value.X;
        int sy = (int)_magicWandSeedPixel.Value.Y;

        byte[] mask = MagicWandSelector.FloodFill(
            _magicWandDistance, _magicWandCacheW, _magicWandCacheH, sx, sy, threshold);
        List<(int X, int Y)> contour = MagicWandSelector.ExtractExternalContour(
            mask, _magicWandCacheW, _magicWandCacheH);

        if (contour.Count < 3)
        {
            _magicWandCurrentPixel = null;
            if (_magicWandPreview != null)
                _magicWandPreview.Visibility = Visibility.Collapsed;
            return;
        }

        List<(double X, double Y)> simplified = MagicWandSelector.SimplifyDouglasPeucker(contour, 0.5);
        if (simplified.Count < 3)
            simplified = contour.Select(p => ((double)p.X, (double)p.Y)).ToList();

        var pixel = simplified
            .Select(p => new List<double> { Math.Round(p.X, 3), Math.Round(p.Y, 3) })
            .ToList();
        _magicWandCurrentPixel = pixel;

        double scale = _displayScale <= 0 ? 1.0 : _displayScale;
        var points = new PointCollection();
        foreach (var pt in pixel)
            points.Add(new Point(pt[0] * scale, pt[1] * scale));

        EnsureMagicWandPreview();
        _magicWandPreview!.Points = points;
        _magicWandPreview.Visibility = Visibility.Visible;
    }

    /// <summary>松开鼠标：选区有效则提交为多边形，否则提示并清理。</summary>
    private void FinishMagicWandDrawing()
    {
        List<List<double>>? pixel = _magicWandCurrentPixel;

        _magicWandActive = false;
        _magicWandDistance = null;
        _magicWandSeedPixel = null;
        _magicWandCurrentPixel = null;
        if (_magicWandPreview != null)
            _magicWandPreview.Visibility = Visibility.Collapsed;

        if (pixel == null || pixel.Count < 3)
        {
            StatusTextBlock.Text = "魔棒：未选中足够的连续区域，请在目标颜色上按下并拖动增大容差";
            RenderAnnotations();
            return;
        }

        CommitMagicWandPolygon(pixel);
    }

    /// <summary>取消魔棒拖拽 / 隐藏预览（切工具、切图、退出标注、Esc 时调用）。</summary>
    private void CancelMagicWandDrawing(bool silent)
    {
        bool wasActive = _magicWandActive ||
                         (_magicWandPreview != null && _magicWandPreview.Visibility == Visibility.Visible);

        _magicWandActive = false;
        _magicWandDistance = null;
        _magicWandSeedPixel = null;
        _magicWandCurrentPixel = null;

        if (_magicWandPreview != null)
            _magicWandPreview.Visibility = Visibility.Collapsed;

        if (_dragMode == DragMode.MagicWand)
        {
            _dragMode = DragMode.None;
            try
            {
                if (AnnotationCanvas.IsMouseCaptured)
                    AnnotationCanvas.ReleaseMouseCapture();
            }
            catch
            {
                /* 捕获已释放时忽略 */
            }
        }

        if (!silent && wasActive)
            StatusTextBlock.Text = "已取消魔棒选择";
    }

    /// <summary>把魔棒选区（图像像素多边形）走标准提交链路：弹类别框 → polygon shape → 自动保存。</summary>
    private void CommitMagicWandPolygon(List<List<double>> pixel)
    {
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        foreach (var pt in pixel)
        {
            minX = Math.Min(minX, pt[0]);
            minY = Math.Min(minY, pt[1]);
            maxX = Math.Max(maxX, pt[0]);
            maxY = Math.Max(maxY, pt[1]);
        }

        HideOverlay();

        string preselect = CurrentLabelComboBox.SelectedItem as string ?? "";
        var dlg = new ClassSelectWindow(_labelManager, preselect) { Owner = this };
        bool? result = dlg.ShowDialog();

        if (result != true || dlg.SelectedLabel.Length == 0)
        {
            StatusTextBlock.Text = "已取消魔棒选区";
            RenderAnnotations();
            return;
        }

        PushUndoSnapshot();

        var shape = new AnnotationShape
        {
            Label = dlg.SelectedLabel,
            ShapeType = "polygon",
            PolygonPoints = pixel,
            X = minX,
            Y = minY,
            Width = Math.Max(1, maxX - minX),
            Height = Math.Max(1, maxY - minY)
        };

        _shapes.Add(shape);
        _selectedShape = shape;

        RefreshLabelCombo();
        if (_labelManager.Contains(dlg.SelectedLabel))
            CurrentLabelComboBox.SelectedItem = dlg.SelectedLabel;

        RefreshLabelPanel();
        RefreshObjectPanel();
        RenderAnnotations();
        UpdateShapeInfo(shape);
        UpdateShapeCount();
        UpdateCurrentLabelCaption();
        ScheduleAutoSave();

        StatusTextBlock.Text = $"已添加魔棒多边形：{shape.Label}（{pixel.Count} 个顶点）";
    }
}
