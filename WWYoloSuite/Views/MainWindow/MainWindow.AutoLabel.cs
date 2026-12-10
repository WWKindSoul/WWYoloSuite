using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace WWYoloSuite;

/// <summary>
/// 标注页的「自动标注」功能（参考 X-AnyLabeling 的自动标注工具条）：
///   模型选择 → 运行 → 把检测结果按「标签覆盖 / 标签过滤」规则写进当前图片的标注。
///
/// 实现方式与训练链路保持一致：复用「训练 → 配置」页指定的 Python 环境，
/// 用 Ultralytics 的 YOLO.predict() 做推理，通过带前缀的 JSON 事件协议回传结果。
/// </summary>
public partial class MainWindow
{
    /// <summary>自动标注脚本的序列化选项：不转义非 ASCII，脚本内容可读。</summary>
    private static readonly JsonSerializerOptions AutoLabelJsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// 自动标注 Python 侧统一几何提取函数（一次性脚本与常驻服务共用）。
    /// 按模型实际输出自动探测：OBB→rotation 四点、Segment→polygon 轮廓、其余→rect 矩形；
    /// 异常或顶点不足时降级为检测框矩形，保证不丢目标。
    /// </summary>
    internal const string AutoLabelExtractShapesPy = """
def extract_shapes(results, names):
    shapes = []
    for r in results:
        obb = getattr(r, "obb", None)
        if obb is not None and len(obb) > 0:
            try:
                xyxyxyxy = obb.xyxyxyxy
                cls = obb.cls
                conf = obb.conf
                for i in range(len(obb)):
                    c = int(cls[i].item())
                    score = float(conf[i].item())
                    pts = [[float(v) for v in p] for p in xyxyxyxy[i].tolist()]
                    label = names[c] if 0 <= c < len(names) else str(c)
                    xs = [p[0] for p in pts]
                    ys = [p[1] for p in pts]
                    shapes.append({
                        "kind": "rotation",
                        "label": label,
                        "score": round(score, 4),
                        "points": pts,
                        "x": min(xs), "y": min(ys),
                        "w": max(xs) - min(xs), "h": max(ys) - min(ys),
                    })
                continue
            except Exception:
                pass
        masks = getattr(r, "masks", None)
        boxes = getattr(r, "boxes", None)
        if masks is not None and getattr(masks, "xy", None) is not None and boxes is not None and len(boxes) > 0:
            try:
                polys = masks.xy
                cls = boxes.cls
                conf = boxes.conf
                xyxy = boxes.xyxy
                for i in range(len(boxes)):
                    c = int(cls[i].item())
                    score = float(conf[i].item())
                    label = names[c] if 0 <= c < len(names) else str(c)
                    poly = []
                    if i < len(polys):
                        poly = [[float(p[0]), float(p[1])] for p in polys[i]]
                    if len(poly) >= 3:
                        xs = [p[0] for p in poly]
                        ys = [p[1] for p in poly]
                        shapes.append({
                            "kind": "polygon",
                            "label": label,
                            "score": round(score, 4),
                            "points": poly,
                            "x": min(xs), "y": min(ys),
                            "w": max(xs) - min(xs), "h": max(ys) - min(ys),
                        })
                    else:
                        b = [float(v) for v in xyxy[i].tolist()]
                        shapes.append({
                            "kind": "rect", "label": label, "score": round(score, 4),
                            "x": b[0], "y": b[1], "w": b[2] - b[0], "h": b[3] - b[1],
                        })
                continue
            except Exception:
                pass
        if boxes is None or len(boxes) == 0:
            continue
        for i in range(len(boxes)):
            c = int(boxes.cls[i].item())
            score = float(boxes.conf[i].item())
            xyxy = [float(v) for v in boxes.xyxy[i].tolist()]
            label = names[c] if 0 <= c < len(names) else str(c)
            shapes.append({
                "kind": "rect",
                "label": label,
                "score": round(score, 4),
                "x": xyxy[0], "y": xyxy[1],
                "w": xyxy[2] - xyxy[0], "h": xyxy[3] - xyxy[1],
            })
    return shapes

""";

    /// <summary>自动标注进程（推理期间不允许重复启动）。</summary>
    private Process? _autoLabelProcess;

    /// <summary>自动标注是否正在运行。</summary>
    private bool _autoLabelRunning;

    /// <summary>本次运行的任务类型。</summary>
    private enum AutoLabelTask
    {
        None,
        /// <summary>只读取模型类别（供标签过滤对话框使用）。</summary>
        Probe,
        /// <summary>对当前图片做检测。</summary>
        Predict,
    }

    /// <summary>当前运行的任务类型。</summary>
    private AutoLabelTask _autoLabelTask = AutoLabelTask.None;

    /// <summary>是否覆盖原有标注（对应界面上的「标签覆盖」）。</summary>
    private bool _autoLabelOverwrite = true;

    /// <summary>标签过滤：需要保留的类别；null 表示不过滤（保留全部）。</summary>
    private HashSet<string>? _autoLabelClassFilter;

    /// <summary>当前模型的类别列表（探测得到）。</summary>
    private readonly List<string> _autoLabelModelClasses = new();

    /// <summary>本次推理回传的检测框。</summary>
    private readonly List<AutoLabelShape> _autoLabelShapes = new();

    /// <summary>
    /// 本次推理锁定的目标图片（点击「运行」时的那一张）。
    /// 推理是异步的，用户中途可能切换图片；结果必须写回锁定的那张，
    /// 否则会标注到别的图上。
    /// </summary>
    private string? _autoLabelTargetImage;

    /// <summary>目标图片的像素宽高，写盘时需要。</summary>
    private int _autoLabelTargetWidth;

    /// <summary>目标图片的像素高，写盘时需要。</summary>
    private int _autoLabelTargetHeight;

    /// <summary>推理过程中的错误信息。</summary>
    private string _autoLabelError = "";

    /// <summary>脚本是否已经输出完成标记（WORKER_DONE）。</summary>
    private volatile bool _autoLabelScriptDone;

    /// <summary>进程是否已经退出。</summary>
    private volatile bool _autoLabelProcessExited;

    /// <summary>收尾重试计时器是否已经启动（避免重复启动）。</summary>
    private bool _autoLabelFinishTimerStarted;

    /// <summary>进程退出后等待完成标记的重试次数。</summary>
    private int _autoLabelGraceCount;

    /// <summary>推理超时看门狗。</summary>
    private System.Windows.Threading.DispatcherTimer? _autoLabelWatchdog;

    /// <summary>推理超时秒数。</summary>
    private const int AutoLabelTimeoutSeconds = 180;

    /// <summary>当前推理阶段（用于状态提示）。</summary>
    private string _autoLabelStage = "";

    /// <summary>待写入日志的普通输出行（由 UI 线程定时批量刷新）。</summary>
    private readonly List<string> _autoLabelLogQueue = new();

    /// <summary>本次是否走常驻服务（false 表示走一次性脚本）。</summary>
    private bool _autoLabelUseServer;

    /// <summary>常驻服务中途挂掉时，用于降级重跑的请求参数。</summary>
    private string _autoLabelPendingModel = "";
    private string? _autoLabelPendingImage;
    private double _autoLabelPendingConf;
    private double _autoLabelPendingIou;
    private string _autoLabelPendingPython = "";

    /// <summary>日志批量刷新计时器。</summary>
    private System.Windows.Threading.DispatcherTimer? _autoLabelLogTimer;

    // ------------------------------------------------------------------
    // 初始化与模型列表
    // ------------------------------------------------------------------

    /// <summary>
    /// 把一行普通输出放进队列，由 UI 线程定时批量写入日志。
    /// 逐行 Text += 会让日志文本块反复重排，输出量大时界面会明显卡顿。
    /// </summary>
    private void QueueAutoLabelLog(string line)
    {
        _autoLabelLogQueue.Add("[自动标注] " + line);

        if (_autoLabelLogTimer == null)
        {
            _autoLabelLogTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(300)
            };
            _autoLabelLogTimer.Tick += (_, _) => FlushAutoLabelLog();
        }

        if (!_autoLabelLogTimer.IsEnabled)
            _autoLabelLogTimer.Start();
    }

    /// <summary>把队列里的日志一次性写入日志框。</summary>
    private void FlushAutoLabelLog()
    {
        if (_autoLabelLogQueue.Count == 0)
        {
            _autoLabelLogTimer?.Stop();
            return;
        }

        var batch = new List<string>(_autoLabelLogQueue);
        _autoLabelLogQueue.Clear();

        AppendLogBatch(batch);
    }

    /// <summary>初始化自动标注控件（窗口构造时调用一次）。</summary>
    private void InitAutoLabelControls()
    {
        AutoLabelOverwriteButton.Content = _autoLabelOverwrite ? "标签覆盖（开启）" : "标签覆盖（关闭）";
        UpdateAutoLabelTarget();
        SetAutoLabelStatus("未选择模型");
    }

    /// <summary>
    /// 刷新「运行」按钮的可用状态（当前图片提示 UI 已移除）。
    /// 「运行」只对当前选中的这一张图片生效，没有选中图片时不可用。
    /// </summary>
    private void UpdateAutoLabelTarget()
    {
        string? target = ResolveAutoLabelTargetImage();

        if (!string.IsNullOrEmpty(target))
        {
            AutoLabelRunButton.IsEnabled = !_autoLabelRunning;
            AutoLabelRunButton.ToolTip = $"对「{Path.GetFileName(target!)}」执行自动标注（快捷键 I）";
        }
        else
        {
            AutoLabelRunButton.IsEnabled = false;
            AutoLabelRunButton.ToolTip = "请先选中一张图片";
        }
    }

    /// <summary>
    /// 解析「运行」的目标图片：
    ///   优先用当前已载入预览的图；预览被清空但列表仍选中某张时，回退到列表选中项。
    /// 这样即使预览曾被清空，重新点同一行（SelectionChanged 不再触发）也能继续标注。
    /// </summary>
    private string? ResolveAutoLabelTargetImage()
    {
        if (!string.IsNullOrEmpty(_currentImagePath) && File.Exists(_currentImagePath))
            return _currentImagePath;

        if (FileListBox.SelectedItem is FileTreeRow row && File.Exists(row.FullPath))
            return row.FullPath;

        return null;
    }

    // ------------------------------------------------------------------
    // 选中的模型（不再自动扫描，用户必须手动选择 yaml）
    // ------------------------------------------------------------------

    /// <summary>当前选中的 ONNX 模型文件路径。</summary>
    private string _autoLabelSelectedModelPath = "";

    /// <summary>当前选中的推理配置 yaml 路径（空 = 从未选择）。</summary>
    private string _autoLabelSelectedConfigPath = "";

    /// <summary>配置里指定的置信度阈值（null = 使用界面上用户手动填的值）。</summary>
    private double? _autoLabelSelectedConf;

    /// <summary>配置里指定的 IoU 阈值（null = 使用界面上用户手动填的值）。</summary>
    private double? _autoLabelSelectedIou;

    /// <summary>配置里指定的类别列表（null = 以模型探测为准）。</summary>
    private List<string>? _autoLabelSelectedClasses;

    /// <summary>当前选中模型的任务类型（detect/segment/obb；裸权重为 auto，由推理侧自动探测）。</summary>
    private string _autoLabelSelectedTask = "detect";

    /// <summary>取当前选中的模型路径；空字符串表示未选择。</summary>
    private string GetSelectedAutoLabelModel() => _autoLabelSelectedModelPath;

    /// <summary>配置切换时：类别缓存与过滤条件失效。</summary>
    private void OnAutoLabelModelChanged()
    {
        _autoLabelClassFilter = null;
        UpdateAutoLabelFilterButton();
        _autoLabelServerModel = ""; // 常驻服务重载
    }

    /// <summary>
    /// 把当前选中 yaml 里的阈值与类别套用到界面上。
    /// </summary>
    private void ApplySelectedConfigToUi()
    {
        if (_autoLabelSelectedConf.HasValue)
            AutoLabelConfTextBox.Text = _autoLabelSelectedConf.Value.ToString("0.##", CultureInfo.InvariantCulture);
        if (_autoLabelSelectedIou.HasValue)
            AutoLabelIouTextBox.Text = _autoLabelSelectedIou.Value.ToString("0.##", CultureInfo.InvariantCulture);

        if (_autoLabelSelectedClasses != null && _autoLabelSelectedClasses.Count > 0)
        {
            _autoLabelModelClasses.Clear();
            _autoLabelModelClasses.AddRange(_autoLabelSelectedClasses);
        }
    }

    /// <summary>「选择模型」：挑选 X-AnyLabeling 风格的推理配置 yaml。</summary>
    private void BrowseAutoLabelModel_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择自动标注模型配置",
            Filter = "模型配置 (*.yaml;*.yml)|*.yaml;*.yml|所有文件 (*.*)|*.*"
        };

        string current = GetSelectedAutoLabelModel();
        if (current.Length > 0)
        {
            try
            {
                string? dir = Path.GetDirectoryName(current);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                    dialog.InitialDirectory = dir;
            }
            catch { }
        }

        if (dialog.ShowDialog() != true) return;

        string yamlPath = dialog.FileName;
        var cfg = AutoLabelConfigLoader.Load(yamlPath);
        if (cfg == null)
        {
            MessageBox.Show(
                $"无法解析该配置文件：\n{yamlPath}\n\n" +
                "推理配置里必须包含 model_path（相对路径按配置文件所在目录解析）。",
                "选择自动标注模型", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!File.Exists(cfg.ModelPath))
        {
            MessageBox.Show(
                $"配置里的模型文件不存在：\n{cfg.ModelPath}\n\n" +
                $"（来自 {yamlPath} 的 model_path）",
                "选择自动标注模型", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 只用 ONNX：yaml 指向 .pt 时自动换成同目录的同名 .onnx
        string? onnxPath = AutoLabelModelCatalog.ResolveOnnxModelPath(cfg.ModelPath);
        if (onnxPath == null)
        {
            MessageBox.Show(
                $"该配置只支持 ONNX 推理，但找不到对应的 ONNX 文件：\n{cfg.ModelPath}\n\n" +
                "自动标注只使用导出的 .onnx 权重。\n" +
                "请先在训练页导出 ONNX，或把 yaml 的 model_path 改为 .onnx 文件。",
                "选择自动标注模型", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 构造模型项并复用统一的选中应用逻辑（手动选择与目录自动加载一致）
        var selectedItem = new AutoLabelModelItem
        {
            Path = onnxPath,
            ConfigPath = yamlPath,
            Display = cfg.DisplayName.Length > 0
                ? cfg.DisplayName
                : Path.GetFileNameWithoutExtension(yamlPath),
            Detail = $"配置：{yamlPath}\n模型：{onnxPath}",
            Conf = cfg.ConfThreshold,
            Iou = cfg.IouThreshold,
            Classes = cfg.Classes.Count > 0 ? cfg.Classes : null,
        };
        ApplyAutoLabelModelSelection(selectedItem);

        AppendLog($"自动标注模型配置已选择：{yamlPath}\n" +
                  $"模型：{onnxPath}｜置信度 {cfg.ConfThreshold:0.##}｜交并比 {cfg.IouThreshold:0.##}" +
                  (cfg.Classes.Count > 0 ? $"｜类别 {cfg.Classes.Count} 个" : ""));
    }

    // ------------------------------------------------------------------
    // 目录打开后的模型自动加载
    // ------------------------------------------------------------------

    /// <summary>
    /// 把一个模型项写入自动标注选中状态并刷新工具条（不含日志）。
    /// 手动「选择模型」与打开目录自动加载共用同一套状态写入，保证行为一致。
    /// </summary>
    private void ApplyAutoLabelModelSelection(AutoLabelModelItem item)
    {
        if (item == null || string.IsNullOrWhiteSpace(item.Path)) return;

        _autoLabelSelectedModelPath = item.Path;
        _autoLabelSelectedConfigPath = item.ConfigPath ?? "";
        _autoLabelSelectedTask = string.IsNullOrWhiteSpace(item.Task) ? "detect" : item.Task;
        _autoLabelSelectedConf = item.Conf;
        _autoLabelSelectedIou = item.Iou;
        _autoLabelSelectedClasses = item.Classes;

        BrowseAutoLabelModelButton.Content = string.IsNullOrWhiteSpace(item.Display)
            ? Path.GetFileName(item.Path)
            : item.Display;
        BrowseAutoLabelModelButton.ToolTip = string.IsNullOrWhiteSpace(item.Detail)
            ? item.Path
            : item.Detail;

        ApplySelectedConfigToUi();
        OnAutoLabelModelChanged();
        UpdateAutoLabelFilterButton();
        UpdateAutoLabelStatus();
        UpdateAutoLabelButtons();
    }

    /// <summary>
    /// 打开数据集目录后，自动扫描并加载该目录下第一个可用 ONNX 模型到自动标注工具条。
    /// 与验证页 RefreshVerifyModels 共用 AutoLabelModelCatalog.Build；
    /// 目录无效或没有可用模型时清空旧选择（静默，不弹框），避免指向旧目录。
    /// </summary>
    private void AutoLoadAutoLabelModelOnDirectoryChanged()
    {
        if (BrowseAutoLabelModelButton == null) return;

        if (string.IsNullOrWhiteSpace(_datasetRoot) || !Directory.Exists(_datasetRoot))
        {
            ClearAutoLabelModelSelection();
            return;
        }

        List<AutoLabelModelItem> items;
        try
        {
            items = AutoLabelModelCatalog.Build(_datasetRoot, null);
        }
        catch (Exception ex)
        {
            App.LogError("AutoLabel.AutoLoadModel", ex);
            return;
        }

        if (items.Count == 0)
        {
            ClearAutoLabelModelSelection();
            return;
        }

        // 多个模型时优先选 ONNX 修改时间最新的（通常是最近一次训练导出）；
        // 时间缺失或读取失败时按显示名稳定排序兜底。
        AutoLabelModelItem item = items
            .OrderByDescending(i => GetAutoLabelModelTimeUtc(i.Path))
            .ThenBy(i => i.Display, StringComparer.OrdinalIgnoreCase)
            .First();
        ApplyAutoLabelModelSelection(item);

        AppendLog($"打开目录已自动加载最新自动标注模型（最新优先）：{item.Display}\n" +
                  $"模型：{item.Path}" +
                  (item.Conf.HasValue ? $"｜置信度 {item.Conf.Value:0.##}" : "") +
                  (item.Iou.HasValue ? $"｜交并比 {item.Iou.Value:0.##}" : "") +
                  (item.Classes != null && item.Classes.Count > 0 ? $"｜类别 {item.Classes.Count} 个" : ""));
    }

    /// <summary>取模型 ONNX 文件的最后修改时间（UTC）；路径为空、文件不存在或读取失败时返回 DateTime.MinValue。</summary>
    private static DateTime GetAutoLabelModelTimeUtc(string? modelPath)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(modelPath) && File.Exists(modelPath)
                ? File.GetLastWriteTimeUtc(modelPath)
                : DateTime.MinValue;
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    /// <summary>清空自动标注模型选择，工具条按钮恢复为「选择模型」。</summary>
    private void ClearAutoLabelModelSelection()
    {
        _autoLabelSelectedModelPath = "";
        _autoLabelSelectedConfigPath = "";
        _autoLabelSelectedTask = "detect";
        _autoLabelSelectedConf = null;
        _autoLabelSelectedIou = null;
        _autoLabelSelectedClasses = null;

        BrowseAutoLabelModelButton.Content = "选择模型";
        BrowseAutoLabelModelButton.ToolTip = "选择 X-AnyLabeling 风格的推理配置 yaml（内含 ONNX 模型路径、阈值与类别）";

        OnAutoLabelModelChanged();
        UpdateAutoLabelStatus();
        UpdateAutoLabelButtons();
    }

    // ------------------------------------------------------------------
    // 工具条动作
    // ------------------------------------------------------------------

    /// <summary>「标签覆盖」开关：开启=清空原标注后写入；关闭=保留原标注并追加。</summary>
    private void AutoLabelOverwrite_Click(object sender, RoutedEventArgs e)
    {
        _autoLabelOverwrite = !_autoLabelOverwrite;
        AutoLabelOverwriteButton.Content = _autoLabelOverwrite ? "标签覆盖（开启）" : "标签覆盖（关闭）";
        UpdateAutoLabelStatus();
    }

    /// <summary>「标签过滤」：从模型类别中多选需要保留的类别。</summary>
    private void AutoLabelFilter_Click(object sender, RoutedEventArgs e)
    {
        string model = GetSelectedAutoLabelModel();
        if (model.Length == 0)
        {
            MessageBox.Show("请先选择自动标注模型。", "标签过滤",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_autoLabelModelClasses.Count == 0)
        {
            // 还没读过模型类别 → 先探测一次，探测完再弹对话框
            SetAutoLabelStatus("正在读取模型类别...");
            _ = RunAutoLabelAsync(AutoLabelTask.Probe);
            return;
        }

        OpenClassFilterDialog();
    }

    /// <summary>弹出标签过滤对话框并保存选择。</summary>
    private void OpenClassFilterDialog()
    {
        var dialog = new ClassFilterWindow(_autoLabelModelClasses, _autoLabelClassFilter)
        {
            Owner = this,
            HintText = $"共 {_autoLabelModelClasses.Count} 个类别，勾选需要保留的类别（未勾选的类别结果将被丢弃）。",
        };

        if (dialog.ShowDialog() != true) return;

        _autoLabelClassFilter = dialog.SelectedClasses.Count > 0
            ? dialog.SelectedClasses
            : new HashSet<string>(StringComparer.Ordinal);

        UpdateAutoLabelFilterButton();
        UpdateAutoLabelStatus();
        AppendLog(_autoLabelClassFilter.Count > 0
            ? $"标签过滤：仅保留 {_autoLabelClassFilter.Count} 个类别"
            : "标签过滤：已清空（将不保留任何类别）");
    }

    /// <summary>刷新「标签过滤」按钮上的提示文字。</summary>
    private void UpdateAutoLabelFilterButton()
    {
        if (_autoLabelClassFilter == null)
        {
            AutoLabelFilterButton.Content = "标签过滤";
            AutoLabelFilterButton.ToolTip = "从模型类别中挑选需要保留的类别";
            return;
        }

        int count = _autoLabelClassFilter.Count;
        AutoLabelFilterButton.Content = count > 0 ? $"标签过滤 ({count})" : "标签过滤 (0)";
        AutoLabelFilterButton.ToolTip = count > 0
            ? "已启用过滤：" + string.Join("、", _autoLabelClassFilter.Take(6)) +
              (count > 6 ? " …" : "")
            : "已启用过滤，但没有勾选任何类别（检测结果会被全部丢弃）";
    }

    /// <summary>「运行」按钮：执行 ONNX 自动标注。</summary>
    private void AutoLabelRun_Click(object sender, RoutedEventArgs e)
    {
        _ = RunAutoLabelAsync(AutoLabelTask.Predict);
    }

    // ------------------------------------------------------------------
    // 推理流程
    // ------------------------------------------------------------------

    /// <summary>
    /// 执行自动标注任务。
    /// </summary>
    /// <param name="task">Probe=只读取模型类别；Predict=对当前图片做检测。</param>
    private async Task RunAutoLabelAsync(AutoLabelTask task)
    {
        if (_autoLabelRunning)
        {
            SetAutoLabelStatus("自动标注正在运行中...");
            return;
        }

        string model = GetSelectedAutoLabelModel();
        if (model.Length == 0 || !File.Exists(model))
        {
            MessageBox.Show("请先选择自动标注模型（仅支持 ONNX）。", "自动标注",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!model.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(
                $"自动标注只使用 ONNX 模型，当前选择的是：\n{model}\n\n" +
                "请在下拉框中选择 ONNX 模型，或重新用「选择模型」挑一个推理配置 yaml。",
                "自动标注", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string? image = null;
        if (task == AutoLabelTask.Predict)
        {
            // 目标 = 当前选中的那张图（预览已载入时优先用它）
            image = ResolveAutoLabelTargetImage();
            if (string.IsNullOrEmpty(image))
            {
                MessageBox.Show("请先在左侧文件列表中选中一张图片，再执行自动标注。", "自动标注",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 目标图还没载入预览（例如预览被清空过）：先载入，保证像素尺寸正确
            if (!string.Equals(image, _currentImagePath, StringComparison.OrdinalIgnoreCase))
            {
                if (FileListBox.SelectedItem is FileTreeRow row &&
                    string.Equals(row.FullPath, image, StringComparison.OrdinalIgnoreCase))
                {
                    ShowImage(row);
                }
                else
                {
                    MessageBox.Show("目标图片无法载入预览，已取消自动标注。", "自动标注",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
        }

        // 锁定目标图片：推理期间用户可能切换图片，结果必须回到这一张
        _autoLabelTargetImage = image;
        _autoLabelTargetWidth = image != null ? _imagePixelWidth : 0;
        _autoLabelTargetHeight = image != null ? _imagePixelHeight : 0;

        // Python 解释器：优先用配置页 Env 手动指定的，其次自动用环境变量里的
        string pythonExe = await EnsurePythonAsync();
        if (string.IsNullOrWhiteSpace(pythonExe))
        {
            ShowNoPythonMessage("自动标注");
            return;
        }

        double conf = ParseDouble(AutoLabelConfTextBox.Text, 0.45, 0.01, 1.0);
        double iou = ParseDouble(AutoLabelIouTextBox.Text, 0.45, 0.0, 1.0);

        // ① 优先走常驻服务：模型常驻显存，第二次起每次只要几十毫秒
        if (TryRunAutoLabelWithServer(task, model, image, conf, iou, pythonExe))
            return;

        // ② 降级：一次性脚本（每次重新加载模型，慢但独立可靠）
        await RunAutoLabelWithScriptAsync(task, model, image, conf, iou, pythonExe);
    }

    /// <summary>
    /// 用常驻服务执行任务：模型已驻留显存，直接下发命令即可。
    /// </summary>
    /// <returns>是否已交给常驻服务处理（false 表示需要降级到一次性脚本）。</returns>
    private bool TryRunAutoLabelWithServer(AutoLabelTask task, string model, string? image,
                                           double conf, double iou, string pythonExe)
    {
        try
        {
            if (!EnsureAutoLabelServer(pythonExe))
                return false;

            string device = GetAutoLabelDevice();

            _autoLabelTask = task;
            _autoLabelShapes.Clear();
            _autoLabelError = "";
            _autoLabelRunning = true;
            _autoLabelScriptDone = false;
            _autoLabelProcessExited = false;
            _autoLabelFinishTimerStarted = false;
            _autoLabelGraceCount = 0;
            _autoLabelUseServer = true;

            // 记住本次请求：常驻服务中途挂掉时用它降级重跑
            _autoLabelPendingModel = model;
            _autoLabelPendingImage = image;
            _autoLabelPendingConf = conf;
            _autoLabelPendingIou = iou;
            _autoLabelPendingPython = pythonExe;

            AutoLabelRunButton.IsEnabled = false;
            SetAutoLabelStatus(task == AutoLabelTask.Probe
                ? "正在读取模型类别..."
                : "正在推理当前图片...");
            StartAutoLabelWatchdog();

            _autoLabelServerRequestId++;
            string json = task == AutoLabelTask.Probe
                ? JsonSerializer.Serialize(new
                {
                    cmd = "load",
                    model,
                    device,
                    id = _autoLabelServerRequestId
                })
                : JsonSerializer.Serialize(new
                {
                    cmd = "predict",
                    model,
                    image,
                    conf,
                    iou,
                    device,
                    id = _autoLabelServerRequestId
                });

            if (!SendAutoLabelServerCommand(json))
            {
                // 服务已死：复位后降级到一次性脚本
                _autoLabelRunning = false;
                _autoLabelUseServer = false;
                _autoLabelWatchdog?.Stop();
                StopAutoLabelServer();
                return false;
            }

            // 注意：_autoLabelServerModel 由服务端的 auto_label_model_loaded 事件确认，
            // 这里不能提前设——模型可能还没加载完。
            UpdateAutoLabelStatus();
            return true;
        }
        catch (Exception ex)
        {
            AppendLog("[自动标注] 常驻服务不可用，改用一次性脚本：" + ex.Message);
            _autoLabelRunning = false;
            _autoLabelUseServer = false;
            _autoLabelWatchdog?.Stop();
            StopAutoLabelServer();
            return false;
        }
    }

    /// <summary>
    /// 降级路径：启动一次性脚本做推理（每次重新加载模型）。
    /// </summary>
    private async Task RunAutoLabelWithScriptAsync(AutoLabelTask task, string model, string? image,
                                                   double conf, double iou, string pythonExe)
    {
        _autoLabelTask = task;
        _autoLabelShapes.Clear();
        _autoLabelError = "";
        _autoLabelRunning = true;
        _autoLabelScriptDone = false;
        _autoLabelProcessExited = false;
        _autoLabelFinishTimerStarted = false;
        _autoLabelGraceCount = 0;
        _autoLabelUseServer = false;

        AutoLabelRunButton.IsEnabled = false;
        SetAutoLabelStatus(task == AutoLabelTask.Probe ? "正在读取模型类别..." : "正在启动推理...");
        StartAutoLabelWatchdog();

        try
        {
            string scriptPath = BuildAutoLabelScript(model, image ?? "", conf, iou,
                GetAutoLabelDevice(), task == AutoLabelTask.Probe ? null : _autoLabelClassFilter?.ToList(),
                task == AutoLabelTask.Probe);

            var psi = new ProcessStartInfo
            {
                FileName = pythonExe,
                Arguments = $"-u \"{scriptPath}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";
            // 禁止 Ultralytics 运行时自动装包（详见常驻服务处的说明）：
            // 自动安装会抢占 stdin，导致命令通道被吞、推理永远不返回。
            psi.EnvironmentVariables["YOLO_AUTOINSTALL"] = "false";

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += AutoLabelOutput_Handler;
            proc.ErrorDataReceived += AutoLabelOutput_Handler;
            proc.Exited += (_, _) => AutoLabelExited_Handler(proc);

            _autoLabelProcess = proc;
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            await Task.CompletedTask;
        }
        catch (Exception ex)
        {
            _autoLabelRunning = false;
            _autoLabelWatchdog?.Stop();
            UpdateAutoLabelTarget();
            SetAutoLabelStatus($"自动标注启动失败：{ex.Message}");
            MessageBox.Show($"自动标注启动失败：{ex.Message}", "自动标注",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>启动推理超时看门狗。</summary>
    private void StartAutoLabelWatchdog()
    {
        _autoLabelWatchdog = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(AutoLabelTimeoutSeconds)
        };
        _autoLabelWatchdog.Tick += (_, _) =>
        {
            _autoLabelWatchdog.Stop();
            if (!_autoLabelRunning) return;

            bool wasServer = _autoLabelUseServer;

            try { _autoLabelProcess?.Kill(true); } catch { }
            try { _autoLabelServer?.Kill(true); } catch { }

            _autoLabelRunning = false;
            _autoLabelScriptDone = false;
            _autoLabelProcessExited = false;
            _autoLabelUseServer = false;

            // 常驻服务卡住时不要直接判死：换一次性脚本重跑一遍（更独立可靠）
            if (wasServer)
            {
                string model = _autoLabelPendingModel;
                string? image = _autoLabelPendingImage;
                double conf = _autoLabelPendingConf;
                double iou = _autoLabelPendingIou;
                string pythonExe = _autoLabelPendingPython;
                var task = _autoLabelTask;

                AppendLog("[自动标注] 常驻服务超时，改用一次性脚本重试");
                StopAutoLabelServer();
                UpdateAutoLabelTarget();

                if (model.Length > 0 && pythonExe.Length > 0 && File.Exists(pythonExe))
                {
                    _ = RunAutoLabelWithScriptAsync(task, model, image, conf, iou, pythonExe);
                    return;
                }
            }

            UpdateAutoLabelTarget();
            SetAutoLabelStatus($"自动标注超时（{AutoLabelTimeoutSeconds} 秒）");
            AppendLog("[自动标注] 推理超时，已终止进程");
            MessageBox.Show($"自动标注超过 {AutoLabelTimeoutSeconds} 秒未完成，已终止。\n" +
                            "可尝试降低置信度、更换模型，或检查 Env 环境。", "自动标注",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        };
        _autoLabelWatchdog.Start();
    }

    /// <summary>生成自动标注推理脚本。</summary>
    private string BuildAutoLabelScript(string model, string image, double conf, double iou,
                                       string device, List<string>? classes, bool probeOnly)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# -*- coding: utf-8 -*-");
        sb.AppendLine("# 由 WWYoloSuite 自动生成：自动标注推理（Ultralytics）");
        sb.AppendLine("import sys, json, traceback");
        sb.AppendLine();
        sb.AppendLine("PREFIX = " + PyStr(EventPrefix));
        sb.AppendLine("MODEL = " + PyStr(model));
        sb.AppendLine("IMAGE = " + PyStr(image));
        // conf / iou 必须是数值类型：Ultralytics 的 check_cfg 会拒绝字符串
        sb.AppendLine("CONF = " + conf.ToString("F4", CultureInfo.InvariantCulture));
        sb.AppendLine("IOU = " + iou.ToString("F4", CultureInfo.InvariantCulture));
        sb.AppendLine("DEVICE = " + PyStr(device));
        sb.AppendLine("PROBE = " + (probeOnly ? "True" : "False"));
        sb.AppendLine("CLASSES = " +
                      (classes == null ? "None" : JsonSerializer.Serialize(classes, AutoLabelJsonOptions)));
        sb.AppendLine();
        sb.AppendLine("def emit(event, **data):");
        sb.AppendLine("    payload = {\"event\": event, **data}");
        sb.AppendLine("    stream = sys.__stdout__ or sys.stdout");
        sb.AppendLine("    stream.write(PREFIX + json.dumps(payload, ensure_ascii=False) + \"\\n\")");
        sb.AppendLine("    stream.flush()");
        sb.AppendLine();
        sb.Append(AutoLabelExtractShapesPy);
        sb.AppendLine("try:");
        sb.AppendLine("    import matplotlib");
        sb.AppendLine("    matplotlib.use(\"Agg\")");
        sb.AppendLine("    from ultralytics import YOLO");
        sb.AppendLine("    model = YOLO(MODEL)");
        sb.AppendLine("    raw_names = model.names");
        sb.AppendLine("    if isinstance(raw_names, dict):");
        sb.AppendLine("        names = [str(raw_names[k]) for k in sorted(raw_names.keys())]");
        sb.AppendLine("    else:");
        sb.AppendLine("        names = [str(n) for n in raw_names]");
        sb.AppendLine("    emit(\"auto_label_model_info\", names=names)");
        sb.AppendLine("    if not PROBE:");
        sb.AppendLine("        emit(\"auto_label_stage\", stage=\"predict\")");
        sb.AppendLine("        results = model.predict(source=IMAGE, conf=CONF, iou=IOU, device=DEVICE, verbose=False)");
        sb.AppendLine("        shapes = extract_shapes(results, names)");
        sb.AppendLine("        emit(\"auto_label_result\", shapes=shapes)");
        sb.AppendLine("except Exception:");
        sb.AppendLine("    emit(\"auto_label_error\", error=traceback.format_exc())");
        sb.AppendLine("finally:");
        sb.AppendLine("    sys.__stdout__.write(\"WORKER_DONE\\n\")");
        sb.AppendLine("    sys.__stdout__.flush()");

        string dir = Path.Combine(Path.GetTempPath(), "wwyolo_autolabel");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "_wwyolo_autolabel.py");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        return path;
    }

    /// <summary>解析自动标注脚本输出的事件。</summary>
    private void AutoLabelOutput_Handler(object sender, DataReceivedEventArgs e)
    {
        if (e.Data == null) return;
        string line = e.Data;

        // 窗口正在关闭时不再往 UI 线程投递
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;

        // 注意：必须用 BeginInvoke（异步投递）而不是 Invoke（同步等待）。
        // Invoke 会让读取 stdout 的工作线程阻塞在 UI 线程上，
        // 而进程退出回调里又要等这些读取结束 → 互相等待，界面直接卡死。
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!line.StartsWith(EventPrefix, StringComparison.Ordinal))
                {
                    if (line.Trim().Equals("WORKER_DONE", StringComparison.Ordinal))
                    {
                        // 脚本自己跑完了：结果已经全部读到，立刻收尾
                        _autoLabelScriptDone = true;
                        Dispatcher.BeginInvoke(new Action(() => AutoLabelFinish()));
                        return;
                    }

                    if (line.Trim().Length > 0)
                        QueueAutoLabelLog(line.Trim());
                    return;
                }

                try
                {
                    using var doc = JsonDocument.Parse(line[EventPrefix.Length..]);
                    var root = doc.RootElement;
                    string ev = root.GetProperty("event").GetString() ?? "";

                    switch (ev)
                    {
                        case "auto_label_model_info":
                            _autoLabelModelClasses.Clear();
                            if (root.TryGetProperty("names", out var namesEl) &&
                                namesEl.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var n in namesEl.EnumerateArray())
                                {
                                    string? name = n.GetString();
                                    if (!string.IsNullOrWhiteSpace(name)) _autoLabelModelClasses.Add(name);
                                }
                            }
                            break;

                        case "auto_label_result":
                            _autoLabelShapes.Clear();
                            if (root.TryGetProperty("shapes", out var shapesEl) &&
                                shapesEl.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var s in shapesEl.EnumerateArray())
                                    _autoLabelShapes.Add(AutoLabelShape.FromJson(s));
                            }
                            break;

                        case "auto_label_error":
                            _autoLabelError = root.TryGetProperty("error", out var er) ? er.GetString() ?? "" : "";
                            break;

                        case "auto_label_stage":
                            _autoLabelStage = root.TryGetProperty("stage", out var st) ? st.GetString() ?? "" : "";
                            if (_autoLabelStage.Length > 0)
                            {
                                SetAutoLabelStatus(_autoLabelStage);
                                if (_autoLabelStage != "predict")  // YOLO 的 "predict" 阶段日志里单独一条，避免重复
                                    QueueAutoLabelLog($"[SAM 3] stage: {_autoLabelStage}");
                            }
                            break;
                    }
                }
                catch
                {
                    // 单行解析失败不影响其它行
                }
            }));
        }
        catch
        {
            // 窗口关闭过程中投递失败属正常情况，忽略
        }
    }

    /// <summary>推理进程结束：标记退出状态并尝试收尾。</summary>
    private void AutoLabelExited_Handler(Process proc)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            try { proc.Dispose(); } catch { }
            return;
        }

        _autoLabelProcessExited = true;

        // 同样用 BeginInvoke：不能在这里同步等待进程，
        // 否则会和 stdout 读取线程互相等待造成卡死。
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { proc.Dispose(); } catch { }
                _autoLabelProcess = null;

                // 脚本的完成标记可能还没被读到，稍后再统一收尾
                AutoLabelFinish();
            }));
        }
        catch
        {
            // 窗口关闭过程中投递失败属正常情况，忽略
        }
    }

    /// <summary>
    /// 自动标注收尾：等「脚本完成标记」到齐后再落地结果。
    /// 进程退出但完成标记迟迟没到（例如脚本被强杀）时，最多等 3 秒就强制收尾，
    /// 避免界面永远停在「运行中」。
    /// </summary>
    private void AutoLabelFinish()
    {
        if (!_autoLabelRunning) return;

        // 脚本完成标记已到 → 可以收尾
        if (_autoLabelScriptDone)
        {
            CompleteAutoLabel();
            return;
        }

        // 进程还在跑 → 等完成标记
        if (!_autoLabelProcessExited)
            return;

        // 进程已退出但没等到完成标记 → 最多宽限 3 秒
        _autoLabelGraceCount++;
        if (_autoLabelGraceCount > 10)
        {
            AppendLog("[自动标注] 未收到脚本完成标记，按当前结果收尾");
            CompleteAutoLabel();
            return;
        }

        if (!_autoLabelFinishTimerStarted)
        {
            _autoLabelFinishTimerStarted = true;
            var timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(300)
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                _autoLabelFinishTimerStarted = false;
                AutoLabelFinish();
            };
            timer.Start();
        }
    }

    /// <summary>真正的收尾：落地检测结果。</summary>
    private void CompleteAutoLabel()
    {
        _autoLabelRunning = false;
        _autoLabelScriptDone = false;
        _autoLabelProcessExited = false;
        _autoLabelGraceCount = 0;
        _autoLabelWatchdog?.Stop();

        // 恢复 YOLO 运行按钮状态
        if (AutoLabelRunButton != null) AutoLabelRunButton.IsEnabled = true;

        UpdateAutoLabelTarget();

        // 剩余日志一次性刷出
        FlushAutoLabelLog();
        _autoLabelLogTimer?.Stop();

        var task = _autoLabelTask;
        _autoLabelTask = AutoLabelTask.None;

        if (_autoLabelError.Length > 0)
        {
            SetAutoLabelStatus("自动标注失败");
            AppendLog("[自动标注] 失败：" + _autoLabelError);
            MessageBox.Show("自动标注失败：\n" + _autoLabelError, "自动标注",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        if (task == AutoLabelTask.Probe)
        {
            if (_autoLabelModelClasses.Count == 0)
            {
                SetAutoLabelStatus("未能读取模型类别");
                MessageBox.Show("未能读取该模型的类别列表。", "标签过滤",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            SetAutoLabelStatus($"模型共 {_autoLabelModelClasses.Count} 个类别");
            OpenClassFilterDialog();
            return;
        }

        if (task == AutoLabelTask.Predict)
            ApplyAutoLabelShapes(_autoLabelShapes);
    }

    // ------------------------------------------------------------------
    // 结果落地
    // ------------------------------------------------------------------

    /// <summary>把检测结果写入目标图片的标注。</summary>
    private void ApplyAutoLabelShapes(List<AutoLabelShape> shapes)
    {
        string? target = _autoLabelTargetImage;
        if (string.IsNullOrEmpty(target))
            return;

        // 1) 标签过滤（脚本里已过滤，这里再兜底一次，防止脚本与界面状态不同步）
        if (_autoLabelClassFilter != null)
        {
            shapes = shapes.Where(s => _autoLabelClassFilter.Contains(s.Label)).ToList();
        }

        // 2) 新类别登记到 tag.yaml（否则 YOLO txt 的类别索引会错）
        var newLabels = new List<string>();
        foreach (var shape in shapes)
        {
            if (shape.Label.Length == 0) continue;
            if (_labelManager.Contains(shape.Label)) continue;
            if (newLabels.Contains(shape.Label)) continue;
            newLabels.Add(shape.Label);
        }

        foreach (string label in newLabels)
            _labelManager.Add(label);

        if (newLabels.Count > 0)
        {
            RefreshLabelCombo();
            AppendLog($"[自动标注] 新增类别并写入 tag.yaml：{string.Join("、", newLabels)}");
        }

        // 3) 转换成标注形状（rect→矩形、polygon→多边形、rotation→旋转框）
        var boxes = AutoLabelResultMapper.ToAnnotationShapes(shapes);

        // 4) 目标图仍是当前图 → 直接改内存并刷新界面；否则按目标图路径单独写盘
        bool sameImage = string.Equals(target, _currentImagePath, StringComparison.OrdinalIgnoreCase);

        if (sameImage)
        {
            // 标签覆盖：先让未落盘的改动写盘，再清空
            if (_autoLabelOverwrite)
            {
                FlushAutoSave();
                _shapes.Clear();
            }

            _shapes.AddRange(boxes);

            _selectedShape = null;
            RefreshLabelPanel();
            RefreshObjectPanel();
            RenderAnnotations();
            ScheduleAutoSave();
        }
        else
        {
            // 推理期间用户切到了别的图：结果只写回锁定的那张，不动当前图
            SaveAutoLabelToImage(target, boxes);
            AppendLog($"[自动标注] 结果已写回：{Path.GetFileName(target)}");
        }

        string summary = BuildAutoLabelSummary(boxes, Path.GetFileName(target), sameImage);
        SetAutoLabelStatus(summary);
        StatusTextBlock.Text = summary;
        AppendLog("[自动标注] " + summary);
    }

    /// <summary>
    /// 把检测框合并进指定图片的标注文件并写盘。
    /// 用于「推理期间用户切换了图片」的情况：结果属于锁定的那张图。
    /// </summary>
    private void SaveAutoLabelToImage(string imagePath, List<AnnotationShape> boxes)
    {
        // 读取该图片已有的标注（Labelme 优先，否则 YOLO txt）
        var existing = new List<AnnotationShape>();
        if (LabelmeIO.LabelmeExists(imagePath, _datasetRoot))
        {
            existing = LabelmeIO.LoadLabelme(imagePath, _datasetRoot);
        }
        else
        {
            int w = _autoLabelTargetWidth;
            int h = _autoLabelTargetHeight;
            if (w > 0 && h > 0)
            {
                existing = LabelmeIO.LoadYolo(imagePath, w, h, _labelManager.Snapshot(), _datasetRoot);
            }
        }

        if (_autoLabelOverwrite)
            existing.Clear();

        existing.AddRange(boxes);

        int width = _autoLabelTargetWidth;
        int height = _autoLabelTargetHeight;
        if (width <= 0 || height <= 0)
        {
            // 兜底：读取目标图的实际像素尺寸
            try
            {
                var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(
                    new Uri(imagePath, UriKind.Absolute),
                    System.Windows.Media.Imaging.BitmapCreateOptions.None,
                    System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                var frame = decoder.Frames[0];
                width = frame.PixelWidth;
                height = frame.PixelHeight;
                _autoLabelTargetWidth = width;
                _autoLabelTargetHeight = height;
            }
            catch
            {
                // 读不到尺寸就只能写 Labelme（无像素信息），YOLO txt 跳过
            }
        }

        LabelmeIO.SaveLabelme(imagePath, width, height, existing, _datasetRoot);

        // 列表里的文件名绿色高亮跟随标注状态
        RefreshRowAnnotationState(imagePath);

        if (true == true && width > 0 && height > 0)
        {
            var unmapped = LabelmeIO.FindUnmappedLabels(existing, _labelManager.Snapshot());
            if (unmapped.Count == 0)
            {
                LabelmeIO.SaveYolo(imagePath, width, height, existing,
                                   _labelManager.Snapshot(), _datasetRoot);
            }
            else
            {
                AppendLog($"[自动标注] {unmapped.Count} 个标签未登记，已跳过 YOLO txt 写入");
            }
        }

        // 结果直接写回了非当前图的 Labelme JSON，训练页统计缓存需失效，切到训练页时按最新磁盘重扫
        InvalidateDatasetStatsCache();
    }

    /// <summary>拼接自动标注结果摘要。</summary>
    private string BuildAutoLabelSummary(List<AnnotationShape> boxes, string imageName, bool sameImage)
    {
        var groups = boxes
            .GroupBy(s => s.Label, StringComparer.Ordinal)
            .Select(g => $"{g.Key} {g.Count()}");

        string detail = string.Join("、", groups);
        string mode = _autoLabelOverwrite ? "覆盖" : "追加";
        string target = string.IsNullOrEmpty(imageName) ? "" : $"「{imageName}」";
        string where = sameImage ? "" : "（已写回该图）";

        return boxes.Count > 0
            ? $"自动标注完成（{mode}）：{target}新增 {boxes.Count} 个标注，{detail}{where}"
            : $"自动标注完成（{mode}）：{target}没有检测到目标{where}";
    }

    // ------------------------------------------------------------------
    // 辅助
    // ------------------------------------------------------------------

    /// <summary>推理用的设备：cpu 或单张显卡序号（推理不走多卡 DDP）。</summary>
    private string GetAutoLabelDevice()
    {
        if (GetSelectedDeviceText().Equals("cpu", StringComparison.OrdinalIgnoreCase))
            return "cpu";

        var indices = GetSelectedGpuIndices();
        if (indices.Count > 0)
            return indices[0].ToString(CultureInfo.InvariantCulture);

        var first = _gpuDevices.FirstOrDefault(g => g.Available);
        return first != null ? first.Index.ToString(CultureInfo.InvariantCulture) : "0";
    }

    /// <summary>刷新自动标注状态栏文字。</summary>
    private void UpdateAutoLabelStatus()
    {
        if (_autoLabelRunning) return;

        string model = GetSelectedAutoLabelModel();
        if (model.Length == 0)
        {
            SetAutoLabelStatus("未选择模型");
        }
        else
        {
            string name = Path.GetFileName(model);
            string extra = _autoLabelClassFilter == null ? "" : $"，过滤 {_autoLabelClassFilter.Count} 类";
            extra += _autoLabelSelectedTask switch
            {
                "segment" => "，分割模型",
                "obb" => "，旋转框模型",
                "auto" => "，任务自动识别",
                _ => "",
            };
            if (_autoLabelServer != null && _autoLabelServerReady && _autoLabelServerModel == model)
                extra += "（模型已驻留，秒回）";
            else if (_autoLabelServer != null && !_autoLabelServerReady)
                extra += "（服务启动中）";
            else if (_autoLabelServer != null && _autoLabelServerModel == model)
                extra += "（模型加载中）";
            SetAutoLabelStatus($"模型：{name}{extra}");
        }

        UpdateAutoLabelButtons();
    }

    /// <summary>统一决定 YOLO 运行按钮的 IsEnabled。</summary>
    private void UpdateAutoLabelButtons()
    {
        bool running = _autoLabelRunning;
        bool hasImage = !string.IsNullOrEmpty(_currentImagePath) && File.Exists(_currentImagePath);
        if (AutoLabelRunButton != null)
            AutoLabelRunButton.IsEnabled = !running && hasImage && GetSelectedAutoLabelModel().Length > 0;
    }

    /// <summary>设置自动标注状态栏文字（写入底部 StatusTextBlock）。</summary>
    private void SetAutoLabelStatus(string text)
    {
        if (StatusTextBlock != null) StatusTextBlock.Text = text;
    }

    /// <summary>YOLO/SAM 模式切换（当前只有 YOLO，保留占位）。</summary>
    private void AutoLabelModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        // 模式已移除，保留 stub 供 XAML Binding
    }

    /// <summary>解析文本框里的 double 值，超出 [min,max] 时夹到边界。</summary>
    private static double ParseDouble(string? text, double fallback, double min, double max)
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) return fallback;
        if (v < min) v = min;
        if (v > max) v = max;
        return v;
    }
}
