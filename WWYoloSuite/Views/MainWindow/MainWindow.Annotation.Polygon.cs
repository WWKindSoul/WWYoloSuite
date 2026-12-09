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
        Polygon,
        Quadrilateral,
        Circle,
        Rotation,
        MagicWand,
        GrabCut,
        /// <summary>箭头选择/编辑工具：选中、移动、缩放、改顶点，不绘制新框。</summary>
        Select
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

    /// <summary>整体平移开始时多边形顶点的像素快照；拖拽中据此重算绝对位置，避免逐帧累加飞出。</summary>
    private List<List<double>>? _dragOrigPolygonPoints;

    /// <summary>工具栏「多边形(P)」切换按钮。</summary>
    private void PolygonToolToggle_Click(object sender, RoutedEventArgs e)
    {
        bool wantPolygon = PolygonToolToggle.IsChecked == true;

        if (wantPolygon && _currentImagePath == null)
        {
            StatusTextBlock.Text = "请先在左侧文件列表中选择一张图片";
            _annotationTool = AnnotationTool.Rectangle;
            SyncAnnotationToolToggles();
            return;
        }

        if (wantPolygon)
        {
            // 未开启标注模式时先开启（与「标注(W)」按钮一致）
            if (!_annotationMode)
                ToggleAnnotationMode();

            _annotationTool = AnnotationTool.Polygon;
            SyncAnnotationToolToggles();
            CancelPolygonDrawing(silent: true);
            CancelCircleDrawing(silent: true);
            CancelRotationDrag(silent: true);
            CancelMagicWandDrawing(silent: true);
            CancelGrabCutDrawing(silent: true);
            MagicWandOptionsPanel.Visibility = Visibility.Collapsed;
            EnsurePolygonPreview();
            ImageCanvas.Cursor = Cursors.Cross;
            StatusTextBlock.Text = "多边形工具：单击添加顶点，双击 / 回车 / 点击首点闭合（至少 3 点），Esc 取消，Backspace 撤销上一点";
        }
        else
        {
            SelectRectangleTool();
        }
    }

    /// <summary>工具栏「四边形(Q)」切换按钮：4 点自动闭合，复用多边形绘制/渲染/顶点编辑链路。</summary>
    private void QuadToolToggle_Click(object sender, RoutedEventArgs e)
    {
        bool wantQuad = QuadToolToggle.IsChecked == true;

        if (wantQuad && _currentImagePath == null)
        {
            StatusTextBlock.Text = "请先在左侧文件列表中选择一张图片";
            _annotationTool = AnnotationTool.Rectangle;
            SyncAnnotationToolToggles();
            return;
        }

        if (wantQuad)
        {
            if (!_annotationMode)
                ToggleAnnotationMode();

            _annotationTool = AnnotationTool.Quadrilateral;
            SyncAnnotationToolToggles();
            CancelPolygonDrawing(silent: true);
            CancelCircleDrawing(silent: true);
            CancelRotationDrag(silent: true);
            CancelMagicWandDrawing(silent: true);
            CancelGrabCutDrawing(silent: true);
            MagicWandOptionsPanel.Visibility = Visibility.Collapsed;
            EnsurePolygonPreview();
            ImageCanvas.Cursor = Cursors.Cross;
            StatusTextBlock.Text = "四边形工具：单击依次添加 4 个顶点，第 4 点自动闭合，Esc 取消，Backspace 撤点";
        }
        else
        {
            SelectRectangleTool();
        }
    }

    /// <summary>工具栏「矩形(R)」切换按钮（默认工具）；与多边形按钮手动互斥。</summary>
    private void RectangleToolToggle_Click(object sender, RoutedEventArgs e)
    {
        // 互斥组内点击已选中项时 ToggleButton 可能被点成 false，这里强制保持选中
        if (RectangleToolToggle.IsChecked != true)
            RectangleToolToggle.IsChecked = true;

        SelectRectangleTool();
    }

    /// <summary>切到矩形工具：进入标注模式、取消未完成多边形、同步按钮态与光标/状态提示。</summary>
    private void SelectRectangleTool()
    {
        if (!_annotationMode)
            ToggleAnnotationMode();

        _annotationTool = AnnotationTool.Rectangle;
        CancelPolygonDrawing(silent: true);
        CancelCircleDrawing(silent: true);
        CancelRotationDrag(silent: true);
        CancelMagicWandDrawing(silent: true);
        CancelGrabCutDrawing(silent: true);
        MagicWandOptionsPanel.Visibility = Visibility.Collapsed;
        SyncAnnotationToolToggles();
        ImageCanvas.Cursor = Cursors.Cross;
        StatusTextBlock.Text = "矩形工具：空白处拖拽画新框；点击已有框选中，拖控制点缩放，Delete 删除";
    }

    /// <summary>
    /// 按当前 <see cref="_annotationTool"/> 统一同步 7 个标注工具按钮的选中态，保证绘制工具唯一高亮（互斥）。
    /// 新增绘制工具时务必在此登记，避免各 Click 手工同步遗漏而出现多按钮同时激活。
    /// </summary>
    private void SyncAnnotationToolToggles()
    {
        RectangleToolToggle.IsChecked = _annotationTool == AnnotationTool.Rectangle;
        PolygonToolToggle.IsChecked = _annotationTool == AnnotationTool.Polygon;
        QuadToolToggle.IsChecked = _annotationTool == AnnotationTool.Quadrilateral;
        CircleToolToggle.IsChecked = _annotationTool == AnnotationTool.Circle;
        RotationToolToggle.IsChecked = _annotationTool == AnnotationTool.Rotation;
        MagicWandToolToggle.IsChecked = _annotationTool == AnnotationTool.MagicWand;
        GrabCutToolToggle.IsChecked = _annotationTool == AnnotationTool.GrabCut;
        SelectToolToggle.IsChecked = _annotationTool == AnnotationTool.Select;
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
        if (_annotationTool != AnnotationTool.Polygon && _annotationTool != AnnotationTool.Quadrilateral) return false;

        if (!_isDrawingPolygon)
        {
            StartPolygonDrawing(p);
            return true;
        }

        bool isQuad = _annotationTool == AnnotationTool.Quadrilateral;

        // 双击闭合（多边形：已确认顶点 ≥ 3；四边形靠第 4 点自动闭合，不响应双击）
        if (!isQuad && isDoubleClick && _polyCanvasPoints.Count >= 3)
        {
            FinishPolygonDrawing();
            return true;
        }

        // 点击首点闭合（多边形，容差 10 显示像素；四边形不使用首点闭合）
        if (!isQuad && _polyCanvasPoints.Count >= 3 && _polyFirstCanvasPoint is Point first &&
            (p - first).Length <= 10)
        {
            FinishPolygonDrawing();
            return true;
        }

        AddPolygonPoint(p);

        // 四边形：第 4 个顶点加入后自动闭合
        if (isQuad && _polyCanvasPoints.Count >= 4)
            FinishPolygonDrawing();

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
            {
                int minPoints = _annotationTool == AnnotationTool.Quadrilateral ? 4 : 3;
                if (_polyCanvasPoints.Count >= minPoints)
                    FinishPolygonDrawing();
                else
                    StatusTextBlock.Text = _annotationTool == AnnotationTool.Quadrilateral
                        ? "四边形需要 4 个顶点"
                        : "多边形至少需要 3 个顶点";
                return true;
            }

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
        bool isQuad = _annotationTool == AnnotationTool.Quadrilateral;
        int minPoints = isQuad ? 4 : 3;
        if (_polyCanvasPoints.Count < minPoints)
        {
            StatusTextBlock.Text = isQuad ? "四边形需要 4 个顶点" : "多边形至少需要 3 个顶点";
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
            StatusTextBlock.Text = isQuad ? "已取消四边形绘制" : "已取消多边形绘制";
            RenderAnnotations();
            return;
        }

        PushUndoSnapshot();

        var shape = new AnnotationShape
        {
            Label = dlg.SelectedLabel,
            ShapeType = isQuad ? "quadrilateral" : "polygon",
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

        StatusTextBlock.Text = $"已添加{(isQuad ? "四边形" : "多边形")}：{shape.Label}（{pixel.Count} 个顶点）";
    }

    /// <summary>构建多边形的画布可视元素（几何 + 标签 + 选中时的顶点手柄），并加入标注画布。</summary>
    private ShapeVisual BuildPolygonVisual(AnnotationShape shape, bool selected, double opacity, Color color)
    {
        double scale = _displayScale;
        var points = new PointCollection();
        foreach (var p in shape.PolygonPoints!)
            points.Add(new Point(p[0] * scale, p[1] * scale));

        Color strokeColor = selected ? DarkenForContrast(color) : color;
        // 填充浓度与矩形一致：开关开时未选中 28%、选中 43%；关闭时未选中透明、选中保留 22%
        byte fillAlpha = selected
            ? (_showMasks ? (byte)110 : (byte)56)
            : (_showMasks ? (byte)72 : (byte)0);
        fillAlpha = (byte)Math.Round(fillAlpha * _fillOpacityFactor);
        var poly = new Polygon
        {
            Points = points,
            Stroke = new SolidColorBrush(strokeColor),
            StrokeThickness = selected ? 3.5 : 1.8,
            Fill = fillAlpha > 0
                ? new SolidColorBrush(Color.FromArgb(fillAlpha, color.R, color.G, color.B))
                : Brushes.Transparent,
            IsHitTestVisible = false,
            Opacity = opacity,
            Tag = shape
        };
        AnnotationCanvas.Children.Add(poly);

        // 标签贴在外接框左上角：白字 + 半透明底板，开启置信度时类别名后追加分数
        double x = shape.X * scale;
        double y = shape.Y * scale;
        Color plateColor = DarkenForContrast(color);
        var text = new TextBlock
        {
            Text = shape.FormatLabelText(_showScores),
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromArgb(selected ? (byte)235 : (byte)175, plateColor.R, plateColor.G, plateColor.B)),
            Padding = new Thickness(4, 1, 4, 1),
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

        var visual = new ShapeVisual { Poly = poly, Label = text };

        if (selected)
        {
            // 包围盒 8 手柄（M7.4）先建，顶点圆点后建以保持在上层；命中时顶点优先
            CreateHandles(shape, visual, color);

            foreach (var p in shape.PolygonPoints!)
            {
                var handle = new Ellipse
                {
                    Width = 9,
                    Height = 9,
                    Fill = Brushes.White,
                    Stroke = new SolidColorBrush(color),
                    StrokeThickness = 2,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(handle, p[0] * scale - 4.5);
                Canvas.SetTop(handle, p[1] * scale - 4.5);
                visual.PolyHandles.Add(handle);
                AnnotationCanvas.Children.Add(handle);
            }
        }

        return visual;
    }

    /// <summary>拖拽过程中按当前顶点刷新多边形几何、标签与顶点手柄位置。</summary>
    private void UpdatePolygonVisual(AnnotationShape shape, ShapeVisual visual, Color color)
    {
        if (visual.Poly == null || shape.PolygonPoints == null) return;

        double scale = _displayScale;
        var points = new PointCollection();
        foreach (var p in shape.PolygonPoints)
            points.Add(new Point(p[0] * scale, p[1] * scale));
        visual.Poly.Points = points;

        double x = shape.X * scale;
        double y = shape.Y * scale;
        visual.Label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double th = visual.Label.DesiredSize.Height;
        double ty = y - th - 1;
        if (ty < 0) ty = y + 1;
        Canvas.SetLeft(visual.Label, Math.Max(0, x));
        Canvas.SetTop(visual.Label, ty);

        for (int i = 0; i < visual.PolyHandles.Count && i < shape.PolygonPoints.Count; i++)
        {
            var h = visual.PolyHandles[i];
            Canvas.SetLeft(h, shape.PolygonPoints[i][0] * scale - 4.5);
            Canvas.SetTop(h, shape.PolygonPoints[i][1] * scale - 4.5);
        }

        // 包围盒 8 手柄跟随外接框（M7.4）
        double bw = shape.Width * scale;
        double bh = shape.Height * scale;
        for (int i = 0; i < visual.Handles.Count && i < HandleFactors.Length; i++)
        {
            var (fx, fy) = HandleFactors[i];
            var boxHandle = visual.Handles[i];
            boxHandle.Width = 9;
            boxHandle.Height = 9;
            boxHandle.Fill = Brushes.White;
            boxHandle.Stroke = new SolidColorBrush(color);
            boxHandle.StrokeThickness = 2;
            Canvas.SetLeft(boxHandle, x + fx * bw - 4.5);
            Canvas.SetTop(boxHandle, y + fy * bh - 4.5);
        }
    }

    /// <summary>命中选中多边形的某个顶点手柄，返回顶点索引；未命中返回 -1。</summary>
    private int FindPolygonVertexAt(Point canvasPoint)
    {
        if (_selectedShape?.HasPolygonGeometry != true || _selectedShape.PolygonPoints == null)
            return -1;

        double px = canvasPoint.X / _displayScale;
        double py = canvasPoint.Y / _displayScale;
        double tol = 7.0 / Math.Max(_displayScale, 0.02);
        var pts = _selectedShape.PolygonPoints;

        for (int i = 0; i < pts.Count; i++)
        {
            if (Math.Abs(px - pts[i][0]) <= tol && Math.Abs(py - pts[i][1]) <= tol)
                return i;
        }
        return -1;
    }

    /// <summary>拖拽多边形顶点：顶点跟随鼠标（像素坐标，限制在图片内），并重算外接框。</summary>
    private void UpdatePolygonVertex(Point p)
    {
        var s = _selectedShape;
        if (s?.PolygonPoints == null || _polyVertexIndex < 0 || _polyVertexIndex >= s.PolygonPoints.Count)
            return;

        double px = Math.Clamp(p.X / _displayScale, 0, Math.Max(0, _imagePixelWidth));
        double py = Math.Clamp(p.Y / _displayScale, 0, Math.Max(0, _imagePixelHeight));
        s.PolygonPoints[_polyVertexIndex] = new List<double> { px, py };
        s.EnsureBoundsFromPolygon();

        RefreshShapeVisual(s);
        UpdateShapeInfo(s);
    }

    /// <summary>多边形/四边形包围盒整体缩放：按手柄算出目标包围盒，把原始顶点归一化仿射映射进去（M7.4）。</summary>
    private void UpdatePolygonResize(Point p)
    {
        var s = _selectedShape;
        if (s?.PolygonPoints == null || _dragOrigPolygonPoints == null || _resizeHandle < 0) return;

        double px = p.X / _displayScale;
        double py = p.Y / _displayScale;

        double left = _dragOrigX;
        double top = _dragOrigY;
        double right = _dragOrigX + _dragOrigW;
        double bottom = _dragOrigY + _dragOrigH;

        switch (_resizeHandle)
        {
            case 0: left = px; top = py; break;      // 左上
            case 1: top = py; break;                 // 上
            case 2: right = px; top = py; break;      // 右上
            case 3: right = px; break;               // 右
            case 4: right = px; bottom = py; break;  // 右下
            case 5: bottom = py; break;              // 下
            case 6: left = px; bottom = py; break;   // 左下
            case 7: left = px; break;                // 左
        }

        double newX = Math.Min(left, right);
        double newY = Math.Min(top, bottom);
        double newW = Math.Max(2.0, Math.Abs(right - left));
        double newH = Math.Max(2.0, Math.Abs(bottom - top));
        newX = Math.Clamp(newX, 0, Math.Max(0, _imagePixelWidth - newW));
        newY = Math.Clamp(newY, 0, Math.Max(0, _imagePixelHeight - newH));

        double origW = Math.Max(_dragOrigW, 1e-6);
        double origH = Math.Max(_dragOrigH, 1e-6);
        var mapped = new List<List<double>>(_dragOrigPolygonPoints.Count);
        foreach (var pt in _dragOrigPolygonPoints)
        {
            double nx = (pt[0] - _dragOrigX) / origW;
            double ny = (pt[1] - _dragOrigY) / origH;
            mapped.Add(new List<double>
            {
                newX + nx * newW,
                newY + ny * newH
            });
        }

        s.PolygonPoints = mapped;
        s.EnsureBoundsFromPoints();

        RefreshShapeVisual(s);
        UpdateShapeInfo(s);
    }

    /// <summary>整体平移多边形：按拖拽增量移动全部顶点，并把外接框限制在图片内。</summary>
    private void UpdatePolygonMove(Point p)
    {
        var s = _selectedShape;
        var origPoints = _dragOrigPolygonPoints;
        if (s?.PolygonPoints == null || origPoints == null) return;

        double dx = (p.X - _dragStart.X) / _displayScale;
        double dy = (p.Y - _dragStart.Y) / _displayScale;

        double nx = Math.Clamp(_dragOrigX + dx, 0, Math.Max(0, _imagePixelWidth - _dragOrigW));
        double ny = Math.Clamp(_dragOrigY + dy, 0, Math.Max(0, _imagePixelHeight - _dragOrigH));

        double shiftX = nx - _dragOrigX;
        double shiftY = ny - _dragOrigY;

        // 始终从拖拽开始时的顶点快照平移到绝对位置；不能在当前顶点上累加，否则逐帧叠加导致飞出
        s.PolygonPoints = GeometryHelper.TranslatePoints(origPoints, shiftX, shiftY);
        s.X = nx;
        s.Y = ny;

        RefreshShapeVisual(s);
        UpdateShapeInfo(s);
    }

    /// <summary>方向键微调多边形整体位置（像素步长），外接框限制在图片内。</summary>
    private void NudgePolygon(AnnotationShape s, double dx, double dy)
    {
        if (s.PolygonPoints == null) return;

        double nx = Math.Clamp(s.X + dx, 0, Math.Max(0, _imagePixelWidth - s.Width));
        double ny = Math.Clamp(s.Y + dy, 0, Math.Max(0, _imagePixelHeight - s.Height));
        double shiftX = nx - s.X;
        double shiftY = ny - s.Y;

        foreach (var pt in s.PolygonPoints)
        {
            pt[0] += shiftX;
            pt[1] += shiftY;
        }
        s.X = nx;
        s.Y = ny;
    }
}
