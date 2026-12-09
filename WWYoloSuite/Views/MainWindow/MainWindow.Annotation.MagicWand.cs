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
/// M6.5 魔棒（连续颜色区域选择）交互：
/// 左键按下播种并拖动调容差（画布位移 / 灵敏度 3.0，对齐 X-AnyLabeling），松开保留预览；
/// 右键或回车确认，用当前类别直接生成多边形（不弹类别框）；Esc 清空。
/// Shift+左键追加选区（加选），Alt+左键从选区扣除（减选）；「全局相似」开关切换为不连通色彩范围。
/// 像素与算法在 <see cref="MagicWandSelector"/>（纯 C# 零依赖，LAB 距离 / 洪水填充 / mask 并差 / 多轮廓）。
/// </summary>
public partial class MainWindow
{
    /// <summary>魔棒预览多边形集合（累积选区可能含多个连通块）。</summary>
    private readonly List<Polygon> _magicWandPreviewPolys = new();

    /// <summary>是否正在左键拖拽调容差（按下到松开之间）。</summary>
    private bool _magicWandActive;

    /// <summary>种子点（图像像素坐标）。</summary>
    private Point? _magicWandSeedPixel;

    /// <summary>按下时的画布坐标，用于按拖动距离调整容差。</summary>
    private Point _magicWandStartCanvas;

    /// <summary>种子颜色到全图的距离缓存；拖动调容差时只重算洪水填充，不重复算距离。</summary>
    private double[]? _magicWandDistance;

    /// <summary>当前容差（0–255），与工具栏滑块双向同步。</summary>
    private int _magicWandThreshold = 15;

    /// <summary>本次按下时滑块基础容差快照；拖动增量始终基于它，避免与被反向同步的当前值累积导致阈值暴涨。</summary>
    private int _magicWandBaseThreshold = 15;

    /// <summary>本次拖拽的合并结果 mask（松开时写回累积 mask）。</summary>
    private byte[]? _magicWandDragDisplayMask;

    /// <summary>跨多次播种累积的选区 mask（加选/减选/替换）。</summary>
    private byte[]? _magicWandAccumMask;

    /// <summary>每次按下时累积 mask 的快照，拖拽中据此与本次 mask 合并，避免逐帧重复叠加。</summary>
    private byte[]? _magicWandAccumSnapshot;

    /// <summary>本次播种的合并模式：替换 / 加选 / 减选。</summary>
    private MagicWandCombineMode _magicWandCombine = MagicWandCombineMode.Replace;

    /// <summary>全局相似模式（不要求连通）。</summary>
    private bool _magicWandGlobal;

    /// <summary>当前图片的像素缓存（Bgra32），同图重复播种不重复解码。</summary>
    private byte[]? _magicWandCachePixels;
    private string? _magicWandCachePath;
    private int _magicWandCacheW;
    private int _magicWandCacheH;

    private enum MagicWandCombineMode { Replace, Add, Subtract }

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
            MagicWandOptionsPanel.Visibility = Visibility.Visible;
            ImageCanvas.Cursor = Cursors.Cross;
            StatusTextBlock.Text = "魔棒：左键单击选色，按住拖动微调容差（拖回可减小）；松开后右键/回车确认；Shift 加选、Alt 减选；Esc 清空（M 键切换）";
        }
        else
        {
            SelectRectangleTool();
        }
    }

    /// <summary>容差滑块：更新容差与数值；松开待确认状态下手动拖滑块时，基于最近一次播种实时重算选区。</summary>
    private void MagicWandThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (MagicWandThresholdText == null) return;
        _magicWandThreshold = (int)Math.Round(e.NewValue);
        MagicWandThresholdText.Text = _magicWandThreshold.ToString();

        // 拖拽中由鼠标移动反向同步滑块，UpdateMagicWandDrag 已负责重算，这里不重复。
        if (_magicWandActive) return;

        byte[]? current = ComputeCurrentMagicWandMask(_magicWandThreshold);
        if (current == null) return;

        // 松开后滑块微调：以最近一次播种的颜色/种子重算并整体替换当前预览
        // （多次 Shift/Alt 合并后再拖滑块会回到最近一次播种的选区，属预期）。
        _magicWandAccumMask = current;
        RenderMagicWandPreview(current);
        StatusTextBlock.Text = $"魔棒：容差 {_magicWandThreshold}，右键/回车确认；Shift 加选、Alt 减选，Esc 清空";
    }

    /// <summary>「全局相似」开关：切换不连通色彩范围模式。</summary>
    private void MagicWandGlobalToggle_Click(object sender, RoutedEventArgs e)
    {
        _magicWandGlobal = MagicWandGlobalToggle.IsChecked == true;
        StatusTextBlock.Text = _magicWandGlobal
            ? "魔棒：全局相似模式（选中全图颜色相近像素，不要求连通）"
            : "魔棒：连通区域模式（仅选中与种子相连的相似区域）";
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

    /// <summary>魔棒工具下鼠标按下：播种、确定加/减/替换模式、开始拖拽调容差。</summary>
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

        // 修饰键决定合并模式：Shift 加选、Alt 减选、否则替换
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        bool alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        _magicWandCombine = shift ? MagicWandCombineMode.Add
            : alt ? MagicWandCombineMode.Subtract
            : MagicWandCombineMode.Replace;

        if (_magicWandCombine == MagicWandCombineMode.Replace)
            _magicWandAccumMask = null;

        _magicWandAccumSnapshot = (byte[]?)_magicWandAccumMask?.Clone();
        _magicWandSeedPixel = new Point(sx, sy);
        _magicWandStartCanvas = canvasP;
        _magicWandThreshold = (int)Math.Clamp(MagicWandThresholdSlider.Value, 0, 255);
        _magicWandBaseThreshold = _magicWandThreshold;
        _magicWandDistance = MagicWandSelector.ComputeLabDistance(pixels, w, h, 4, true, sx, sy, 0.5);
        _magicWandDragDisplayMask = null;
        _magicWandActive = true;

        _dragMode = DragMode.MagicWand;
        AnnotationCanvas.CaptureMouse();

        UpdateMagicWandDragPreview();
        StatusTextBlock.Text = $"魔棒：容差 {_magicWandThreshold}，单击即可选色，按住拖动微调（拖回减小）；松开后右键/回车确认；Shift 加选、Alt 减选";
    }

    /// <summary>拖拽中按画布位移调整容差（参考：默认值 + 视图像素位移 / 灵敏度 3.0，缩放一致）。</summary>
    private void UpdateMagicWandDrag(Point canvasP)
    {
        if (!_magicWandActive || _magicWandDistance == null || _magicWandSeedPixel == null)
            return;

        // 增量始终相对按下时的基础容差（_magicWandBaseThreshold），不能用会被滑块反向同步的 _magicWandThreshold：
        // 否则每帧在已增大的阈值上再叠加总位移，形成正反馈，轻微滑动就冲到 255 选中全屏。
        double dragDistance = (canvasP - _magicWandStartCanvas).Length;
        int threshold = Math.Clamp((int)Math.Round(_magicWandBaseThreshold + dragDistance / 3.0), 0, 255);

        if (threshold != (int)MagicWandThresholdSlider.Value)
            MagicWandThresholdSlider.Value = threshold; // ValueChanged 同步 _magicWandThreshold 与文本

        UpdateMagicWandDragPreview();
        StatusTextBlock.Text = $"魔棒：容差 {threshold}，松开后右键/回车确认；Shift 加选、Alt 减选";
    }

    /// <summary>按当前容差与全局/连通模式计算单次播种 mask；无有效种子/距离时返回 null。</summary>
    private byte[]? ComputeCurrentMagicWandMask(int threshold)
    {
        if (_magicWandDistance == null || _magicWandSeedPixel == null || _magicWandCacheW <= 0)
            return null;

        int sx = (int)_magicWandSeedPixel.Value.X;
        int sy = (int)_magicWandSeedPixel.Value.Y;

        return _magicWandGlobal
            ? MagicWandSelector.SelectGlobalMask(_magicWandDistance, threshold)
            : MagicWandSelector.FloodFill(_magicWandDistance, _magicWandCacheW, _magicWandCacheH, sx, sy, threshold);
    }

    /// <summary>按当前容差计算本次 mask，并与按下时快照按加/减/替换合并，刷新预览。</summary>
    private void UpdateMagicWandDragPreview()
    {
        byte[]? current = ComputeCurrentMagicWandMask(_magicWandThreshold);
        if (current == null) return;

        byte[] display;
        switch (_magicWandCombine)
        {
            case MagicWandCombineMode.Add:
                display = MagicWandSelector.UnionMasks(
                    _magicWandAccumSnapshot ?? new byte[_magicWandCacheW * _magicWandCacheH], current);
                break;
            case MagicWandCombineMode.Subtract:
                display = MagicWandSelector.SubtractMask(
                    _magicWandAccumSnapshot ?? new byte[_magicWandCacheW * _magicWandCacheH], current);
                break;
            default:
                display = current;
                break;
        }

        _magicWandDragDisplayMask = display;
        RenderMagicWandPreview(display);
    }

    /// <summary>左键松开：结束拖拽，把最终合并 mask 写回累积，保留预览等待确认（不提交）。</summary>
    private void FinishMagicWandDrag()
    {
        if (_magicWandDragDisplayMask != null)
            _magicWandAccumMask = _magicWandDragDisplayMask;

        _magicWandActive = false;
        _magicWandAccumSnapshot = null;
        _magicWandDragDisplayMask = null;
        // 保留 _magicWandDistance / _magicWandSeedPixel，供松开后拖动容差滑块实时重算；提交/Esc/切图时由 ClearMagicWandSelection 清除。

        if (_magicWandAccumMask != null)
            RenderMagicWandPreview(_magicWandAccumMask);

        StatusTextBlock.Text = "魔棒：选区已保留，右键或回车确认生成多边形；可继续 Shift 加选 / Alt 减选，Esc 清空";
    }

    /// <summary>把 mask 的所有外轮廓渲染为青色半透明预览多边形。</summary>
    private void RenderMagicWandPreview(byte[] mask)
    {
        foreach (var poly in _magicWandPreviewPolys)
            OverlayCanvas.Children.Remove(poly);
        _magicWandPreviewPolys.Clear();

        if (mask == null || _magicWandCacheW <= 0)
            return;

        var contours = MagicWandSelector.ExtractAllExternalContours(mask, _magicWandCacheW, _magicWandCacheH);
        var polygons = MagicWandSelector.SimplifyContours(contours, 0.5);
        double scale = _displayScale <= 0 ? 1.0 : _displayScale;

        foreach (var pixel in polygons)
        {
            var points = new PointCollection();
            foreach (var pt in pixel)
                points.Add(new Point(pt[0] * scale, pt[1] * scale));

            var poly = new Polygon
            {
                Points = points,
                Stroke = new SolidColorBrush(Color.FromRgb(0, 200, 255)),
                StrokeThickness = 2,
                Fill = new SolidColorBrush(Color.FromArgb(110, 0, 200, 255)),
                IsHitTestVisible = false
            };
            OverlayCanvas.Children.Add(poly);
            _magicWandPreviewPolys.Add(poly);
        }
    }

    /// <summary>右键 / 回车确认：把累积选区的所有轮廓用当前类别一次性提交为 polygon（不弹框）。</summary>
    private void CommitMagicWandSelection()
    {
        if (_magicWandActive)
            FinishMagicWandDrag();

        if (_magicWandAccumMask == null)
        {
            StatusTextBlock.Text = "魔棒：请先在目标颜色上按下左键拖动选择区域";
            return;
        }

        var contours = MagicWandSelector.ExtractAllExternalContours(
            _magicWandAccumMask, _magicWandCacheW, _magicWandCacheH);
        var polygons = MagicWandSelector.SimplifyContours(contours, 0.5);

        if (polygons.Count == 0)
        {
            StatusTextBlock.Text = "魔棒：选区为空或过小，请调整容差后重试";
            ClearMagicWandSelection();
            return;
        }

        string label = CurrentLabelComboBox.SelectedItem as string ?? "";
        if (string.IsNullOrWhiteSpace(label))
        {
            StatusTextBlock.Text = "魔棒：请先在右侧标签面板选择一个类别，再确认生成";
            return;
        }

        PushUndoSnapshot();

        AnnotationShape? last = null;
        foreach (var pixel in polygons)
        {
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (var pt in pixel)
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

        int count = polygons.Count;
        ClearMagicWandSelection();
        StatusTextBlock.Text = $"已添加 {count} 个魔棒多边形：{label}";
    }

    /// <summary>清空累积选区与预览（提交后 / Esc / 切图时调用）。</summary>
    private void ClearMagicWandSelection()
    {
        _magicWandAccumMask = null;
        _magicWandAccumSnapshot = null;
        _magicWandDragDisplayMask = null;
        _magicWandDistance = null;
        _magicWandSeedPixel = null;
        _magicWandActive = false;

        foreach (var poly in _magicWandPreviewPolys)
            OverlayCanvas.Children.Remove(poly);
        _magicWandPreviewPolys.Clear();
    }

    /// <summary>取消魔棒拖拽 / 清空预览（切工具、切图、退出标注、Esc 时调用）。</summary>
    private void CancelMagicWandDrawing(bool silent)
    {
        bool wasActive = _magicWandActive || _magicWandAccumMask != null || _magicWandPreviewPolys.Count > 0;

        ClearMagicWandSelection();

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
}
