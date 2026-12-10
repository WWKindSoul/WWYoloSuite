using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace WWYoloSuite;

/// <summary>
/// 图片标注功能：在图片上拖拽绘制矩形框、指定标签类别，
/// 可保存为 Labelme JSON 与 YOLO txt 两种格式。
/// </summary>
public partial class MainWindow
{
    /// <summary>标签（类别）管理器。</summary>
    private readonly LabelManager _labelManager = new();

    /// <summary>当前图片的全部标注框（图片原始像素坐标）。</summary>
    private readonly List<AnnotationShape> _shapes = new();

    /// <summary>当前选中的标注框。</summary>
    private AnnotationShape? _selectedShape;

    /// <summary>是否处于标注模式。</summary>
    private bool _annotationMode;

    /// <summary>当前显示比例：显示 DIP 尺寸 / 图片像素尺寸。</summary>
    private double _displayScale = 1.0;

    /// <summary>当前图片的原始像素尺寸。</summary>
    private int _imagePixelWidth;
    private int _imagePixelHeight;

    /// <summary>当前正在标注的图片路径。</summary>
    private string? _currentImagePath;

    /// <summary>是否处于「适应窗口」缩放模式。</summary>
    private bool _fitMode = true;

    /// <summary>手动缩放倍率：1.0 表示原始大小（与适应窗口模式叠加使用）。</summary>
    private double _zoomFactor = 1.0;

    // M2.4 错例跳转高亮：待绘制的模型误报框（原图 xyxy 像素坐标；seg/obb 时为点集多边形）与标签
    private string? _errorHighlightPath;
    private double[]? _errorHighlightBox;
    private double[][]? _errorHighlightPoints;
    private string _errorHighlightLabel = "模型误报框";

    /// <summary>跳转高亮待激活：从评估错例跳转后、目标图真正载入前，
    /// 目录切换/列表重置会先清空预览或载入中间图，此时不能提前清掉高亮；目标图匹配载入后激活。</summary>
    private bool _errorHighlightPending;

    // ---------------- 平移（Pan：右键拖动） ----------------

    /// <summary>是否正在用右键拖动平移图片。</summary>
    private bool _isPanning;

    /// <summary>平移起始时 ScrollViewer 的偏移量。</summary>
    private Point _panStartOffset;

    /// <summary>平移起始时鼠标在 ScrollViewer 上的位置。</summary>
    private Point _panStartMouse;

    // ---------------- 自动保存 ----------------

    /// <summary>自动写盘的防抖计时器：连续操作合并成一次写盘。</summary>
    private DispatcherTimer? _autoSaveTimer;

    /// <summary>是否有尚未落盘的改动。</summary>
    private bool _autoSavePending;

    /// <summary>是否已经提示过保存失败（避免连续弹窗打扰）。</summary>
    private bool _saveErrorShown;

    /// <summary>初始化自动保存计时器（在构造函数中调用一次）。</summary>
    private void InitAutoSave()
    {
        _autoSaveTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(400)
        };
        _autoSaveTimer.Tick += AutoSaveTimer_Tick;
    }

    /// <summary>标注发生变化：安排一次自动写盘（400ms 内的连续改动会合并）。</summary>
    private void ScheduleAutoSave()
    {
        if (_currentImagePath == null) return;

        _autoSavePending = true;

        if (_autoSaveTimer == null) return;

        _autoSaveTimer.Stop();
        _autoSaveTimer.Start();
    }

    /// <summary>计时器触发：真正把标注写到磁盘。</summary>
    private void AutoSaveTimer_Tick(object? sender, EventArgs e)
    {
        _autoSaveTimer?.Stop();
        FlushAutoSave();
    }

    /// <summary>立即把待写盘的改动落盘（切换图片 / 目录 / 关闭程序时调用）。</summary>
    private void FlushAutoSave()
    {
        if (!_autoSavePending) return;

        _autoSavePending = false;
        SaveAnnotationToDisk();
    }

    /// <summary>
    /// 把当前标注写回磁盘：
    ///   · Labelme JSON —— 始终写入（图片同级，即 &lt;根&gt;/images 下）；
    ///   · YOLO txt —— 勾选「同时写入 YOLO txt」时写入 &lt;根&gt;/labels 下；
    ///     若存在未登记到类别表的标签，则跳过 txt 写入，避免把旧 txt 里的框抹掉。
    /// </summary>
    private void SaveAnnotationToDisk()
    {
        if (_currentImagePath == null) return;

        try
        {
            LabelmeIO.SaveLabelme(_currentImagePath, _imagePixelWidth, _imagePixelHeight,
                                  _shapes, _datasetRoot);

            string[] order = _labelManager.Snapshot();
            bool yoloDone = false;
            string yoloNote = "";

            var unmapped = LabelmeIO.FindUnmappedLabels(_shapes, order);

            if (unmapped.Count == 0)
            {
                LabelmeIO.SaveYolo(_currentImagePath, _imagePixelWidth, _imagePixelHeight,
                                   _shapes, order, _datasetRoot);
                yoloDone = true;
            }
            else
            {
                // 保护已有 txt：类别表里没有的标签无法编码成 class_id，
                // 直接写会静默丢掉 txt 里对应的行，因此跳过本次 txt 写入。
                yoloNote = $"；{unmapped.Count} 个标签未登记（{string.Join("、", unmapped)}），已跳过 YOLO txt 写入";
            }

            MarkAutoSaved();
            _saveErrorShown = false;

            // 列表里的文件名颜色跟随标注状态（已标注 → 绿色）
            RefreshRowAnnotationState(_currentImagePath);

            // 标注框数量变化，训练页数据集概要缓存失效，下次切到训练页时重新扫描
            InvalidateDatasetStatsCache();

            // 状态栏只在没有更具体的提示时补充说明，避免覆盖用户刚看到的操作反馈
            if (StatusTextBlock.Text.Length == 0 || StatusTextBlock.Text == "准备就绪")
            {
                StatusTextBlock.Text = yoloDone
                    ? $"已自动保存 {_shapes.Count} 个标注框（Labelme JSON + YOLO txt）"
                    : $"已自动保存 {_shapes.Count} 个标注框（Labelme JSON{yoloNote}）";
            }
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"保存失败：{ex.Message}";

            // 连续失败只提示一次，避免反复弹窗打断操作
            if (!_saveErrorShown)
            {
                _saveErrorShown = true;
                MessageBox.Show($"保存失败：{ex.Message}", "提示",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    // ---------------- 拖拽状态机 ----------------

    /// <summary>标注画布上的交互类型。</summary>
    private enum DragMode
    {
        /// <summary>无拖拽。</summary>
        None,
        /// <summary>绘制新框。</summary>
        Draw,
        /// <summary>移动已有框。</summary>
        Move,
        /// <summary>拖控制点缩放已有框。</summary>
        Resize,
        /// <summary>拖拽多边形顶点。</summary>
        PolygonVertex,
        /// <summary>拖拽多边形/四边形包围盒手柄整体仿射缩放（M7.4）。</summary>
        PolygonResize,
        /// <summary>拖拽绘制圆形（圆心 + 半径）。</summary>
        CircleDraw,
        /// <summary>拖拽圆形半径手柄改变半径。</summary>
        CircleResize,
        /// <summary>拖拽旋转框手柄改变角度。</summary>
        Rotate,
        /// <summary>拖拽旋转框四角手柄保持角度缩放（M7.3）。</summary>
        RotationResize,
        /// <summary>魔棒按下播种 + 拖动调容差。</summary>
        MagicWand,
        /// <summary>智能抠图拖初始化矩形。</summary>
        GrabCutRect
    }

    /// <summary>当前交互类型。</summary>
    private DragMode _dragMode = DragMode.None;

    /// <summary>拖拽起点（画布显示坐标）。</summary>
    private Point _dragStart;

    /// <summary>拖拽开始时框的原始位置与尺寸（图片像素坐标）。</summary>
    private double _dragOrigX, _dragOrigY, _dragOrigW, _dragOrigH;

    /// <summary>正在缩放的角点 / 边中点索引，-1 表示无。</summary>
    private int _resizeHandle = -1;

    /// <summary>正在拖拽的多边形顶点索引，-1 表示无。</summary>
    private int _polyVertexIndex = -1;

    /// <summary>上一次鼠标按下时间，用于手动判定双击（e.ClickCount 在鼠标捕获时不可靠）。</summary>
    private DateTime _lastClickTime = DateTime.MinValue;

    /// <summary>上一次鼠标按下位置（画布坐标），用于判定双击是否在同一处。</summary>
    private Point _lastClickPoint;

    /// <summary>拖拽过程中的预览框（复用同一实例，避免叠加成一坨实心色块）。</summary>
    private Rectangle? _dragPreview;

    /// <summary>十字辅助线——竖线。</summary>
    private Line? _crosshairVertical;

    /// <summary>十字辅助线——横线。</summary>
    private Line? _crosshairHorizontal;

    /// <summary>框与其可视元素（线框、文字、控制点）的对应关系。</summary>
    private sealed class ShapeVisual
    {
        public Rectangle Rect = null!;
        public TextBlock Label = null!;
        /// <summary>选中框背后的白色柔光外框；未选中时为 null。</summary>
        public Rectangle? Glow;
        public readonly List<Rectangle> Handles = new();
        /// <summary>多边形几何（M4.2b）；矩形时为 null。</summary>
        public Polygon? Poly;
        /// <summary>多边形选中时的顶点手柄。</summary>
        public readonly List<Ellipse> PolyHandles = new();
        /// <summary>圆形几何（M6.3b）；矩形/多边形时为 null。</summary>
        public Ellipse? Circle;
        /// <summary>圆形选中时的半径手柄（M7.2）。</summary>
        public Ellipse? CircleHandle;
        /// <summary>旋转框选中时的旋转手柄（M6.4）。</summary>
        public Ellipse? RotationHandle;
        /// <summary>旋转手柄到框边的连线（M6.4）。</summary>
        public Line? RotationHandleLine;
        /// <summary>旋转框选中时的四角缩放手柄（M7.3）。</summary>
        public readonly List<Ellipse> RotationResizeHandles = new();
    }

    private readonly Dictionary<AnnotationShape, ShapeVisual> _visuals = new();

    /// <summary>控制点在框上的相对位置（0~1）：左上、上、右上、右、右下、下、左下、左。</summary>
    private static readonly (double Fx, double Fy)[] HandleFactors =
    {
        (0, 0), (0.5, 0), (1, 0), (1, 0.5),
        (1, 1), (0.5, 1), (0, 1), (0, 0.5)
    };

    // ---------------- 模式切换 ----------------

    /// <summary>切换标注模式（W 键 / 「标注(W)」按钮）。</summary>
    private void ToggleAnnotationMode()
    {
        if (_currentImagePath == null)
        {
            StatusTextBlock.Text = "请先在左侧文件列表中选择一张图片";
            return;
        }

        _annotationMode = !_annotationMode;
        _selectedShape = null;

        // AnnotationToolbar 始终可见，不再根据标注模式切换
        AnnotateToggleButton.Content = _annotationMode ? "退出标注(W)" : "标注(W)";
        AnnotationCanvas.IsHitTestVisible = _annotationMode;

        if (_annotationMode)
        {
            // 进入标注模式时按当前工具强制同步按钮唯一高亮，防止历史残留导致多按钮同时激活。
            SyncAnnotationToolToggles();
            RefreshLabelCombo();
            RefreshLabelPanel();
            RefreshObjectPanel();
            EnsureOverlayElements();
            ImageCanvas.Cursor = Cursors.Cross;
            StatusTextBlock.Text =
                "标注模式：空白处拖拽画新框；点击已有框选中，拖控制点缩放，Delete 删除，双击改类别";

            // 若当前工具是多边形，提示多边形操作（工具选择在退出标注后保留）
            if (_annotationTool == AnnotationTool.Polygon)
                StatusTextBlock.Text = "多边形工具：单击添加顶点，双击 / 回车 / 点击首点闭合（至少 3 点），Esc 取消，Backspace 撤点";
            else if (_annotationTool == AnnotationTool.Quadrilateral)
                StatusTextBlock.Text = "四边形工具：单击依次添加 4 个顶点，第 4 点自动闭合，Esc 取消，Backspace 撤点";
            else if (_annotationTool == AnnotationTool.Circle)
                StatusTextBlock.Text = "圆形工具：空白处按住左键拖拽定圆心与半径，松开完成，Esc 取消";
            else if (_annotationTool == AnnotationTool.Rotation)
                StatusTextBlock.Text = "旋转框工具：空白处拖拽画矩形，松开后选中，拖动框上方圆点旋转，O 键切换";

            // 后台预热常驻推理服务：提前加载模型并建好 CUDA 上下文，
            // 这样第一次点「运行」也是秒回，而不是等几秒的模型加载。
            PrewarmAutoLabelServer();
        }
        else
        {
            CancelPolygonDrawing(silent: true);
            CancelCircleDrawing(silent: true);
            CancelRotationDrag(silent: true);
            CancelMagicWandDrawing(silent: true);
            CancelGrabCutDrawing(silent: true);
            ImageCanvas.Cursor = Cursors.Arrow;
            StatusTextBlock.Text = "已退出标注模式";
        }

        HideOverlay();
        RenderAnnotations();
    }

    private void AnnotateToggle_Click(object sender, RoutedEventArgs e)
    {
        ToggleAnnotationMode();
    }

    /// <summary>图片载入后同步标注状态。</summary>
    private void OnImageLoaded(string path, int pixelWidth, int pixelHeight)
    {
        // 切换图片前先把上一张的改动落盘，避免写错文件
        FlushAutoSave();

        // 已激活的高亮：切换到非目标图片时清除；跳转加载过程中（pending）目录切换/列表重置
        // 可能先载入中间图，此时保留待激活高亮，等目标图匹配后再激活。
        if (!_errorHighlightPending &&
            !string.IsNullOrEmpty(_errorHighlightPath) &&
            !string.Equals(_errorHighlightPath, path, StringComparison.OrdinalIgnoreCase))
        {
            ClearErrorHighlight();
        }

        _currentImagePath = path;
        _imagePixelWidth = pixelWidth;
        _imagePixelHeight = pixelHeight;

        // M10：画布视觉调整（填充/亮度/对比度/网格）仅对当前图片有效，切图恢复默认；
        // 审核状态三态由 UpdateReviewApproveButton 按本图 JSON 同步，不受影响。
        ResetCanvasAdjustmentsForNewImage();

        _selectedShape = null;
        _shapes.Clear();
        CancelPolygonDrawing(silent: true);
        CancelMagicWandDrawing(silent: true);
        CancelGrabCutDrawing(silent: true);

        LoadAnnotationFromDisk(path);

        // 重建右侧「标签 / 对象」面板
        RefreshLabelPanel();
        RefreshObjectPanel();

        // AnnotationToolbar 始终可见，不再根据标注模式切换
        AnnotationCanvas.IsHitTestVisible = _annotationMode;
        ImageCanvas.Cursor = _annotationMode ? Cursors.Cross : Cursors.Arrow;

        // 自动标注工具条：提示当前目标图片
        UpdateAutoLabelTarget();

        ApplyZoomDeferred();
        RenderAnnotations();

        // M2.4：从错例跳转而来时，目标图载入后激活高亮并聚焦到模型误报框
        if ((_errorHighlightBox != null || _errorHighlightPoints != null) &&
            string.Equals(_errorHighlightPath, path, StringComparison.OrdinalIgnoreCase))
        {
            _errorHighlightPending = false;
            Dispatcher.BeginInvoke(new Action(FocusErrorHighlight),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }

        UpdateShapeCount();
        UpdateCurrentLabelCaption();
        UpdateAnnotationStatus();
        UpdateReviewApproveButton();
    }

    /// <summary>清除预览时一并清空标注。</summary>
    private void OnPreviewCleared()
    {
        // 预览被清空前，先把当前图片的改动落盘
        FlushAutoSave();

        _currentImagePath = null;
        _shapes.Clear();
        _selectedShape = null;
        AnnotationCanvas.Children.Clear();
        _visuals.Clear();
        HideOverlay();
        // 跳转加载流程中 SwitchDirectory 会先清空预览，pending 期间保留待激活高亮；
        // 仅在非跳转状态（用户手动清空/切目录）时清除。
        if (!_errorHighlightPending)
            ClearErrorHighlight();

        // 清空「对象」面板
        _objectPanelItems.Clear();
        ObjectPanelListBox.ItemsSource = null;

        // AnnotationToolbar 始终可见
        AnnotateToggleButton.Content = "标注(W)";
        _annotationMode = false;
        ImageCanvas.Cursor = Cursors.Arrow;

        UpdateShapeCount();
        UpdateAnnotationStatus();
        UpdateReviewApproveButton();

        // 自动标注工具条：清空目标提示
        UpdateAutoLabelTarget();
    }

    // ---------------- 缩放 ----------------

    /// <summary>按当前缩放模式重新计算显示比例并布局画布。</summary>
    private void ApplyZoom()
    {
        if (_imagePixelWidth <= 0 || _imagePixelHeight <= 0) return;

        if (_fitMode)
        {
            // 视口尺寸在布局完成后才准确，取不到时退回控件实际尺寸
            double vw = ImageScrollViewer.ViewportWidth;
            double vh = ImageScrollViewer.ViewportHeight;
            if (vw <= 0 || vh <= 0)
            {
                vw = ImageScrollViewer.ActualWidth;
                vh = ImageScrollViewer.ActualHeight;
            }

            if (vw > 0 && vh > 0)
            {
                double s = Math.Min(vw / _imagePixelWidth, vh / _imagePixelHeight);
                // 不放大超过 100%，避免小图被拉伸失真
                _displayScale = Math.Max(0.02, Math.Min(s, 1.0));
            }
            else
            {
                _displayScale = 1.0;
            }
        }
        else
        {
            _displayScale = 1.0;
        }

        // 手动缩放倍率叠加在基础比例之上
        _displayScale = Math.Max(0.02, _displayScale * _zoomFactor);

        double w = _imagePixelWidth * _displayScale;
        double h = _imagePixelHeight * _displayScale;

        PreviewImage.Width = w;
        PreviewImage.Height = h;
        PreviewImage.Stretch = Stretch.Fill;

        AnnotationCanvas.Width = w;
        AnnotationCanvas.Height = h;

        OverlayCanvas.Width = w;
        OverlayCanvas.Height = h;

        ErrorHighlightCanvas.Width = w;
        ErrorHighlightCanvas.Height = h;

        GridCanvas.Width = w;
        GridCanvas.Height = h;

        ImageCanvas.Width = w;
        ImageCanvas.Height = h;

        RenderAnnotations();
        RenderErrorHighlight();
        RenderGrid();
    }

    /// <summary>
    /// 布局完成后再套用缩放：初次显示时 ScrollViewer 的视口尺寸尚未确定，
    /// 直接计算会得到 1:1 而非「适应窗口」。
    /// </summary>
    private void ApplyZoomDeferred()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_currentImagePath == null) return;
            ApplyZoom();
        }));
    }

    private void ImageScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_fitMode) ApplyZoomDeferred();
    }

    private void FitImage_Click(object sender, RoutedEventArgs e)
    {
        if (PreviewImage.Source == null) return;
        _fitMode = true;
        _zoomFactor = 1.0;
        ApplyZoomDeferred();
        UpdateZoomStatus();
    }

    private void ActualSizeImage_Click(object sender, RoutedEventArgs e)
    {
        if (PreviewImage.Source == null) return;
        _fitMode = false;
        _zoomFactor = 1.0;
        ApplyZoom();
        UpdateZoomStatus();
    }

    // ---------------- 标注框绘制 ----------------

    /// <summary>重绘所有标注框。</summary>
    private void RenderAnnotations()
    {
        AnnotationCanvas.Children.Clear();
        _visuals.Clear();

        bool hasSelection = _selectedShape != null;

        foreach (var shape in _shapes)
        {
            // 被面板勾选掉（隐藏）的框不画在画布上
            if (!shape.Visible) continue;

            // 多边形走独立几何渲染（M4.2b），构建 ShapeVisual 以便拖拽时局部刷新
            if (shape.HasPolygonGeometry)
            {
                var polyVisual = BuildPolygonVisual(shape, ReferenceEquals(shape, _selectedShape),
                    hasSelection && !ReferenceEquals(shape, _selectedShape) ? 0.5 : 1.0,
                    _labelManager.GetColor(shape.Label));
                _visuals[shape] = polyVisual;
                continue;
            }

            // 圆形走 Ellipse 独立渲染（M6.3b）
            if (shape.IsCircle)
            {
                var circleVisual = BuildCircleVisual(shape, ReferenceEquals(shape, _selectedShape),
                    hasSelection && !ReferenceEquals(shape, _selectedShape) ? 0.5 : 1.0,
                    _labelManager.GetColor(shape.Label));
                _visuals[shape] = circleVisual;
                continue;
            }

            // 旋转框走 Polygon + 旋转手柄独立渲染（M6.4）
            if (shape.IsRotation)
            {
                var rotationVisual = BuildRotationVisual(shape, ReferenceEquals(shape, _selectedShape),
                    hasSelection && !ReferenceEquals(shape, _selectedShape) ? 0.5 : 1.0,
                    _labelManager.GetColor(shape.Label));
                _visuals[shape] = rotationVisual;
                continue;
            }

            Color color = _labelManager.GetColor(shape.Label);
            bool selected = ReferenceEquals(shape, _selectedShape);

            // 选中时压暗其余框，让目标框一眼可见
            double opacity = hasSelection && !selected ? 0.5 : 1.0;

            // 选中框背后的白色柔光：先画，保证位于彩色线框下方
            Rectangle? glow = null;
            if (selected)
            {
                glow = new Rectangle
                {
                    Stroke = Brushes.White,
                    StrokeThickness = 6,
                    Fill = Brushes.Transparent,
                    Effect = new BlurEffect { Radius = 2.5 },
                    Opacity = 0.95,
                    IsHitTestVisible = false
                };
                AnnotationCanvas.Children.Add(glow);
            }

            // 选中框用更深的颜色 + 更粗的线 + 半透明填充；未选中保持空心线框
            Color strokeColor = selected ? DarkenForContrast(color) : color;
            // 填充浓度：开关开时未选中 28%、选中 43%；关闭时未选中透明、选中保留 22% 选中反馈
            byte fillAlpha = selected
                ? (_showMasks ? (byte)110 : (byte)56)
                : (_showMasks ? (byte)72 : (byte)0);
            fillAlpha = (byte)Math.Round(fillAlpha * _fillOpacityFactor);
            var rect = new Rectangle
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

            // 框上方标签条：白字 + 半透明类别色底板；开启置信度时在类别名后追加分数（对齐 X-AnyLabeling）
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

            var visual = new ShapeVisual { Rect = rect, Label = text, Glow = glow };
            _visuals[shape] = visual;

            AnnotationCanvas.Children.Add(rect);
            AnnotationCanvas.Children.Add(text);

            UpdateShapeVisual(shape, visual, color);

            if (selected) CreateHandles(shape, visual, color);
        }

        AnnotationCountTextBlock.Text = $"{_shapes.Count} 个框";
    }

    // ---------------- M2.4 错例跳转：模型误报框高亮 ----------------

    /// <summary>按当前缩放把跳转携带的误报框画到独立高亮层（缩放/适应窗口时随 ApplyZoom 重绘）。</summary>
    private void RenderErrorHighlight()
    {
        ErrorHighlightCanvas.Children.Clear();
        bool hasBox = _errorHighlightBox is { Length: >= 4 };
        bool hasPoly = _errorHighlightPoints is { Length: >= 3 };
        if (!hasBox && !hasPoly) return;
        if (!string.Equals(_errorHighlightPath, _currentImagePath, StringComparison.OrdinalIgnoreCase)) return;

        double s = _displayScale;
        var brush = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D));
        double tagX, tagY;

        if (hasPoly)
        {
            var pts = _errorHighlightPoints!;
            var points = new PointCollection(pts.Length);
            double minX = double.MaxValue, minY = double.MaxValue;
            foreach (var p in pts)
            {
                if (p.Length < 2) continue;
                double x = p[0] * s, y = p[1] * s;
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
                Fill = new SolidColorBrush(Color.FromArgb(46, 0xE5, 0x48, 0x4D)),
                IsHitTestVisible = false
            };
            ErrorHighlightCanvas.Children.Add(poly);
            tagX = minX;
            tagY = minY;
        }
        else
        {
            var box = _errorHighlightBox!;
            double x1 = box[0] * s, y1 = box[1] * s;
            double x2 = box[2] * s, y2 = box[3] * s;
            double w = Math.Max(2, x2 - x1), h = Math.Max(2, y2 - y1);

            var rect = new Rectangle
            {
                Width = w,
                Height = h,
                Stroke = brush,
                StrokeThickness = 3,
                Fill = new SolidColorBrush(Color.FromArgb(46, 0xE5, 0x48, 0x4D)),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(rect, x1);
            Canvas.SetTop(rect, y1);
            ErrorHighlightCanvas.Children.Add(rect);
            tagX = x1;
            tagY = y1;
        }

        var tag = new Border
        {
            Background = brush,
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(6, 2, 6, 2),
            IsHitTestVisible = false
        };
        tag.Child = new TextBlock
        {
            Text = _errorHighlightLabel,
            Foreground = Brushes.White,
            FontSize = 13,
            FontWeight = FontWeights.Bold
        };
        Canvas.SetLeft(tag, tagX);
        Canvas.SetTop(tag, tagY >= 24 ? tagY - 24 : tagY + 2);
        ErrorHighlightCanvas.Children.Add(tag);
    }

    /// <summary>跳转后把视口聚焦到误报框：必要时放大，并滚动使框居中。</summary>
    private void FocusErrorHighlight()
    {
        if (_imagePixelWidth <= 0) return;
        if (!string.Equals(_errorHighlightPath, _currentImagePath, StringComparison.OrdinalIgnoreCase)) return;

        double x1, y1, x2, y2;
        if (_errorHighlightPoints is { Length: >= 3 })
        {
            x1 = double.MaxValue; y1 = double.MaxValue; x2 = double.MinValue; y2 = double.MinValue;
            foreach (var p in _errorHighlightPoints)
            {
                if (p.Length < 2) continue;
                if (p[0] < x1) x1 = p[0];
                if (p[1] < y1) y1 = p[1];
                if (p[0] > x2) x2 = p[0];
                if (p[1] > y2) y2 = p[1];
            }
            if (x1 > x2) return;
        }
        else if (_errorHighlightBox is { Length: >= 4 })
        {
            x1 = _errorHighlightBox[0]; y1 = _errorHighlightBox[1];
            x2 = _errorHighlightBox[2]; y2 = _errorHighlightBox[3];
        }
        else
        {
            return;
        }
        double bw = Math.Max(1, x2 - x1), bh = Math.Max(1, y2 - y1);

        double vw = ImageScrollViewer.ViewportWidth, vh = ImageScrollViewer.ViewportHeight;
        if (vw <= 0) vw = ImageScrollViewer.ActualWidth;
        if (vh <= 0) vh = ImageScrollViewer.ActualHeight;
        if (vw <= 0 || vh <= 0) return;

        double fitBase = Math.Max(0.02, Math.Min(Math.Min(vw / _imagePixelWidth, vh / _imagePixelHeight), 1.0));
        double target = Math.Clamp(Math.Min(vw * 0.45 / bw, vh * 0.45 / bh), fitBase, 4.0);
        if (target > _displayScale + 0.02)
        {
            _fitMode = false;
            _zoomFactor = target; // 非适应模式下 _displayScale = 1.0 * _zoomFactor
            ApplyZoom();
        }

        double cx = (x1 + x2) / 2.0 * _displayScale;
        double cy = (y1 + y2) / 2.0 * _displayScale;
        ImageScrollViewer.ScrollToHorizontalOffset(Math.Max(0, cx - vw / 2.0));
        ImageScrollViewer.ScrollToVerticalOffset(Math.Max(0, cy - vh / 2.0));
    }

    /// <summary>清除误报高亮（切换图片/清空预览时调用）。</summary>
    private void ClearErrorHighlight()
    {
        _errorHighlightPending = false;
        _errorHighlightPath = null;
        _errorHighlightBox = null;
        _errorHighlightPoints = null;
        _errorHighlightLabel = "模型误报框";
        ErrorHighlightCanvas.Children.Clear();
    }

    /// <summary>把类别色压暗一档，用作选中框的描边/标签底色，保证在浅色图片上也有对比度。</summary>
    private static Color DarkenForContrast(Color c)
        => Color.FromArgb(255, (byte)(c.R * 0.72), (byte)(c.G * 0.72), (byte)(c.B * 0.72));

    /// <summary>按当前缩放比例更新某个框的可视元素位置与尺寸。</summary>
    private void UpdateShapeVisual(AnnotationShape shape, ShapeVisual visual, Color color)
    {
        // 圆形走 Ellipse 独立刷新（M6.3b）
        if (visual.Circle != null)
        {
            UpdateCircleVisual(shape, visual, color);
            return;
        }

        // 旋转框走独立刷新（含旋转手柄，M6.4）
        if (shape.IsRotation && visual.Poly != null)
        {
            UpdateRotationVisual(shape, visual);
            return;
        }

        // 多边形走独立几何刷新（M4.2b）
        if (visual.Poly != null)
        {
            UpdatePolygonVisual(shape, visual, color);
            return;
        }

        double x = shape.X * _displayScale;
        double y = shape.Y * _displayScale;
        double w = Math.Max(shape.Width * _displayScale, 1);
        double h = Math.Max(shape.Height * _displayScale, 1);

        visual.Rect.Width = w;
        visual.Rect.Height = h;
        Canvas.SetLeft(visual.Rect, x);
        Canvas.SetTop(visual.Rect, y);

        if (visual.Glow != null)
        {
            visual.Glow.Width = w;
            visual.Glow.Height = h;
            Canvas.SetLeft(visual.Glow, x);
            Canvas.SetTop(visual.Glow, y);
        }

        visual.Label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double th = visual.Label.DesiredSize.Height;

        // 贴住框的上边；超出图片顶部时改放到框内
        double ty = y - th - 1;
        if (ty < 0) ty = y + 1;

        Canvas.SetLeft(visual.Label, Math.Max(0, x));
        Canvas.SetTop(visual.Label, ty);

        // 控制点跟随框边
        for (int i = 0; i < visual.Handles.Count && i < HandleFactors.Length; i++)
        {
            var (fx, fy) = HandleFactors[i];
            var handle = visual.Handles[i];
            handle.Width = 9;
            handle.Height = 9;
            handle.Fill = Brushes.White;
            handle.Stroke = new SolidColorBrush(color);
            handle.StrokeThickness = 2;
            Canvas.SetLeft(handle, x + fx * w - 4.5);
            Canvas.SetTop(handle, y + fy * h - 4.5);
        }
    }

    /// <summary>为选中的框创建 8 个缩放控制点。</summary>
    private void CreateHandles(AnnotationShape shape, ShapeVisual visual, Color color)
    {
        foreach (var old in visual.Handles) AnnotationCanvas.Children.Remove(old);
        visual.Handles.Clear();

        for (int i = 0; i < HandleFactors.Length; i++)
        {
            var handle = new Rectangle
            {
                Width = 9,
                Height = 9,
                Fill = Brushes.White,
                Stroke = new SolidColorBrush(color),
                StrokeThickness = 2,
                IsHitTestVisible = false
            };
            visual.Handles.Add(handle);
            AnnotationCanvas.Children.Add(handle);
        }
    }

    /// <summary>刷新单个框的可视元素（拖拽移动 / 缩放时调用，不重建整个画布）。</summary>
    private void RefreshShapeVisual(AnnotationShape shape)
    {
        if (!_visuals.TryGetValue(shape, out var visual)) return;
        UpdateShapeVisual(shape, visual, _labelManager.GetColor(shape.Label));
    }

    // ---------------- 命中测试 ----------------

    /// <summary>判断画布坐标是否落在某个已存在的框内（后画的优先）。</summary>
    private AnnotationShape? FindShapeAt(Point canvasPoint)
    {
        double px = canvasPoint.X / _displayScale;
        double py = canvasPoint.Y / _displayScale;

        for (int i = _shapes.Count - 1; i >= 0; i--)
        {
            var s = _shapes[i];
            if (s.HasPolygonGeometry)
            {
                if (GeometryHelper.PointInPolygon(px, py, s.PolygonPoints))
                    return s;
            }
            else if (s.IsCircle && s.PolygonPoints is { Count: >= 2 })
            {
                double cx = s.PolygonPoints[0][0];
                double cy = s.PolygonPoints[0][1];
                double r = s.Width / 2.0;
                double d2 = (px - cx) * (px - cx) + (py - cy) * (py - cy);
                if (d2 <= r * r)
                    return s;
            }
            else if (s.IsRotation && s.PolygonPoints is { Count: >= 4 })
            {
                if (GeometryHelper.PointInPolygon(px, py, s.PolygonPoints))
                    return s;
            }
            else if (px >= s.X && px <= s.Right && py >= s.Y && py <= s.Bottom)
            {
                return s;
            }
        }

        return null;
    }

    /// <summary>判断画布坐标是否落在选中框的某个控制点上，返回索引，未命中返回 -1。</summary>
    private int FindHandleAt(Point canvasPoint)
    {
        if (_selectedShape == null) return -1;

        double px = canvasPoint.X / _displayScale;
        double py = canvasPoint.Y / _displayScale;

        // 容差按显示像素算，保证缩得很小时也好点中
        double tol = 6.0 / Math.Max(_displayScale, 0.02);
        var s = _selectedShape;

        for (int i = 0; i < HandleFactors.Length; i++)
        {
            var (fx, fy) = HandleFactors[i];
            double hx = s.X + fx * s.Width;
            double hy = s.Y + fy * s.Height;
            if (Math.Abs(px - hx) <= tol && Math.Abs(py - hy) <= tol)
                return i;
        }

        return -1;
    }

    // ---------------- 鼠标交互 ----------------

    /// <summary>
    /// 创建覆盖层元素（拖拽预览框 + 十字辅助线）。
    /// 这些元素只创建一次并复用，避免每次鼠标移动都叠加新图形。
    /// </summary>
    private void EnsureOverlayElements()
    {
        if (_dragPreview != null) return;

        // 预览框：X-AnyLabeling 风格的绿色空心矩形
        _dragPreview = new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0, 255, 0)),
            StrokeThickness = 1.5,
            Fill = Brushes.Transparent,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        OverlayCanvas.Children.Add(_dragPreview);

        // 十字辅助线：跟随鼠标贯穿整张图片
        _crosshairVertical = new Line
        {
            Stroke = new SolidColorBrush(Color.FromArgb(170, 0, 255, 0)),
            StrokeThickness = 1,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        OverlayCanvas.Children.Add(_crosshairVertical);

        _crosshairHorizontal = new Line
        {
            Stroke = new SolidColorBrush(Color.FromArgb(170, 0, 255, 0)),
            StrokeThickness = 1,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        OverlayCanvas.Children.Add(_crosshairHorizontal);
    }

    /// <summary>隐藏覆盖层上的预览框与辅助线。</summary>
    private void HideOverlay()
    {
        if (_dragPreview != null) _dragPreview.Visibility = Visibility.Collapsed;
        if (_crosshairVertical != null) _crosshairVertical.Visibility = Visibility.Collapsed;
        if (_crosshairHorizontal != null) _crosshairHorizontal.Visibility = Visibility.Collapsed;
    }

    /// <summary>只隐藏拖拽预览框，保留十字辅助线。</summary>
    private void HidePreviewOnly()
    {
        if (_dragPreview != null) _dragPreview.Visibility = Visibility.Collapsed;
    }

    /// <summary>更新十字辅助线到当前鼠标位置。</summary>
    private void UpdateCrosshair(Point p)
    {
        if (_crosshairVertical == null || _crosshairHorizontal == null) return;

        double w = _imagePixelWidth * _displayScale;
        double h = _imagePixelHeight * _displayScale;

        _crosshairVertical.X1 = p.X;
        _crosshairVertical.X2 = p.X;
        _crosshairVertical.Y1 = 0;
        _crosshairVertical.Y2 = h;
        _crosshairVertical.Visibility = Visibility.Visible;

        _crosshairHorizontal.X1 = 0;
        _crosshairHorizontal.X2 = w;
        _crosshairHorizontal.Y1 = p.Y;
        _crosshairHorizontal.Y2 = p.Y;
        _crosshairHorizontal.Visibility = Visibility.Visible;
    }

    private void AnnotationCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_annotationMode || _currentImagePath == null) return;
        if (e.Handled) return;

        Point p = e.GetPosition(AnnotationCanvas);
        EnsureOverlayElements();

        // 让画布获得焦点，保证 Delete / W / 方向键快捷键始终有效
        AnnotationCanvas.Focus();

        // 双击已有框 → 修改它的类别
        // 手动判定双击：e.ClickCount 在鼠标捕获下不可靠，改用时间 + 位置判断
        double dx = p.X - _lastClickPoint.X;
        double dy = p.Y - _lastClickPoint.Y;
        bool isDoubleClick = (DateTime.Now - _lastClickTime).TotalMilliseconds < 400
                             && Math.Abs(dx) < 4 && Math.Abs(dy) < 4;
        _lastClickTime = DateTime.Now;
        _lastClickPoint = p;

        // 多边形工具：多点点击绘制 / 双击或点首点闭合，不进入矩形拖拽状态机
        if ((_annotationTool == AnnotationTool.Polygon || _annotationTool == AnnotationTool.Quadrilateral)
            && HandlePolygonMouseDown(p, isDoubleClick))
        {
            e.Handled = true;
            return;
        }

        // 魔棒工具：无论是否命中已有框，都以点击处为种子开始选区（优先于选中/拖拽）
        if (_annotationTool == AnnotationTool.MagicWand)
        {
            StartMagicWandDrawing(p);
            e.Handled = true;
            return;
        }

        // 智能抠图工具：按下开始拖初始化矩形（优先于选中/拖拽）
        if (_annotationTool == AnnotationTool.GrabCut)
        {
            StartGrabCutDrawing(p);
            e.Handled = true;
            return;
        }

        if (isDoubleClick)
        {
            var dblHit = FindShapeAt(p);
            if (dblHit != null)
            {
                e.Handled = true;

                // 延迟到鼠标事件结束后再弹窗，避免模态窗口在事件处理中打开导致重入问题
                var pending = dblHit;
                Dispatcher.BeginInvoke(DispatcherPriority.Input,
                    new Action(() => ChangeShapeClass(pending)));
                return;
            }
        }

        // 按住 Ctrl 强制画新框（即使该位置已有框）
        bool forceDraw = Keyboard.Modifiers == ModifierKeys.Control ||
                         Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift);

        // -1) 选中旋转框的旋转手柄 → 拖拽旋转（优先于移动 / 缩放）
        if (!forceDraw && _selectedShape?.IsRotation == true)
        {
            int rotHandle = FindRotationHandleAt(p);
            if (rotHandle >= 0)
            {
                PushUndoSnapshot();
                StartRotationDrag(p);
                e.Handled = true;
                return;
            }
        }

        // -0.2) 选中旋转框的四角缩放手柄 → 保持角度沿旋转轴缩放（中心固定）
        if (!forceDraw && _selectedShape?.IsRotation == true)
        {
            int rotCorner = FindRotationResizeHandleAt(p);
            if (rotCorner >= 0)
            {
                PushUndoSnapshot();
                StartRotationResizeDrag(p);
                e.Handled = true;
                return;
            }
        }

        // -0.5) 选中圆形的半径手柄 → 拖拽改半径（优先于整体移动）
        if (!forceDraw && _selectedShape?.IsCircle == true)
        {
            int circleHandle = FindCircleRadiusHandleAt(p);
            if (circleHandle >= 0)
            {
                PushUndoSnapshot();
                StartCircleResizeDrag(p);
                e.Handled = true;
                return;
            }
        }

        // 0) 选中多边形的顶点手柄 → 拖拽顶点（优先于矩形 8 手柄与整体移动）
        if (!forceDraw && _selectedShape?.HasPolygonGeometry == true)
        {
            int polyVertex = FindPolygonVertexAt(p);
            if (polyVertex >= 0)
            {
                PushUndoSnapshot();
                _dragMode = DragMode.PolygonVertex;
                _polyVertexIndex = polyVertex;
                AnnotationCanvas.CaptureMouse();
                e.Handled = true;
                return;
            }
        }

        // 0.5) 多边形/四边形包围盒手柄 → 整体仿射缩放（顶点手柄优先，角点重合时拖顶点）
        if (!forceDraw && _selectedShape?.HasPolygonGeometry == true)
        {
            int boxHandle = FindHandleAt(p);
            if (boxHandle >= 0)
            {
                PushUndoSnapshot();
                _dragMode = DragMode.PolygonResize;
                _resizeHandle = boxHandle;
                _dragStart = p;
                _dragOrigX = _selectedShape.X;
                _dragOrigY = _selectedShape.Y;
                _dragOrigW = _selectedShape.Width;
                _dragOrigH = _selectedShape.Height;
                _dragOrigPolygonPoints = _selectedShape.PolygonPoints!
                    .Select(pt => pt.ToList()).ToList();
                AnnotationCanvas.CaptureMouse();
                e.Handled = true;
                return;
            }
        }

        // 1) 命中选中框的控制点 → 缩放
        int handle = FindHandleAt(p);
        if (handle >= 0 && _selectedShape != null && !forceDraw &&
            !_selectedShape.HasPolygonGeometry && !_selectedShape.IsRotation &&
            !_selectedShape.IsCircle)
        {
            PushUndoSnapshot();
            _dragMode = DragMode.Resize;
            _resizeHandle = handle;
            _dragStart = p;
            _dragOrigX = _selectedShape.X;
            _dragOrigY = _selectedShape.Y;
            _dragOrigW = _selectedShape.Width;
            _dragOrigH = _selectedShape.Height;
            AnnotationCanvas.CaptureMouse();
            e.Handled = true;
            return;
        }

        // 2) 命中已有框 → 选中它（Ctrl 时跳过，直接画新框）
        var hit = forceDraw ? null : FindShapeAt(p);
        if (hit != null)
        {
            bool changed = !ReferenceEquals(hit, _selectedShape);
            _selectedShape = hit;

            if (changed)
            {
                // 重建画布，让控制点出现
                RenderAnnotations();
                SyncObjectPanelSelection();
            }

            // 多边形与矩形统一进入整体移动（多边形在 UpdateMove 内平移全部顶点）
            PushUndoSnapshot();
            _dragMode = DragMode.Move;
            _dragStart = p;
            _dragOrigX = hit.X;
            _dragOrigY = hit.Y;
            _dragOrigW = hit.Width;
            _dragOrigH = hit.Height;
            _dragOrigPolygonPoints = (hit.HasPolygonGeometry || hit.IsCircle || hit.IsRotation)
                ? hit.PolygonPoints!.Select(pt => pt.ToList()).ToList()
                : null;
            AnnotationCanvas.CaptureMouse();
            UpdateShapeInfo(hit);
            e.Handled = true;
            return;
        }

        // 选择工具：空白处点击取消选中，不绘制新框
        if (_annotationTool == AnnotationTool.Select)
        {
            if (_selectedShape != null)
            {
                _selectedShape = null;
                RenderAnnotations();
                SyncObjectPanelSelection();
            }
            e.Handled = true;
            return;
        }

        // 3) 空白处 → 绘制新框
        if (_annotationTool == AnnotationTool.Circle)
        {
            StartCircleDrawing(p);
            e.Handled = true;
            return;
        }

        _dragStart = p;
        _dragMode = DragMode.Draw;

        // 立即显示一个起点处的预览框，避免第一帧看不到反馈
        if (_dragPreview != null)
        {
            _dragPreview.Width = 0;
            _dragPreview.Height = 0;
            Canvas.SetLeft(_dragPreview, p.X);
            Canvas.SetTop(_dragPreview, p.Y);
            _dragPreview.Visibility = Visibility.Visible;
        }

        UpdateCrosshair(p);

        AnnotationCanvas.CaptureMouse();
        e.Handled = true;
    }

    private void AnnotationCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_annotationMode || _currentImagePath == null) return;

        Point p = e.GetPosition(AnnotationCanvas);

        if (_isDrawingPolygon)
        {
            HandlePolygonMouseMove(p);
            return;
        }

        switch (_dragMode)
        {
            case DragMode.Draw:
                UpdateDrawPreview(p);
                return;

            case DragMode.Move:
                UpdateMove(p);
                return;

            case DragMode.Resize:
                UpdateResize(p);
                return;

            case DragMode.PolygonVertex:
                UpdatePolygonVertex(p);
                return;

            case DragMode.PolygonResize:
                UpdatePolygonResize(p);
                return;

            case DragMode.CircleDraw:
                UpdateCircleDrawPreview(p);
                return;

            case DragMode.CircleResize:
                UpdateCircleResize(p);
                return;

            case DragMode.Rotate:
                UpdateRotationDrag(p);
                return;

            case DragMode.RotationResize:
                UpdateRotationResize(p);
                return;

            case DragMode.MagicWand:
                UpdateMagicWandDrag(p);
                return;

            case DragMode.GrabCutRect:
                UpdateGrabCutDrag(p);
                return;
        }

        // 未拖拽：显示十字辅助线，便于对齐（X-AnyLabeling 同款行为）
        EnsureOverlayElements();
        UpdateCrosshair(p);
        UpdateHoverCursor(p);
    }

    /// <summary>悬停在控制点附近时显示对应的缩放光标。</summary>
    private void UpdateHoverCursor(Point p)
    {
        // 魔棒 / 智能抠图工具：始终十字，点击即播种/拖框，不做框选中光标
        if (_annotationTool == AnnotationTool.MagicWand ||
            _annotationTool == AnnotationTool.GrabCut)
        {
            ImageCanvas.Cursor = Cursors.Cross;
            return;
        }

        // 圆形：半径手柄显示左右尺寸光标，内部可移动，外部按工具给箭头/十字
        if (_selectedShape?.IsCircle == true)
        {
            ImageCanvas.Cursor = FindCircleRadiusHandleAt(p) >= 0
                ? Cursors.SizeWE
                : FindShapeAt(p) != null
                    ? Cursors.SizeAll
                    : (_annotationTool == AnnotationTool.Select ? Cursors.Arrow : Cursors.Cross);
            return;
        }

        // 旋转框：上方圆点旋转，四角手柄缩放，内部移动
        if (_selectedShape?.IsRotation == true)
        {
            if (FindRotationHandleAt(p) >= 0)
            {
                ImageCanvas.Cursor = Cursors.Hand;
                return;
            }
            int rotCorner = FindRotationResizeHandleAt(p);
            if (rotCorner >= 0)
            {
                ImageCanvas.Cursor = (rotCorner == 0 || rotCorner == 2) ? Cursors.SizeNWSE : Cursors.SizeNESW;
                return;
            }
            ImageCanvas.Cursor = FindShapeAt(p) != null
                ? Cursors.SizeAll
                : (_annotationTool == AnnotationTool.Select ? Cursors.Arrow : Cursors.Cross);
            return;
        }

        // 多边形：顶点手型优先，其次包围盒手柄尺寸光标，内部移动，外部按工具给箭头/十字
        if (_selectedShape?.HasPolygonGeometry == true)
        {
            if (FindPolygonVertexAt(p) >= 0)
            {
                ImageCanvas.Cursor = Cursors.Hand;
                return;
            }
            int boxHandle = FindHandleAt(p);
            if (boxHandle >= 0)
            {
                ImageCanvas.Cursor = boxHandle switch
                {
                    0 or 6 => Cursors.SizeNWSE,
                    2 or 4 => Cursors.SizeNESW,
                    1 or 5 => Cursors.SizeNS,
                    3 or 7 => Cursors.SizeWE,
                    _ => Cursors.SizeAll
                };
                return;
            }
            ImageCanvas.Cursor = FindShapeAt(p) != null
                ? Cursors.SizeAll
                : (_annotationTool == AnnotationTool.Select ? Cursors.Arrow : Cursors.Cross);
            return;
        }

        int handle = FindHandleAt(p);
        ImageCanvas.Cursor = handle switch
        {
            0 or 6 => Cursors.SizeNWSE,
            2 or 4 => Cursors.SizeNESW,
            1 or 5 => Cursors.SizeNS,
            3 or 7 => Cursors.SizeWE,
            _ => FindShapeAt(p) != null
                ? Cursors.SizeAll
                : (_annotationTool == AnnotationTool.Select ? Cursors.Arrow : Cursors.Cross)
        };
    }

    /// <summary>更新正在绘制的新框预览。</summary>
    private void UpdateDrawPreview(Point p)
    {
        double x = Math.Min(p.X, _dragStart.X);
        double y = Math.Min(p.Y, _dragStart.Y);
        double w = Math.Abs(p.X - _dragStart.X);
        double h = Math.Abs(p.Y - _dragStart.Y);

        // 复用同一个预览框，只更新位置和大小
        if (_dragPreview != null)
        {
            _dragPreview.Width = w;
            _dragPreview.Height = h;
            Canvas.SetLeft(_dragPreview, x);
            Canvas.SetTop(_dragPreview, y);
            _dragPreview.Visibility = Visibility.Visible;
        }

        UpdateCrosshair(p);
    }

    /// <summary>拖拽移动已有框。</summary>
    private void UpdateMove(Point p)
    {
        if (_selectedShape == null) return;

        // 圆形整体平移：同步圆心与圆周点（M6.3b）
        if (_selectedShape.IsCircle)
        {
            UpdateCircleMove(p);
            return;
        }

        // 旋转框整体平移：同步 4 角点，角度保持不变（M6.4）
        if (_selectedShape.IsRotation)
        {
            UpdateRotationMove(p);
            return;
        }

        // 多边形整体平移：移动全部顶点（外接框同步）
        if (_selectedShape.HasPolygonGeometry)
        {
            UpdatePolygonMove(p);
            return;
        }

        double dx = (p.X - _dragStart.X) / _displayScale;
        double dy = (p.Y - _dragStart.Y) / _displayScale;

        double nx = _dragOrigX + dx;
        double ny = _dragOrigY + dy;

        // 不允许拖出图片范围
        nx = Math.Clamp(nx, 0, Math.Max(0, _imagePixelWidth - _dragOrigW));
        ny = Math.Clamp(ny, 0, Math.Max(0, _imagePixelHeight - _dragOrigH));

        _selectedShape.X = nx;
        _selectedShape.Y = ny;

        RefreshShapeVisual(_selectedShape);
        UpdateShapeInfo(_selectedShape);
    }

    /// <summary>拖拽控制点缩放已有框。</summary>
    private void UpdateResize(Point p)
    {
        if (_selectedShape == null || _resizeHandle < 0) return;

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
            case 2: right = px; top = py; break;     // 右上
            case 3: right = px; break;               // 右
            case 4: right = px; bottom = py; break;  // 右下
            case 5: bottom = py; break;              // 下
            case 6: left = px; bottom = py; break;   // 左下
            case 7: left = px; break;                // 左
        }

        double newX = Math.Min(left, right);
        double newY = Math.Min(top, bottom);
        double newW = Math.Abs(right - left);
        double newH = Math.Abs(bottom - top);

        // 至少保留 2 像素，并限制在图片范围内
        if (newW < 2) newW = 2;
        if (newH < 2) newH = 2;

        newX = Math.Clamp(newX, 0, Math.Max(0, _imagePixelWidth - newW));
        newY = Math.Clamp(newY, 0, Math.Max(0, _imagePixelHeight - newH));

        _selectedShape.X = newX;
        _selectedShape.Y = newY;
        _selectedShape.Width = newW;
        _selectedShape.Height = newH;

        RefreshShapeVisual(_selectedShape);
        UpdateShapeInfo(_selectedShape);
    }

    private void AnnotationCanvas_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_dragMode != DragMode.None) return;
        if (_isDrawingPolygon) return; // 多边形绘制中保留预览与鼠标捕获
        HideOverlay();
        ImageCanvas.Cursor = Cursors.Cross;
    }

    private void AnnotationCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode == DragMode.None) return;

        DragMode mode = _dragMode;
        _dragMode = DragMode.None;
        _resizeHandle = -1;
        _polyVertexIndex = -1;
        _dragOrigPolygonPoints = null;
        _dragOrigRotationPoints = null;
        AnnotationCanvas.ReleaseMouseCapture();

        if (mode == DragMode.Draw)
        {
            FinishDrawing(e.GetPosition(AnnotationCanvas));
            return;
        }

        if (mode == DragMode.CircleDraw)
        {
            FinishCircleDrawing(e.GetPosition(AnnotationCanvas));
            return;
        }

        if (mode == DragMode.MagicWand)
        {
            FinishMagicWandDrag();
            return;
        }

        if (mode == DragMode.GrabCutRect)
        {
            FinishGrabCutDrag();
            return;
        }

        // 移动 / 缩放结束：保留选中状态
        HidePreviewOnly();
        if (_selectedShape != null)
        {
            StatusTextBlock.Text =
                $"已调整：{_selectedShape.Label}    {_selectedShape.Width:F0}×{_selectedShape.Height:F0}" +
                $"    位于 ({_selectedShape.X:F0}, {_selectedShape.Y:F0})";

            // 位置/尺寸确实变了 → 自动写盘；多边形顶点拖拽即使外接框未变也强制保存
            if (mode == DragMode.PolygonVertex || mode == DragMode.Rotate ||
                mode == DragMode.RotationResize || mode == DragMode.PolygonResize ||
                Math.Abs(_selectedShape.X - _dragOrigX) > 0.01 ||
                Math.Abs(_selectedShape.Y - _dragOrigY) > 0.01 ||
                Math.Abs(_selectedShape.Width - _dragOrigW) > 0.01 ||
                Math.Abs(_selectedShape.Height - _dragOrigH) > 0.01)
            {
                ScheduleAutoSave();
            }
        }
    }

    /// <summary>双击已有框 → 修改它的类别。</summary>
    private void ChangeShapeClass(AnnotationShape shape)
    {
        string oldLabel = shape.Label;
        var dlg = new ClassSelectWindow(_labelManager, oldLabel) { Owner = this };

        if (dlg.ShowDialog() == true && dlg.SelectedLabel.Length > 0)
        {
            PushUndoSnapshot();
            shape.Label = dlg.SelectedLabel;
            RefreshObjectPanel();
            RenderAnnotations();
            StatusTextBlock.Text = $"框的类别已由「{oldLabel}」改为「{dlg.SelectedLabel}」";

            // 改类别 → 自动写盘
            ScheduleAutoSave();
        }
    }

    /// <summary>绘制结束：弹类别对话框 → 创建 shape。</summary>
    private void FinishDrawing(Point p)
    {
        double w = Math.Abs(p.X - _dragStart.X);
        double h = Math.Abs(p.Y - _dragStart.Y);

        // 过滤误点击（小于 3 像素视为无效）
        if (w < 3 || h < 3)
        {
            HidePreviewOnly();
            RenderAnnotations();
            return;
        }

        // 原始框（显示坐标 → 原始像素坐标）
        double origX = Math.Min(p.X, _dragStart.X) / _displayScale;
        double origY = Math.Min(p.Y, _dragStart.Y) / _displayScale;
        double origW = w / _displayScale;
        double origH = h / _displayScale;

        // 先隐藏辅助图形，避免弹窗期间还留在画面上
        HideOverlay();

        // 弹出类别选择对话框
        string preselect = CurrentLabelComboBox.SelectedItem as string ?? "";
        var dlg = new ClassSelectWindow(_labelManager, preselect) { Owner = this };
        bool? result = dlg.ShowDialog();

        HidePreviewOnly();

        // 取消：不添加该框
        if (result != true || dlg.SelectedLabel.Length == 0)
        {
            StatusTextBlock.Text = "已取消绘制";
            RenderAnnotations();
            return;
        }

        PushUndoSnapshot();

        bool isRotation = _annotationTool == AnnotationTool.Rotation;
        var shape = new AnnotationShape
        {
            Label = dlg.SelectedLabel,
            X = origX,
            Y = origY,
            Width = origW,
            Height = origH,
            ShapeType = isRotation ? "rotation" : "rectangle",
            AngleDegrees = isRotation ? 0 : null,
            PolygonPoints = isRotation
                ? new List<List<double>>
                {
                    new() { origX, origY },
                    new() { origX + origW, origY },
                    new() { origX + origW, origY + origH },
                    new() { origX, origY + origH }
                }
                : null
        };

        _shapes.Add(shape);
        _selectedShape = shape;

        // 弹窗中可能新建了类别，同步下拉框并把它设为当前类别
        RefreshLabelCombo();
        if (_labelManager.Contains(dlg.SelectedLabel))
            CurrentLabelComboBox.SelectedItem = dlg.SelectedLabel;

        // 同步右侧面板
        RefreshLabelPanel();
        RefreshObjectPanel();

        RenderAnnotations();
        UpdateShapeInfo(shape);
        UpdateShapeCount();
        UpdateCurrentLabelCaption();

        // 新增标注 → 自动写盘
        ScheduleAutoSave();
    }

    /// <summary>底部状态栏显示选中框的信息。</summary>
    private void UpdateShapeInfo(AnnotationShape shape)
    {
        ImageInfoTextBlock.Text =
            $"{shape.Label}    {shape.Width:F0}×{shape.Height:F0}    位于 ({shape.X:F0}, {shape.Y:F0})";

        if (StatusCoordinateTextBlock != null)
            StatusCoordinateTextBlock.Text = $"{shape.X:F0}, {shape.Y:F0}";
    }

    /// <summary>删除当前选中的标注框。</summary>
    private void DeleteSelectedShape()
    {
        if (_selectedShape == null)
        {
            StatusTextBlock.Text = "请先点击一个标注框再删除";
            return;
        }

        PushUndoSnapshot();
        _shapes.Remove(_selectedShape);
        _selectedShape = null;
        RefreshObjectPanel();
        RenderAnnotations();
        UpdateShapeCount();
        StatusTextBlock.Text = "已删除选中的标注框";

        // 删除标注 → 自动写盘
        ScheduleAutoSave();
    }

    private void DeleteSelectedShape_Click(object sender, RoutedEventArgs e)
    {
        DeleteSelectedShape();
    }

    /// <summary>清空当前图片的全部标注。</summary>
    private void ClearAnnotations_Click(object sender, RoutedEventArgs e)
    {
        if (_shapes.Count == 0) return;

        if (MessageBox.Show("确定清空当前图片的全部标注？", "确认",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        PushUndoSnapshot();
        _shapes.Clear();
        _selectedShape = null;
        RefreshObjectPanel();
        RenderAnnotations();
        UpdateShapeCount();
        StatusTextBlock.Text = "已清空标注";

        // 清空标注 → 自动写盘（写出一个空标注文件）
        ScheduleAutoSave();
    }

    // ---------------- 标签管理 ----------------

    /// <summary>
    /// 切换到指定目录：清空界面内容（预览图、标注、对象面板），
    /// 并按目录重新加载标签（tag.yaml，不存在则创建）。
    /// </summary>
    private void SwitchDirectory(string? directory)
    {
        string dir = (directory ?? "").Trim();

        // 切换目录前先把当前图片的改动落盘
        FlushAutoSave();

        _loadedDirectory = dir;

        // 数据集根目录：截图与 JSON 放 <根>/images，YOLO txt 放 <根>/labels，tag.yaml 放根目录
        _datasetRoot = LabelmeIO.ResolveRoot(dir);

        // 抽帧页的默认输出目录跟着工作区走（用户手动改过就不动）
        RefreshVideoOutputDirOnDatasetChange();

        // 1) 清空界面：预览图、标注框、对象面板、标签面板
        ClearPreview();
        _selectedPath = null;
        _shapes.Clear();
        _selectedShape = null;
        AnnotationCanvas.Children.Clear();
        _visuals.Clear();
        HideOverlay();

        _objectPanelItems.Clear();
        ObjectPanelListBox.ItemsSource = null;
        _labelPanelItems.Clear();
        LabelPanelListBox.ItemsSource = null;

        ImageInfoTextBlock.Text = "";
        AnnotationCountTextBlock.Text = "0 个框";

        // 2) 按目录重新加载标签（tag.yaml 优先，没有则创建）
        bool created = _labelManager.LoadForDirectory(_datasetRoot);
        RefreshLabelCombo();
        RefreshLabelPanel();
        RefreshObjectPanel();

        // 3) 刷新验证页的模型列表
        RefreshVerifyModels();

        // 4) 自动标注工具条自动加载当前目录下的模型（无需手动点「选择模型」）
        AutoLoadAutoLabelModelOnDirectoryChanged();

        if (!string.IsNullOrWhiteSpace(_datasetRoot) && Directory.Exists(_datasetRoot))
        {
            string layout = $"图片/JSON → {LabelmeIO.GetImagesDirectory(_datasetRoot)}" +
                            $"    YOLO → {LabelmeIO.GetLabelsDirectory(_datasetRoot)}";

            StatusTextBlock.Text = created
                ? $"已切换到目录：{_datasetRoot}（已创建 {LabelManager.TagFileName}，共 {_labelManager.Labels.Count} 个类别）"
                : $"已切换到目录：{_datasetRoot}（{LabelManager.TagFileName} 共 {_labelManager.Labels.Count} 个类别）";

            StatusTextBlock.Text += "    " + layout;
        }
        else
        {
            StatusTextBlock.Text = "目录无效，界面已清空";
        }

        // 目录切换后刷新训练页（真实标注统计 + 配置默认值 Project/Data）
        RefreshTrainingSummary();
        RefreshTrainingConfigDefaults();
    }

    /// <summary>把标签管理器中的标签同步到下拉框。</summary>
    private void RefreshLabelCombo()
    {
        string previous = CurrentLabelComboBox.SelectedItem as string ?? "";
        CurrentLabelComboBox.ItemsSource = null;
        CurrentLabelComboBox.ItemsSource = _labelManager.Labels;

        if (previous.Length > 0 && _labelManager.Contains(previous))
            CurrentLabelComboBox.SelectedItem = previous;
        else if (_labelManager.Labels.Count > 0)
            CurrentLabelComboBox.SelectedIndex = 0;

        UpdateCurrentLabelCaption();
    }

    private void ManageLabels_Click(object sender, RoutedEventArgs e)
    {
        var win = new LabelManagerWindow(_labelManager, CurrentLabelComboBox.SelectedItem as string ?? "")
        {
            Owner = this
        };

        win.ShowDialog();

        // 处理批量删除的标签：同步清理磁盘所有标注文件
        if (win.DeletedLabels.Count > 0 && !string.IsNullOrEmpty(_datasetRoot) && Directory.Exists(_datasetRoot))
        {
            var remaining = _labelManager.Snapshot();
            int totalAffected = 0;
            foreach (var deleted in win.DeletedLabels)
            {
                totalAffected += LabelmeIO.RemoveLabelFromAllAnnotations(deleted, _datasetRoot, remaining);
            }

            // 从当前图片内存标注中也删掉这些标签
            _shapes.RemoveAll(s => win.DeletedLabels.Contains(s.Label));

            // 从磁盘 reload 当前图片
            if (!string.IsNullOrEmpty(_currentImagePath) && File.Exists(LabelmeIO.GetLabelmePath(_currentImagePath, _datasetRoot)))
            {
                LoadAnnotationFromDisk(_currentImagePath);
            }

            if (totalAffected > 0)
                StatusTextBlock.Text = $"已清理 {win.DeletedLabels.Count} 个标签 — 影响 {totalAffected} 张图片的标注";
        }

        RenderAnnotations();
        RefreshLabelCombo();
        RefreshLabelPanel();

        if (win.SelectedLabel.Length > 0 && _labelManager.Contains(win.SelectedLabel))
            CurrentLabelComboBox.SelectedItem = win.SelectedLabel;
    }

    // ---------------- 存取 ----------------

    /// <summary>
    /// 从磁盘读取已有标注：
    ///   · 有 Labelme JSON → 以它为准（即使内容为空，也不再回退 txt，
    ///     否则「清空标注」后旧的 txt 会把已删除的框复活）；
    ///   · 没有 JSON → 退而读取 YOLO txt。
    /// </summary>
    private void LoadAnnotationFromDisk(string imagePath)
    {
        _shapes.Clear();

        if (LabelmeIO.LabelmeExists(imagePath, _datasetRoot))
        {
            _shapes.AddRange(LabelmeIO.LoadLabelme(imagePath, _datasetRoot));
            return;
        }

        var fromYolo = LabelmeIO.LoadYolo(imagePath, _imagePixelWidth, _imagePixelHeight,
                                         _labelManager.Snapshot(), _datasetRoot);
        if (fromYolo.Count > 0) _shapes.AddRange(fromYolo);
    }

    /// <summary>
    /// 重新从磁盘读取当前图片的标注（覆盖当前内存中的标注）。
    /// 标注现在会自动写盘，此方法只在需要丢弃内存改动时使用。
    /// </summary>
    private void ReloadAnnotationFromDisk()
    {
        if (_currentImagePath == null) return;

        LoadAnnotationFromDisk(_currentImagePath);
        _selectedShape = null;
        RefreshObjectPanel();
        RenderAnnotations();
        StatusTextBlock.Text = $"已载入 {_shapes.Count} 个标注框";
    }

    // ---------------- 键盘 ----------------

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 文本输入时不拦截按键
        if (e.OriginalSource is TextBox || e.OriginalSource is ComboBox) return;

        // 多边形绘制中：Enter/空格闭合、Esc 取消、Backspace/Delete 撤点
        if (_isDrawingPolygon && HandlePolygonKeyDown(e.Key))
        {
            e.Handled = true;
            return;
        }

        // 圆形拖拽绘制中：Esc 仅取消当前圆，不退出标注模式
        if (_dragMode == DragMode.CircleDraw && e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelCircleDrawing(silent: false);
            return;
        }

        // 魔棒工具：Esc 取消拖拽 / 清空已保留的选区
        if (_annotationTool == AnnotationTool.MagicWand && e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelMagicWandDrawing(silent: false);
            return;
        }

        // 智能抠图工具：Esc 取消拖框 / 清空分割预览
        if (_annotationTool == AnnotationTool.GrabCut && e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelGrabCutDrawing(silent: false);
            return;
        }

        // V：箭头选择/编辑工具
        if (e.Key == Key.V)
        {
            e.Handled = true;
            SelectToolToggle.IsChecked = true;
            SelectToolToggle_Click(this, new RoutedEventArgs());
            return;
        }

        // R / P：矩形 / 多边形工具切换（与工具栏按钮一致）
        if (e.Key == Key.R)
        {
            e.Handled = true;
            RectangleToolToggle_Click(this, new RoutedEventArgs());
            return;
        }
        if (e.Key == Key.P)
        {
            e.Handled = true;
            PolygonToolToggle.IsChecked = true;
            PolygonToolToggle_Click(this, new RoutedEventArgs());
            return;
        }
        if (e.Key == Key.Q)
        {
            e.Handled = true;
            QuadToolToggle.IsChecked = true;
            QuadToolToggle_Click(this, new RoutedEventArgs());
            return;
        }
        if (e.Key == Key.C)
        {
            e.Handled = true;
            CircleToolToggle.IsChecked = true;
            CircleToolToggle_Click(this, new RoutedEventArgs());
            return;
        }
        if (e.Key == Key.O)
        {
            e.Handled = true;
            RotationToolToggle.IsChecked = true;
            RotationToolToggle_Click(this, new RoutedEventArgs());
            return;
        }
        if (e.Key == Key.M)
        {
            e.Handled = true;
            MagicWandToolToggle.IsChecked = true;
            MagicWandToolToggle_Click(this, new RoutedEventArgs());
            return;
        }
        if (e.Key == Key.G)
        {
            e.Handled = true;
            GrabCutToolToggle.IsChecked = true;
            GrabCutToolToggle_Click(this, new RoutedEventArgs());
            return;
        }

        // 魔棒工具：回车确认累积选区（与右键等价）
        if (_annotationTool == AnnotationTool.MagicWand && e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitMagicWandSelection();
            return;
        }

        // 智能抠图工具：回车确认分割结果（与右键等价）
        if (_annotationTool == AnnotationTool.GrabCut && e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitGrabCutSelection();
            return;
        }

        if (e.Key == Key.W)
        {
            e.Handled = true;
            ToggleAnnotationMode();
            return;
        }

        // I 键：运行自动标注（与工具条上的「运行 (i)」一致）
        if (e.Key == Key.I)
        {
            e.Handled = true;
            AutoLabelRun_Click(this, new RoutedEventArgs());
            return;
        }

        // Ctrl+Z / Ctrl+Y：撤销 / 重做
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Z)
        {
            e.Handled = true;
            AnnotationUndoButton_Click(this, new RoutedEventArgs());
            return;
        }
        if ((Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Y) ||
            (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.Z))
        {
            e.Handled = true;
            AnnotationRedoButton_Click(this, new RoutedEventArgs());
            return;
        }

        // Delete：删除选中框
        if (e.Key == Key.Delete)
        {
            if (_annotationMode && _selectedShape != null)
            {
                e.Handled = true;
                DeleteSelectedShape();
            }
            return;
        }

        // 空格 / PageDown：下一张；Backspace / PageUp：上一张（全局）
        if (e.Key == Key.Space || e.Key == Key.PageDown)
        {
            e.Handled = true;
            GoToRelativeImage(1);
            return;
        }
        if (e.Key == Key.Back || e.Key == Key.PageUp)
        {
            e.Handled = true;
            GoToRelativeImage(-1);
            return;
        }

        // ←/→：翻页（未选中框时）；如果有选中框，交给下面的微调逻辑
        if ((e.Key == Key.Right || e.Key == Key.Left) && !(_annotationMode && _selectedShape != null))
        {
            e.Handled = true;
            GoToRelativeImage(e.Key == Key.Right ? 1 : -1);
            return;
        }

        // 方向键微调选中框的位置（矩形移动外接框；多边形平移全部顶点）；多边形绘制中不微调
        if (_annotationMode && _selectedShape != null && !_isDrawingPolygon &&
            e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
        {
            e.Handled = true;
            double step = Keyboard.Modifiers == ModifierKeys.Shift ? 10 : 1;
            double dx = 0, dy = 0;

            switch (e.Key)
            {
                case Key.Left: dx = -step; break;
                case Key.Right: dx = step; break;
                case Key.Up: dy = -step; break;
                case Key.Down: dy = step; break;
            }

            if (_selectedShape.IsCircle)
            {
                NudgeCircle(_selectedShape, dx, dy);
            }
            else if (_selectedShape.IsRotation)
            {
                NudgeRotation(_selectedShape, dx, dy);
            }
            else if (_selectedShape.HasPolygonGeometry)
            {
                NudgePolygon(_selectedShape, dx, dy);
            }
            else
            {
                _selectedShape.X += dx;
                _selectedShape.Y += dy;
                _selectedShape.X = Math.Clamp(_selectedShape.X, 0,
                    Math.Max(0, _imagePixelWidth - _selectedShape.Width));
                _selectedShape.Y = Math.Clamp(_selectedShape.Y, 0,
                    Math.Max(0, _imagePixelHeight - _selectedShape.Height));
            }

            RefreshShapeVisual(_selectedShape);
            UpdateShapeInfo(_selectedShape);

            // 位置微调 → 自动写盘
            ScheduleAutoSave();
            return;
        }

        if (e.Key == Key.Escape && _annotationMode)
        {
            e.Handled = true;
            ToggleAnnotationMode();
        }
    }

    // ============================================================
    // 画布交互：Ctrl+滚轮缩放 + 右键拖动平移
    // ============================================================

    /// <summary>Ctrl+鼠标滚轮：以鼠标位置为中心缩放；非 Ctrl 时交给 ScrollViewer 原生滚动。</summary>
    private void ImageScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (PreviewImage?.Source == null || ImageScrollViewer == null) return;

        // 魔棒工具：普通滚轮直接调节容差（拦截原生滚动）；Ctrl+滚轮仍保留画布缩放；鼠标拖拽调容差中不重复处理。
        if (_annotationTool == AnnotationTool.MagicWand &&
            (Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control)
        {
            e.Handled = true;
            if (!_magicWandActive)
            {
                int next = MagicWandSelector.ComputeWheelThreshold(
                    (int)Math.Round(MagicWandThresholdSlider.Value), e.Delta,
                    Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
                if (next != (int)Math.Round(MagicWandThresholdSlider.Value))
                    MagicWandThresholdSlider.Value = next; // 触发 ValueChanged：同步数值/文本，并按已有种子实时重算预览
                StatusTextBlock.Text = $"魔棒：容差 {(int)Math.Round(MagicWandThresholdSlider.Value)}（滚轮调节，Shift 加速；Ctrl+滚轮缩放画布）；单击选色，右键/回车确认";
            }
            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control)
            return; // 非 Ctrl → 让 ScrollViewer 正常滚动

        e.Handled = true;

        double factor = e.Delta > 0 ? 1.2 : 1 / 1.2;
        Point mouseInViewer = e.GetPosition(ImageScrollViewer);

        // 记录鼠标指向的图片位置（缩放前）
        double relX = (ImageScrollViewer.HorizontalOffset + mouseInViewer.X) / ImageCanvas.Width;
        double relY = (ImageScrollViewer.VerticalOffset + mouseInViewer.Y) / ImageCanvas.Height;

        ChangeZoom(factor);

        // 按新尺寸 + 原相对位置 → 调整 ScrollViewer 偏移，让鼠标指向点视觉上不动
        double newW = ImageCanvas.Width;
        double newH = ImageCanvas.Height;

        // 处理 HorizontalContentAlignment="Center" / VerticalContentAlignment="Center" 的居中偏移
        double vw = ImageScrollViewer.ViewportWidth;
        double vh = ImageScrollViewer.ViewportHeight;
        double offsetX = newW < vw ? (vw - newW) / 2 : 0;
        double offsetY = newH < vh ? (vh - newH) / 2 : 0;

        ImageScrollViewer.ScrollToHorizontalOffset(Math.Max(0, relX * newW - mouseInViewer.X - offsetX));
        ImageScrollViewer.ScrollToVerticalOffset(Math.Max(0, relY * newH - mouseInViewer.Y - offsetY));
    }

    /// <summary>右键按下：开始 Pan 平移。</summary>
    private void ImageScrollViewer_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (PreviewImage?.Source == null || ImageScrollViewer == null) return;

        // 魔棒工具下右键用于确认提交选区，不启动画布平移
        if (_annotationTool == AnnotationTool.MagicWand)
        {
            CommitMagicWandSelection();
            e.Handled = true;
            return;
        }

        // 智能抠图工具下右键用于确认提交分割结果，不启动画布平移
        if (_annotationTool == AnnotationTool.GrabCut)
        {
            CommitGrabCutSelection();
            e.Handled = true;
            return;
        }

        _isPanning = true;
        _panStartOffset = new Point(ImageScrollViewer.HorizontalOffset, ImageScrollViewer.VerticalOffset);
        _panStartMouse = e.GetPosition(ImageScrollViewer);
        ImageScrollViewer.CaptureMouse();
        ImageCanvas.Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    /// <summary>右键拖动中：更新 ScrollViewer 偏移实现平移。</summary>
    private void ImageScrollViewer_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning || ImageScrollViewer == null) return;

        Point p = e.GetPosition(ImageScrollViewer);
        double dx = p.X - _panStartMouse.X;
        double dy = p.Y - _panStartMouse.Y;

        ImageScrollViewer.ScrollToHorizontalOffset(_panStartOffset.X - dx);
        ImageScrollViewer.ScrollToVerticalOffset(_panStartOffset.Y - dy);
    }

    /// <summary>右键松开：结束 Pan 平移。</summary>
    private void ImageScrollViewer_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanning) return;

        _isPanning = false;
        ImageScrollViewer.ReleaseMouseCapture();
        ImageCanvas.Cursor = _annotationMode ? Cursors.Cross : Cursors.Arrow;
        e.Handled = true;
    }
}
