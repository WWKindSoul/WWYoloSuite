using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace WWYoloSuite;

/// <summary>
/// M4.2a 多边形标注：工具切换、多点点击绘制、橡皮筋预览、闭合提交与画布渲染。
/// 顶点编辑（拖拽 / 平移 / 缩放）在 M4.2b 实现；本切片多边形仅支持绘制、选中高亮、删除与撤销。
/// </summary>
public partial class MainWindow
{
    /// <summary>标注形状工具：矩形（默认）或多边形。</summary>
    private enum AnnotationTool
    {
        Rectangle,
        Polygon
    }

    private AnnotationTool _annotationTool = AnnotationTool.Rectangle;

    /// <summary>是否正在绘制一个未闭合的多边形。</summary>
    private bool _isDrawingPolygon;

    /// <summary>当前未闭合多边形已确认的顶点（画布显示 DIP 坐标）。</summary>
    private readonly List<Point> _polyCanvasPoints = new();

    /// <summary>多边形绘制预览（OverlayCanvas 上的绿色半透明多边形，含跟随鼠标的临时点）。</summary>
    private Polygon? _polyPreview;

    /// <summary>第一个顶点（画布坐标），用于「点击首点闭合」判定。</summary>
    private Point? _polyFirstCanvasPoint;

    /// <summary>工具栏「多边形(P)」切换按钮。</summary>
    private void PolygonToolToggle_Click(object sender, RoutedEventArgs e)
    {
        bool wantPolygon = PolygonToolToggle.IsChecked == true;

        if (wantPolygon && _currentImagePath == null)
        {
            StatusTextBlock.Text = "请先在左侧文件列表中选择一张图片";
            PolygonToolToggle.IsChecked = false;
            return;
        }

        if (wantPolygon)
        {
            // 未开启标注模式时先开启（与「标注(W)」按钮一致）
            if (!_annotationMode)
                ToggleAnnotationMode();

            _annotationTool = AnnotationTool.Polygon;
            CancelPolygonDrawing(silent: true);
            EnsurePolygonPreview();
            ImageCanvas.Cursor = Cursors.Cross;
            StatusTextBlock.Text = "多边形工具：单击添加顶点，双击 / 回车 / 点击首点闭合（至少 3 点），Esc 取消，Backspace 撤销上一点";
        }
        else
        {
            _annotationTool = AnnotationTool.Rectangle;
            CancelPolygonDrawing(silent: true);
            ImageCanvas.Cursor = _annotationMode ? Cursors.Cross : Cursors.Arrow;
            StatusTextBlock.Text = "矩形工具：空白处拖拽画新框";
        }
    }

    private void EnsurePolygonPreview()
    {
        if (_polyPreview != null) return;

        _polyPreview = new Polygon
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0, 255, 0)),
            StrokeThickness = 1.8,
            Fill = new SolidColorBrush(Color.FromArgb(40, 0, 255, 0)),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        OverlayCanvas.Children.Add(_polyPreview);
    }

    private void StartPolygonDrawing(Point p)
    {
        EnsurePolygonPreview();
        _isDrawingPolygon = true;
        _polyCanvasPoints.Clear();
        _polyFirstCanvasPoint = p;
        _polyCanvasPoints.Add(p);
        AnnotationCanvas.CaptureMouse();
        UpdatePolygonPreview(p);
        StatusTextBlock.Text = "多边形：继续单击添加顶点，双击 / 回车闭合，Esc 取消";
    }

    private void AddPolygonPoint(Point p)
    {
        if (!_isDrawingPolygon) return;
        _polyCanvasPoints.Add(p);
        UpdatePolygonPreview(p);
    }

    private void HandlePolygonMouseMove(Point p)
    {
        if (_isDrawingPolygon)
            UpdatePolygonPreview(p);
    }

    /// <summary>用已确认顶点 + 当前鼠标位置（橡皮筋临时点）刷新预览。</summary>
    private void UpdatePolygonPreview(Point mouse)
    {
        if (_polyPreview == null) return;

        var pts = new PointCollection(_polyCanvasPoints);
        if (_isDrawingPolygon)
            pts.Add(mouse);

        _polyPreview.Points = pts;
        _polyPreview.Visibility = Visibility.Visible;
    }

    /// <summary>多边形绘制中的鼠标按下处理；返回 true 表示已消费该事件。</summary>
    private bool HandlePolygonMouseDown(Point p, bool isDoubleClick)
    {
        if (_annotationTool != AnnotationTool.Polygon) return false;

        if (!_isDrawingPolygon)
        {
            StartPolygonDrawing(p);
            return true;
        }

        // 双击闭合（已确认顶点 ≥ 3）
        if (isDoubleClick && _polyCanvasPoints.Count >= 3)
        {
            FinishPolygonDrawing();
            return true;
        }

        // 点击首点闭合（容差 10 显示像素）
        if (_polyCanvasPoints.Count >= 3 && _polyFirstCanvasPoint is Point first &&
            (p - first).Length <= 10)
        {
            FinishPolygonDrawing();
            return true;
        }

        AddPolygonPoint(p);
        return true;
    }

    /// <summary>多边形绘制中的键盘快捷键；返回 true 表示已消费。</summary>
    private bool HandlePolygonKeyDown(Key key)
    {
        if (!_isDrawingPolygon) return false;

        switch (key)
        {
            case Key.Enter:
            case Key.Space:
                if (_polyCanvasPoints.Count >= 3)
                    FinishPolygonDrawing();
                else
                    StatusTextBlock.Text = "多边形至少需要 3 个顶点";
                return true;

            case Key.Escape:
                CancelPolygonDrawing(silent: false);
                return true;

            case Key.Back:
            case Key.Delete:
                if (_polyCanvasPoints.Count > 1)
                {
                    _polyCanvasPoints.RemoveAt(_polyCanvasPoints.Count - 1);
                    _polyFirstCanvasPoint = _polyCanvasPoints[0];
                    UpdatePolygonPreview(_polyCanvasPoints[^1]);
                }
                return true;
        }

        return false;
    }

    /// <summary>取消未完成的多边形绘制并隐藏预览。</summary>
    private void CancelPolygonDrawing(bool silent)
    {
        bool wasActive = _isDrawingPolygon || _polyPreview != null && _polyPreview.Visibility == Visibility.Visible;

        _isDrawingPolygon = false;
        _polyCanvasPoints.Clear();
        _polyFirstCanvasPoint = null;

        if (_polyPreview != null)
            _polyPreview.Visibility = Visibility.Collapsed;

        try
        {
            if (AnnotationCanvas.IsMouseCaptured)
                AnnotationCanvas.ReleaseMouseCapture();
        }
        catch
        {
            /* 捕获已释放时忽略 */
        }

        if (!silent && wasActive)
            StatusTextBlock.Text = "已取消多边形绘制";
    }

    /// <summary>闭合多边形：画布坐标转像素、弹类别框、创建 polygon shape 并自动保存。</summary>
    private void FinishPolygonDrawing()
    {
        if (_polyCanvasPoints.Count < 3)
        {
            StatusTextBlock.Text = "多边形至少需要 3 个顶点";
            return;
        }

        double scale = _displayScale <= 0 ? 1.0 : _displayScale;
        var pixel = new List<List<double>>();
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;

        foreach (Point pt in _polyCanvasPoints)
        {
            double x = Math.Clamp(pt.X / scale, 0, Math.Max(0, _imagePixelWidth));
            double y = Math.Clamp(pt.Y / scale, 0, Math.Max(0, _imagePixelHeight));
            pixel.Add(new List<double> { x, y });
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }

        // 先清理绘制状态与预览，再弹模态类别框
        _isDrawingPolygon = false;
        _polyCanvasPoints.Clear();
        _polyFirstCanvasPoint = null;
        if (_polyPreview != null)
            _polyPreview.Visibility = Visibility.Collapsed;
        try
        {
            if (AnnotationCanvas.IsMouseCaptured)
                AnnotationCanvas.ReleaseMouseCapture();
        }
        catch
        {
            /* 忽略 */
        }

        HideOverlay();

        string preselect = CurrentLabelComboBox.SelectedItem as string ?? "";
        var dlg = new ClassSelectWindow(_labelManager, preselect) { Owner = this };
        bool? result = dlg.ShowDialog();

        if (result != true || dlg.SelectedLabel.Length == 0)
        {
            StatusTextBlock.Text = "已取消多边形绘制";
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

        StatusTextBlock.Text = $"已添加多边形：{shape.Label}（{pixel.Count} 个顶点）";
    }

    /// <summary>在标注画布上渲染一个已保存的多边形（像素坐标 × 缩放）。</summary>
    private void RenderPolygonShape(AnnotationShape shape, bool selected, double opacity, Color color)
    {
        if (shape.PolygonPoints is not { Count: >= 3 }) return;

        double scale = _displayScale;
        var points = new PointCollection();
        foreach (var p in shape.PolygonPoints)
            points.Add(new Point(p[0] * scale, p[1] * scale));

        Color strokeColor = selected ? DarkenForContrast(color) : color;
        var poly = new Polygon
        {
            Points = points,
            Stroke = new SolidColorBrush(strokeColor),
            StrokeThickness = selected ? 3.5 : 1.8,
            Fill = selected
                ? new SolidColorBrush(Color.FromArgb(48, color.R, color.G, color.B))
                : new SolidColorBrush(Color.FromArgb(28, color.R, color.G, color.B)),
            IsHitTestVisible = false,
            Opacity = opacity,
            Tag = shape
        };
        AnnotationCanvas.Children.Add(poly);

        // 标签贴在外接框左上角（与矩形标签一致的选中样式）
        double x = shape.X * scale;
        double y = shape.Y * scale;
        Color plateColor = DarkenForContrast(color);
        var text = new TextBlock
        {
            Text = shape.Label,
            Foreground = selected ? Brushes.White : new SolidColorBrush(color),
            Background = selected
                ? new SolidColorBrush(Color.FromArgb(235, plateColor.R, plateColor.G, plateColor.B))
                : null,
            Padding = selected ? new Thickness(4, 1, 4, 1) : new Thickness(0),
            FontSize = selected ? 13 : 12,
            FontWeight = selected ? FontWeights.Bold : FontWeights.SemiBold,
            IsHitTestVisible = false,
            Opacity = opacity
        };
        text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double ty = y - text.DesiredSize.Height - 1;
        if (ty < 0) ty = y + 1;
        Canvas.SetLeft(text, Math.Max(0, x));
        Canvas.SetTop(text, ty);
        AnnotationCanvas.Children.Add(text);
    }
}
