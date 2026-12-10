using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WWYoloSuite;

/// <summary>
/// 一条检测结果（验证页用）。
/// </summary>
internal sealed class VerifyDetection
{
    public string Label { get; set; } = "";
    public double Score { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }

    /// <summary>seg 分割掩码轮廓（原图像素坐标）；detect 模型或掩码顶点不足时为 null。</summary>
    public List<Point>? MaskPolygon { get; set; }

    /// <summary>是否具备可绘制的 seg 多边形（≥3 点）。</summary>
    public bool HasMask => MaskPolygon is { Count: >= 3 };

    /// <summary>obb 旋转框四角（原图像素坐标，顺时针）；非 obb 模型或点数不足时为 null。</summary>
    public List<Point>? ObbPolygon { get; set; }

    /// <summary>是否具备可绘制的 obb 旋转四边形（≥4 点）。</summary>
    public bool HasObb => ObbPolygon is { Count: >= 4 };

    public string Display =>
        $"{Label}  {Score:0.00}  [{X:0},{Y:0} – {X + Width:0},{Y + Height:0}]";
}

/// <summary>
/// 验证页：绑定一个窗口，用选中的 YOLO 模型实时检测窗口内容。
///
/// 参考 E:\python\yolo-trainer--main\yolo-trainer--main 的「检测」页，但按本项目实际情况调整：
///   - 参考源码用 mss 抓屏幕矩形（没有真正的窗口绑定）；本项目用已有的 ScreenCapture.CaptureWindow
///     按 HWND 抓目标窗口，窗口移动/被遮挡都能正确抓到。
///   - 参考源码三套推理架构（一次性子进程 / 共享 Hub / 同步 legacy）；本项目统一用一套常驻 worker，
///     模型常驻显存，一请求一响应 + C# 侧节流。
/// </summary>
/// <summary>验证页检测源。</summary>
internal enum VerifySource
{
    Image,
    Video,
    Window,
}

public partial class MainWindow
{
    // ---------------- 状态 ----------------

    /// <summary>验证页绑定的窗口句柄（IntPtr.Zero = 未绑定）。</summary>
    private IntPtr _verifyWindowHandle = IntPtr.Zero;

    /// <summary>绑定窗口的标题。</summary>
    private string _verifyWindowTitle = "";

    /// <summary>验证页当前选中的模型路径（来自 yaml 配置的 ONNX，与自动标注页一致）。</summary>
    private string _verifyModelPath = "";

    /// <summary>验证页模型下拉框的当前项（含 yaml 的 conf/iou）。</summary>
    private List<AutoLabelModelItem> _verifyModelItems = new();

    /// <summary>上一次套用 yaml 阈值对应的模型路径（避免刷新列表时覆盖用户手改的值）。</summary>
    private string _verifyConfigAppliedTo = "";

    /// <summary>模型是否已成功加载进 worker。</summary>
    private bool _verifyModelLoaded;

    /// <summary>推理 worker 进程。</summary>
    private Process? _verifyWorker;
    private UiLogBatcher? _verifyLogBatcher;   // 验证 worker 普通日志批量刷新到 UI

    /// <summary>worker 脚本路径。</summary>
    private string _verifyWorkerScriptPath = "";

    /// <summary>是否正在实时检测。</summary>
    private bool _verifyRunning;

    /// <summary>是否有一帧正在推理中（背压：期间不再发新帧）。</summary>
    private bool _verifyFramePending;

    /// <summary>点了「开始检测」但模型仍在加载：加载完成后要自动启动实时循环。</summary>
    private bool _verifyWaitingToStart;

    /// <summary>点了「单帧检测」但模型仍在加载：加载完成后要抓一帧推理。</summary>
    private bool _verifyWaitingSingleFrame;

    /// <summary>当前检测源（图片 / 视频 / 窗口）。</summary>
    private VerifySource _verifySource = VerifySource.Window;

    /// <summary>待检测的图片原始帧。</summary>
    private BitmapSource? _verifyImageFrame;

    /// <summary>点了「检测图片」但模型仍在加载：加载完成后立即推理该图片。</summary>
    private bool _verifyWaitingImage;

    /// <summary>视频文件与状态（帧由 worker 读取并回传）。</summary>
    private string _verifyVideoPath = "";
    private int _verifyVideoIndex;
    private int _verifyVideoTotal;
    private bool _verifyVideoOpened;
    private double _verifyVideoFps;

    /// <summary>拖动时间轴去抖（避免每格都发 seek）。</summary>
    private DispatcherTimer? _verifySeekTimer;

    /// <summary>程序自己在改 Slider.Value，不要回环触发 seek。</summary>
    private bool _verifyVideoSeekSetting;

    /// <summary>用户正在拖动时间轴：期间不读新帧，避免与 seek 交错。</summary>
    private bool _verifyVideoSeekPending;

    /// <summary>实时检测抓帧节流计时器。</summary>
    private DispatcherTimer? _verifyTimer;

    /// <summary>最近一次检测结果。</summary>
    private readonly List<VerifyDetection> _verifyDetections = new();

    /// <summary>当前帧序号。</summary>
    private int _verifyFrameIndex;

    /// <summary>最近一次带框图像（供「保存标注图」使用）。</summary>
    private BitmapSource? _verifyLastAnnotated;

    /// <summary>最近一次原始窗口截图（供单帧重画使用）。</summary>
    private BitmapSource? _verifyLastRaw;

    /// <summary>最近一次推理耗时（毫秒）。</summary>
    private double _verifyLastElapsed;

    /// <summary>模型类别名（worker 加载后回报）。</summary>
    private readonly List<string> _verifyClassNames = new();

    /// <summary>worker 的 stdout/stderr 日志缓冲（避免每行都刷 UI）。</summary>
    private readonly List<string> _verifyPendingLogs = new();

    /// <summary>参数滑块调整日志防抖计时器（停手后合并输出一次）。</summary>
    private DispatcherTimer? _verifyParamLogTimer;
    private bool _suppressVerifyParamLog;
    private double _lastLoggedConf = 0.25;
    private double _lastLoggedIou = 0.45;
    private string? _lastLoggedFps = "10";

    // ---------------- 初始化 ----------------

    /// <summary>初始化验证页控件（构造时调用一次）。</summary>
    private void InitVerifyControls()
    {
        _suppressVerifyParamLog = true;
        VerifyConfidenceSlider.Value = 0.25;
        VerifyIouSlider.Value = 0.45;
        VerifyFpsTextBox.Text = "10";
        _lastLoggedConf = 0.25;
        _lastLoggedIou = 0.45;
        _lastLoggedFps = "10";
        _suppressVerifyParamLog = false;
        UpdateVerifyConfidenceText();
        UpdateVerifyIouText();
        UpdateVerifyTargetDisplay();
        RefreshVerifyModels();
        UpdateVerifyModelDisplay();
        UpdateVerifyButtons();
        UpdateVerifySourceUi();
        _verifySeekTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _verifySeekTimer.Tick += VerifySeekTimer_Tick;
    }

    private void UpdateVerifyConfidenceText()
    {
        // XAML 加载期设置 Slider.Minimum 会触发 ValueChanged，
        // 此时后面的 TextBlock 字段尚未注入，必须跳过。
        if (VerifyConfidenceSlider == null || VerifyConfidenceValueTextBlock == null) return;
        VerifyConfidenceValueTextBlock.Text =
            VerifyConfidenceSlider.Value.ToString("0.00", CultureInfo.InvariantCulture);
    }

    private void UpdateVerifyIouText()
    {
        if (VerifyIouSlider == null || VerifyIouValueTextBlock == null) return;
        VerifyIouValueTextBlock.Text =
            VerifyIouSlider.Value.ToString("0.00", CultureInfo.InvariantCulture);
    }

    // ---------------- 视频时间轴（拖动定位） ----------------

    private void VerifyVideoSeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_verifyVideoSeekSetting) return;
        if (VerifyVideoSeekSlider == null || !VerifyVideoSeekSlider.IsInitialized) return;

        UpdateVerifyVideoTimeText((int)Math.Round(VerifyVideoSeekSlider.Value));
        if (!_verifyVideoOpened || _verifyWorker == null) return;

        // 去抖：拖动过程中不每格都发 seek，停手 180ms 后定位一次
        _verifyVideoSeekPending = true;
        _verifySeekTimer?.Stop();
        _verifySeekTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _verifySeekTimer.Tick -= VerifySeekTimer_Tick;
        _verifySeekTimer.Tick += VerifySeekTimer_Tick;
        _verifySeekTimer.Start();
    }

    private void VerifySeekTimer_Tick(object? sender, EventArgs e)
    {
        _verifySeekTimer?.Stop();
        _verifyVideoSeekPending = false;
        if (!_verifyVideoOpened || _verifyWorker == null || VerifyVideoSeekSlider == null) return;
        int target = (int)Math.Round(VerifyVideoSeekSlider.Value);
        SendVerifyCommand(JsonSerializer.Serialize(new { cmd = "seek", index = target }));
        AppendVerifyLog($"定位到第 {target} 帧");
    }

    private void UpdateVerifyVideoTimeText(int frame)
    {
        if (VerifyVideoProgressTextBlock == null || VerifyVideoSeekSlider == null) return;
        int total = (int)Math.Round(VerifyVideoSeekSlider.Maximum);
        VerifyVideoProgressTextBlock.Text = $"{FormatVerifyVideoTime(frame)} / {FormatVerifyVideoTime(total)}";
    }

    private string FormatVerifyVideoTime(int frame)
    {
        double seconds = _verifyVideoFps > 0 ? frame / _verifyVideoFps : 0;
        int m = (int)(seconds / 60);
        int s = (int)(seconds % 60);
        return $"{m:00}:{s:00}";
    }

    /// <summary>程序设置时间轴位置（worker 回报帧时），不回环触发 seek。</summary>
    private void SetVerifyVideoPosition(int frame)
    {
        if (VerifyVideoSeekSlider == null) return;
        _verifyVideoSeekSetting = true;
        VerifyVideoSeekSlider.Value = Math.Max(VerifyVideoSeekSlider.Minimum,
            Math.Min(VerifyVideoSeekSlider.Maximum, frame));
        _verifyVideoSeekSetting = false;
        UpdateVerifyVideoTimeText(frame);
    }

    private void VerifyConfidenceSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateVerifyConfidenceText();
        ScheduleVerifyParamLog();
    }

    private void VerifyIouSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateVerifyIouText();
        ScheduleVerifyParamLog();
    }

    /// <summary>滑块拖动过程中高频触发，停手 350ms 后合并输出一次参数变更日志。</summary>
    private void ScheduleVerifyParamLog()
    {
        if (_suppressVerifyParamLog || !IsLoaded) return;
        if (_verifyParamLogTimer == null)
        {
            _verifyParamLogTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            _verifyParamLogTimer.Tick += (s, e) => FlushVerifyParamLog();
        }
        _verifyParamLogTimer.Stop();
        _verifyParamLogTimer.Start();
    }

    private void FlushVerifyParamLog()
    {
        _verifyParamLogTimer?.Stop();
        if (VerifyConfidenceSlider == null || VerifyIouSlider == null) return;

        var parts = new List<string>();
        double conf = VerifyConfidenceSlider.Value;
        if (Math.Abs(conf - _lastLoggedConf) > 0.001)
        {
            parts.Add($"置信度 {conf:0.00}");
            _lastLoggedConf = conf;
        }
        double iou = VerifyIouSlider.Value;
        if (Math.Abs(iou - _lastLoggedIou) > 0.001)
        {
            parts.Add($"IoU 阈值 {iou:0.00}");
            _lastLoggedIou = iou;
        }
        if (parts.Count > 0)
            AppendVerifyLog("参数调整：" + string.Join("｜", parts));
    }

    /// <summary>帧率输入框失焦或回车时提交并记录（仅在合法且变化时）。</summary>
    private void VerifyFpsTextBox_Commit(object sender, RoutedEventArgs e) => CommitVerifyFps();

    private void VerifyFpsTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitVerifyFps();
            e.Handled = true;
        }
    }

    private void CommitVerifyFps()
    {
        if (VerifyFpsTextBox == null) return;
        string raw = VerifyFpsTextBox.Text.Trim();
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double fps) || fps <= 0)
            return;
        int rounded = (int)Math.Round(fps);
        if (rounded < 1 || rounded > 60) return;
        string normalized = rounded.ToString(CultureInfo.InvariantCulture);
        if (string.Equals(normalized, _lastLoggedFps, StringComparison.Ordinal)) return;
        _lastLoggedFps = normalized;
        AppendVerifyLog($"帧率调整为 {normalized} fps");
    }

    // ---------------- 窗口绑定 ----------------

    /// <summary>「选择窗口」：从进程列表里挑一个顶层窗口。</summary>
    private void VerifySelectWindow_Click(object sender, RoutedEventArgs e)
    {
        var picker = new ProcessPickerWindow { Owner = this };
        if (picker.ShowDialog() == true)
            BindVerifyWindow(picker.SelectedHandle, picker.SelectedTitle);
    }

    /// <summary>「拖拽拾取」：复用截图页已有的鼠标穿透高亮层。</summary>
    private void VerifyPickWindow_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_dragging) return;
        _dragging = true;
        _leftButtonWasDown = true;
        _pickStarted = DateTime.Now;
        _highlightWindow = new WindowHighlightWindow();

        VerifyPickWindowButton.CaptureMouse();
        Mouse.OverrideCursor = Cursors.Cross;
        UseCrosshairCursorGlobally();
        VerifyPickWindowButton.Opacity = 0.6;
        VerifyStatusTextBlock.Text = "按住拖到目标窗口，松开绑定；按 Esc 取消";

        // 临时隐藏主窗口，避免遮挡要拾取的目标
        Hide();

        if (_hwndSource != null)
        {
            _pickCancelHotkeyRegistered = NativeMethods.RegisterHotKey(
                _hwndSource.Handle, PICK_CANCEL_HOTKEY_ID, 0, VK_ESCAPE);
        }

        _pickerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _pickerTimer.Tick += VerifyPickerTimer_Tick;
        _pickerTimer.Start();
        e.Handled = true;
    }

    private void VerifyPickWindow_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        if (TryGetWindowUnderCursor(out var handle, out var title, out _))
            BindVerifyWindow(handle, title);
        StopDrag();
        e.Handled = true;
    }

    private void VerifyPickerTimer_Tick(object? sender, EventArgs e)
    {
        if (DateTime.Now - _pickStarted > TimeSpan.FromSeconds(15))
        {
            StopDrag();
            VerifyStatusTextBlock.Text = "窗口拾取超时，已取消";
            return;
        }

        // 轮询左键释放（主窗口隐藏后 WPF MouseUp 不会派发）
        bool leftDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0;
        if (!leftDown && _leftButtonWasDown)
        {
            if (TryGetWindowUnderCursor(out var vHandle, out var vTitle, out _))
                BindVerifyWindow(vHandle, vTitle);
            StopDrag();
            return;
        }
        _leftButtonWasDown = leftDown;

        if (TryGetWindowUnderCursor(out var handle, out _, out var rect))
            _highlightWindow?.ShowAt(handle, rect);
        else
            _highlightWindow?.Hide();
    }

    /// <summary>绑定窗口：仅验证页使用，不干扰截图页的 _targetHandle。</summary>
    private void BindVerifyWindow(IntPtr handle, string title)
    {
        if (handle == IntPtr.Zero) return;
        _verifyWindowHandle = handle;
        _verifyWindowTitle = title;
        UpdateVerifyTargetDisplay();
        UpdateVerifyButtons();
        SetVerifyStatus($"已绑定窗口「{title}」");
        AppendVerifyLog($"绑定窗口：{title}（HWND=0x{handle.ToInt64():X}）");
    }

    private void VerifyUnbindWindow_Click(object sender, RoutedEventArgs e)
    {
        StopVerifyLoop();
        _verifyWindowHandle = IntPtr.Zero;
        _verifyWindowTitle = "";
        UpdateVerifyTargetDisplay();
        UpdateVerifyButtons();
        VerifyPreviewImage.Source = null;
        VerifyPreviewHintTextBlock.Visibility = Visibility.Visible;
        VerifyPreviewHintTextBlock.Text = "未绑定窗口";
        SetVerifyStatus("已解除绑定");
    }

    private void UpdateVerifyTargetDisplay()
    {
        VerifyTargetTextBlock.Text = _verifyWindowHandle == IntPtr.Zero
            ? "未绑定窗口"
            : _verifyWindowTitle;
        VerifyTargetTextBlock.ToolTip = _verifyWindowHandle == IntPtr.Zero
            ? null
            : $"HWND=0x{_verifyWindowHandle.ToInt64():X}";
        VerifyUnbindWindowButton.Visibility =
            _verifyWindowHandle == IntPtr.Zero ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---------------- 模型（与自动标注页共用同一套 yaml 模型目录） ----------------

    /// <summary>
    /// 扫描工作区，填充验证页模型下拉框。列表规则与自动标注页完全一致：
    /// 只收录 ONNX、yaml 优先、同一模型只显示一次。
    /// </summary>
    private void RefreshVerifyModels()
    {
        if (VerifyModelComboBox == null) return;

        string current = _verifyModelPath;
        _verifyModelItems = AutoLabelModelCatalog.Build(_datasetRoot, TrainingModelTextBox.Text.Trim());

        VerifyModelComboBox.ItemsSource = _verifyModelItems;
        VerifyModelComboBox.DisplayMemberPath = "Display";

        if (_verifyModelItems.Count > 0)
        {
            int index = _verifyModelItems.FindIndex(
                i => string.Equals(i.Path, current, StringComparison.OrdinalIgnoreCase));
            VerifyModelComboBox.SelectedIndex = index >= 0 ? index : 0;
        }
        else
        {
            VerifyModelComboBox.SelectedIndex = -1;
        }

        // ItemsSource 变更时 SelectionChanged 不一定触发，显式套用一次
        ApplyVerifySelectedConfig();
        UpdateVerifyModelDisplay();
    }

    /// <summary>取当前选中的 ONNX 模型路径（与自动标注页 GetSelectedAutoLabelModel 对齐）。</summary>
    private string GetSelectedVerifyModel()
    {
        if (VerifyModelComboBox?.SelectedItem is AutoLabelModelItem item)
            return item.Path;
        return "";
    }

    /// <summary>
    /// 模型切换：把 yaml 里的置信度/IoU 套用到滑块（用户之后仍可手动改），
    /// 并让常驻服务里驻留的旧模型失效。
    /// </summary>
    private void VerifyModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 换模型 = 旧模型在 worker 里失效；停止实时循环并取消尚未完成的加载等待
        StopVerifyLoop();
        _verifyModelLoaded = false;
        _verifyWaitingToStart = false;
        _verifyWaitingSingleFrame = false;
        _verifyWaitingImage = false;
        ApplyVerifySelectedConfig();
        UpdateVerifyModelDisplay();
        UpdateVerifyButtons();
    }

    /// <summary>
    /// 把选中项（推理配置 yaml）里的 conf/iou 套用到验证页滑块。
    /// 只在「模型变了」时套用，避免刷新列表覆盖用户手动调过的值。
    /// </summary>
    private void ApplyVerifySelectedConfig()
    {
        if (VerifyModelComboBox == null) return;

        if (VerifyModelComboBox.SelectedItem is not AutoLabelModelItem item)
        {
            VerifyModelComboBox.ToolTip = "选择用于检测的 ONNX 模型（X-AnyLabeling 风格 yaml）";
            return;
        }

        string tip = item.Detail.Length > 0 ? item.Detail : item.Path;
        VerifyModelComboBox.ToolTip = tip;

        // 模型没变就不覆盖用户手调的阈值
        if (string.Equals(_verifyConfigAppliedTo, item.Path, StringComparison.OrdinalIgnoreCase))
            return;

        _suppressVerifyParamLog = true;
        if (item.Conf.HasValue)
        {
            VerifyConfidenceSlider.Value = item.Conf.Value;
            _lastLoggedConf = item.Conf.Value;
        }
        if (item.Iou.HasValue)
        {
            VerifyIouSlider.Value = item.Iou.Value;
            _lastLoggedIou = item.Iou.Value;
        }
        _suppressVerifyParamLog = false;
        _verifyConfigAppliedTo = item.Path;

        if (item.Conf.HasValue || item.Iou.HasValue)
        {
            string desc = $"已套用 yaml 阈值：置信度 {VerifyConfidenceSlider.Value:0.##}｜IoU {VerifyIouSlider.Value:0.##}";
            AppendVerifyLog(desc);
        }
    }

    private void UpdateVerifyModelDisplay()
    {
        if (VerifyModelStateTextBlock == null) return;

        if (VerifyModelComboBox?.SelectedItem is AutoLabelModelItem item)
        {
            VerifyModelStateTextBlock.Text = _verifyModelLoaded
                ? $"已加载：{item.Display}（{_verifyClassNames.Count} 类）"
                : $"已选：{item.Display}（未加载）";
            VerifyModelStateTextBlock.ToolTip = item.Detail.Length > 0 ? item.Detail : item.Path;
        }
        else
        {
            VerifyModelStateTextBlock.Text = "未找到可用模型（请先在训练页导出 ONNX 模型）";
            VerifyModelStateTextBlock.ToolTip = null;
        }

        VerifyModelStateTextBlock.Foreground = new SolidColorBrush(
            _verifyModelLoaded ? Color.FromRgb(0x1E, 0x8E, 0x3E) : Color.FromRgb(0x99, 0x99, 0x99));
    }

    // ---------------- 实时检测循环 ----------------

    /// <summary>「开始检测」：启动常驻 worker（如未启动）并周期性抓窗口帧推理。</summary>
    private async void VerifyStart_Click(object sender, RoutedEventArgs e)
    {
        if (_verifyRunning || _verifyWaitingToStart) return;
        _verifyModelPath = GetSelectedVerifyModel();
        if (_verifySource == VerifySource.Video)
        {
            if (!_verifyVideoOpened || string.IsNullOrWhiteSpace(_verifyVideoPath))
            {
                MessageBox.Show("请先选择视频文件", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
        }
        else if (_verifySource == VerifySource.Window && _verifyWindowHandle == IntPtr.Zero)
        {
            MessageBox.Show("请先绑定一个窗口", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (string.IsNullOrWhiteSpace(_verifyModelPath) || !File.Exists(_verifyModelPath))
        {
            MessageBox.Show("请先选择模型（在「选择模型」下拉框里选一个 ONNX 模型）",
                "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string pythonExe = await EnsurePythonAsync();
        if (string.IsNullOrWhiteSpace(pythonExe) || !File.Exists(pythonExe))
        {
            SetVerifyStatus("未找到可用的 Python");
            return;
        }

        if (!EnsureVerifyWorker(pythonExe))
        {
            SetVerifyStatus("推理服务启动失败");
            return;
        }

        // 模型还没加载：先发 load，等 worker 回报 loaded 后再自动开始抓帧
        if (!_verifyModelLoaded)
        {
            string loadJson = JsonSerializer.Serialize(new
            {
                cmd = "load",
                model = _verifyModelPath,
                device = GetSelectedDeviceText(),
            });
            _verifyWaitingToStart = true;
            if (!SendVerifyCommand(loadJson))
            {
                _verifyWaitingToStart = false;
                SetVerifyStatus("加载命令发送失败");
                return;
            }
            SetVerifyStatus("正在加载模型，加载完成后自动开始检测…");
            AppendVerifyLog("模型加载中，稍后自动开始实时检测");
        }
        else
        {
            StartVerifyLoop();
        }
    }

    /// <summary>模型加载完成后由事件处理调用：如果用户在等待，自动开始实时检测。</summary>
    private void StartVerifyLoop()
    {
        if (_verifyRunning) return;
        _verifyRunning = true;
        UpdateVerifyButtons();
        SetVerifyStatus("实时检测中");

        _verifyTimer?.Stop();
        _verifyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(GetVerifyIntervalMs()) };
        _verifyTimer.Tick += VerifyTimer_Tick;
        _verifyTimer.Start();

        // 立刻抓第一帧，不用等一个完整周期
        CaptureAndSendVerifyFrame();
    }

    private void VerifyTimer_Tick(object? sender, EventArgs e)
    {
        if (!_verifyRunning) return;
        CaptureAndSendVerifyFrame();
    }

    private int GetVerifyIntervalMs()
    {
        if (double.TryParse(VerifyFpsTextBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture,
                out double fps) && fps > 0)
            return Math.Max(30, (int)Math.Round(1000.0 / Math.Min(fps, 60.0)));

        return 100; // 默认 10 fps
    }

    /// <summary>「停止检测」。</summary>
    private void VerifyStop_Click(object sender, RoutedEventArgs e)
    {
        StopVerifyLoop();
        SetVerifyStatus("已停止");
    }

    private void StopVerifyLoop()
    {
        _verifyTimer?.Stop();
        _verifyTimer = null;
        _verifyRunning = false;
        _verifyFramePending = false;
        _verifyWaitingToStart = false;
        // 单帧/图片等待也一并取消：用户点了停止/换模型/解绑后不应再突然弹一帧
        _verifyWaitingSingleFrame = false;
        _verifyWaitingImage = false;
        UpdateVerifyButtons();
    }

    /// <summary>「单帧检测」：只抓一帧窗口画面并推理一次。</summary>
    private async void VerifySingleFrame_Click(object sender, RoutedEventArgs e)
    {
        _verifyModelPath = GetSelectedVerifyModel();
        if (_verifySource == VerifySource.Video)
        {
            if (!_verifyVideoOpened || string.IsNullOrWhiteSpace(_verifyVideoPath))
            {
                MessageBox.Show("请先选择视频文件", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
        }
        else if (_verifySource == VerifySource.Window && _verifyWindowHandle == IntPtr.Zero)
        {
            MessageBox.Show("请先绑定一个窗口", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (string.IsNullOrWhiteSpace(_verifyModelPath) || !File.Exists(_verifyModelPath))
        {
            MessageBox.Show("请先选择模型（在「选择模型」下拉框里选一个 ONNX 模型）",
                "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string pythonExe = await EnsurePythonAsync();
        if (string.IsNullOrWhiteSpace(pythonExe) || !File.Exists(pythonExe)) return;
        if (!EnsureVerifyWorker(pythonExe)) return;

        if (!_verifyModelLoaded)
        {
            if (_verifyWaitingSingleFrame) return;
            string loadJson = JsonSerializer.Serialize(new
            {
                cmd = "load",
                model = _verifyModelPath,
                device = GetSelectedDeviceText(),
            });
            _verifyWaitingSingleFrame = true;
            if (!SendVerifyCommand(loadJson))
            {
                _verifyWaitingSingleFrame = false;
                SetVerifyStatus("加载命令发送失败");
                return;
            }
            SetVerifyStatus("正在加载模型…");
            AppendVerifyLog("单帧检测：模型加载中");
            return;
        }

        CaptureAndSendVerifyFrame();
    }

    /// <summary>按当前检测源抓一帧并发给 worker（视频帧由 worker 回传后再推理）。</summary>
    private void CaptureAndSendVerifyFrame()
    {
        if (_verifyFramePending || _verifyWorker == null) return;

        if (_verifySource == VerifySource.Video)
        {
            // 拖动时间轴期间不读新帧，避免与 seek 交错跳帧
            if (_verifyVideoSeekPending) return;
            // worker 读到帧后回 verify_video_frame，C# 再发 detect（用 worker 缓存的帧）
            if (_verifyVideoOpened && SendVerifyCommand("{\"cmd\":\"read_frame\"}"))
                _verifyFramePending = true;
            return;
        }

        if (_verifyWindowHandle == IntPtr.Zero) return;

        BitmapSource frame;
        try
        {
            frame = ScreenCapture.CaptureWindow(_verifyWindowHandle);
        }
        catch (Exception ex)
        {
            StopVerifyLoop();
            SetVerifyStatus("抓帧失败");
            AppendVerifyLog("抓帧失败：" + ex.Message);
            return;
        }

        // 太高就等比缩小到 720（参考 Python 版 screen_capture max_height），省显存也快
        if (frame.PixelHeight > 720)
        {
            double scale = 720.0 / frame.PixelHeight;
            frame = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
        }

        string b64;
        try
        {
            b64 = EncodeVerifyFrame(frame);
        }
        catch (Exception ex)
        {
            AppendVerifyLog("JPEG 编码失败：" + ex.Message);
            return;
        }

        _verifyFramePending = true;
        _verifyLastRaw = frame;

        string json = JsonSerializer.Serialize(new
        {
            cmd = "detect",
            frame = b64,
            conf = VerifyConfidenceSlider.Value,
            iou = VerifyIouSlider.Value,
        });
        SendVerifyCommand(json);
    }

    /// <summary>把一帧编码成 JPEG base64（图片与窗口检测共用）。</summary>
    private static string EncodeVerifyFrame(BitmapSource frame)
    {
        var encoder = new JpegBitmapEncoder { QualityLevel = 60 };
        encoder.Frames.Add(BitmapFrame.Create(frame));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return Convert.ToBase64String(ms.ToArray());
    }

    private void UpdateVerifyButtons()
    {
        if (VerifyStartButton == null) return;
        VerifyStartButton.IsEnabled = !_verifyRunning;
        VerifyStopButton.IsEnabled = _verifyRunning;
        VerifySingleFrameButton.IsEnabled = !_verifyRunning;
    }

    private void SetVerifyStatus(string text)
    {
        if (VerifyStatusTextBlock != null) VerifyStatusTextBlock.Text = text;
        if (VerifyMainWindowStatusTextBlock != null) VerifyMainWindowStatusTextBlock.Text = text;
    }

    // ---------------- Python worker ----------------

    /// <summary>
    /// 生成常驻推理 worker 脚本。协议：stdin 收 JSON（load / detect / quit），
    /// stdout 回带 __WWYOLO_EVENT__= 前缀的 JSON 事件。
    /// </summary>
    private static string BuildVerifyWorkerScript()
    {
        var sb = new StringBuilder();
        void L(string line = "") => sb.AppendLine(line);

        L("# -*- coding: utf-8 -*-");
        L("# 由 WWYoloSuite 自动生成：验证页常驻推理服务");
        L("import sys, json, base64, time, traceback");
        L();
        L("PREFIX = " + PyStr(EventPrefix));
        L();
        L();
        L("def emit(event, **data):");
        L("    payload = {\"event\": event, **data}");
        L("    stream = sys.__stdout__ or sys.stdout");
        L("    stream.write(PREFIX + json.dumps(payload, ensure_ascii=False) + \"\\n\")");
        L("    stream.flush()");
        L();
        L();
        L("STATE = {\"model\": None, \"path\": \"\", \"device\": \"\", \"names\": [], \"cap\": None, \"last_frame\": \"\", \"video_index\": 0}");
        L();
        L();
        L("def load_model(path, device):");
        L("    global STATE");
        L("    if STATE[\"model\"] is not None and STATE[\"path\"] == path \\");
        L("            and STATE[\"device\"] == device:");
        L("        emit(\"verify_model_loaded\", names=STATE[\"names\"], changed=False)");
        L("        return");
        L("    from ultralytics import YOLO");
        L("    m = YOLO(path)");
        L("    raw_names = m.names");
        L("    if isinstance(raw_names, dict):");
        L("        names = [str(raw_names[k]) for k in sorted(raw_names.keys())]");
        L("    else:");
        L("        names = [str(n) for n in raw_names]");
        L("    STATE[\"model\"] = m");
        L("    STATE[\"path\"] = path");
        L("    STATE[\"device\"] = device");
        L("    STATE[\"names\"] = names");
        L("    # 预热：建 CUDA 上下文 + cudnn 选算法，省掉首帧约 3 秒");
        L("    try:");
        L("        import numpy as np");
        L("        m.predict(source=np.zeros((64, 64, 3), dtype=np.uint8),");
        L("                  device=device, verbose=False)");
        L("    except Exception:");
        L("        pass");
        L("    emit(\"verify_model_loaded\", names=names, changed=True)");
        L();
        L();
        L("def close_video():");
        L("    cap = STATE.get(\"cap\")");
        L("    if cap is not None:");
        L("        try:");
        L("            cap.release()");
        L("        except Exception:");
        L("            pass");
        L("    STATE[\"cap\"] = None");
        L("    STATE[\"last_frame\"] = \"\"");
        L();
        L();
        L("def open_video(path):");
        L("    import cv2");
        L("    close_video()");
        L("    cap = cv2.VideoCapture(path)");
        L("    if not cap.isOpened():");
        L("        emit(\"verify_error\", error=\"无法打开视频：\" + str(path))");
        L("        return");
        L("    fps = float(cap.get(cv2.CAP_PROP_FPS) or 0.0)");
        L("    frames = int(cap.get(cv2.CAP_PROP_FRAME_COUNT) or 0)");
        L("    w = int(cap.get(cv2.CAP_PROP_FRAME_WIDTH) or 0)");
        L("    h = int(cap.get(cv2.CAP_PROP_FRAME_HEIGHT) or 0)");
        L("    STATE[\"cap\"] = cap");
        L("    STATE[\"video_index\"] = 0");
        L("    emit(\"verify_video_opened\", fps=fps, frames=frames, width=w, height=h, path=path)");
        L();
        L();
        L("def read_video_frame():");
        L("    import cv2");
        L("    cap = STATE.get(\"cap\")");
        L("    if cap is None:");
        L("        emit(\"verify_error\", error=\"video not opened\")");
        L("        return");
        L("    ok, frame = cap.read()");
        L("    if not ok:");
        L("        emit(\"verify_video_ended\", index=STATE[\"video_index\"])");
        L("        close_video()");
        L("        return");
        L("    idx = STATE[\"video_index\"]");
        L("    STATE[\"video_index\"] = idx + 1");
        L("    hh, ww = frame.shape[:2]");
        L("    if ww > 960:");
        L("        scale = 960.0 / float(ww)");
        L("        frame = cv2.resize(frame, (960, max(1, int(hh * scale))), interpolation=cv2.INTER_AREA)");
        L("    ok2, buf = cv2.imencode(\".jpg\", frame, [int(cv2.IMWRITE_JPEG_QUALITY), 82])");
        L("    if not ok2:");
        L("        emit(\"verify_error\", error=\"frame encode failed\")");
        L("        return");
        L("    b64 = base64.b64encode(buf.tobytes()).decode(\"ascii\")");
        L("    STATE[\"last_frame\"] = b64");
        L("    emit(\"verify_video_frame\", frame=b64, index=idx)");
        L();
        L();
        L("def seek_video(index):");
        L("    import cv2");
        L("    cap = STATE.get(\"cap\")");
        L("    if cap is None:");
        L("        emit(\"verify_error\", error=\"video not opened\")");
        L("        return");
        L("    idx = max(0, int(index))");
        L("    try:");
        L("        cap.set(cv2.CAP_PROP_POS_FRAMES, float(idx))");
        L("    except Exception:");
        L("        pass");
        L("    STATE[\"video_index\"] = idx");
        L("    emit(\"verify_video_seeked\", index=idx)");
        L("    read_video_frame()");
        L();
        L();
        L("def do_detect(frame_b64, conf, iou, use_video_frame=False):");
        L("    import numpy as np");
        L("    import cv2");
        L("    if use_video_frame and not frame_b64:");
        L("        frame_b64 = STATE.get(\"last_frame\", \"\")");
        L("    raw = base64.b64decode(frame_b64)");
        L("    arr = np.frombuffer(raw, np.uint8)");
        L("    frame = cv2.imdecode(arr, cv2.IMREAD_COLOR)");
        L("    if frame is None:");
        L("        emit(\"verify_error\", error=\"invalid frame\")");
        L("        return");
        L("    t0 = time.perf_counter()");
        L("    results = STATE[\"model\"].predict(source=frame, conf=conf, iou=iou,");
        L("                                       device=STATE[\"device\"], verbose=False)");
        L("    dets = []");
        L("    h, w = frame.shape[:2]");
        L("    for r in results:");
        L("        boxes = getattr(r, \"boxes\", None)");
        L("        obb = getattr(r, 'obb', None)");
        L("        obb_xy = getattr(obb, 'xyxyxyxy', None) if obb is not None else None");
        L("        if (boxes is None or len(boxes) == 0) and obb_xy is not None and len(obb_xy) > 0:");
        L("            for i in range(len(obb_xy)):");
        L("                cls = int(obb.cls[i].item())");
        L("                score = float(obb.conf[i].item())");
        L("                obb_pts = obb_xy[i].tolist()");
        L("                xs = [float(p[0]) for p in obb_pts]");
        L("                ys = [float(p[1]) for p in obb_pts]");
        L("                x1 = max(0.0, min(float(w), min(xs)))");
        L("                y1 = max(0.0, min(float(h), min(ys)))");
        L("                x2 = max(0.0, min(float(w), max(xs)))");
        L("                y2 = max(0.0, min(float(h), max(ys)))");
        L("                name = STATE[\"names\"][cls] if 0 <= cls < len(STATE[\"names\"]) else str(cls)");
        L("                det = {'label': name, 'score': round(score, 4),");
        L("                       'x': x1, 'y': y1, 'w': max(0.0, x2-x1), 'h': max(0.0, y2-y1)}");
        L("                opts = []");
        L("                for p in obb_pts:");
        L("                    ox = max(0.0, min(float(w), float(p[0])))");
        L("                    oy = max(0.0, min(float(h), float(p[1])))");
        L("                    opts.append([round(ox, 2), round(oy, 2)])");
        L("                if len(opts) >= 4:");
        L("                    det['obb'] = opts");
        L("                dets.append(det)");
        L("            continue");
        L("        if boxes is None or len(boxes) == 0:");
        L("            continue");
        L("        masks = getattr(r, 'masks', None)");
        L("        mask_xy = getattr(masks, 'xy', None) if masks is not None else None");
        L("        for i in range(len(boxes)):");
        L("            cls = int(boxes.cls[i].item())");
        L("            score = float(boxes.conf[i].item())");
        L("            xyxy = [float(v) for v in boxes.xyxy[i].tolist()]");
        L("            x1 = max(0.0, min(float(w), xyxy[0]))");
        L("            y1 = max(0.0, min(float(h), xyxy[1]))");
        L("            x2 = max(0.0, min(float(w), xyxy[2]))");
        L("            y2 = max(0.0, min(float(h), xyxy[3]))");
        L("            name = STATE[\"names\"][cls] if 0 <= cls < len(STATE[\"names\"]) else str(cls)");
        L("            det = {'label': name, 'score': round(score, 4),");
        L("                   'x': x1, 'y': y1, 'w': max(0.0, x2-x1), 'h': max(0.0, y2-y1)}");
        L("            if mask_xy is not None and i < len(mask_xy):");
        L("                try:");
        L("                    poly = mask_xy[i]");
        L("                    if poly is not None and len(poly) >= 3:");
        L("                        pts = []");
        L("                        for p in poly:");
        L("                            px = max(0.0, min(float(w), float(p[0])))");
        L("                            py = max(0.0, min(float(h), float(p[1])))");
        L("                            pts.append([round(px, 2), round(py, 2)])");
        L("                        if len(pts) >= 3:");
        L("                            det['mask'] = pts");
        L("                except Exception:");
        L("                    pass");
        L("            if obb_xy is not None and i < len(obb_xy):");
        L("                try:");
        L("                    obb_pts = obb_xy[i]");
        L("                    if obb_pts is not None and len(obb_pts) >= 4:");
        L("                        opts = []");
        L("                        for p in obb_pts:");
        L("                            ox = max(0.0, min(float(w), float(p[0])))");
        L("                            oy = max(0.0, min(float(h), float(p[1])))");
        L("                            opts.append([round(ox, 2), round(oy, 2)])");
        L("                        if len(opts) >= 4:");
        L("                            det['obb'] = opts");
        L("                except Exception:");
        L("                    pass");
        L("            dets.append(det)");
        L("    elapsed = (time.perf_counter() - t0) * 1000.0");
        L("    emit(\"verify_result\", detections=dets, elapsed=round(elapsed, 1))");
        L();
        L();
        L("emit(\"verify_ready\")");
        L("while True:");
        L("    line = sys.stdin.readline()");
        L("    if not line:");
        L("        break");
        L("    line = line.strip()");
        L("    if not line:");
        L("        continue");
        L("    try:");
        L("        cmd = json.loads(line)");
        L("    except Exception:");
        L("        continue");
        L("    try:");
        L("        action = cmd.get(\"cmd\")");
        L("        if action == \"quit\":");
        L("            close_video()");
        L("            break");
        L("        elif action == \"load\":");
        L("            load_model(cmd[\"model\"], cmd.get(\"device\", \"0\"))");
        L("        elif action == \"open_video\":");
        L("            open_video(cmd[\"path\"])");
        L("        elif action == \"read_frame\":");
        L("            read_video_frame()");
        L("        elif action == \"seek\":");
        L("            seek_video(int(cmd.get(\"index\", 0)))");
        L("        elif action == \"close_video\":");
        L("            close_video()");
        L("            emit(\"verify_video_closed\")");
        L("        elif action == \"detect\":");
        L("            if STATE[\"model\"] is None:");
        L("                emit(\"verify_error\", error=\"model not loaded\")");
        L("            else:");
        L("                do_detect(cmd.get(\"frame\", \"\"), cmd.get(\"conf\", 0.25),");
        L("                         cmd.get(\"iou\", 0.45), bool(cmd.get(\"use_video_frame\", False)))");
        L("    except Exception:");
        L("        emit(\"verify_error\", error=traceback.format_exc())");
        L("try:");
        L("    sys.__stdout__.write(\"VERIFY_WORKER_DONE\\n\")");
        L("    sys.__stdout__.flush()");
        L("except Exception:");
        L("    pass");

        string dir = Path.Combine(Path.GetTempPath(), "wwyolo_verify");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "_wwyolo_verify_worker.py");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        return path;
    }

    /// <summary>确保验证 worker 已启动（模型只在工作进程里加载一次）。</summary>
    private bool EnsureVerifyWorker(string pythonExe)
    {
        if (_verifyWorker != null)
        {
            try
            {
                if (!_verifyWorker.HasExited) return true;
            }
            catch { }
        }

        StopVerifyWorker();

        try
        {
            _verifyWorkerScriptPath = BuildVerifyWorkerScript();
            var psi = new ProcessStartInfo
            {
                FileName = pythonExe,
                Arguments = $"-u \"{_verifyWorkerScriptPath}\"",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";
            // 关键：禁止 ultralytics 运行时自动 pip 安装依赖（否则 pip 会继承 stdin 通道导致服务卡死）
            psi.EnvironmentVariables["YOLO_AUTOINSTALL"] = "false";

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += VerifyWorkerOutput_Handler;
            proc.ErrorDataReceived += VerifyWorkerOutput_Handler;
            proc.Exited += VerifyWorkerExited_Handler;

            _verifyWorker = proc;
            _verifyLogBatcher?.Dispose();
            _verifyLogBatcher = new UiLogBatcher(line =>
            {
                string text = line.Trim();
                if (text.Length > 0 && text != "VERIFY_WORKER_DONE")
                    QueueVerifyLog(text);
            }, Dispatcher);
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            _verifyModelLoaded = false;
            AppendVerifyLog("验证推理服务已启动（模型常驻显存）");
            return true;
        }
        catch (Exception ex)
        {
            _verifyWorker = null;
            AppendVerifyLog("验证推理服务启动失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>停止验证 worker（释放显存）。</summary>
    private void StopVerifyWorker()
    {
        StopVerifyLoop();
        var proc = _verifyWorker;
        _verifyWorker = null;
        _verifyModelLoaded = false;
        _verifyFramePending = false;
        _verifyVideoOpened = false;

        if (proc == null) return;

        _verifyLogBatcher?.Dispose();
        _verifyLogBatcher = null;

        ProcessRunner.StopAndDispose(proc, gracefulWaitMs: 2000, gracefulQuit: p =>
        {
            p.StandardInput.WriteLine("{\"cmd\":\"quit\"}");
            p.StandardInput.Flush();
            p.StandardInput.Close();
        });
    }

    private bool SendVerifyCommand(string json)
    {
        var proc = _verifyWorker;
        if (proc == null) return false;
        try
        {
            if (proc.HasExited) return false;
            proc.StandardInput.WriteLine(json);
            proc.StandardInput.Flush();
            return true;
        }
        catch (Exception ex)
        {
            AppendVerifyLog("发送命令失败：" + ex.Message);
            return false;
        }
    }

    private void VerifyWorkerOutput_Handler(object sender, DataReceivedEventArgs e)
    {
        if (e.Data == null) return;
        string line = e.Data;
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;

        // 普通日志高频输出：入队由 UiLogBatcher 批量刷新；JSON 事件仍立即投递以保证状态机时序
        if (!line.StartsWith(EventPrefix, StringComparison.Ordinal))
        {
            _verifyLogBatcher?.Enqueue(line);
            return;
        }

        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!line.StartsWith(EventPrefix, StringComparison.Ordinal))
                {
                    string text = line.Trim();
                    if (text.Length > 0 && text != "VERIFY_WORKER_DONE")
                        QueueVerifyLog(text);
                    return;
                }

                try
                {
                    using var doc = JsonDocument.Parse(line[EventPrefix.Length..]);
                    var root = doc.RootElement;
                    string ev = root.GetProperty("event").GetString() ?? "";

                    switch (ev)
                    {
                        case "verify_ready":
                            AppendVerifyLog("验证推理服务就绪");
                            break;

                        case "verify_model_loaded":
                            _verifyClassNames.Clear();
                            if (root.TryGetProperty("names", out var namesEl) &&
                                namesEl.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var n in namesEl.EnumerateArray())
                                {
                                    string? name = n.GetString();
                                    if (!string.IsNullOrWhiteSpace(name))
                                        _verifyClassNames.Add(name);
                                }
                            }
                            _verifyModelLoaded = true;
                            UpdateVerifyModelDisplay();
                            UpdateVerifyButtons();
                            AppendVerifyLog($"模型已加载（{_verifyClassNames.Count} 类）");

                            // 用户在模型加载期间点了「开始检测」/「单帧检测」：这里补上
                            if (_verifyWaitingToStart)
                            {
                                _verifyWaitingToStart = false;
                                StartVerifyLoop();
                            }
                            else if (_verifyWaitingSingleFrame)
                            {
                                _verifyWaitingSingleFrame = false;
                                bool sourceReady = _verifySource == VerifySource.Video
                                    ? _verifyVideoOpened
                                    : _verifyWindowHandle != IntPtr.Zero;
                                if (sourceReady) CaptureAndSendVerifyFrame();
                            }
                            else if (_verifyWaitingImage)
                            {
                                _verifyWaitingImage = false;
                                SendImageForDetect();
                            }
                            break;

                        case "verify_video_opened":
                            _verifyVideoOpened = true;
                            _verifyVideoTotal = root.TryGetProperty("frames", out var vfTotal) ? vfTotal.GetInt32() : 0;
                            double vfps = root.TryGetProperty("fps", out var vfFps) ? vfFps.GetDouble() : 0;
                            _verifyVideoFps = vfps;
                            // 时间轴：0 到总帧数-1，拖动即可定位
                            VerifyVideoSeekSlider.IsEnabled = _verifyVideoTotal > 0;
                            VerifyVideoSeekSlider.Maximum = Math.Max(0, _verifyVideoTotal - 1);
                            SetVerifyVideoPosition(0);
                            AppendVerifyLog($"视频已打开（{_verifyVideoTotal} 帧，{vfps:0.0} fps）");
                            break;

                        case "verify_video_frame":
                            _verifyVideoIndex = root.TryGetProperty("index", out var vfIdx) ? vfIdx.GetInt32() : 0;
                            string frameB64 = root.TryGetProperty("frame", out var vfData) ? vfData.GetString() ?? "" : "";
                            if (!string.IsNullOrEmpty(frameB64))
                            {
                                try
                                {
                                    byte[] bytes = Convert.FromBase64String(frameB64);
                                    using var ms = new MemoryStream(bytes);
                                    var bmp = BitmapFrame.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                                    bmp.Freeze();
                                    _verifyLastRaw = bmp;
                                    VerifyPreviewImage.Source = bmp;
                                    VerifyPreviewHintTextBlock.Visibility = Visibility.Collapsed;
                                }
                                catch (Exception ex)
                                {
                                    AppendVerifyLog("视频帧解码失败：" + ex.Message);
                                }
                                // 让 worker 用刚缓存的那一帧推理，避免来回传 base64。
                                // 模型还没加载时只预览这一帧，不刷 "model not loaded"。
                                if (_verifyModelLoaded)
                                {
                                    SendVerifyCommand(JsonSerializer.Serialize(new
                                    {
                                        cmd = "detect",
                                        conf = VerifyConfidenceSlider.Value,
                                        iou = VerifyIouSlider.Value,
                                        use_video_frame = true,
                                    }));
                                }
                            }
                            else
                            {
                                _verifyFramePending = false;
                            }
                            SetVerifyVideoPosition(_verifyVideoIndex);
                            break;

                        case "verify_video_ended":
                            StopVerifyLoop();
                            SetVerifyVideoPosition((int)VerifyVideoSeekSlider.Maximum);
                            VerifyVideoProgressTextBlock.Text = "已到视频末尾";
                            SetVerifyStatus("视频检测完成");
                            AppendVerifyLog("视频检测完成（已到末尾）");
                            break;

                        case "verify_video_closed":
                            _verifyVideoOpened = false;
                            break;

                        case "verify_result":
                            HandleVerifyResult(root);
                            break;

                        case "verify_error":
                            string err = root.TryGetProperty("error", out var er) ? er.GetString() ?? "" : "";
                            _verifyFramePending = false;
                            SetVerifyStatus("推理失败");
                            AppendVerifyLog("推理失败：" + err);
                            break;
                    }
                }
                catch
                {
                    // 单行解析失败不影响后续
                }
            }));
        }
        catch { }
    }

    private void VerifyWorkerExited_Handler(object? sender, EventArgs e)
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _verifyLogBatcher?.Flush();
                if (_verifyWorker == null) return;
                StopVerifyLoop();
                _verifyWorker = null;
                _verifyModelLoaded = false;
                _verifyFramePending = false;
                _verifyVideoOpened = false;
                AppendVerifyLog("验证推理服务已退出");
                SetVerifyStatus("推理服务已退出");
                _verifyLogBatcher?.Dispose();
                _verifyLogBatcher = null;
            }));
        }
        catch (Exception ex)
        {
            App.LogError("Verify.Exited", ex);
        }
    }

    // ---------------- 结果与绘制 ----------------

    private void HandleVerifyResult(JsonElement root)
    {
        _verifyDetections.Clear();
        if (root.TryGetProperty("detections", out var detsEl) &&
            detsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var d in detsEl.EnumerateArray())
            {
                var det = new VerifyDetection
                {
                    Label = d.TryGetProperty("label", out var l) ? l.GetString() ?? "" : "",
                    Score = d.TryGetProperty("score", out var s) ? s.GetDouble() : 0,
                    X = d.TryGetProperty("x", out var x) ? x.GetDouble() : 0,
                    Y = d.TryGetProperty("y", out var y) ? y.GetDouble() : 0,
                    Width = d.TryGetProperty("w", out var w) ? w.GetDouble() : 0,
                    Height = d.TryGetProperty("h", out var h) ? h.GetDouble() : 0,
                };

                if (d.TryGetProperty("mask", out var maskEl) && maskEl.ValueKind == JsonValueKind.Array)
                {
                    var pts = new List<Point>();
                    foreach (var p in maskEl.EnumerateArray())
                    {
                        if (p.ValueKind == JsonValueKind.Array && p.GetArrayLength() >= 2)
                            pts.Add(new Point(p[0].GetDouble(), p[1].GetDouble()));
                    }
                    if (pts.Count >= 3) det.MaskPolygon = pts;
                }

                if (d.TryGetProperty("obb", out var obbEl) && obbEl.ValueKind == JsonValueKind.Array)
                {
                    var obbPts = new List<Point>();
                    foreach (var p in obbEl.EnumerateArray())
                    {
                        if (p.ValueKind == JsonValueKind.Array && p.GetArrayLength() >= 2)
                            obbPts.Add(new Point(p[0].GetDouble(), p[1].GetDouble()));
                    }
                    if (obbPts.Count >= 4) det.ObbPolygon = obbPts;
                }

                _verifyDetections.Add(det);
            }
        }

        _verifyLastElapsed = root.TryGetProperty("elapsed", out var el) ? el.GetDouble() : 0;
        _verifyFrameIndex++;

        // 悬浮检测输出（右栏结果卡已移除，目标明细由视频右下角悬浮面板呈现）
        UpdateVerifyOverlay();

        // 画框
        if (_verifyLastRaw != null)
        {
            _verifyLastAnnotated = DrawVerifyBoxes(_verifyLastRaw, _verifyDetections);
            VerifyPreviewImage.Source = _verifyLastAnnotated;
            VerifyPreviewHintTextBlock.Visibility = Visibility.Collapsed;
        }

        UpdateVerifyButtons();
        string doneText = _verifySource == VerifySource.Image ? "图片检测完成" : "单帧检测完成";
        SetVerifyStatus(_verifyRunning
            ? $"实时检测中 · 第 {_verifyFrameIndex} 帧 · {_verifyDetections.Count} 个目标"
            : $"{doneText} · {_verifyDetections.Count} 个目标");

        if (!_verifyRunning)
            AppendVerifyLog($"{doneText}：{_verifyDetections.Count} 个目标，耗时 {_verifyLastElapsed:0} ms");

        _verifyFramePending = false;
    }

    /// <summary>在截图上叠加检测框（纯 WPF 绘制，保留中文标签）。</summary>
    private static BitmapSource DrawVerifyBoxes(BitmapSource source, IReadOnlyList<VerifyDetection> detections)
    {
        int w = source.PixelWidth;
        int h = source.PixelHeight;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(source, new Rect(0, 0, w, h));

            var font = new Typeface(new FontFamily("Microsoft YaHei"), FontStyles.Normal,
                FontWeights.SemiBold, FontStretches.Normal);

            foreach (var d in detections)
            {
                if (d.MaskPolygon is { Count: >= 3 } poly)
                {
                    // seg 分割掩码：半透明填充 + 轮廓描边（坐标为原图像素，与绘制画布同尺寸）
                    var geo = new StreamGeometry();
                    using (var gc = geo.Open())
                    {
                        gc.BeginFigure(poly[0], true, true);
                        for (int i = 1; i < poly.Count; i++)
                            gc.LineTo(poly[i], true, false);
                    }
                    geo.Freeze();
                    var maskFill = new SolidColorBrush(Color.FromArgb(58, 30, 136, 229));
                    var maskPen = new Pen(new SolidColorBrush(Color.FromRgb(79, 195, 247)), 2.0);
                    dc.DrawGeometry(maskFill, maskPen, geo);
                }
                else if (d.ObbPolygon is { Count: >= 4 } obb)
                {
                    // obb 旋转框：四点多边形半透明填充 + 琥珀色描边（区别于 seg 蓝、detect 绿）
                    var obbGeo = new StreamGeometry();
                    using (var ogc = obbGeo.Open())
                    {
                        ogc.BeginFigure(obb[0], true, true);
                        for (int i = 1; i < obb.Count; i++)
                            ogc.LineTo(obb[i], true, false);
                    }
                    obbGeo.Freeze();
                    var obbFill = new SolidColorBrush(Color.FromArgb(58, 255, 171, 0));
                    var obbPen = new Pen(new SolidColorBrush(Color.FromRgb(255, 183, 77)), 2.0);
                    dc.DrawGeometry(obbFill, obbPen, obbGeo);
                }
                else
                {
                    var pen = new Pen(Brushes.LimeGreen, 2.0);
                    var rect = new Rect(d.X, d.Y, d.Width, d.Height);
                    dc.DrawRectangle(null, pen, rect);
                }

                string text = $"{d.Label} {d.Score:0.00}";
                var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    font, 14, Brushes.White, 1.0);
                double labelW = ft.Width + 8;
                double labelH = ft.Height + 2;
                double lx = Math.Max(0, Math.Min(d.X, w - labelW));
                double ly = d.Y - labelH >= 0 ? d.Y - labelH : d.Y;
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(210, 0x1E, 0x88, 0xE5)), null,
                    new Rect(lx, ly, labelW, labelH));
                dc.DrawText(ft, new Point(lx + 4, ly + 1));
            }
        }

        var bmp = new RenderTargetBitmap(w, h, source.DpiX, source.DpiY, PixelFormats.Pbgra32);
        bmp.Render(visual);
        bmp.Freeze();
        return bmp;
    }

    // ---------------- 日志 ----------------

    private void QueueVerifyLog(string line)
    {
        _verifyPendingLogs.Add(line);
        if (_verifyPendingLogs.Count > 200)
            _verifyPendingLogs.RemoveRange(0, _verifyPendingLogs.Count - 200);

        if (_verifyLogTimer == null)
        {
            _verifyLogTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _verifyLogTimer.Tick += VerifyLogTimer_Tick;
            _verifyLogTimer.Start();
        }
    }

    private DispatcherTimer? _verifyLogTimer;

    private void VerifyLogTimer_Tick(object? sender, EventArgs e)
    {
        if (_verifyPendingLogs.Count == 0) return;
        string text = string.Join("\n", _verifyPendingLogs);
        _verifyPendingLogs.Clear();
        AppendVerifyLog(text);
    }

    private void AppendVerifyLog(string line)
    {
        if (string.IsNullOrEmpty(line)) return;
        if (VerifyLogTextBlock.Text.Length > 100000)
            VerifyLogTextBlock.Text = VerifyLogTextBlock.Text.Substring(50000);
        VerifyLogTextBlock.Text += "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + line + "\n";
        VerifyLogScrollViewer.ScrollToEnd();
        UpdateVerifyOverlay();
    }

    /// <summary>同步视频预览右下角的悬浮检测输出面板（当前帧目标明细 + 最近日志）。</summary>
    private void UpdateVerifyOverlay()
    {
        if (VerifyOverlayPanel == null || VerifyOverlayTextBlock == null || VerifyOverlayTitleTextBlock == null) return;

        int targetCount = _verifyDetections.Count;
        VerifyOverlayTitleTextBlock.Text = targetCount > 0
            ? $"检测输出 · {targetCount} 个目标 · 耗时 {_verifyLastElapsed:0} ms"
            : "检测输出";

        var sb = new System.Text.StringBuilder();
        if (targetCount > 0)
        {
            foreach (var d in _verifyDetections)
                sb.AppendLine(d.Display);
        }

        var log = VerifyLogTextBlock.Text ?? string.Empty;
        var lines = log.Split('\n');
        int tail = targetCount > 0 ? 2 : 6;
        int start = Math.Max(0, lines.Length - tail);
        for (int i = start; i < lines.Length; i++)
        {
            var l = lines[i].TrimEnd('\r');
            if (!string.IsNullOrWhiteSpace(l))
                sb.AppendLine(l);
        }

        string text = sb.ToString().TrimEnd();
        VerifyOverlayTextBlock.Text = text;
        VerifyOverlayPanel.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        if (VerifyOverlayScrollViewer != null)
            VerifyOverlayScrollViewer.ScrollToEnd();
    }
}
