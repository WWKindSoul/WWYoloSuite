using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace WWYoloSuite;

/// <summary>
/// M6.5d 智能抠图（GrabCut）交互：拖矩形框住目标 → 后台 GrabCut 分割 → Overlay 预览轮廓 →
/// 分割完成（或右键/回车）弹出类别选择窗后提交 polygon；Esc/切工具清理。与颜色魔棒互补，适合平涂 + 清晰描边的卡通物体。
/// 像素读取复用魔棒的 Bgra32 缓存 <see cref="MainWindow.TryGetMagicWandPixels"/>。
/// </summary>
public partial class MainWindow
{
    private readonly List<Polygon> _grabCutPreviewPolys = new();
    private Rectangle? _grabCutRubber;
    private bool _grabCutBusy;
    private Point _grabCutStartCanvas;
    private Point _grabCutCurrentCanvas;
    private List<List<List<double>>>? _grabCutContours;
    private CancellationTokenSource? _grabCutCts;

    /// <summary>工具栏「智能抠图(G)」切换按钮。</summary>
    private void GrabCutToolToggle_Click(object sender, RoutedEventArgs e)
    {
        bool want = GrabCutToolToggle.IsChecked == true;

        if (want && _currentImagePath == null)
        {
            StatusTextBlock.Text = "请先在左侧文件列表中选择一张图片";
            GrabCutToolToggle.IsChecked = false;
            RectangleToolToggle.IsChecked = true;
            return;
        }

        if (want)
        {
            if (!_annotationMode) ToggleAnnotationMode();

            _annotationTool = AnnotationTool.GrabCut;
            RectangleToolToggle.IsChecked = false;
            PolygonToolToggle.IsChecked = false;
            QuadToolToggle.IsChecked = false;
            CircleToolToggle.IsChecked = false;
            RotationToolToggle.IsChecked = false;
            MagicWandToolToggle.IsChecked = false;

            CancelPolygonDrawing(silent: true);
            CancelCircleDrawing(silent: true);
            CancelRotationDrag(silent: true);
            CancelMagicWandDrawing(silent: true);
            MagicWandOptionsPanel.Visibility = Visibility.Collapsed;

            ImageCanvas.Cursor = Cursors.Cross;
            StatusTextBlock.Text = "智能抠图：在目标上拖一个矩形框住它，松开后自动分割并弹出标签选择；Esc 取消（G 键切换）";
        }
        else
        {
            SelectRectangleTool();
        }
    }

    /// <summary>智能抠图工具下鼠标按下：开始拖初始化矩形。</summary>
    private void StartGrabCutDrawing(Point canvasP)
    {
        if (_grabCutBusy)
        {
            StatusTextBlock.Text = "智能抠图正在分割，请稍候…";
            return;
        }
        if (!TryGetMagicWandPixels(out byte[] pixels, out int w, out int h))
        {
            StatusTextBlock.Text = "智能抠图：无法读取当前图片像素，请重新打开图片";
            return;
        }

        // 新一次拖框：作废上一次待确认结果与后台任务。
        _grabCutCts?.Cancel();
        _grabCutCts?.Dispose();
        _grabCutCts = null;
        _grabCutContours = null;
        ClearGrabCutPreview();
        RemoveGrabCutRubber();

        _selectedShape = null;
        RenderAnnotations();

        _grabCutStartCanvas = canvasP;
        _grabCutCurrentCanvas = canvasP;
        _dragMode = DragMode.GrabCutRect;
        AnnotationCanvas.CaptureMouse();

        _grabCutRubber = new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromRgb(255, 179, 0)),
            StrokeThickness = 1.5,
            StrokeDashArray = new DoubleCollection { 4, 3 },
            Fill = new SolidColorBrush(Color.FromArgb(30, 255, 179, 0)),
            IsHitTestVisible = false
        };
        OverlayCanvas.Children.Add(_grabCutRubber);
        UpdateGrabCutRubber();

        StatusTextBlock.Text = "智能抠图：拖动框住目标，松开开始分割；Esc 取消";
    }

    /// <summary>拖拽中更新橡皮筋矩形。</summary>
    private void UpdateGrabCutDrag(Point canvasP)
    {
        if (_dragMode != DragMode.GrabCutRect) return;
        _grabCutCurrentCanvas = canvasP;
        UpdateGrabCutRubber();
    }

    private void UpdateGrabCutRubber()
    {
        if (_grabCutRubber == null) return;
        double x = Math.Min(_grabCutStartCanvas.X, _grabCutCurrentCanvas.X);
        double y = Math.Min(_grabCutStartCanvas.Y, _grabCutCurrentCanvas.Y);
        double w = Math.Abs(_grabCutCurrentCanvas.X - _grabCutStartCanvas.X);
        double h = Math.Abs(_grabCutCurrentCanvas.Y - _grabCutStartCanvas.Y);
        Canvas.SetLeft(_grabCutRubber, x);
        Canvas.SetTop(_grabCutRubber, y);
        _grabCutRubber.Width = w;
        _grabCutRubber.Height = h;
    }

    /// <summary>左键松开：把画布矩形换算成图像像素，启动后台 GrabCut。</summary>
    private void FinishGrabCutDrag()
    {
        // 注意：MouseLeftButtonUp 处理器在调用本方法前已把 _dragMode 置为 None，
        // 这里不能再用 _dragMode == GrabCutRect 做守卫，否则会直接返回、橡皮筋不清理也不启动分割。
        _dragMode = DragMode.None;
        try { if (AnnotationCanvas.IsMouseCaptured) AnnotationCanvas.ReleaseMouseCapture(); } catch { }
        RemoveGrabCutRubber();

        double scale = _displayScale <= 0 ? 1.0 : _displayScale;
        double x1 = Math.Min(_grabCutStartCanvas.X, _grabCutCurrentCanvas.X) / scale;
        double y1 = Math.Min(_grabCutStartCanvas.Y, _grabCutCurrentCanvas.Y) / scale;
        double x2 = Math.Max(_grabCutStartCanvas.X, _grabCutCurrentCanvas.X) / scale;
        double y2 = Math.Max(_grabCutStartCanvas.Y, _grabCutCurrentCanvas.Y) / scale;
        int ix = (int)Math.Floor(x1);
        int iy = (int)Math.Floor(y1);
        int iw = (int)Math.Ceiling(x2 - x1);
        int ih = (int)Math.Ceiling(y2 - y1);

        if (iw < 3 || ih < 3)
        {
            StatusTextBlock.Text = "智能抠图：选区太小，请拖大一些";
            return;
        }

        _ = RunGrabCutSegmentAsync(ix, iy, iw, ih);
    }

    /// <summary>后台线程跑 GrabCut，完成后回 UI 线程渲染预览。</summary>
    private async Task RunGrabCutSegmentAsync(int x, int y, int w, int h)
    {
        if (!TryGetMagicWandPixels(out byte[] pixels, out int pw, out int ph))
        {
            StatusTextBlock.Text = "智能抠图：无法读取当前图片像素";
            return;
        }

        _grabCutBusy = true;
        _grabCutCts?.Cancel();
        _grabCutCts?.Dispose();
        var cts = new CancellationTokenSource();
        _grabCutCts = cts;
        CancellationToken token = cts.Token;
        StatusTextBlock.Text = "智能抠图：正在分割…";

        try
        {
            GrabCutResult result = await Task.Run(
                () => GrabCutSelector.SegmentRect(pixels, pw, ph, x, y, w, h, 5), token);

            if (token.IsCancellationRequested) return;

            _grabCutBusy = false;
            if (!result.Success)
            {
                _grabCutContours = null;
                ClearGrabCutPreview();
                StatusTextBlock.Text = $"智能抠图：{result.Error}";
                return;
            }

            _grabCutContours = result.Contours;
            RenderGrabCutPreview(result.Contours);
            StatusTextBlock.Text = $"智能抠图：分割出 {result.Contours.Count} 个区域（{result.ForegroundPixels} 像素），正在选择标签…";

            // 分割完成立即弹出标签选择（与多边形/圆形绘制完成一致）；取消则保留预览，可右键/回车重选。
            PromptGrabCutLabelAndCommit();
        }
        catch (OperationCanceledException)
        {
            // 切工具 / 重新拖框导致的取消，无需提示。
        }
        catch (Exception ex)
        {
            _grabCutBusy = false;
            StatusTextBlock.Text = $"智能抠图失败：{ex.Message}";
        }
    }

    /// <summary>把分割轮廓渲染为青色半透明预览多边形。</summary>
    private void RenderGrabCutPreview(List<List<List<double>>> contours)
    {
        ClearGrabCutPreview();
        double scale = _displayScale <= 0 ? 1.0 : _displayScale;

        foreach (List<List<double>> poly in contours)
        {
            var points = new PointCollection();
            foreach (List<double> pt in poly)
                points.Add(new Point(pt[0] * scale, pt[1] * scale));
            if (points.Count < 3) continue;

            var shape = new Polygon
            {
                Points = points,
                Stroke = new SolidColorBrush(Color.FromRgb(0, 200, 255)),
                StrokeThickness = 2,
                Fill = new SolidColorBrush(Color.FromArgb(110, 0, 200, 255)),
                IsHitTestVisible = false
            };
            OverlayCanvas.Children.Add(shape);
            _grabCutPreviewPolys.Add(shape);
        }
    }

    private void ClearGrabCutPreview()
    {
        foreach (Polygon poly in _grabCutPreviewPolys)
            OverlayCanvas.Children.Remove(poly);
        _grabCutPreviewPolys.Clear();
    }

    private void RemoveGrabCutRubber()
    {
        if (_grabCutRubber != null)
        {
            OverlayCanvas.Children.Remove(_grabCutRubber);
            _grabCutRubber = null;
        }
    }

    /// <summary>右键 / 回车确认：弹出类别选择窗，选定后把分割轮廓一次性提交为 polygon。</summary>
    private void CommitGrabCutSelection()
    {
        if (_grabCutBusy)
        {
            StatusTextBlock.Text = "智能抠图正在分割，请稍候…";
            return;
        }

        PromptGrabCutLabelAndCommit();
    }

    /// <summary>弹出类别选择窗并提交；用户取消时保留青色预览，便于再次确认或重新拖框。</summary>
    private void PromptGrabCutLabelAndCommit()
    {
        List<List<List<double>>>? contours = _grabCutContours;
        if (contours == null || contours.Count == 0)
        {
            StatusTextBlock.Text = "智能抠图：请先在目标上拖一个矩形框";
            return;
        }

        // 与多边形 / 圆形绘制完成一致：弹模态类别窗，默认高亮当前类别，可改选或输入新类别。
        string preselect = CurrentLabelComboBox.SelectedItem as string ?? "";
        var dlg = new ClassSelectWindow(_labelManager, preselect) { Owner = this };
        bool? result = dlg.ShowDialog();

        if (result != true || dlg.SelectedLabel.Length == 0)
        {
            // 取消提交：保留预览与轮廓，右键 / 回车可重新弹窗，或重新拖框覆盖、Esc 放弃。
            StatusTextBlock.Text = "已取消标签选择：右键/回车可重新选择标签，或重新拖框；Esc 放弃";
            return;
        }

        int count = CommitContoursAsPolygons(contours, dlg.SelectedLabel);
        ClearGrabCutSelection();
        StatusTextBlock.Text = $"已添加 {count} 个智能抠图多边形：{dlg.SelectedLabel}";
    }

    /// <summary>清空分割结果、预览与后台任务（提交后 / Esc / 切图时调用）。</summary>
    private void ClearGrabCutSelection()
    {
        _grabCutCts?.Cancel();
        _grabCutCts?.Dispose();
        _grabCutCts = null;
        _grabCutBusy = false;
        _grabCutContours = null;
        RemoveGrabCutRubber();
        ClearGrabCutPreview();
    }

    /// <summary>取消智能抠图拖拽 / 清空预览（切工具、切图、退出标注、Esc 时调用）。</summary>
    private void CancelGrabCutDrawing(bool silent)
    {
        bool wasActive = _grabCutBusy || _grabCutContours != null ||
                         _grabCutRubber != null || _grabCutPreviewPolys.Count > 0;

        ClearGrabCutSelection();

        if (_dragMode == DragMode.GrabCutRect)
        {
            _dragMode = DragMode.None;
            try { if (AnnotationCanvas.IsMouseCaptured) AnnotationCanvas.ReleaseMouseCapture(); } catch { }
        }

        if (!silent && wasActive)
            StatusTextBlock.Text = "已取消智能抠图";
    }

    /// <summary>
    /// 把图像像素坐标的外轮廓集合用当前类别一次性提交为 polygon（魔棒 / 智能抠图共用）。
    /// 返回新增形状数。
    /// </summary>
    private int CommitContoursAsPolygons(List<List<List<double>>> polygons, string label)
    {
        PushUndoSnapshot();

        AnnotationShape? last = null;
        foreach (List<List<double>> pixel in polygons)
        {
            double minX = double.MaxValue, minY = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue;
            foreach (List<double> pt in pixel)
            {
                minX = Math.Min(minX, pt[0]);
                minY = Math.Min(minY, pt[1]);
                maxX = Math.Max(maxX, pt[0]);
                maxY = Math.Max(maxY, pt[1]);
            }

            var shape = new AnnotationShape
            {
                Label = label,
                ShapeType = "polygon",
                PolygonPoints = pixel,
                X = minX,
                Y = minY,
                Width = Math.Max(1, maxX - minX),
                Height = Math.Max(1, maxY - minY)
            };
            _shapes.Add(shape);
            last = shape;
        }

        if (last != null)
            _selectedShape = last;

        RefreshLabelCombo();
        if (_labelManager.Contains(label))
            CurrentLabelComboBox.SelectedItem = label;

        RefreshLabelPanel();
        RefreshObjectPanel();
        RenderAnnotations();
        if (last != null) UpdateShapeInfo(last);
        UpdateShapeCount();
        UpdateCurrentLabelCaption();
        ScheduleAutoSave();

        return polygons.Count;
    }
}
