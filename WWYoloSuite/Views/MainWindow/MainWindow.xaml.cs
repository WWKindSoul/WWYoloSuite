using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WWYoloSuite;

public partial class MainWindow : Wpf.Ui.Controls.FluentWindow
{
    private const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_ID = 1001;
    private const int PICK_CANCEL_HOTKEY_ID = 1002;
    private const uint VK_ESCAPE = 0x1B;

    /// <summary>文件列表中识别为图片的扩展名。</summary>
    private static readonly string[] ImageExtensions =
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".webp"
    };

    private readonly ObservableCollection<FileTreeRow> _fileRows = new();
    private readonly AppSettings _settings;

    // 文件列表后台加载：快速切换目录时取消旧任务，避免旧结果覆盖新列表
    private CancellationTokenSource? _fileLoadCts;
    private int _fileLoadGeneration;

    // 训练页数据集统计后台扫描 + 按目录缓存（原始标签计数，行拼装在 UI 线程按当前类别顺序进行）
    private CancellationTokenSource? _statsScanCts;
    private Dictionary<string, TrainingSummaryRow>? _datasetStatsCache;
    private string? _datasetStatsCacheRoot;
    private int _datasetStatsValidImages;
    private int _datasetStatsApproved;
    private int _datasetStatsPending;
    private int _datasetStatsFailed;
    private int _datasetStatsEmpty;
    private HwndSource? _hwndSource;
    private DispatcherTimer? _timer;
    private DispatcherTimer? _pickerTimer;
    private WindowHighlightWindow? _highlightWindow;
    private IntPtr _targetHandle = IntPtr.Zero;
    private string _targetTitle = "";
    private HotkeyInfo _hotkey = HotkeyInfo.Default;
    private bool _hotkeyRegistered;
    private bool _pickCancelHotkeyRegistered;
    private bool _dragging;
    private bool _leftButtonWasDown;  // 轮询左键状态的边沿检测
    private DateTime _pickStarted;
    private IntPtr _savedArrowCursor = IntPtr.Zero;
    private bool _systemCursorReplaced;
    private bool _capturing;
    private string? _selectedPath;

    /// <summary>截图采集页与标注页的文件列表互相同步时的抑制标志。</summary>
    private bool _syncingFileSelection;

    /// <summary>当前已同步（已加载标签、已渲染文件树）的目录路径。</summary>
    private string _loadedDirectory = "";

    /// <summary>上次打开过的目录，仅用于「打开」对话框的默认位置。</summary>
    private string _lastUsedDirectory = "";

    /// <summary>最近一次右键命中的文件行（右键菜单的操作对象）。</summary>
    private FileTreeRow? _rightClickRow;

    /// <summary>
    /// 当前数据集根目录：截图与 Labelme JSON 放在 &lt;根&gt;/images，
    /// YOLO txt 放在 &lt;根&gt;/labels，tag.yaml 放在根目录。
    /// </summary>
    private string _datasetRoot = "";

    public MainWindow()
    {
        _settings = AppSettings.Load();
        InitializeComponent();
        FileListBox.ItemsSource = _fileRows;
        CaptureFileListBox.ItemsSource = _fileRows;

        // 底部缩略图条：显示最近采集的图片
        CaptureThumbStrip.ItemsSource = RecentCaptures;

        // 顶部导航胶囊 / 标题栏操作区 / 底部状态栏按当前页签初始化
        UpdatePageChrome();
        UpdateUndoRedoButtons();

        // 上次用过的目录只作为「打开」对话框的默认位置，不回填到输入框
        _lastUsedDirectory = _settings.Directory;

        // 启动时目录框留空：界面保持初始状态，需要用户重新打开文件夹
        DirectoryTextBox.Text = "";
        IntervalTextBox.Text = _settings.IntervalSeconds.ToString();

        // M6.1 标注画布显示开关：半透明填充 / 对象内置信度（状态持久化在 AppSettings）
        _showMasks = _settings.AnnotationShowMasks;
        _showScores = _settings.AnnotationShowScores;
        ShowMasksToggle.IsChecked = _showMasks;
        ShowScoresToggle.IsChecked = _showScores;

        // M9 画布调整浮层（填充/亮度/对比度/网格/审核状态）
        InitAdjustmentPanel();

        // 快捷键：优先使用用户保存的配置，解析失败回退到默认 Alt+E
        _hotkey = HotkeyInfo.Parse(_settings.Hotkey) ?? HotkeyInfo.Default;

        // 默认使用「单张」模式
        SingleModeRadio.IsChecked = true;
        IntervalModeRadio.IsChecked = false;

        // 标注自动写盘的防抖计时器
        InitAutoSave();

        // 等 XAML 加载完、所有控件字段就绪后再挂事件，避免初始化期间触发处理器
        SingleModeRadio.Checked += ModeRadio_Checked;
        IntervalModeRadio.Checked += ModeRadio_Checked;
        UpdateCaptureButtonText();

        // 初始状态：空列表、无预览、无标注，仅显示提示
        ClearPreview();

        // 标签 / 对象面板在打开文件夹后才由 SwitchDirectory 读取目录的 tag.yaml 并加载；
        // 启动未绑定目录时保持为空，不显示全局默认类别。

        // 启动未绑定目录，训练页表格先显示空状态
        RefreshTrainingSummary();

        // 高级设置默认优化器为 auto：立即提示哪些参数会被 Ultralytics 自动覆盖
        UpdateOptimizerHint();

        // 设备下拉框与显卡检测（真实探测在进入「配置」页或 Env 变化时进行）
        InitDeviceControls();

        // 自动标注工具条
        InitAutoLabelControls();

        // 验证页控件初值
        InitVerifyControls();

        // 后台探测环境变量中的 Python（PATH / CONDA_PREFIX / VIRTUAL_ENV），
        // 探测到装了 ultralytics + torch 的那个后自动填入配置页 Env
        PreDetectPython();

        StatusTextBlock.Text = "请先点击「打开」选择截图目录";

        // 界面初始化完成，允许导航胶囊 / 下拉框等联动逻辑生效
        _uiReady = true;
        UpdatePageChrome();
        UpdateTargetDisplay();
        UpdateShapeCount();
        UpdateCurrentLabelCaption();
        UpdateAnnotationStatus();
    }

    /// <summary>
    /// 从当前数据集的真实标注统计训练页「数据集概要」表格：
    /// 扫描 &lt;root&gt;/images 下每张图片的同名 Labelme JSON，按标签累加矩形框数量。
    /// 类别顺序取 tag.yaml（_labelManager.Labels），JSON 中出现但未登记的标签追加在后。
    /// 扫描在后台线程进行，结果按目录缓存；标注保存 / 抽帧完成后调用
    /// <see cref="InvalidateDatasetStatsCache"/> 使缓存失效。
    /// </summary>
    private void RefreshTrainingSummary()
    {
        string dir = DirectoryTextBox.Text.Trim();
        string root = LabelmeIO.ResolveRoot(dir);

        // 审核过滤口径：仅训练合格（XAML 默认勾选）；控件尚未就绪时按产品默认 true
        bool onlyApproved = OnlyApprovedCheckBox?.IsChecked ?? true;

        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            _datasetStatsCache = null;
            _datasetStatsCacheRoot = null;
            _datasetStatsApproved = _datasetStatsPending = _datasetStatsFailed = _datasetStatsEmpty = 0;
            TrainingSummaryDataGrid.ItemsSource = new List<TrainingSummaryRow>();
            TrainingValidImageTextBlock.Text = "有效图片：0，要求：0";
            if (TrainingReviewBreakdownTextBlock != null)
                TrainingReviewBreakdownTextBlock.Text = "";
            return;
        }

        // 缓存命中：直接用缓存的原始计数在 UI 线程按当前类别顺序拼行
        if (_datasetStatsCache != null &&
            string.Equals(_datasetStatsCacheRoot, root, StringComparison.OrdinalIgnoreCase))
        {
            BindTrainingSummary(_datasetStatsCache, _datasetStatsValidImages);
            BindReviewBreakdown();
            return;
        }

        // 取消上一次未完成的扫描（快速切换目录 / 连续刷新时避免旧结果覆盖）
        _statsScanCts?.Cancel();
        _statsScanCts?.Dispose();
        var cts = new CancellationTokenSource();
        _statsScanCts = cts;
        CancellationToken token = cts.Token;
        string scanRoot = root;

        _ = Task.Run(() =>
        {
            var counts = new Dictionary<string, TrainingSummaryRow>(StringComparer.Ordinal);
            int validImages = 0;
            int approved = 0, pending = 0, failed = 0, empty = 0;
            try
            {
                string imagesDir = LabelmeIO.GetImagesDirectory(scanRoot);
                var images = new List<string>();
                if (Directory.Exists(imagesDir))
                    CollectImageFiles(imagesDir, images, 0);

                // 按标签 + 形状类型分桶统计（检测/分割/OBB 数据页矩阵共用）
                foreach (string imagePath in images)
                {
                    if (token.IsCancellationRequested) return;
                    if (!LabelmeIO.LabelmeExists(imagePath, scanRoot)) continue;

                    // 审核三态分布（无论是否启用过滤都统计，供右上角展示）
                    string review = LabelmeIO.GetReviewStatus(imagePath, scanRoot);
                    if (review == LabelmeIO.ReviewApproved) approved++;
                    else if (review == LabelmeIO.ReviewFailed) failed++;
                    else pending++;

                    var shapes = LabelmeIO.LoadLabelme(imagePath, scanRoot);
                    if (shapes.Count == 0) { empty++; continue; }   // 空标注不计入有效图片

                    // 仅训练合格：未验收 / 不合格不进入有效统计与标签矩阵
                    if (onlyApproved && review != LabelmeIO.ReviewApproved) continue;

                    validImages++;

                    foreach (var shape in shapes)
                    {
                        string label = shape.Label;
                        if (string.IsNullOrWhiteSpace(label)) continue;
                        if (!counts.TryGetValue(label, out var row))
                        {
                            row = new TrainingSummaryRow { Label = label };
                            counts[label] = row;
                        }
                        switch ((shape.ShapeType ?? "rectangle").Trim().ToLowerInvariant())
                        {
                            case "polygon": row.Polygon++; break;
                            case "rotation": row.Rotation++; break;
                            case "quadrilateral": row.Quadrilateral++; break;
                            case "circle": row.Circle++; break;
                            default: row.Rectangle++; break;
                        }
                    }
                }
            }
            catch
            {
                // 扫描失败按空结果处理，不阻断界面
            }

            if (token.IsCancellationRequested) return;

            Dispatcher.BeginInvoke(() =>
            {
                if (token.IsCancellationRequested) return;
                _datasetStatsCache = counts;
                _datasetStatsCacheRoot = scanRoot;
                _datasetStatsValidImages = validImages;
                _datasetStatsApproved = approved;
                _datasetStatsPending = pending;
                _datasetStatsFailed = failed;
                _datasetStatsEmpty = empty;
                BindTrainingSummary(counts, validImages);
                BindReviewBreakdown();
            });
        }, token);
    }

    /// <summary>使训练页数据集统计缓存失效（标注保存、抽帧新增图片后调用）。</summary>
    private void InvalidateDatasetStatsCache()
    {
        _datasetStatsCache = null;
        _datasetStatsCacheRoot = null;
    }

    /// <summary>在 UI 线程把后台扫描得到的按形状分桶计数拼成表格行（类别顺序取当前 tag.yaml）。</summary>
    private void BindTrainingSummary(Dictionary<string, TrainingSummaryRow> counts, int validImages)
    {
        var rows = new List<TrainingSummaryRow>();
        int sumPolygon = 0, sumRectangle = 0, sumRotation = 0, sumQuad = 0, sumCircle = 0;
        var knownLabels = new HashSet<string>(_labelManager.Labels, StringComparer.Ordinal);

        TrainingSummaryRow BuildRow(string label, TrainingSummaryRow? src)
        {
            int polygon = src?.Polygon ?? 0;
            int rectangle = src?.Rectangle ?? 0;
            int rotation = src?.Rotation ?? 0;
            int quad = src?.Quadrilateral ?? 0;
            int circle = src?.Circle ?? 0;
            return new TrainingSummaryRow
            {
                Label = label,
                Polygon = polygon,
                Rectangle = rectangle,
                Rotation = rotation,
                Quadrilateral = quad,
                Circle = circle,
                Total = polygon + rectangle + rotation + quad + circle
            };
        }

        // 先按 tag.yaml 类别顺序输出
        foreach (string label in _labelManager.Labels)
        {
            counts.TryGetValue(label, out var src);
            var row = BuildRow(label, src);
            rows.Add(row);
            sumPolygon += row.Polygon;
            sumRectangle += row.Rectangle;
            sumRotation += row.Rotation;
            sumQuad += row.Quadrilateral;
            sumCircle += row.Circle;
        }

        // JSON 中出现但未登记到 tag.yaml 的标签追加在后（不修改缓存字典）
        foreach (var kv in counts.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            if (knownLabels.Contains(kv.Key)) continue;
            var row = BuildRow(kv.Key, kv.Value);
            rows.Add(row);
            sumPolygon += row.Polygon;
            sumRectangle += row.Rectangle;
            sumRotation += row.Rotation;
            sumQuad += row.Quadrilateral;
            sumCircle += row.Circle;
        }

        rows.Add(new TrainingSummaryRow
        {
            Label = "合计",
            Polygon = sumPolygon,
            Rectangle = sumRectangle,
            Rotation = sumRotation,
            Quadrilateral = sumQuad,
            Circle = sumCircle,
            Total = sumPolygon + sumRectangle + sumRotation + sumQuad + sumCircle,
            IsTotal = true
        });

        TrainingSummaryDataGrid.ItemsSource = rows;
        TrainingValidImageTextBlock.Text = $"有效图片：{validImages}，要求：0";
    }

    /// <summary>右上角审核三态 + 空标注分布（不受「仅训练合格」开关影响，始终展示全量审核情况）。</summary>
    private void BindReviewBreakdown()
    {
        if (TrainingReviewBreakdownTextBlock == null) return;
        TrainingReviewBreakdownTextBlock.Text =
            $"合格 {_datasetStatsApproved} · 未验收 {_datasetStatsPending} · 不合格 {_datasetStatsFailed} · 空标注 {_datasetStatsEmpty}";
    }

    /// <summary>读取数据页当前选中的训练任务。</summary>
    private TrainingTaskKind GetSelectedTrainingTask()
    {
        if (TrainingTaskSegmentRadio.IsChecked == true) return TrainingTaskKind.Segment;
        if (TrainingTaskObbRadio.IsChecked == true) return TrainingTaskKind.Obb;
        return TrainingTaskKind.Detect;
    }

    /// <summary>按配置回填数据页任务单选（旧配置缺省 detect）。</summary>
    private void SetSelectedTrainingTask(string? taskKey)
    {
        var task = TrainingTaskKinds.Parse(taskKey);
        TrainingTaskDetectRadio.IsChecked = task == TrainingTaskKind.Detect;
        TrainingTaskSegmentRadio.IsChecked = task == TrainingTaskKind.Segment;
        TrainingTaskObbRadio.IsChecked = task == TrainingTaskKind.Obb;
        UpdateTrainingTaskHint();
    }

    private void TrainingTask_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        UpdateTrainingTaskHint();
    }

    private void UpdateTrainingTaskHint()
    {
        if (TrainingTaskHintTextBlock == null) return;
        TrainingTaskHintTextBlock.Text = GetSelectedTrainingTask() switch
        {
            TrainingTaskKind.Segment => "分割：多边形/四边形保留真实顶点，矩形/旋转框/圆形转外接四角，输出 class + 成对归一化顶点。",
            TrainingTaskKind.Obb => "旋转框：旋转框/合格四边形保留四点角度，矩形/圆形/多边形按外接四点导出，输出 9 列 OBB 标签。",
            _ => "检测：矩形/外接框，输出 5 列 YOLO 检测标签；多边形、旋转框、圆形按外接框导出。"
        };
    }

    /// <summary>
    /// 填充训练配置默认值：Project = 数据集根目录下的 detect，Data = 根目录下的 tag.yaml。
    /// Name / Env / Model 保持为空，由用户填写或 Browse 选择。
    /// </summary>
    private void RefreshTrainingConfigDefaults()
    {
        string dir = DirectoryTextBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
        {
            string root = LabelmeIO.ResolveRoot(dir);
            TrainingProjectTextBox.Text = Path.Combine(root, "detect");
            TrainingDataTextBox.Text = Path.Combine(root, LabelManager.TagFileName);
        }
        else
        {
            TrainingProjectTextBox.Text = "";
            TrainingDataTextBox.Text = "";
        }
        // Name / Env / Model 不覆盖用户输入，保持默认空
    }

    private void BrowseEnv_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 Python 解释器",
            Filter = "Python 解释器 (python.exe)|python.exe|所有文件 (*.*)|*.*"
        };
        if (dialog.ShowDialog() == true)
        {
            TrainingEnvTextBox.Text = dialog.FileName;
            UpdatePythonHint();
        }
    }

    private void BrowseModel_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 YOLO 模型",
            Filter = "YOLO 模型 (*.pt;*.onnx;*.engine)|*.pt;*.onnx;*.engine|所有文件 (*.*)|*.*"
        };
        if (dialog.ShowDialog() == true)
            TrainingModelTextBox.Text = dialog.FileName;
    }

    private void BrowseData_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择数据集配置 (tag.yaml)",
            Filter = "YAML 配置 (*.yaml;*.yml)|*.yaml;*.yml|所有文件 (*.*)|*.*"
        };
        if (dialog.ShowDialog() == true)
            TrainingDataTextBox.Text = dialog.FileName;
    }

    /// <summary>切换到「训练」主标签时刷新数据概要，保证显示的是最新标注统计。</summary>
    private void MainTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Contains(TrainingTabItem))
            RefreshTrainingSummary();

        if (e.AddedItems.Contains(VideoExtractTabItem))
            VideoExtractTab_Selected(this, new RoutedEventArgs());

        // 顶部导航胶囊、标题栏操作区与底部状态栏跟随当前页签切换
        SyncNavPills();
        UpdatePageChrome();
        UpdateAnnotationStatus();
    }

    /// <summary>
    /// 训练页的子标签头（数据/配置/训练）不允许直接点击切换，
    /// 只能通过「上一步/下一步」按钮控制。这里拦截落在标签头区域的鼠标按下。
    /// </summary>
    private void TrainingSubTabs_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? src = e.OriginalSource as DependencyObject;
        while (src != null && !(src is TabControl))
        {
            if (src is TabPanel)
            {
                e.Handled = true;
                return;
            }
            src = VisualTreeHelper.GetParent(src);
        }
    }

    /// <summary>下一步：前进到下一个子标签，并同步底部按钮。</summary>
    private void TrainingNext_Click(object sender, RoutedEventArgs e)
    {
        if (TrainingSubTabs.SelectedIndex < TrainingSubTabs.Items.Count - 1)
            TrainingSubTabs.SelectedIndex++;
        UpdateTrainingStepButtons();
    }

    /// <summary>
    /// 切换训练子标签时：进入「配置」页（索引 1）时检查该 Name 下是否已有训练模型，
    /// 若有则提示用户已有，可选择用已有模型继续训练或从头训练；
    /// 同时用当前 Python 环境探测一次显卡（Device 下拉框与 GPU 复选框）。
    /// </summary>
    private void TrainingSubTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TrainingSubTabs.SelectedIndex == 1)
        {
            CheckExistingModelOnConfigEnter();
            DetectDevicesOnConfigEnter();
        }
    }

    /// <summary>
    /// Name 变化时实时重新检测已有模型，只更新提示条而不弹窗（避免打断输入）。
    /// </summary>
    private void TrainingNameTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // 初始化期间控件尚未全部就绪，直接返回
        if (TrainingProjectTextBox == null || ExistingModelHintTextBlock == null) return;

        string project = TrainingProjectTextBox.Text.Trim();
        string name = TrainingNameTextBox.Text.Trim();
        _existingModelInfo = DetectExistingModel(project, name);
        UpdateExistingModelHint();

        // 之前选择过「用已有模型继续训练」时，Model 指向的是旧 Name 的 best.pt，
        // Name 一变就必须重新指向（或还原为用户原始设置），否则会训练到错误的基座上。
        if (_continueFromExistingModel)
        {
            string newBest = _existingModelInfo?.BestPt ?? "";
            if (newBest.Length > 0)
            {
                TrainingModelTextBox.Text = newBest;
            }
            else
            {
                // 新 Name 下没有已有模型，退出「继续训练」状态并还原 Model
                _continueFromExistingModel = false;
                if (_modelBeforeExistingChoice.Length > 0)
                    TrainingModelTextBox.Text = _modelBeforeExistingChoice;
                _modelBeforeExistingChoice = "";
                UpdateExistingModelHint();
            }
        }
    }

    /// <summary>上一步：退回上一个子标签，并同步底部按钮。</summary>
    private void TrainingPrev_Click(object sender, RoutedEventArgs e)
    {
        if (TrainingSubTabs.SelectedIndex > 0)
            TrainingSubTabs.SelectedIndex--;
        UpdateTrainingStepButtons();
    }

    /// <summary>根据当前子标签显示对应的底部按钮组。</summary>
    private void UpdateTrainingStepButtons()
    {
        int step = TrainingSubTabs.SelectedIndex;
        DataPageButtons.Visibility = step == 0 ? Visibility.Visible : Visibility.Collapsed;
        ConfigPageButtons.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        TrainPageButtons.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwndSource = (HwndSource)PresentationSource.FromVisual(this)!;
        _hwndSource.AddHook(WndProc);

        RegisterHotkey();
    }

    /// <summary>注册当前配置的全局截图快捷键。</summary>
    private bool RegisterHotkey()
    {
        if (_hwndSource == null) return false;

        if (_hotkeyRegistered)
        {
            NativeMethods.UnregisterHotKey(_hwndSource.Handle, HOTKEY_ID);
            _hotkeyRegistered = false;
        }

        if (_hotkey.Key == Key.None) return true;

        _hotkeyRegistered = NativeMethods.RegisterHotKey(
            _hwndSource.Handle, HOTKEY_ID, _hotkey.ModifierFlags, _hotkey.VirtualKey);
        if (!_hotkeyRegistered)
            StatusTextBlock.Text = $"{_hotkey.Display} 全局热键被占用，可在窗口内使用 {_hotkey.Display}";

        return _hotkeyRegistered;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == HOTKEY_ID)
            {
                if (_dragging)
                {
                    StopDrag();
                    StatusTextBlock.Text = "已取消窗口拾取";
                }
                else
                {
                    TriggerCapture();
                }
                handled = true;
            }
            else if (id == PICK_CANCEL_HOTKEY_ID)
            {
                StopDrag();
                StatusTextBlock.Text = "已取消窗口拾取";
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // 全局热键注册失败时，窗口内仍可用同样的组合键
        if (!_hotkeyRegistered && _hotkey.Key != Key.None && e.Key == _hotkey.Key)
        {
            var modifiers = Keyboard.Modifiers;
            bool match =
                modifiers.HasFlag(ModifierKeys.Control) == _hotkey.Ctrl &&
                modifiers.HasFlag(ModifierKeys.Alt) == _hotkey.Alt &&
                modifiers.HasFlag(ModifierKeys.Shift) == _hotkey.Shift &&
                modifiers.HasFlag(ModifierKeys.Windows) == _hotkey.Win;

            if (match)
            {
                TriggerCapture();
                e.Handled = true;
            }
        }
        base.OnKeyDown(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        StopTimer();
        StopDrag();

        // 取消后台文件列表 / 数据集统计扫描，避免关窗后回调访问已释放控件
        try { _fileLoadCts?.Cancel(); } catch { }
        try { _statsScanCts?.Cancel(); } catch { }

        // 取消显卡探测（其 linked token 会触发 Kill 探测用 python 子进程），避免关窗后回调
        try { _deviceProbeCts?.Cancel(); } catch { }

        // 关闭前把尚未落盘的标注写出去
        FlushAutoSave();

        // 终止训练/导出进程树（训练未重定向 stdin，Kill 兜底，避免孤儿 python.exe 占用显存）
        StopTraining(userInitiated: false);

        // 终止常驻自动标注服务（释放显存，也避免留下孤儿进程）
        StopAutoLabelServer();

        // 终止抽帧常驻服务
        StopVideoWorker();

        // 终止验证页常驻推理服务（释放显存）
        StopVerifyWorker();

        if (_hwndSource != null)
        {
            if (_hotkeyRegistered)
                NativeMethods.UnregisterHotKey(_hwndSource.Handle, HOTKEY_ID);
            if (_pickCancelHotkeyRegistered)
                NativeMethods.UnregisterHotKey(_hwndSource.Handle, PICK_CANCEL_HOTKEY_ID);
            _hwndSource.RemoveHook(WndProc);
        }
        SaveSettings();
        base.OnClosed(e);
    }

    private void SaveSettings()
    {
        // 目录框启动时是空的，这里保存的是「上次打开过的目录」，
        // 仅用于下次「打开」对话框的默认位置
        _settings.Directory = _lastUsedDirectory;
        if (int.TryParse(IntervalTextBox.Text.Trim(), out int seconds) && seconds > 0)
            _settings.IntervalSeconds = seconds;
        _settings.Hotkey = _hotkey.Serialize();
        _settings.Save();
    }

    private void OpenDirectory_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog();
        string current = DirectoryTextBox.Text.Trim();
        if (!Directory.Exists(current)) current = _lastUsedDirectory;
        if (Directory.Exists(current))
            dialog.FolderName = current;

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;

        DirectoryTextBox.Text = dialog.FolderName;
        _lastUsedDirectory = dialog.FolderName;
        SaveSettings();
        SwitchDirectory(dialog.FolderName);
        LoadFileTree();
    }

    /// <summary>底部状态栏「打开目录」：用资源管理器直接打开当前目录。</summary>
    private void StatusOpenDirectory_Click(object sender, RoutedEventArgs e)
    {
        string path = DirectoryTextBox.Text.Trim();
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
        {
            MessageBox.Show(this, "当前没有已打开的目录。", "打开目录",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "打开目录失败：" + ex.Message, "提示",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SelectProcess_Click(object sender, RoutedEventArgs e)
    {
        var picker = new ProcessPickerWindow { Owner = this };
        if (picker.ShowDialog() == true)
            BindTarget(picker.SelectedHandle, picker.SelectedTitle);
    }

    private void PickWindowButton_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_dragging) return;
        _dragging = true;
        _leftButtonWasDown = true;
        _pickStarted = DateTime.Now;
        _highlightWindow = new WindowHighlightWindow();

        PickWindowButton.CaptureMouse();
        Mouse.OverrideCursor = Cursors.Cross;
        UseCrosshairCursorGlobally();
        PickWindowButton.Opacity = 0.6;
        PickWindowButton.ToolTip = "按住拖动到目标窗口，松开鼠标后绑定";
        StatusTextBlock.Text = "按住拖动到目标窗口，松开鼠标后绑定；按 Esc 取消";

        // 临时隐藏主窗口，避免遮挡要拾取的目标
        Hide();

        if (_hwndSource != null)
        {
            _pickCancelHotkeyRegistered = NativeMethods.RegisterHotKey(
                _hwndSource.Handle, PICK_CANCEL_HOTKEY_ID, 0, VK_ESCAPE);
        }

        _pickerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _pickerTimer.Tick += PickerTimer_Tick;
        _pickerTimer.Start();
        e.Handled = true;
    }

    private void PickWindowButton_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        TryBindWindowUnderCursor();
        StopDrag();
        e.Handled = true;
    }

    private void PickerTimer_Tick(object? sender, EventArgs e)
    {
        // 超时兜底（15秒）
        if (DateTime.Now - _pickStarted > TimeSpan.FromSeconds(15))
        {
            StopDrag();
            StatusTextBlock.Text = "窗口拾取超时，已取消";
            return;
        }

        // 轮询鼠标左键状态：主窗口隐藏后 WPF MouseUp 事件不会再派发
        // 用 GetAsyncKeyState 检测左键从「按下」变成「释放」的边沿
        bool leftDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0;
        if (!leftDown && _leftButtonWasDown)
        {
            // 左键刚松开：绑定或取消
            TryBindWindowUnderCursor();
            StopDrag();
            return;
        }
        _leftButtonWasDown = leftDown;

        if (TryGetWindowUnderCursor(out var handle, out _, out var rect))
            _highlightWindow?.ShowAt(handle, rect);
        else
            _highlightWindow?.Hide();
    }

    /// <summary>获取光标下的顶层窗口及其标题、矩形，不执行绑定。</summary>
    private bool TryGetWindowUnderCursor(out IntPtr handle, out string title, out NativeMethods.RECT rect)
    {
        handle = IntPtr.Zero;
        title = "";
        rect = default;

        if (!NativeMethods.GetCursorPos(out var point)) return false;

        IntPtr hovered = NativeMethods.WindowFromPoint(point);
        if (hovered == IntPtr.Zero) return false;

        IntPtr root = NativeMethods.GetAncestor(hovered, NativeMethods.GA_ROOT);
        if (root == IntPtr.Zero || root == _hwndSource?.Handle || root == NativeMethods.GetDesktopWindow())
            return false;

        title = GetWindowTitle(root);
        if (string.IsNullOrWhiteSpace(title)) return false;

        if (!NativeMethods.GetWindowRect(root, out rect)) return false;

        handle = root;
        return true;
    }

    private bool TryBindWindowUnderCursor()
    {
        if (!TryGetWindowUnderCursor(out var handle, out var title, out _)) return false;

        StopDrag();
        BindTarget(handle, title);
        return true;
    }

    private static string GetWindowTitle(IntPtr handle)
    {
        int length = NativeMethods.GetWindowTextLength(handle);
        var builder = new StringBuilder(length + 1);
        if (length > 0) NativeMethods.GetWindowText(handle, builder, builder.Capacity);

        if (builder.Length > 0) return builder.ToString();

        // 无标题窗口退回到进程名，便于识别
        NativeMethods.GetWindowThreadProcessId(handle, out uint pid);
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch
        {
            return "";
        }
    }

    private void StopDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        _leftButtonWasDown = false;

        _pickerTimer?.Stop();
        _pickerTimer = null;

        _highlightWindow?.Close();
        _highlightWindow = null;

        if (PickWindowButton.IsMouseCaptured)
            PickWindowButton.ReleaseMouseCapture();

        // 验证页「拖拽拾取」与截图页共用同一套拾取状态，这里一并复位
        if (VerifyPickWindowButton != null)
        {
            if (VerifyPickWindowButton.IsMouseCaptured)
                VerifyPickWindowButton.ReleaseMouseCapture();
            VerifyPickWindowButton.Opacity = 1.0;
        }

        if (_hwndSource != null && _pickCancelHotkeyRegistered)
        {
            NativeMethods.UnregisterHotKey(_hwndSource.Handle, PICK_CANCEL_HOTKEY_ID);
            _pickCancelHotkeyRegistered = false;
        }

        Mouse.OverrideCursor = null;
        RestoreArrowCursorGlobally();
        PickWindowButton.Opacity = 1.0;
        PickWindowButton.ToolTip = "按住拖动到目标窗口，松开鼠标后绑定";

        // 恢复主窗口显示
        Show();
        Activate();
    }

    /// <summary>拖拽拾取期间把系统箭头光标替换为十字，移出工具窗口也保持十字光标。</summary>
    private void UseCrosshairCursorGlobally()
    {
        try
        {
            IntPtr arrow = NativeMethods.LoadCursor(IntPtr.Zero, NativeMethods.OCR_NORMAL);
            IntPtr crosshair = NativeMethods.LoadCursor(IntPtr.Zero, NativeMethods.OCR_CROSS);
            if (arrow == IntPtr.Zero || crosshair == IntPtr.Zero) return;

            _savedArrowCursor = NativeMethods.CopyIcon(arrow);
            IntPtr crosshairCopy = NativeMethods.CopyIcon(crosshair);
            if (_savedArrowCursor == IntPtr.Zero || crosshairCopy == IntPtr.Zero) return;

            // SetSystemCursor 接管传入的副本句柄，成功后由系统负责释放
            _systemCursorReplaced = NativeMethods.SetSystemCursor(
                crosshairCopy, NativeMethods.OCR_NORMAL);
        }
        catch
        {
            _systemCursorReplaced = false;
        }
    }

    private void RestoreArrowCursorGlobally()
    {
        if (_systemCursorReplaced && _savedArrowCursor != IntPtr.Zero)
            NativeMethods.SetSystemCursor(_savedArrowCursor, NativeMethods.OCR_NORMAL);

        _systemCursorReplaced = false;
        _savedArrowCursor = IntPtr.Zero;
    }

    private void BindTarget(IntPtr handle, string title)
    {
        _targetHandle = handle;
        _targetTitle = title;
        UpdateTargetDisplay();
        StatusTextBlock.Text = $"已绑定窗口「{title}」，截图仅包含该窗口区域";
    }

    private void ResetTarget_Click(object sender, RoutedEventArgs e)
    {
        _targetHandle = IntPtr.Zero;
        _targetTitle = "";
        UpdateTargetDisplay();
        StatusTextBlock.Text = "已解除绑定，截图范围为整个屏幕";
    }

    private void UpdateTargetDisplay()
    {
        bool isWindow = CaptureSourceWindowRadio?.IsChecked == true;
        if (!isWindow)
        {
            // 整个屏幕模式：隐藏指定窗口相关控件
            if (TargetWindowTextBlock != null) TargetWindowTextBlock.Visibility = Visibility.Collapsed;
            if (CaptureTargetPanel != null) CaptureTargetPanel.Visibility = Visibility.Collapsed;
            if (ResetTargetButton != null) ResetTargetButton.Visibility = Visibility.Collapsed;
            return;
        }

        if (TargetWindowTextBlock != null)
        {
            TargetWindowTextBlock.Text = _targetHandle == IntPtr.Zero
                ? ""
                : $"已绑定：{_targetTitle}";
            TargetWindowTextBlock.Visibility = _targetHandle == IntPtr.Zero
                ? Visibility.Collapsed : Visibility.Visible;
        }
        if (ResetTargetButton != null)
            ResetTargetButton.Visibility = _targetHandle == IntPtr.Zero ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (IntervalModeRadio == null) return;

        bool intervalOn = IntervalModeRadio.IsChecked == true;

        // 「定时连续」才显示间隔秒
        if (IntervalRowPanel != null) IntervalRowPanel.Visibility = intervalOn ? Visibility.Visible : Visibility.Collapsed;

        if (!intervalOn)
            StopTimer();

        UpdateCaptureButtonText();
        SaveSettings();
    }

    /// <summary>按当前模式与运行状态刷新截图按钮文案。</summary>
    private void UpdateCaptureButtonText()
    {
        bool hasKey = _hotkey.Key != Key.None;
        string key = hasKey ? _hotkey.DisplayUpper : "";

        if (_timer != null)
            CaptureButton.Content = hasKey ? $"停止截图<{key}>" : "停止截图";
        else if (IntervalModeRadio?.IsChecked == true)
            CaptureButton.Content = hasKey ? $"开始截图<{key}>" : "开始截图";
        else
            CaptureButton.Content = hasKey ? $"截图{key}" : "截图";

        // 快捷键提示已移除，不再同步标题栏按钮
        UpdateEmptyHint();
        UpdateCaptureSummary();
    }

    private void UpdateEmptyHint()
    {
        if (EmptyHintTextBlock == null) return;

        bool hasKey = _hotkey.Key != Key.None;
        string key = hasKey ? _hotkey.DisplayUpper : "";

        EmptyHintTextBlock.Text = hasKey
            ? $"暂无截图，点击「截图{key}」或按 {key} 开始截图"
            : "暂无截图，点击「截图」开始截图";
    }

    /// <summary>按当前选择的模式执行截图：单张截一张，定时模式按间隔秒数循环截图。</summary>
    private void TriggerCapture()
    {
        if (IntervalModeRadio?.IsChecked == true)
        {
            if (_timer == null) StartTimer();
            else StopTimer();
        }
        else
        {
            Capture();
        }
    }

    private void CaptureButton_Click(object sender, RoutedEventArgs e)
    {
        TriggerCapture();
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        // 打开设置窗口时先注销全局热键，避免录入组合键时误触发截图
        UnregisterHotkey();

        HotkeyInfo previous = _hotkey;
        HotkeyInfo? newHotkey = null;

        var dialog = new HotkeySettingsWindow(_hotkey) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.SelectedHotkey != null)
            newHotkey = dialog.SelectedHotkey;

        if (newHotkey == null)
        {
            // 取消：恢复原热键
            _hotkey = previous;
            RegisterHotkey();
            return;
        }

        // 先尝试注册新热键，失败则保留原热键
        _hotkey = newHotkey;
        if (newHotkey.Key != Key.None && !RegisterHotkey())
        {
            _hotkey = previous;
            RegisterHotkey();
            MessageBox.Show($"{newHotkey.Display} 已被其他程序占用，请更换快捷键。",
                "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_hotkey.Key == Key.None)
            StatusTextBlock.Text = "已清除截图快捷键，只能点击截图按钮截图";
        else
            StatusTextBlock.Text = $"截图快捷键已设置为 {_hotkey.Display}";

        UpdateCaptureButtonText();
        SaveSettings();
    }

    private void UnregisterHotkey()
    {
        if (_hotkeyRegistered && _hwndSource != null)
        {
            NativeMethods.UnregisterHotKey(_hwndSource.Handle, HOTKEY_ID);
            _hotkeyRegistered = false;
        }
    }

    private void StartTimer()
    {
        if (!int.TryParse(IntervalTextBox.Text.Trim(), out int seconds) || seconds < 1)
        {
            Feedback.ShowSnackbar("间隔无效", "请输入大于 0 的间隔秒数。",
                Wpf.Ui.Controls.ControlAppearance.Caution, 3);
            return;
        }

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        _timer.Tick += (_, _) => Capture();
        _timer.Start();
        UpdateCaptureButtonText();
        StatusTextBlock.Text = $"定时截图已启动，每 {seconds} 秒一次";
        SaveSettings();
        Capture();
    }

    private void StopTimer()
    {
        if (_timer == null) return;
        _timer.Stop();
        _timer = null;
        UpdateCaptureButtonText();
        StatusTextBlock.Text = "定时截图已停止";
    }

    private void Capture()
    {
        if (_capturing) return;
        _capturing = true;

        try
        {
            if (_targetHandle != IntPtr.Zero && !NativeMethods.IsWindow(_targetHandle))
            {
                _targetHandle = IntPtr.Zero;
                _targetTitle = "";
                UpdateTargetDisplay();
                StatusTextBlock.Text = "绑定的窗口已关闭，请重新选择窗口";
                return;
            }

            string dir = DirectoryTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(dir))
                throw new InvalidOperationException("请先设置截图目录");

            // 截图统一存到数据集根目录的 images 子目录下
            string root = LabelmeIO.ResolveRoot(dir);
            string imagesDir = LabelmeIO.GetImagesDirectory(root);
            Directory.CreateDirectory(imagesDir);

            string path = BuildCaptureFilePath(imagesDir);

            // 截图来源：优先看 RadioButton 选择，其次看句柄
            bool useWindow = CaptureSourceWindowRadio?.IsChecked == true && _targetHandle != IntPtr.Zero;
            var bitmap = useWindow
                ? ScreenCapture.CaptureWindow(_targetHandle)
                : ScreenCapture.CaptureVirtualScreen();

            if (SaveFormatJpgRadio.IsChecked == true)
            {
                var jpeg = new JpegBitmapEncoder { QualityLevel = 92 };
                jpeg.Frames.Add(BitmapFrame.Create(bitmap));
                using (var stream = File.Create(path))
                    jpeg.Save(stream);
            }
            else
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var stream = File.Create(path))
                    encoder.Save(stream);
            }

            RegisterRecentCapture(path, bitmap);

            LoadFileTree(selectPath: path);
            UpdateCaptureSummary();
            StatusTextBlock.Text = $"已保存：{path}";

            // 「采集后进入标注」打开时，采集完成后直接跳到标注页并选中该图片
            if (CaptureGoAnnotateSwitch.IsChecked == true)
            {
                MainTabControl.SelectedItem = AnnotationTabItem;
                var row = _fileRows.FirstOrDefault(r =>
                    string.Equals(r.FullPath, path, StringComparison.OrdinalIgnoreCase));
                if (row != null)
                {
                    FileListBox.SelectedItem = row;
                    FileListBox.ScrollIntoView(row);
                }
            }
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = "截图失败：" + ex.Message;
        }
        finally
        {
            _capturing = false;
        }
    }

    /// <summary>
    /// 读取截图目录，构建「文件名 / 时间」两列的文件列表。
    /// 列表中只出现图片文件，不出现文件夹；
    /// 图片按创建时间从小到大排序（最早的在最上面）。
    /// </summary>
    private async void LoadFileTree(string? selectPath = null)
    {
        string dir = DirectoryTextBox.Text.Trim();
        string root = LabelmeIO.ResolveRoot(dir);

        // 取消上一次未完成的加载（快速切换目录 / 抽帧完成连续刷新时，避免旧结果覆盖新列表）
        _fileLoadCts?.Cancel();
        _fileLoadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _fileLoadCts = cts;
        int generation = Interlocked.Increment(ref _fileLoadGeneration);
        CancellationToken token = cts.Token;

        List<FileTreeRow> rows;
        try
        {
            rows = await Task.Run(() =>
            {
                var files = new List<string>();
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    // 只显示数据集根目录下 images 子目录里的图片；
                    // 根目录、labels 等其它位置的图片（如训练生成的 train_batch*.jpg、labels.jpg）不列出。
                    // 截图本身也统一保存在 <root>/images 下，与此处保持一致。
                    string imagesDir = LabelmeIO.GetImagesDirectory(root);
                    if (Directory.Exists(imagesDir))
                        CollectImageFiles(imagesDir, files, 0);
                }

                // 去重后逐行构建（每行只读一次标注 JSON），再按创建时间排序
                var result = new List<FileTreeRow>(files.Count);
                foreach (string p in files.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (token.IsCancellationRequested) return new List<FileTreeRow>();
                    result.Add(CreateFileRow(p, root, () => token.IsCancellationRequested));
                }

                return result
                    .OrderBy(r => r.SortTime)
                    .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            return;
        }

        if (token.IsCancellationRequested || generation != _fileLoadGeneration) return;

        ApplyRows(rows, selectPath);

        // 目录变化后同步空状态提示语
        UpdateEmptyHintText();
    }

    /// <summary>递归收集目录下的图片文件路径。</summary>
    private static void CollectImageFiles(string dir, List<string> results, int depth)
    {
        // 限制递归深度，避免异常深的目录结构拖慢界面
        if (depth > 8) return;

        try
        {
            foreach (string file in Directory.GetFiles(dir))
                if (IsImageFile(file))
                    results.Add(file);

            foreach (string sub in Directory.GetDirectories(dir))
                CollectImageFiles(sub, results, depth + 1);
        }
        catch
        {
            // 忽略无法访问的目录
        }
    }

    /// <summary>把文件行写入列表，并恢复选中项。</summary>
    private void ApplyRows(List<FileTreeRow> rows, string? selectPath)
    {
        string? keep = selectPath ?? _selectedPath;
        _fileRows.Clear();
        FileListBox.SelectedItem = null;
        CaptureFileListBox.SelectedItem = null;

        foreach (var row in rows)
            _fileRows.Add(row);

        if (!string.IsNullOrEmpty(keep))
        {
            // 规范化后比较：评估 worker 等外部来源可能写入混合斜杠（images/val\x.png），
            // 逐字符 OrdinalIgnoreCase 会失配，导致无法选中/滚动/载入目标图
            string keepNorm = NormalizePathForCompare(keep);
            var target = _fileRows.FirstOrDefault(r =>
                string.Equals(NormalizePathForCompare(r.FullPath), keepNorm, StringComparison.OrdinalIgnoreCase));
            if (target != null)
            {
                FileListBox.SelectedItem = target;
                FileListBox.ScrollIntoView(target);

                // 标注页触发的图片载入已经完成，这里只同步采集页的选择
                _syncingFileSelection = true;
                try
                {
                    CaptureFileListBox.SelectedItem = target;
                    CaptureFileListBox.ScrollIntoView(target);
                }
                finally
                {
                    _syncingFileSelection = false;
                }
            }
        }
    }

    /// <summary>路径比较前规范化：统一斜杠、解析相对段与尾部分隔符，避免混合斜杠/相对路径导致选中失配。</summary>
    private static string NormalizePathForCompare(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Replace('/', '\\').TrimEnd('\\');
        }
    }

    /// <summary>判断文件是否为受支持的图片格式。</summary>
    private static bool IsImageFile(string path)
    {
        string ext = Path.GetExtension(path);
        if (ext.Length == 0) return false;

        foreach (string e in ImageExtensions)
            if (string.Equals(ext, e, StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }

    private static FileTreeRow CreateFileRow(string path, string datasetRoot, Func<bool>? isStale = null)
    {
        var info = new FileInfo(path);
        DateTime created = info.CreationTime;

        // 已有标注的图片在列表里显示为绿色文件名，并标注框数量；同时读取审核状态（只读一次 JSON）
        var (hasAnnotation, annotationCount, reviewStatus) = LabelmeIO.GetAnnotationSummary(path, datasetRoot);

        var row = new FileTreeRow(
            path,
            info.Name,
            FormatSize(info.Length),
            created.ToString("HH:mm:ss"),
            created,
            hasAnnotation,
            annotationCount,
            reviewStatus);

        // 列表缩略图在后台生成，回填后自动刷新；切目录/取消加载时丢弃过期回调
        ThumbnailCache.Request(path, thumb => row.Thumbnail = thumb, isStale);

        return row;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0") + " KB";
        return (bytes / 1024.0 / 1024.0).ToString("0.0") + " MB";
    }

    /// <summary>
    /// 刷新文件列表中某一张图片的「已标注」状态（用于文件名绿色高亮）。
    /// 标注写盘或清空后调用，让列表颜色实时跟随。
    /// </summary>
    private void RefreshRowAnnotationState(string? imagePath)
    {
        if (string.IsNullOrEmpty(imagePath)) return;

        var row = _fileRows.FirstOrDefault(r =>
            string.Equals(r.FullPath, imagePath, StringComparison.OrdinalIgnoreCase));
        if (row == null) return;

        // 单次读取 JSON/YOLO txt 同时得到是否有标注与数量，避免重复解析两遍
        var summary = LabelmeIO.GetAnnotationSummary(imagePath, _datasetRoot);
        row.HasAnnotation = summary.HasAnnotation;
        row.AnnotationCount = summary.Count;
    }

    private void RefreshFileTree_Click(object sender, RoutedEventArgs e)
    {
        // 目录文本框可能被手动改过：先同步目录（清空界面 + 重载标签），再刷新列表
        string dir = DirectoryTextBox.Text.Trim();
        bool switched = !string.Equals(dir, _loadedDirectory, StringComparison.OrdinalIgnoreCase);
        if (switched)
        {
            SwitchDirectory(dir);
        }

        LoadFileTree();

        if (!switched)
            StatusTextBlock.Text = "已刷新文件列表";
    }

    private void FileListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingFileSelection) return;
        if (FileListBox.SelectedItem is not FileTreeRow row)
        {
            SyncFileSelection(FileListBox, CaptureFileListBox);
            return;
        }

        _selectedPath = row.FullPath;
        SyncFileSelection(FileListBox, CaptureFileListBox);
        ShowImage(row);
    }

    /// <summary>截图采集页文件列表选中：同步到标注页并载入图片。</summary>
    private void CaptureFileListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingFileSelection) return;
        if (CaptureFileListBox.SelectedItem is not FileTreeRow row)
        {
            SyncFileSelection(CaptureFileListBox, FileListBox);
            return;
        }

        _selectedPath = row.FullPath;
        SyncFileSelection(CaptureFileListBox, FileListBox);
        ShowImage(row);
    }

    /// <summary>两个文件列表互相同步选中项，避免递归触发。</summary>
    private void SyncFileSelection(ListBox source, ListBox target)
    {
        if (_syncingFileSelection) return;

        _syncingFileSelection = true;
        try
        {
            target.SelectedItem = source.SelectedItem;
            if (target.SelectedItem != null) target.ScrollIntoView(target.SelectedItem);
        }
        finally
        {
            _syncingFileSelection = false;
        }
    }

    private void FileListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FileListBox.SelectedItem is not FileTreeRow row) return;

        OpenSelectedImage_Click(sender, e);
    }

    /// <summary>
    /// 右键菜单弹出前：把菜单的操作对象固定为鼠标所指的那一行。
    /// 若点在列表空白处，则关闭菜单，不提供删除等操作。
    /// </summary>
    private void FileListBox_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // _rightClickRow 由 PreviewMouseRightButtonDown 通过可视树命中测试得到，
        // 指向鼠标正下方的那一行
        if (_rightClickRow == null)
        {
            // 点在空白处：不弹出菜单
            e.Handled = true;
            return;
        }

        FileListBox.SelectedItem = _rightClickRow;
        _selectedPath = _rightClickRow.FullPath;
    }

    /// <summary>
    /// 右键点击某一行时，先把该行选中，
    /// 这样右键菜单里的「删除」作用于鼠标所指的那张图片。
    /// </summary>
    private void FileListBox_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 找到鼠标位置对应的行容器
        _rightClickRow = FindFileRowUnderMouse(e.OriginalSource as DependencyObject);
        if (_rightClickRow == null) return;

        FileListBox.SelectedItem = _rightClickRow;
        _selectedPath = _rightClickRow.FullPath;
    }

    /// <summary>沿可视树向上查找鼠标所在的文件行。</summary>
    private FileTreeRow? FindFileRowUnderMouse(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is FrameworkElement { DataContext: FileTreeRow row })
                return row;

            source = VisualTreeHelper.GetParent(source);
        }

        return null;
    }

    /// <summary>
    /// 取右键菜单作用的行：
    /// 优先用菜单项自带的 CommandParameter（PlacementTarget 即被右键的行），
    /// 取不到时退回右键命中的行 / 当前选中项。
    /// </summary>
    private FileTreeRow? GetMenuTargetRow(object sender)
    {
        if (sender is MenuItem { CommandParameter: FileTreeRow fromParameter })
            return fromParameter;

        return _rightClickRow ?? FileListBox.SelectedItem as FileTreeRow;
    }

    /// <summary>右键菜单「删除图片」：删除图片及其对应的标注文件。</summary>
    private async void DeleteImageMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var row = GetMenuTargetRow(sender);
        if (row == null)
        {
            MessageBox.Show("请先在列表中选择一张图片。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string imagePath = row.FullPath;

        // 一并删除同名的 Labelme JSON 与 YOLO txt，避免留下孤儿标注文件
        string jsonPath = LabelmeIO.GetLabelmePath(imagePath, _datasetRoot);
        string yoloPath = Path.Combine(
            LabelmeIO.GetYoloDirectory(imagePath, _datasetRoot),
            Path.GetFileNameWithoutExtension(imagePath) + ".txt");

        var targets = new List<string>();
        if (File.Exists(imagePath)) targets.Add(imagePath);
        if (File.Exists(jsonPath)) targets.Add(jsonPath);
        if (File.Exists(yoloPath)) targets.Add(yoloPath);

        if (targets.Count == 0)
        {
            MessageBox.Show("文件已不存在，刷新列表即可。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string detail = string.Join("\n", targets.Select(t => "· " + t));
        if (!await Feedback.ConfirmAsync(
                "确认删除",
                $"确定要删除以下文件吗？\n\n{detail}\n\n此操作不可撤销。",
                primaryText: "删除", secondaryText: "取消", danger: true))
            return;

        // 若删掉的正是当前显示的图片，先清空预览与标注状态
        if (string.Equals(_currentImagePath, imagePath, StringComparison.OrdinalIgnoreCase))
            ClearPreview();

        int deleted = 0;
        var failed = new List<string>();

        foreach (string target in targets)
        {
            try
            {
                File.Delete(target);
                deleted++;
            }
            catch (Exception ex)
            {
                failed.Add($"{target}（{ex.Message}）");
            }
        }

        LoadFileTree();

        // 删除图片及其 Labelme JSON/YOLO txt 会改变训练候选集与标签计数，失效训练统计缓存
        InvalidateDatasetStatsCache();

        if (failed.Count > 0)
        {
            StatusTextBlock.Text = $"已删除 {deleted} 个文件，{failed.Count} 个失败：" +
                                   string.Join("；", failed);
        }
        else
        {
            StatusTextBlock.Text = $"已删除 {deleted} 个文件：{Path.GetFileName(imagePath)}";
        }
    }

    /// <summary>右键菜单「在资源管理器中显示」。</summary>
    private void ShowInExplorerMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var row = GetMenuTargetRow(sender);
        if (row == null) return;

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{row.FullPath}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开资源管理器：{ex.Message}", "提示",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    /// <summary>右键菜单「复制完整路径」。</summary>
    private void CopyPathMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var row = GetMenuTargetRow(sender);
        if (row == null) return;

        try
        {
            Clipboard.SetText(row.FullPath);
            StatusTextBlock.Text = "已复制完整路径";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"复制失败：{ex.Message}", "提示",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void ShowImage(FileTreeRow row)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(row.FullPath, UriKind.Absolute);
            image.EndInit();
            image.Freeze();

            PreviewImage.Source = image;
            _originalPreviewSource = image;
            CapturePreviewImage.Source = image;
            ImageScrollViewer.Visibility = Visibility.Visible;
            EmptyHintTextBlock.Visibility = Visibility.Collapsed;
            CaptureEmptyHintTextBlock.Visibility = Visibility.Collapsed;

            // 通知标注模块：切换当前图片并载入已有标注
            OnImageLoaded(row.FullPath, image.PixelWidth, image.PixelHeight);

            ImageInfoTextBlock.Text =
                $"{row.Name}    {image.PixelWidth}×{image.PixelHeight}    {row.SizeText}    {row.TimeText}";

            UpdateAnnotationStatus();
            UpdateAutoLabelStatus();
        }
        catch
        {
            ClearPreview();
            ImageInfoTextBlock.Text = $"无法读取图片：{row.Name}";
            UpdateAnnotationStatus();
            UpdateAutoLabelStatus();
        }
    }

    private void ClearPreview()
    {
        PreviewImage.Source = null;
        _originalPreviewSource = null;
        GridCanvas.Children.Clear();
        CapturePreviewImage.Source = null;
        ImageScrollViewer.Visibility = Visibility.Collapsed;
        EmptyHintTextBlock.Visibility = Visibility.Visible;
        CaptureEmptyHintTextBlock.Visibility = Visibility.Visible;
        UpdateEmptyHintText();
        OnPreviewCleared();
    }

    /// <summary>
    /// 更新空状态提示语：
    /// 未打开目录时提示先选目录；已打开目录时提示从列表中选图或直接截图。
    /// </summary>
    private void UpdateEmptyHintText()
    {
        string dir = DirectoryTextBox.Text.Trim();
        bool hasDirectory = dir.Length > 0 && Directory.Exists(dir);

        string hint = hasDirectory
            ? "暂无截图，点击「截图」或按快捷键开始截图"
            : "请先点击「打开」选择截图目录";
        EmptyHintTextBlock.Text = hint;
        CaptureEmptyHintTextBlock.Text = hint;
    }

    private void OpenSelectedImage_Click(object sender, RoutedEventArgs e)
    {
        if (FileListBox.SelectedItem is not FileTreeRow row) return;

        try
        {
            Process.Start(new ProcessStartInfo(row.FullPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开图片：{ex.Message}", "提示",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
}
