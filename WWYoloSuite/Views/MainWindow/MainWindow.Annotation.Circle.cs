using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace WWYoloSuite;

/// <summary>
/// M6.3b 圆形标注：拖拽绘制（圆心 + 半径）、Ellipse 橡皮筋预览、渲染、圆形命中与整体移动。
/// 半径手柄缩放编辑留待后续切片；本期支持绘制、选中、整体移动、方向键微调、删除与撤销。
/// </summary>
public partial class MainWindow
{
    /// <summary>圆形绘制橡皮筋预览（OverlayCanvas 上的椭圆）。</summary>
    private Ellipse? _circlePreview;

    /// <summary>工具栏「圆形(C)」切换按钮。</summary>
    private void CircleToolToggle_Click(object sender, RoutedEventArgs e)
    {
        bool wantCircle = CircleToolToggle.IsChecked == true;

        if (wantCircle && _currentImagePath == null)
        {
            StatusTextBlock.Text = "请先在左侧文件列表中选择一张图片";
            CircleToolToggle.IsChecked = false;
            RectangleToolToggle.IsChecked = true;
            return;
        }

        if (wantCircle)
        {
            if (!_annotationMode)
                ToggleAnnotationMode();

            _annotationTool = AnnotationTool.Circle;
            RectangleToolToggle.IsChecked = false;
            PolygonToolToggle.IsChecked = false;
            QuadToolToggle.IsChecked = false;
            RotationToolToggle.IsChecked = false;
            CancelPolygonDrawing(silent: true);
            CancelRotationDrag(silent: true);
            CancelMagicWandDrawing(silent: true);
            CancelGrabCutDrawing(silent: true);
            MagicWandOptionsPanel.Visibility = Visibility.Collapsed;
            EnsureCirclePreview();
            ImageCanvas.Cursor = Cursors.Cross;
            StatusTextBlock.Text = "圆形工具：空白处按住左键拖拽定圆心与半径，松开完成；Esc 取消";
        }
        else
        {
            SelectRectangleTool();
        }
    }

    private void EnsureCirclePreview()
    {
        if (_circlePreview != null) return;

        _circlePreview = new Ellipse
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0, 255, 0)),
            StrokeThickness = 1.8,
            Fill = new SolidColorBrush(Color.FromArgb(40, 0, 255, 0)),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        OverlayCanvas.Children.Add(_circlePreview);
    }

    private void StartCircleDrawing(Point p)
    {
        EnsureCirclePreview();
        _dragStart = p;
        _dragMode = DragMode.CircleDraw;
        if (_circlePreview != null)
        {
            _circlePreview.Visibility = Visibility.Visible;
            UpdateCircleDrawPreview(p);
        }
        AnnotationCanvas.CaptureMouse();
        UpdateCrosshair(p);
        StatusTextBlock.Text = "圆形：按住左键拖拽定圆心与半径，松开完成，Esc 取消";
    }

    private void UpdateCircleDrawPreview(Point p)
    {
        if (_circlePreview == null) return;

        double r = Math.Sqrt((p.X - _dragStart.X) * (p.X - _dragStart.X) +
                             (p.Y - _dragStart.Y) * (p.Y - _dragStart.Y));
        _circlePreview.Width = 2 * r;
        _circlePreview.Height = 2 * r;
        Canvas.SetLeft(_circlePreview, _dragStart.X - r);
        Canvas.SetTop(_circlePreview, _dragStart.Y - r);
    }

    /// <summary>取消未完成的圆形绘制并隐藏预览（不影响已进入 Move/Resize 的拖拽）。</summary>
    private void CancelCircleDrawing(bool silent)
    {
        bool wasActive = _dragMode == DragMode.CircleDraw ||
                         (_circlePreview != null && _circlePreview.Visibility == Visibility.Visible);

        if (_dragMode == DragMode.CircleDraw)
            _dragMode = DragMode.None;
        if (_circlePreview != null)
            _circlePreview.Visibility = Visibility.Collapsed;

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
            StatusTextBlock.Text = "已取消圆形绘制";
    }

    /// <summary>圆形拖拽结束：画布坐标转像素、弹类别框、创建 circle shape 并自动保存。</summary>
    private void FinishCircleDrawing(Point endCanvas)
    {
        double rCanvas = Math.Sqrt((endCanvas.X - _dragStart.X) * (endCanvas.X - _dragStart.X) +
                                   (endCanvas.Y - _dragStart.Y) * (endCanvas.Y - _dragStart.Y));
        _dragMode = DragMode.None;
        if (_circlePreview != null)
            _circlePreview.Visibility = Visibility.Collapsed;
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

        if (rCanvas < 3)
        {
            StatusTextBlock.Text = "圆形半径过小，已取消";
            RenderAnnotations();
            return;
        }

        double scale = _displayScale <= 0 ? 1.0 : _displayScale;
        double cx = _dragStart.X / scale;
        double cy = _dragStart.Y / scale;
        double r = rCanvas / scale;

        // 限制圆完整落在图片范围内
        double maxR = Math.Min(cx, cy);
        maxR = Math.Min(maxR, Math.Max(0, _imagePixelWidth - cx));
        maxR = Math.Min(maxR, Math.Max(0, _imagePixelHeight - cy));
        r = Math.Min(r, maxR);
        if (r < 2)
        {
            StatusTextBlock.Text = "圆形超出图片范围，已取消";
            RenderAnnotations();
            return;
        }

        string preselect = CurrentLabelComboBox.SelectedItem as string ?? "";
        var dlg = new ClassSelectWindow(_labelManager, preselect) { Owner = this };
        bool? result = dlg.ShowDialog();

        if (result != true || dlg.SelectedLabel.Length == 0)
        {
            StatusTextBlock.Text = "已取消圆形绘制";
            RenderAnnotations();
            return;
        }

        PushUndoSnapshot();

        var shape = new AnnotationShape
        {
            Label = dlg.SelectedLabel,
            ShapeType = "circle",
            PolygonPoints = new List<List<double>>
            {
                new() { cx, cy },
                new() { cx + r, cy }
            }
        };
        shape.EnsureBoundsFromCircle(cx, cy, r);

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

        StatusTextBlock.Text = $"已添加圆形：{shape.Label}（半径 {r:F0} px）";
    }

    /// <summary>构建圆形可视元素（Ellipse + 标签条）；选中态不建缩放手柄（半径编辑后续）。</summary>
    private ShapeVisual BuildCircleVisual(AnnotationShape shape, bool selected, double opacity, Color color)
    {
        Color strokeColor = selected ? DarkenForContrast(color) : color;
        byte fillAlpha = selected
            ? (_showMasks ? (byte)110 : (byte)56)
            : (_showMasks ? (byte)72 : (byte)0);

        var ellipse = new Ellipse
        {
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

        var visual = new ShapeVisual { Circle = ellipse, Label = text };
        AnnotationCanvas.Children.Add(ellipse);
        AnnotationCanvas.Children.Add(text);
        UpdateCircleVisual(shape, visual, color);
        return visual;
    }

    /// <summary>拖拽移动时刷新圆形 Ellipse 与标签位置。</summary>
    private void UpdateCircleVisual(AnnotationShape shape, ShapeVisual visual, Color color)
    {
        if (visual.Circle == null) return;

        double scale = _displayScale;
        double x = shape.X * scale;
        double y = shape.Y * scale;
        double w = shape.Width * scale;
        double h = shape.Height * scale;

        Canvas.SetLeft(visual.Circle, x);
        Canvas.SetTop(visual.Circle, y);
        visual.Circle.Width = w;
        visual.Circle.Height = h;

        visual.Label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double th = visual.Label.DesiredSize.Height;
        double ty = y - th - 1;
        if (ty < 0) ty = y + 1;
        Canvas.SetLeft(visual.Label, Math.Max(0, x));
        Canvas.SetTop(visual.Label, ty);
    }

    /// <summary>整体平移圆形：从拖拽开始快照平移圆心与圆周点，再按圆心重算外接正方形。</summary>
    private void UpdateCircleMove(Point p)
    {
        var s = _selectedShape;
        var origPoints = _dragOrigPolygonPoints;
        if (s?.PolygonPoints == null || origPoints == null || s.PolygonPoints.Count < 2) return;

        double dx = (p.X - _dragStart.X) / _displayScale;
        double dy = (p.Y - _dragStart.Y) / _displayScale;

        double nx = Math.Clamp(_dragOrigX + dx, 0, Math.Max(0, _imagePixelWidth - _dragOrigW));
        double ny = Math.Clamp(_dragOrigY + dy, 0, Math.Max(0, _imagePixelHeight - _dragOrigH));
        double shiftX = nx - _dragOrigX;
        double shiftY = ny - _dragOrigY;

        s.PolygonPoints = GeometryHelper.TranslatePoints(origPoints, shiftX, shiftY);
        double cx = s.PolygonPoints[0][0];
        double cy = s.PolygonPoints[0][1];
        double r = s.Width / 2.0;
        s.EnsureBoundsFromCircle(cx, cy, r);

        RefreshShapeVisual(s);
        UpdateShapeInfo(s);
    }

    /// <summary>方向键微调圆形位置（像素步长），同步平移圆心与圆周点。</summary>
    private void NudgeCircle(AnnotationShape s, double dx, double dy)
    {
        if (s.PolygonPoints == null || s.PolygonPoints.Count < 2) return;

        double nx = Math.Clamp(s.X + dx, 0, Math.Max(0, _imagePixelWidth - s.Width));
        double ny = Math.Clamp(s.Y + dy, 0, Math.Max(0, _imagePixelHeight - s.Height));
        double shiftX = nx - s.X;
        double shiftY = ny - s.Y;

        foreach (var pt in s.PolygonPoints)
        {
            pt[0] += shiftX;
            pt[1] += shiftY;
        }

        double cx = s.PolygonPoints[0][0];
        double cy = s.PolygonPoints[0][1];
        double r = s.Width / 2.0;
        s.EnsureBoundsFromCircle(cx, cy, r);
    }
}
