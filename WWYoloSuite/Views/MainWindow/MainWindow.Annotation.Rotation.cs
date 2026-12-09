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
/// M6.4 旋转框（rotation / OBB）：拖拽绘制轴对齐矩形后提交为 rotation（0°），
/// 选中后拖动框上方圆点绕中心旋转，标签条显示角度；支持整体移动、方向键微调、删除与撤销。
/// 旋转矩形的 4 个角点不支持自由顶点拖拽（避免破坏矩形语义），角度由专用手柄调整。
/// </summary>
public partial class MainWindow
{
    /// <summary>旋转拖拽开始时的 4 角点像素快照（用于整体移动 / 旋转重建，避免逐帧累加）。</summary>
    private List<List<double>>? _dragOrigRotationPoints;

    /// <summary>旋转拖拽开始时的矩形中心（像素，旋转过程中固定）。</summary>
    private Point _dragOrigRotationCenter;

    /// <summary>旋转拖拽开始时的角度（度）。</summary>
    private double _dragOrigAngleDegrees;

    /// <summary>旋转拖拽开始时鼠标相对中心的方位角（弧度）。</summary>
    private double _rotateStartPointerAngle;

    /// <summary>旋转矩形局部边长（像素，旋转不变）。</summary>
    private double _dragOrigRotW, _dragOrigRotH;

    /// <summary>工具栏「旋转框(O)」切换按钮。</summary>
    private void RotationToolToggle_Click(object sender, RoutedEventArgs e)
    {
        bool wantRotation = RotationToolToggle.IsChecked == true;

        if (wantRotation && _currentImagePath == null)
        {
            StatusTextBlock.Text = "请先在左侧文件列表中选择一张图片";
            _annotationTool = AnnotationTool.Rectangle;
            SyncAnnotationToolToggles();
            return;
        }

        if (wantRotation)
        {
            if (!_annotationMode)
                ToggleAnnotationMode();

            _annotationTool = AnnotationTool.Rotation;
            SyncAnnotationToolToggles();
            CancelPolygonDrawing(silent: true);
            CancelCircleDrawing(silent: true);
            CancelRotationDrag(silent: true);
            CancelMagicWandDrawing(silent: true);
            CancelGrabCutDrawing(silent: true);
            MagicWandOptionsPanel.Visibility = Visibility.Collapsed;
            ImageCanvas.Cursor = Cursors.Cross;
            StatusTextBlock.Text = "旋转框工具：空白处拖拽画矩形，松开后选中，拖动框上方圆点旋转；O 键切换";
        }
        else
        {
            SelectRectangleTool();
        }
    }

    /// <summary>取消进行中的旋转拖拽（切工具 / 退出标注时调用）。</summary>
    private void CancelRotationDrag(bool silent)
    {
        if (_dragMode == DragMode.Rotate)
            _dragMode = DragMode.None;
        _dragOrigRotationPoints = null;
        try
        {
            if (AnnotationCanvas.IsMouseCaptured)
                AnnotationCanvas.ReleaseMouseCapture();
        }
        catch
        {
            /* 捕获已释放时忽略 */
        }
        if (!silent)
            StatusTextBlock.Text = "已取消旋转";
    }

    /// <summary>计算旋转框手柄与上边中点的像素坐标。</summary>
    private static (double Hx, double Hy, double Ax, double Ay) GetRotationHandlePixel(AnnotationShape shape)
    {
        var pts = shape.PolygonPoints!;
        double cx = pts.Average(p => p[0]);
        double cy = pts.Average(p => p[1]);
        // 点 1→点 2 为矩形的高边（绘制时 0° 下为竖直边），半高用于定位「上边法线」
        double edgeH = Math.Sqrt(Math.Pow(pts[2][0] - pts[1][0], 2) + Math.Pow(pts[2][1] - pts[1][1], 2));
        double halfHeight = edgeH / 2.0;
        double angle = shape.AngleDegrees ?? 0;
        return AnnotationShape.RotationHandlePosition(cx, cy, halfHeight, angle, 22);
    }

    /// <summary>命中选中旋转框的旋转手柄返回 0，否则 -1（像素容差）。</summary>
    private int FindRotationHandleAt(Point canvasPoint)
    {
        if (_selectedShape?.IsRotation != true || _selectedShape.PolygonPoints is not { Count: >= 4 })
            return -1;

        double scale = _displayScale <= 0 ? 1.0 : _displayScale;
        double px = canvasPoint.X / scale;
        double py = canvasPoint.Y / scale;
        var (hx, hy, _, _) = GetRotationHandlePixel(_selectedShape);
        double tol = 8.0 / Math.Max(scale, 0.02);
        return (px - hx) * (px - hx) + (py - hy) * (py - hy) <= tol * tol ? 0 : -1;
    }

    /// <summary>鼠标按下旋转手柄：记录中心、初始角度、局部边长与起始方位角，进入 Rotate 拖拽。</summary>
    private void StartRotationDrag(Point p)
    {
        var s = _selectedShape;
        if (s?.PolygonPoints is not { Count: >= 4 }) return;

        _dragMode = DragMode.Rotate;
        _dragOrigRotationPoints = s.PolygonPoints.Select(pt => pt.ToList()).ToList();
        _dragOrigRotationCenter = new Point(
            s.PolygonPoints.Average(pt => pt[0]),
            s.PolygonPoints.Average(pt => pt[1]));
        _dragOrigAngleDegrees = s.AngleDegrees ?? 0;

        double edgeW = Math.Sqrt(Math.Pow(s.PolygonPoints[1][0] - s.PolygonPoints[0][0], 2) +
                                 Math.Pow(s.PolygonPoints[1][1] - s.PolygonPoints[0][1], 2));
        double edgeH = Math.Sqrt(Math.Pow(s.PolygonPoints[2][0] - s.PolygonPoints[1][0], 2) +
                                 Math.Pow(s.PolygonPoints[2][1] - s.PolygonPoints[1][1], 2));
        _dragOrigRotW = edgeW;
        _dragOrigRotH = edgeH;

        double scale = _displayScale <= 0 ? 1.0 : _displayScale;
        double px = p.X / scale, py = p.Y / scale;
        _rotateStartPointerAngle = Math.Atan2(py - _dragOrigRotationCenter.Y, px - _dragOrigRotationCenter.X);

        AnnotationCanvas.CaptureMouse();
        StatusTextBlock.Text = "旋转中：绕框中心拖动，松开完成";
    }

    /// <summary>旋转拖拽：按鼠标相对中心的角度增量，从局部矩形重建 4 角点（避免逐帧累加变形）。</summary>
    private void UpdateRotationDrag(Point p)
    {
        var s = _selectedShape;
        if (s?.PolygonPoints == null || _dragOrigRotationPoints == null) return;

        double scale = _displayScale <= 0 ? 1.0 : _displayScale;
        double px = p.X / scale, py = p.Y / scale;
        double curAngle = Math.Atan2(py - _dragOrigRotationCenter.Y, px - _dragOrigRotationCenter.X);
        double deltaDeg = (curAngle - _rotateStartPointerAngle) * 180.0 / Math.PI;
        double newTheta = AnnotationShape.NormalizeAngleDegrees(_dragOrigAngleDegrees + deltaDeg);

        double hw = _dragOrigRotW / 2.0;
        double hh = _dragOrigRotH / 2.0;
        var corners = AnnotationShape.RotatedRectangleCorners(
            _dragOrigRotationCenter.X, _dragOrigRotationCenter.Y, hw, hh, newTheta);

        s.PolygonPoints = corners;
        s.AngleDegrees = newTheta;
        s.EnsureBoundsFromPoints();

        RefreshShapeVisual(s);
        UpdateShapeInfo(s);
    }

    /// <summary>命中选中旋转框的四角缩放手柄返回角索引 0~3，否则 -1（像素容差）。</summary>
    private int FindRotationResizeHandleAt(Point canvasPoint)
    {
        if (_selectedShape?.IsRotation != true || _selectedShape.PolygonPoints is not { Count: >= 4 })
            return -1;

        double scale = _displayScale <= 0 ? 1.0 : _displayScale;
        double px = canvasPoint.X / scale;
        double py = canvasPoint.Y / scale;
        double tol = 9.0 / Math.Max(scale, 0.02);
        double tol2 = tol * tol;

        int best = -1;
        double bestD2 = tol2;
        for (int i = 0; i < 4; i++)
        {
            double dx = _selectedShape.PolygonPoints[i][0] - px;
            double dy = _selectedShape.PolygonPoints[i][1] - py;
            double d2 = dx * dx + dy * dy;
            if (d2 <= bestD2)
            {
                bestD2 = d2;
                best = i;
            }
        }
        return best;
    }

    /// <summary>旋转框四角缩放开始：记录中心、角度与外接框，进入 RotationResize。</summary>
    private void StartRotationResizeDrag(Point p)
    {
        var s = _selectedShape;
        if (s?.PolygonPoints is not { Count: >= 4 }) return;

        _dragMode = DragMode.RotationResize;
        _dragStart = p;
        _dragOrigRotationPoints = s.PolygonPoints.Select(pt => pt.ToList()).ToList();
        _dragOrigRotationCenter = new Point(
            s.PolygonPoints.Average(pt => pt[0]),
            s.PolygonPoints.Average(pt => pt[1]));
        _dragOrigAngleDegrees = s.AngleDegrees ?? 0;
        _dragOrigX = s.X;
        _dragOrigY = s.Y;
        _dragOrigW = s.Width;
        _dragOrigH = s.Height;
        AnnotationCanvas.CaptureMouse();
        StatusTextBlock.Text = "调整旋转框大小：拖动角点沿旋转轴缩放，角度保持不变";
    }

    /// <summary>四角缩放：中心固定，鼠标相对中心的局部坐标绝对值决定新半宽/半高，角度不变重建四角。</summary>
    private void UpdateRotationResize(Point p)
    {
        var s = _selectedShape;
        if (s?.PolygonPoints == null || _dragOrigRotationPoints == null) return;

        double scale = _displayScale <= 0 ? 1.0 : _displayScale;
        double px = p.X / scale;
        double py = p.Y / scale;
        double cx = _dragOrigRotationCenter.X;
        double cy = _dragOrigRotationCenter.Y;
        double theta = _dragOrigAngleDegrees;
        double rad = theta * Math.PI / 180.0;
        double cos = Math.Cos(rad), sin = Math.Sin(rad);

        double dx = px - cx;
        double dy = py - cy;
        // 逆旋转到局部坐标（与 RotatedRectangleCorners 正变换互逆）
        double lx = dx * cos + dy * sin;
        double ly = -dx * sin + dy * cos;

        const double minHalf = 3.0;
        double hw = Math.Max(minHalf, Math.Abs(lx));
        double hh = Math.Max(minHalf, Math.Abs(ly));

        s.PolygonPoints = AnnotationShape.RotatedRectangleCorners(cx, cy, hw, hh, theta);
        s.AngleDegrees = theta;
        s.EnsureBoundsFromPoints();

        RefreshShapeVisual(s);
        UpdateShapeInfo(s);
    }

    /// <summary>构建旋转框可视元素（Polygon + 标签条 + 选中时的旋转手柄与连线）。</summary>
    private ShapeVisual BuildRotationVisual(AnnotationShape shape, bool selected, double opacity, Color color)
    {
        double scale = _displayScale;
        var points = new PointCollection();
        foreach (var pt in shape.PolygonPoints!)
            points.Add(new Point(pt[0] * scale, pt[1] * scale));

        Color strokeColor = selected ? DarkenForContrast(color) : color;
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
            Tag = shape,
            Opacity = opacity
        };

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

        var visual = new ShapeVisual { Poly = poly, Label = text };
        AnnotationCanvas.Children.Add(poly);
        AnnotationCanvas.Children.Add(text);

        if (selected)
        {
            var line = new Line
            {
                Stroke = new SolidColorBrush(strokeColor),
                StrokeThickness = 1.4,
                IsHitTestVisible = false,
                Opacity = opacity
            };
            var handle = new Ellipse
            {
                Width = 12,
                Height = 12,
                Fill = Brushes.White,
                Stroke = new SolidColorBrush(strokeColor),
                StrokeThickness = 2,
                IsHitTestVisible = false,
                Opacity = opacity
            };
            visual.RotationHandleLine = line;
            visual.RotationHandle = handle;
            AnnotationCanvas.Children.Add(line);
            AnnotationCanvas.Children.Add(handle);

            // 四角缩放手柄（M7.3）
            for (int i = 0; i < 4; i++)
            {
                var cornerHandle = new Ellipse
                {
                    Width = 10,
                    Height = 10,
                    Fill = Brushes.White,
                    Stroke = new SolidColorBrush(strokeColor),
                    StrokeThickness = 2,
                    IsHitTestVisible = false,
                    Opacity = opacity
                };
                visual.RotationResizeHandles.Add(cornerHandle);
                AnnotationCanvas.Children.Add(cornerHandle);
            }
        }

        UpdateRotationVisual(shape, visual);
        return visual;
    }

    /// <summary>旋转 / 移动时刷新 Polygon 几何、标签与旋转手柄位置。</summary>
    private void UpdateRotationVisual(AnnotationShape shape, ShapeVisual visual)
    {
        if (visual.Poly == null || shape.PolygonPoints == null) return;

        double scale = _displayScale;
        var points = new PointCollection();
        foreach (var pt in shape.PolygonPoints)
            points.Add(new Point(pt[0] * scale, pt[1] * scale));
        visual.Poly.Points = points;

        double x = shape.X * scale;
        double y = shape.Y * scale;
        visual.Label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double th = visual.Label.DesiredSize.Height;
        double ty = y - th - 1;
        if (ty < 0) ty = y + 1;
        Canvas.SetLeft(visual.Label, Math.Max(0, x));
        Canvas.SetTop(visual.Label, ty);

        if (visual.RotationHandle != null && visual.RotationHandleLine != null)
        {
            var (hx, hy, ax, ay) = GetRotationHandlePixel(shape);
            visual.RotationHandleLine.X1 = ax * scale;
            visual.RotationHandleLine.Y1 = ay * scale;
            visual.RotationHandleLine.X2 = hx * scale;
            visual.RotationHandleLine.Y2 = hy * scale;
            Canvas.SetLeft(visual.RotationHandle, hx * scale - 6);
            Canvas.SetTop(visual.RotationHandle, hy * scale - 6);
        }

        // 四角缩放手柄跟随旋转后的 4 个角点
        for (int i = 0; i < visual.RotationResizeHandles.Count && i < shape.PolygonPoints.Count; i++)
        {
            var corner = visual.RotationResizeHandles[i];
            Canvas.SetLeft(corner, shape.PolygonPoints[i][0] * scale - 5);
            Canvas.SetTop(corner, shape.PolygonPoints[i][1] * scale - 5);
        }
    }

    /// <summary>整体平移旋转框：从快照平移 4 角点，角度保持不变，外接框同步。</summary>
    private void UpdateRotationMove(Point p)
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

        s.PolygonPoints = GeometryHelper.TranslatePoints(origPoints, shiftX, shiftY);
        s.EnsureBoundsFromPoints();

        RefreshShapeVisual(s);
        UpdateShapeInfo(s);
    }

    /// <summary>方向键微调旋转框位置（像素步长），同步平移 4 角点。</summary>
    private void NudgeRotation(AnnotationShape s, double dx, double dy)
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
        s.EnsureBoundsFromPoints();
    }
}
