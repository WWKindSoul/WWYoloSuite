using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WWYoloSuite;

/// <summary>
/// 「训练」页的真实训练逻辑（参考 X-AnyLabeling 的训练机制）：
/// 1. 按 Dataset Ratio 把工作区标注切分成 train/val 数据集，生成 data.yaml
/// 2. 用用户指定的 python.exe 执行自动生成的 worker 脚本调用 ultralytics YOLO API
/// 3. worker 用带前缀 JSON 事件协议输出日志/进度/完成/错误，C# 解析事件
/// 4. 进度读 results.csv 行数；训练图片按 glob 模式收集；日志落盘；完成后导出 ONNX
/// 训练过程中可通过「停止训练」按钮终止进程树（worker 未重定向 stdin，无法优雅请求退出）；
/// 开始训练后禁用「开始训练」入口，结束（含停止）后恢复。
/// </summary>
public partial class MainWindow
{
    // worker 输出事件前缀（与 X-AnyLabeling 的 __XANYLABELING_WORKER_EVENT__= 同思路）
    private const string EventPrefix = "__WWYOLO_EVENT__=";

    private Process? _trainProcess;
    private Process? _exportProcess;            // 保持强引用，避免进程对象被 GC 导致 Exited 事件丢失
    private UiLogBatcher? _trainLogBatcher;     // 训练进程 stdout 批量刷新到 UI
    private DispatcherTimer? _trainProgressTimer;
    private DispatcherTimer? _trainImageTimer;
    private DispatcherTimer? _exportWatchdogTimer;
    private DateTime _exportStartTime;
    private long _lastOnnxSize;
    private bool _trainingFinalized;           // 收尾幂等标记：事件/轮询/退出只真正执行一次
    private readonly List<string> _displayedTrainImages = new();
    private readonly HashSet<string> _knownTrainImages = new(StringComparer.OrdinalIgnoreCase);
    private int _trainEpochTotal;
    private volatile bool _trainingInProgress;
    private bool _userStoppedTraining;      // 用户主动停止：Exited 收尾时按「已停止」处理，而非失败
    private bool _trainCompletedEvent;      // 是否收到 training_completed 事件
    private bool _trainErrorEvent;          // 是否收到 training_error 事件（仅主进程的才算）
    private int _trainMainPid;              // 主进程 pid（由首个 training_started 事件带出）
    private string _trainRunDir = "";       // 当前训练的 detect/<Name>
    private string? _trainLogFile;          // 当前训练日志文件

    private const int TrainImageSlots = 6;

    /// <summary>训练数据页过滤开关变化：失效统计缓存并按新口径重扫（仅训练合格 / 跳过空标注）。</summary>
    private void TrainingFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        InvalidateDatasetStatsCache();
        RefreshTrainingSummary();
    }

    /// <summary>点击「开始训练」：校验 → 切分数据集 → 生成 worker → 启动 python.exe。</summary>
    private async void StartTraining_Click(object sender, RoutedEventArgs e)
    {
        if (_trainingInProgress)
            return;

        // Python 解释器：优先配置页 Env 手动指定的，其次自动用环境变量里的
        string pythonExe = await EnsurePythonAsync();
        string model = TrainingModelTextBox.Text.Trim();
        string data = TrainingDataTextBox.Text.Trim();
        string project = TrainingProjectTextBox.Text.Trim();
        string name = TrainingNameTextBox.Text.Trim();

        // 必填项校验
        if (string.IsNullOrWhiteSpace(pythonExe))
        {
            ShowNoPythonMessage("无法开始训练");
            return;
        }
        if (string.IsNullOrWhiteSpace(model))
        {
            MessageBox.Show("请先选择模型文件（Model，.pt 或模型名）。", "无法开始训练",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(project))
        {
            MessageBox.Show("请先打开数据集目录以生成 Project 路径。", "无法开始训练",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show("请输入训练名称（Name），训练结果将保存在 detect\\<Name> 下。", "无法开始训练",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _trainEpochTotal = ParseInt(EpochsTextBox.Text, 150);
        string runDir = Path.Combine(project, name);
        _trainRunDir = runDir;

        // ---- 0. 目标目录已有训练模型：备份旧权重并确认覆盖 ----
        var existing = DetectExistingModel(project, name);
        if (existing != null && existing.HasAnyArtifact)
        {
            _existingModelInfo = existing;
            UpdateExistingModelHint();

            // 点「开始训练」时也要问一次：继续训练（以已有 best.pt 为基座）还是从头训练
            var dlg = new ExistingModelWindow(existing) { Owner = this };
            dlg.ShowDialog();

            switch (dlg.Choice)
            {
                case ExistingModelWindow.ExistingModelChoice.ContinueWithExisting:
                    _continueFromExistingModel = true;
                    _modelBeforeExistingChoice = TrainingModelTextBox.Text.Trim();
                    if (existing.BestPt.Length > 0)
                        TrainingModelTextBox.Text = existing.BestPt;
                    AppendLog($"将以已有模型继续训练，基座：{existing.BestPt}");
                    break;

                case ExistingModelWindow.ExistingModelChoice.TrainFresh:
                    _continueFromExistingModel = false;
                    _modelBeforeExistingChoice = "";
                    AppendLog("已选择忽略已有模型，从头训练。");
                    break;

                default:
                    // 取消：中止本次训练
                    return;
            }

            UpdateExistingModelHint();
        }

        // 训练任务（数据页选择）：Detect/Segment/OBB，决定数据集格式与 worker 的 task 参数
        var task = GetSelectedTrainingTask();
        model = TrainingModelTextBox.Text.Trim();   // 续训可能已把基座改为 best.pt，重新读取
        if (!ConfirmTaskModelMatch(task, model))
            return;

        Directory.CreateDirectory(runDir);

        // 备份已有的 best.pt，避免覆盖后无法回退
        string backup = BackupExistingWeights(runDir);
        if (backup.Length > 0)
            AppendLog($"已备份旧的训练权重：{backup}");

        // ---- 1. 准备数据集：按 Dataset Ratio 切分工作区标注 ----
        string trainData = data;
        string dir = DirectoryTextBox.Text.Trim();
        string workspaceRoot = LabelmeIO.ResolveRoot(dir);
        double ratio = DatasetRatioSlider.Value;

        // 训练数据过滤口径（数据页开关，默认均勾选）：仅合格 + 跳过空标注
        var buildOptions = new TrainingBuildOptions
        {
            OnlyApproved = OnlyApprovedCheckBox?.IsChecked ?? true,
            SkipEmptyFiles = SkipEmptyFilesCheckBox?.IsChecked ?? true,
        };
        var dsResult = TrainingDatasetBuilder.Build(
            workspaceRoot,
            Path.Combine(runDir, "dataset"),
            ratio,
            _labelManager.Labels,
            ImageExtensions,
            task,
            buildOptions);

        if (dsResult.Success)
        {
            trainData = dsResult.DataYamlPath;
            AppendLog($"=== 数据集准备 ===\n{dsResult.Message}\ndata={trainData}");
            foreach (string warning in dsResult.Warnings)
                AppendLog($"  · {warning}");

            if (dsResult.TotalBoxes == 0)
            {
                var empty = MessageBox.Show(
                    "数据集已切分，但没有生成任何有效标注行（可能类别未登记或标注为空）。\n继续训练大概率失败，是否仍要启动？",
                    "无有效标注", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (empty != MessageBoxResult.Yes) return;
            }

            // 合格/有效图片过少时验证集可能为空（如仅 1 张合格图），Ultralytics 无法正常验证，先确认
            if (dsResult.ValCount == 0)
            {
                var noVal = MessageBox.Show(
                    "当前可训练图片过少，无法划分验证集（验证集为空），训练可能无法正常进行。\n建议先在标注页审核更多图片，或调低 Dataset Ratio。\n是否仍要启动训练？",
                    "验证集为空", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (noVal != MessageBoxResult.Yes) return;
            }
        }
        else if (!dsResult.FilteredToEmpty && !string.IsNullOrWhiteSpace(data) && File.Exists(data))
        {
            // 切分失败但用户已指定有效 data.yaml（现有数据集模式），回退直接用它。
            // 若失败是审核/空标注过滤导致候选为空，则不回退，避免绕过过滤用旧 data 全量训练。
            AppendLog($"=== 数据集准备 ===\n工作区切分未执行（{dsResult.Message}），使用指定的 Data：{data}");
        }
        else
        {
            MessageBox.Show(dsResult.Message, "无法开始训练", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // ---- 2. 准备日志目录与文件 ----
        string logsDir = Path.Combine(runDir, "logs");
        Directory.CreateDirectory(logsDir);
        _trainLogFile = Path.Combine(logsDir,
            $"training_log_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
        try { File.WriteAllText(_trainLogFile, "", new UTF8Encoding(false)); } catch { }

        // 归档上一轮的 results.csv：Ultralytics 在 trainer 初始化时才会 unlink 它，
        // 而那之前（import torch 需要数秒）进度轮询会先读到旧数据，
        // 导致进度条一瞬间显示成上一轮的满进度。这里先改名归档，训练自然从 0 开始。
        ArchivePreviousResultsCsv(runDir);

        // ---- 3. 生成 worker 脚本 ----
        string scriptPath = BuildTrainScript(runDir, trainData, task);
        string fullCommand = $"\"{pythonExe}\" -u \"{scriptPath}\"";

        // 重置界面
        TrainingLogTextBlock.Text = "";
        AppendLog("=== 开始训练 ===");
        AppendLog(fullCommand);
        AppendLog(BuildConfigSummary(trainData, task));
        AppendParameterEffectivenessNotes();

        // 继续训练时说明基座来源（已完成训练的权重被 strip_optimizer 清掉了 optimizer 状态，
        // 无法用 resume 断点续训，因此是以 best.pt 为基座开启新一轮训练）
        if (_continueFromExistingModel)
        {
            AppendLog("提示：本次为「以已有模型继续训练」，基座为 " +
                      TrainingModelTextBox.Text.Trim() +
                      "。注意：训练完成后的权重会被 Ultralytics 剥离优化器状态，" +
                      "因此这是新一轮训练而非断点续训，Epochs 从头计数。");
        }
        TrainingStateTextBlock.Text = "训练中...";
        TrainingStateTextBlock.Foreground = Brushes.RoyalBlue;
        TrainingProgressBar.Maximum = Math.Max(1, _trainEpochTotal);
        TrainingProgressBar.Value = 0;
        TrainingProgressTextBlock.Text = $"0/{_trainEpochTotal}";
        StartTrainingButton.IsEnabled = false;
        StopTrainingButton.IsEnabled = true;
        _displayedTrainImages.Clear();
        _knownTrainImages.Clear();
        ClearTrainingImages();
        _trainingInProgress = true;
        _trainingFinalized = false;
        _userStoppedTraining = false;
        _trainCompletedEvent = false;
        _trainErrorEvent = false;
        _trainMainPid = 0;

        // 训练要独占显存：先把常驻自动标注服务的模型卸掉，避免显存不够
        StopAutoLabelServer();

        var psi = new ProcessStartInfo
        {
            FileName = pythonExe,
            Arguments = $"-u \"{scriptPath}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = runDir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
        psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";

        // 释放上一轮已退出的训练进程对象（正常退出路径不 Dispose，避免重复训练时泄漏）
        try { _trainProcess?.Dispose(); } catch { }
        _trainProcess = null;

        try
        {
            _trainProcess = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _trainProcess.OutputDataReceived += TrainOutput_Handler;
            _trainProcess.ErrorDataReceived += TrainOutput_Handler;
            _trainProcess.Exited += TrainExited_Handler;
            _trainLogBatcher?.Dispose();
            _trainLogBatcher = new UiLogBatcher(ProcessTrainOutputLine, Dispatcher);
            _trainProcess.Start();
            _trainProcess.BeginOutputReadLine();
            _trainProcess.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            _trainingInProgress = false;
            StartTrainingButton.IsEnabled = true;
            StopTrainingButton.IsEnabled = false;
            TrainingStateTextBlock.Text = "训练启动失败";
            TrainingStateTextBlock.Foreground = Brushes.Red;
            AppendLog($"启动训练进程失败：{ex.Message}");
            return;
        }

        // ---- 4. 启动进度（results.csv）和图片轮询 ----
        StartProgressPolling(runDir);
        StartTrainImagePolling(runDir);
    }

    /// <summary>点击「停止训练」：确认后终止训练进程树。</summary>
    private async void StopTraining_Click(object sender, RoutedEventArgs e)
    {
        if (!_trainingInProgress) return;

        bool confirmed = await Feedback.ConfirmAsync(
            "停止训练",
            "确定要停止当前训练吗？\n已完成 epoch 的权重会保留在输出目录，但当前 epoch 可能尚未保存。",
            primaryText: "停止训练", secondaryText: "取消", danger: true);
        if (!confirmed) return;

        StopTraining(userInitiated: true);
        AppendLog("用户已停止训练，训练进程已终止。");
        Feedback.ShowSnackbar("训练已停止", "已完成 epoch 的权重保留在输出目录。",
            Wpf.Ui.Controls.ControlAppearance.Caution, 4);
    }

    /// <summary>
    /// 停止训练（用户点击「停止训练」或窗口关闭时调用）。
    /// 训练/导出 worker 均未重定向 stdin，无法优雅请求退出，直接 Kill 进程树
    /// （Kill(true) 连带 DataLoader 等子进程），随后由 Exited 事件或本方法的兜底分支
    /// 统一走幂等的 <see cref="FinalizeTraining"/> 复位按钮、计时器与日志状态。
    /// </summary>
    /// <param name="userInitiated">true=用户主动停止（Exited 收尾按「已停止」处理）；false=关窗兜底。</param>
    private void StopTraining(bool userInitiated = true)
    {
        var trainProc = _trainProcess;
        var exportProc = _exportProcess;

        if (trainProc == null && exportProc == null) return;

        if (userInitiated)
            _userStoppedTraining = true;

        // 先停导出看门狗，避免进程被 Kill 后看门狗误判超时再弹「导出超时」
        try { _exportWatchdogTimer?.Stop(); _exportWatchdogTimer = null; } catch { }

        foreach (var proc in new[] { trainProc, exportProc })
        {
            if (proc == null) continue;
            ProcessRunner.StopAndDispose(proc, killWaitMs: 5000);
        }

        _trainProcess = null;
        _exportProcess = null;
        _trainLogBatcher?.Dispose();
        _trainLogBatcher = null;

        StopProgressPolling();
        StopTrainImagePolling();

        // Exited 事件可能因 Kill/Dispose 竞态未触发，这里兜底收尾；FinalizeTraining 自身幂等
        if (_trainingInProgress && !_trainingFinalized)
        {
            FinalizeTraining(_trainRunDir, "训练已停止", Brushes.Gray, "stopped");
        }
    }

    /// <summary>
    /// 把上一轮的 results.csv 归档改名（results_prev_&lt;时间戳&gt;.csv）。
    /// 目的有二：
    /// 1. 避免进度轮询在 Ultralytics 删文件之前先读到旧数据，导致进度条闪一下满进度；
    /// 2. 保留上一轮的指标历史，不被新一轮训练覆盖。
    /// </summary>
    private static void ArchivePreviousResultsCsv(string runDir)
    {
        try
        {
            string csv = Path.Combine(runDir, "results.csv");
            if (!File.Exists(csv)) return;

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string archived = Path.Combine(runDir, $"results_prev_{stamp}.csv");
            File.Move(csv, archived, overwrite: true);
        }
        catch { /* 归档失败不影响训练，Ultralytics 仍会自己重建 results.csv */ }
    }

    /// <summary>
    /// 生成 worker 脚本：把日志/完成/错误以带前缀 JSON 事件输出到 stdout，
    /// 同时把日志写入 logs 文件；训练用 YOLO API 参数（对齐参考命令）。
    /// </summary>
    private string BuildTrainScript(string runDir, string trainData, TrainingTaskKind task)
    {
        string model = TrainingModelTextBox.Text.Trim();
        string project = TrainingProjectTextBox.Text.Trim();
        string name = TrainingNameTextBox.Text.Trim();
        string logFile = _trainLogFile ?? Path.Combine(runDir, "logs", "training_log.txt");

        string deviceArg = GetDeviceArgument();
        string classes = ClassesTextBox.Text.Trim();
        string classesPy = string.IsNullOrEmpty(classes) || classes.Contains("例如") ? "None" : PyStr(classes);

        var sb = new StringBuilder();
        sb.AppendLine("# -*- coding: utf-8 -*-");
        sb.AppendLine("# 由 WWYoloSuite 自动生成：worker 用事件协议输出日志，日志落盘");
        sb.AppendLine("import sys, json, os, io, traceback, datetime");
        sb.AppendLine();
        sb.AppendLine("PREFIX = " + PyStr(EventPrefix));
        sb.AppendLine("LOG_FILE = " + PyStr(logFile));
        sb.AppendLine();
        sb.AppendLine("def emit(event, **data):");
        // 带 pid：C# 侧据此区分「主进程」与「DataLoader 子进程」的事件，
        // 避免子进程的噪声错误把成功的训练误判为失败。
        sb.AppendLine("    payload = {\"event\": event, \"pid\": os.getpid(), **data}");
        sb.AppendLine("    stream = sys.__stdout__ or sys.stdout");
        sb.AppendLine("    stream.write(PREFIX + json.dumps(payload, ensure_ascii=False) + \"\\n\")");
        sb.AppendLine("    stream.flush()");
        sb.AppendLine();
        sb.AppendLine("class EventLogStream(io.TextIOBase):");
        sb.AppendLine("    def __init__(self, log_file):");
        sb.AppendLine("        self.buf = \"\"");
        sb.AppendLine("        self.log_file = log_file");
        sb.AppendLine("        os.makedirs(os.path.dirname(self.log_file), exist_ok=True)");
        sb.AppendLine("        self.fh = open(self.log_file, \"a\", encoding=\"utf-8\", buffering=1)");
        sb.AppendLine("    def write(self, s):");
        sb.AppendLine("        if not s: return 0");
        sb.AppendLine("        self.fh.write(s)");
        sb.AppendLine("        self.buf += s");
        sb.AppendLine("        while \"\\n\" in self.buf:");
        sb.AppendLine("            line, self.buf = self.buf.split(\"\\n\", 1)");
        sb.AppendLine("            text = line.rstrip()");
        sb.AppendLine("            if text.strip(): emit(\"training_log\", text=text)");
        sb.AppendLine("        return len(s)");
        sb.AppendLine("    def flush(self):");
        sb.AppendLine("        self.fh.flush()");
        sb.AppendLine("    def close(self):");
        sb.AppendLine("        try: self.fh.close()");
        sb.AppendLine("        except Exception: pass");
        sb.AppendLine();
        sb.AppendLine("def main():");
        sb.AppendLine("    log_stream = EventLogStream(LOG_FILE)");
        sb.AppendLine("    old_stdout, old_stderr = sys.stdout, sys.stderr");
        sb.AppendLine("    sys.stdout = log_stream");
        sb.AppendLine("    sys.stderr = log_stream");
        sb.AppendLine();
        sb.AppendLine("    try:");
        sb.AppendLine("        import matplotlib");
        sb.AppendLine("        matplotlib.use(\"Agg\")");
        sb.AppendLine("        from ultralytics import YOLO");
        sb.AppendLine("        emit(\"training_started\", total_epochs=" + _trainEpochTotal + ")");
        sb.AppendLine("        model = YOLO(" + PyStr(model) + ")");
        sb.AppendLine("        model.train(");
        AppendTrainKwargs(sb, trainData, project, name, classesPy, deviceArg, task);
        sb.AppendLine("            verbose=False, show=False, exist_ok=True,");   // exist_ok: 结果固定写到 detect/<Name>
        sb.AppendLine("        )");
        sb.AppendLine("        emit(\"training_completed\")");   // 训练成功事件（C# 据此判定成功，而非只看退出码）
        sb.AppendLine("    except SystemExit as ex:");
        sb.AppendLine("        if ex.code not in (0, None):");
        sb.AppendLine("            emit(\"training_error\", error=\"SystemExit\", traceback=traceback.format_exc())");
        sb.AppendLine("    except Exception:");
        sb.AppendLine("        emit(\"training_error\", error=\"Training failed\", traceback=traceback.format_exc())");
        sb.AppendLine("    finally:");
        sb.AppendLine("        log_stream.flush()");
        sb.AppendLine("        sys.stdout, sys.stderr = old_stdout, old_stderr");
        sb.AppendLine("        log_stream.close()");
        sb.AppendLine("        # 用原始 stdout 发终止事件，避免被 log_stream 吞掉");
        sb.AppendLine("        sys.__stdout__.write(\"WORKER_DONE\\n\")");
        sb.AppendLine("        sys.__stdout__.flush()");
        sb.AppendLine();
        // 必须有 __main__ 守卫：Windows 下 DataLoader 用 spawn 起子进程，
        // 子进程会重新 import 本脚本并再次执行 model.train()，
        // 从而抛出「attempt has been made to start a new process...」并发出假的
        // training_error 事件，导致 C# 把成功的训练误判为失败。
        sb.AppendLine("if __name__ == \"__main__\":");
        sb.AppendLine("    main()");

        string path = Path.Combine(runDir, "_wwyolo_worker.py");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        return path;
    }

    /// <summary>追加 model.train 的参数（每行一个），对齐参考命令。</summary>
    private void AppendTrainKwargs(StringBuilder sb, string trainData, string project, string name,
                                   string classesPy, string deviceArg, TrainingTaskKind task)
    {
        sb.AppendLine($"            data={PyStr(trainData)},");
        sb.AppendLine($"            task={PyStr(TrainingTaskKinds.ToKey(task))},");
        sb.AppendLine($"            project={PyStr(project)},");
        sb.AppendLine($"            name={PyStr(name)},");
        // device 用字符串传：cpu / "0" / "0,1"（多卡自动走 DDP）
        sb.AppendLine($"            device={PyStr(deviceArg)},");
        sb.AppendLine($"            epochs={PyNum(ParseInt(EpochsTextBox.Text, 150).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            batch={PyNum(ParseInt(BatchTextBox.Text, 8).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            imgsz={PyNum(ParseInt(ImageSizeTextBox.Text, 640).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            workers={PyNum(ParseInt(WorkersTextBox.Text, 2).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            single_cls={PyBool(SingleClassCheckBox.IsChecked)},");
        sb.AppendLine($"            classes={classesPy},");
        sb.AppendLine($"            time={PyNum(DecText(TimeComboBox.Text, 0.0).ToString("F1", CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            patience={PyNum(ParseInt(PatienceTextBox.Text, 100).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            close_mosaic={PyNum(ParseInt(CloseMosaicTextBox.Text, 10).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            optimizer={PyStr(OptimizerComboBox.Text.Trim())},");
        sb.AppendLine($"            cos_lr={PyBool(CosLrCheckBox.IsChecked)},");
        sb.AppendLine($"            amp={PyBool(AmpCheckBox.IsChecked)},");
        // multi_scale 在 Ultralytics 8.4+ 是「比例」而非开关：0=关闭，0.5=imgsz±50% 随机
        // Ultralytics 要求取值在 [0,1]，超界会直接抛 ValueError，这里先钳制
        double multiScale = Math.Clamp(DecText(MultiScaleComboBox.Text.Trim(), 0.0), 0.0, 1.0);
        sb.AppendLine($"            multi_scale={PyNum(multiScale.ToString("F3", CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            lr0={PyNum(DecText(Lr0TextBox.Text, 0.01).ToString("F6", CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            lrf={PyNum(DecText(LrfTextBox.Text, 0.01).ToString("F6", CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            momentum={PyNum(DecText(MomentumTextBox.Text, 0.937).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            weight_decay={PyNum(DecText(WeightDecayTextBox.Text, 0.0005).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            warmup_epochs={PyNum(DecText(WarmupEpochsTextBox.Text, 3.0).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            warmup_momentum={PyNum(DecText(WarmupMomentumTextBox.Text, 0.8).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            warmup_bias_lr={PyNum(DecText(WarmupBiasLrTextBox.Text, 0.1).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            hsv_h={PyNum(DecText(HsvHTextBox.Text, 0.015).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            hsv_s={PyNum(DecText(HsvSTextBox.Text, 0.7).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            hsv_v={PyNum(DecText(HsvVTextBox.Text, 0.4).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            degrees={PyNum(DecText(DegreesTextBox.Text, 0.0).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            translate={PyNum(DecText(TranslateTextBox.Text, 0.1).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            scale={PyNum(DecText(ScaleTextBox.Text, 0.5).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            shear={PyNum(DecText(ShearTextBox.Text, 0.0).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            perspective={PyNum(DecText(PerspectiveTextBox.Text, 0.0).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            dropout={PyNum(DecText(DropoutTextBox.Text, 0.0).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            fraction={PyNum(DecText(FractionTextBox.Text, 1.0).ToString(CultureInfo.InvariantCulture))},");
        // rect 矩形批处理仅检测任务适用；分割/OBB 强制关闭，避免 Ultralytics 报参数不支持
        bool rectEnabled = task == TrainingTaskKind.Detect && RectCheckBox.IsChecked == true;
        sb.AppendLine($"            rect={PyBool(rectEnabled)},");
        sb.AppendLine($"            box={PyNum(DecText(BoxLossTextBox.Text, 7.5).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            cls={PyNum(DecText(ClsLossTextBox.Text, 0.5).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            dfl={PyNum(DecText(DflLossTextBox.Text, 1.5).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            pose={PyNum(DecText(PoseLossTextBox.Text, 12.0).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine($"            kobj={PyNum(DecText(KobjLossTextBox.Text, 2.0).ToString(CultureInfo.InvariantCulture))},");
        sb.AppendLine("            save=True, save_period=-1, val=True, plots=True, resume=False, cache=False,");
    }

    /// <summary>供日志显示的配置摘要。</summary>
    private string BuildConfigSummary(string trainData, TrainingTaskKind task)
    {
        var sb = new StringBuilder($"Training command: yolo {TrainingTaskKinds.ToKey(task)} train data=");
        sb.Append(trainData);
        sb.Append(" model=").Append(TrainingModelTextBox.Text.Trim());
        sb.Append(" project=").Append(TrainingProjectTextBox.Text.Trim());
        sb.Append(" name=").Append(TrainingNameTextBox.Text.Trim());
        sb.Append(" epochs=").Append(EpochsTextBox.Text.Trim());
        sb.Append(" batch=").Append(BatchTextBox.Text.Trim());
        sb.Append(" imgsz=").Append(ImageSizeTextBox.Text.Trim());
        sb.Append(" device=").Append(GetDeviceArgument());
        sb.Append(" optimizer=").Append(OptimizerComboBox.Text.Trim());
        sb.Append(" multi_scale=").Append(MultiScaleComboBox.Text.Trim());
        return sb.ToString();
    }

    /// <summary>
    /// 训练前软校验：任务与模型文件名是否明显匹配（seg/obb/detect）。
    /// 仅警告不硬拦（自定义权重、续训 best.pt 可能不含任务后缀），用户确认后可继续。
    /// </summary>
    private bool ConfirmTaskModelMatch(TrainingTaskKind task, string model)
    {
        string fileName = Path.GetFileName(model);
        string m = Path.GetFileNameWithoutExtension(model).ToLowerInvariant();
        bool mismatch = task switch
        {
            TrainingTaskKind.Segment => !m.Contains("seg"),
            TrainingTaskKind.Obb => !m.Contains("obb"),
            _ => m.Contains("seg") || m.Contains("obb")
        };
        if (!mismatch) return true;

        string hint = task switch
        {
            TrainingTaskKind.Segment => "分割任务通常使用 *-seg.pt（例如 yolo11n-seg.pt）。",
            TrainingTaskKind.Obb => "旋转框任务通常使用 *-obb.pt（例如 yolo11n-obb.pt）。",
            _ => "检测任务通常使用不含 seg/obb 的检测模型（例如 yolo11n.pt）。"
        };
        var r = MessageBox.Show(
            $"当前任务为「{TrainingTaskKinds.DisplayName(task)}」，但模型「{fileName}」看起来与任务不匹配。\n{hint}\n\n仍要继续训练吗？",
            "模型与任务可能不匹配", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        return r == MessageBoxResult.Yes;
    }

    /// <summary>
    /// 优化器下拉框变化时的联动提示。
    /// Ultralytics 在 optimizer=auto 时会忽略界面填写的 LR0 / 动量 / 预热偏置学习率，
    /// 改用自动推算值（engine/trainer.py build_optimizer），因此这里明确告知用户。
    /// </summary>
    private void OptimizerComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateOptimizerHint();
    }

    /// <summary>根据当前优化器刷新提示条与相关输入框的可用状态。</summary>
    private void UpdateOptimizerHint()
    {
        if (OptimizerAutoHintTextBlock == null || OptimizerComboBox == null) return;

        bool isAuto = OptimizerComboBox.Text.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase);
        OptimizerAutoHintTextBlock.Visibility = isAuto ? Visibility.Visible : Visibility.Collapsed;

        // auto 时这三个字段不参与实际训练，置灰避免误解
        Lr0TextBox.IsEnabled = !isAuto;
        MomentumTextBox.IsEnabled = !isAuto;
        WarmupBiasLrTextBox.IsEnabled = !isAuto;
    }

    /// <summary>
    /// 训练开始前把「哪些参数会被 Ultralytics 覆盖 / 不生效」写进日志，
    /// 避免用户在训练后才发现填的值没被用上。
    /// </summary>
    private void AppendParameterEffectivenessNotes()
    {
        if (OptimizerComboBox.Text.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            AppendLog("提示：优化器为 auto，Ultralytics 会忽略界面填写的 LR0 / 动量 / 预热偏置学习率，" +
                      "自动推算最优值（lr_fit = 0.002×5÷(4+类别数)），并把预热偏置学习率置为 0。");
        }

        double ms = Math.Clamp(DecText(MultiScaleComboBox.Text.Trim(), 0.0), 0.0, 1.0);
        if (ms > 0)
        {
            int imgsz = ParseInt(ImageSizeTextBox.Text, 640);
            int stride = 32;
            int lo = Math.Max(stride, (int)(imgsz * (1.0 - ms)));
            int hi = (int)(imgsz * (1.0 + ms) + stride);
            AppendLog($"提示：多尺度比例 {ms:F3} 生效，训练图片尺寸将在 {lo}~{hi}px 之间随机。");
        }

        AppendLog("提示：Pose / Kobj 仅姿态任务生效，Dropout 仅分类任务生效，当前为检测任务，这三项不参与训练。");
    }

    // ---------------- 事件协议解析 ----------------

    private void TrainOutput_Handler(object sender, DataReceivedEventArgs e)
    {
        if (e.Data == null) return;
        // 输出线程只入队，由 UiLogBatcher 在 UI 线程批量处理，避免逐行 BeginInvoke 堆积消息队列；
        // 仍保持异步投递，不会卡住 stdout 读取线程造成管道反压。
        _trainLogBatcher?.Enqueue(e.Data);
    }

    /// <summary>UI 线程处理一行训练进程输出（事件协议 / 普通日志）。</summary>
    private void ProcessTrainOutputLine(string line)
    {
        try
        {
            if (line.StartsWith(EventPrefix, StringComparison.Ordinal))
            {
                HandleTrainEvent(line[EventPrefix.Length..]);
                return;
            }
            // 普通输出也写入日志（worker 的 WORKER_DONE 等控制行除外）
            if (line == "WORKER_DONE") return;
            AppendLog(StripAnsi(line));
        }
        catch { /* 单行处理失败不应影响训练 */ }
    }

    /// <summary>解析 worker 发来的 JSON 事件。</summary>
    private void HandleTrainEvent(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string ev = root.GetProperty("event").GetString() ?? "";

            // worker 事件带 pid：主进程与 DataLoader 子进程的事件会混在同一条 stdout 上。
            // 第一个 training_started 来自主进程，用它记下主进程 pid；
            // 之后只有主进程的事件才影响成功/失败判定。
            int pid = root.TryGetProperty("pid", out var pv) && pv.TryGetInt32(out int p) ? p : 0;
            if (pid > 0 && _trainMainPid == 0 && ev == "training_started")
                _trainMainPid = pid;
            bool fromMain = pid == 0 || _trainMainPid == 0 || pid == _trainMainPid;

            switch (ev)
            {
                case "training_started":
                    if (fromMain) AppendLog("训练已启动");
                    break;
                case "training_log":
                    string text = root.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
                    AppendLog(StripAnsi(text));
                    break;
                case "training_completed":
                    _trainCompletedEvent = true;
                    AppendLog("训练完成事件已收到");
                    break;
                case "training_error":
                    string err = root.TryGetProperty("error", out var er) ? er.GetString() ?? "" : "";
                    string tb = root.TryGetProperty("traceback", out var tbv) ? tbv.GetString() ?? "" : "";
                    if (fromMain)
                    {
                        _trainErrorEvent = true;
                        AppendLog($"训练错误：{err}\n{tb}");
                    }
                    else
                    {
                        // 子进程错误：只提示，不参与成败判定
                        AppendLog($"提示：训练子进程（pid {pid}）报错，已忽略：{err}");
                    }
                    break;
            }
        }
        catch
        {
            AppendLog(json);   // 解析失败按普通日志显示
        }
    }

    private static string StripAnsi(string s)
        => Regex.Replace(s, "\x1B(?:[@-Z\\\\-_]|\\[[0-?]*[ -/]*[@-~])", "");

    // ---------------- 进度：读 results.csv ----------------

    private void StartProgressPolling(string runDir)
    {
        StopProgressPolling();
        _trainProgressTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _trainProgressTimer.Tick += (s, e) => UpdateProgressFromCsv(runDir);
        _trainProgressTimer.Start();
        UpdateProgressFromCsv(runDir);
    }

    private void StopProgressPolling()
    {
        _trainProgressTimer?.Stop();
        _trainProgressTimer = null;
    }

    /// <summary>按 results.csv 行数（减去表头）计算 epoch 进度，参考 X-AnyLabeling。</summary>
    private void UpdateProgressFromCsv(string runDir)
    {
        string csv = Path.Combine(runDir, "results.csv");
        if (!File.Exists(csv) || _trainEpochTotal <= 0) return;
        try
        {
            int epochsDone = Math.Max(0, File.ReadLines(csv).Count() - 1);
            int shown = Math.Min(epochsDone, _trainEpochTotal);
            TrainingProgressBar.Value = shown;
            TrainingProgressTextBlock.Text = $"{shown}/{_trainEpochTotal}";
        }
        catch { /* 文件正在写入时忽略 */ }
    }

    // ---------------- 训练图片 ----------------

    private void StartTrainImagePolling(string runDir)
    {
        StopTrainImagePolling();
        _trainImageTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _trainImageTimer.Tick += (s, e) => PollTrainImages(runDir);
        _trainImageTimer.Start();
        PollTrainImages(runDir);
    }

    private void StopTrainImagePolling()
    {
        _trainImageTimer?.Stop();
        _trainImageTimer = null;
    }

    /// <summary>
    /// 按 X-AnyLabeling 的 glob 模式收集训练图片：train_batch / PR_curve / F1_curve /
    /// results / val_batch0 等。前 6 张优先显示；新出现的图顶替最旧（保持 6 张）。
    /// </summary>
    private void PollTrainImages(string runDir)
    {
        if (!Directory.Exists(runDir)) return;

        // 按优先级排列的 glob 模式（X-AnyLabeling 的 image_configs 思路）
        string[] patterns =
        {
            "train_batch*.jpg",
            "*PR_curve.png",
            "*F1_curve.png",
            "results.png",
            "val_batch0_labels.jpg",
            "val_batch0_pred.jpg",
            "*P_curve.png",
            "*R_curve.png",
            "confusion_matrix.png",
            "labels.jpg",
        };

        var found = new List<string>();
        foreach (string pattern in patterns)
        {
            string[] matches;
            try { matches = Directory.GetFiles(runDir, pattern); }
            catch { continue; }
            foreach (string f in matches.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                if (!_knownTrainImages.Contains(f))
                {
                    _knownTrainImages.Add(f);
                    found.Add(f);
                }
            }
        }

        if (found.Count == 0) return;

        foreach (string file in found)
        {
            _displayedTrainImages.Add(file);
            if (_displayedTrainImages.Count > TrainImageSlots)
                _displayedTrainImages.RemoveAt(0);
        }
        RefreshTrainImages();
    }

    private void ClearTrainingImages()
    {
        for (int i = 0; i < TrainingImagesPanel.Children.Count; i++)
        {
            if (TrainingImagesPanel.Children[i] is not Border border) continue;
            if (border.Child is not Grid grid || grid.Children.Count < 2) continue;
            if (grid.Children[0] is TextBlock placeholder)
                placeholder.Visibility = Visibility.Visible;
            if (grid.Children[1] is Image image)
                image.Source = null;
        }
    }

    private void RefreshTrainImages()
    {
        int slot = 0;
        foreach (string file in _displayedTrainImages)
        {
            if (slot >= TrainingImagesPanel.Children.Count) break;
            if (TrainingImagesPanel.Children[slot] is not Border border) { slot++; continue; }
            if (border.Child is not Grid grid || grid.Children.Count < 2) { slot++; continue; }

            if (grid.Children[0] is TextBlock placeholder)
                placeholder.Visibility = Visibility.Collapsed;
            if (grid.Children[1] is Image image)
                image.Source = LoadImageSafe(file);
            slot++;
        }
    }

    /// <summary>以只读共享方式加载图片，避免训练进程正在写入导致文件锁异常。</summary>
    private static BitmapImage? LoadImageSafe(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            ms.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = ms;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    // ---------------- 进程退出与 ONNX 导出 ----------------

    private void TrainExited_Handler(object? sender, EventArgs e)
    {
        Dispatcher.Invoke(() =>
        {
            // 退出前排空批量日志，保证最后一批输出/事件已处理
            _trainLogBatcher?.Flush();

            // 用户主动停止：Kill 导致的非零退出码不应按「训练失败」提示
            if (_userStoppedTraining)
            {
                FinalizeTraining(_trainRunDir, "训练已停止", Brushes.Gray, "stopped");
                _trainLogBatcher?.Dispose();
                _trainLogBatcher = null;
                return;
            }

            int exitCode = _trainProcess?.ExitCode ?? -1;
            string runDir = _trainRunDir;
            PollTrainImages(runDir);   // 抓最后生成的图片
            StopProgressPolling();
            StopTrainImagePolling();
            AppendLog($"训练进程退出，退出码：{exitCode}");

            // 以「主进程发出 training_completed」为准判定成功，而非只看退出码。
            // 注意：不能用 !_trainErrorEvent 作为必要条件 —— Windows 下 DataLoader
            // 子进程可能发出噪声级的 training_error，而主进程依然正常完成训练。
            // training_completed 只在 model.train() 正常返回后才会发出，
            // 所以它存在即代表训练本身成功。
            // 另加一道兜底：best.pt 落盘本身就是训练成功的铁证，
            // 即使事件因 BeginInvoke 异步投递而晚到，也不会误判为失败。
            bool bestPtExists = File.Exists(Path.Combine(runDir, "weights", "best.pt"));
            bool success = (_trainCompletedEvent || bestPtExists) && exitCode == 0;
            if (success && _trainErrorEvent)
            {
                // 有过错误事件但训练确实完成：多为子进程噪声，降级为提示而不是失败
                AppendLog("提示：训练过程中出现过错误事件（来自子进程），但主进程已正常完成训练，按成功处理。");
                _trainErrorEvent = false;
            }
            if (success)
            {
                TrainingProgressBar.Value = _trainEpochTotal;
                TrainingProgressTextBlock.Text = $"{_trainEpochTotal}/{_trainEpochTotal}";
                TrainingStateTextBlock.Text = "训练完成，正在导出 ONNX...";
                ExportOnnx(runDir);
            }
            else
            {
                FinalizeTraining(runDir,
                    _trainErrorEvent ? "训练失败（详见日志）" : $"训练结束（退出码 {exitCode}）",
                    Brushes.DarkOrange,
                    _trainErrorEvent ? "error" : "incomplete");
            }

            _trainLogBatcher?.Dispose();
            _trainLogBatcher = null;
        });
    }

    /// <summary>把日志文件名补上状态标记（completed / error / incomplete）。</summary>
    private void FinalizeLogFile(string runDir, string status)
    {
        if (string.IsNullOrEmpty(_trainLogFile) || !File.Exists(_trainLogFile)) return;
        try
        {
            string target = Path.Combine(Path.GetDirectoryName(_trainLogFile)!,
                $"training_log_{status}_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
            File.Move(_trainLogFile, target, overwrite: true);
            _trainLogFile = target;
        }
        catch (Exception ex)
        {
            App.LogError("Training.FinalizeLogFile", ex);
        }
    }

    /// <summary>训练成功后，用同一个 python.exe 导出 best.onnx（带事件协议）。</summary>
    private void ExportOnnx(string runDir)
    {
        string pythonExe = GetPythonOrEmpty();
        string bestPt = Path.Combine(runDir, "weights", "best.pt");

        if (string.IsNullOrWhiteSpace(pythonExe))
        {
            AppendLog("未找到可用的 Python 解释器，跳过 ONNX 导出。");
            FinalizeTraining(runDir, "训练完成（未导出 ONNX）", Brushes.DarkOrange, "completed");
            return;
        }

        if (!File.Exists(bestPt))
        {
            AppendLog("未找到 weights/best.pt，跳过 ONNX 导出。");
            FinalizeTraining(runDir, "训练完成（未找到 best.pt）", Brushes.DarkOrange, "completed");
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine("# -*- coding: utf-8 -*-");
        sb.AppendLine("# 由 WWYoloSuite 自动生成：导出 ONNX，事件协议输出日志");
        sb.AppendLine("import sys, json");
        sb.AppendLine("PREFIX = " + PyStr(EventPrefix));
        sb.AppendLine("def emit(event, **data):");
        sb.AppendLine("    stream = sys.__stdout__ or sys.stdout");
        sb.AppendLine("    stream.write(PREFIX + json.dumps({\"event\": event, **data}, ensure_ascii=False) + \"\\n\")");
        sb.AppendLine("    stream.flush()");
        sb.AppendLine("def main():");
        sb.AppendLine("    try:");
        sb.AppendLine("        import matplotlib");
        sb.AppendLine("        matplotlib.use(\"Agg\")");
        sb.AppendLine("        from ultralytics import YOLO");
        sb.AppendLine("        emit(\"export_started\")");
        sb.AppendLine("        YOLO(" + PyStr(bestPt) + ").export(format=\"onnx\")");
        sb.AppendLine("        emit(\"export_completed\")");
        sb.AppendLine("    except Exception:");
        sb.AppendLine("        import traceback");
        sb.AppendLine("        emit(\"export_error\", error=traceback.format_exc())");
        sb.AppendLine("    finally:");
        sb.AppendLine("        sys.__stdout__.write(\"WORKER_DONE\\n\")");
        sb.AppendLine("        sys.__stdout__.flush()");
        sb.AppendLine();
        // 同训练脚本：必须有 __main__ 守卫，Windows 下 spawn 子进程会重复执行脚本
        sb.AppendLine("if __name__ == \"__main__\":");
        sb.AppendLine("    main()");
        string scriptPath = Path.Combine(runDir, "_wwyolo_export.py");
        File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(false));

        AppendLog("=== 导出 ONNX ===");
        AppendLog($"\"{pythonExe}\" -u \"{scriptPath}\"");

        var psi = new ProcessStartInfo
        {
            FileName = pythonExe,
            Arguments = $"-u \"{scriptPath}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = runDir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
        psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";

        try
        {
            // 关键修复：用字段保持强引用。局部 Process 对象在异步读取结束后可能被 GC，
            // 导致 Exited 事件丢失 —— UI 会永远停在「正在导出 ONNX...」。
            _exportProcess?.Dispose();
            var exportProcess = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _exportProcess = exportProcess;
            bool exportOk = false;
            string onnxPath = Path.Combine(runDir, "weights", "best.onnx");

            // stdout/stderr 统一入队，由 UiLogBatcher 在 UI 线程批量处理，
            // 避免逐行 BeginInvoke 堆积消息队列；仍为异步，不会卡住读取线程造成管道反压。
            var exportBatcher = new UiLogBatcher(line =>
            {
                try
                {
                    if (line.StartsWith(EventPrefix, StringComparison.Ordinal))
                    {
                        using var doc = JsonDocument.Parse(line[EventPrefix.Length..]);
                        string e = doc.RootElement.GetProperty("event").GetString() ?? "";
                        if (e == "export_completed")
                        {
                            exportOk = true;
                            // 收到完成事件即立即收尾，不再依赖 Exited 事件
                            FinalizeTraining(runDir, File.Exists(onnxPath)
                                ? "训练完成（含 ONNX 导出）" : "训练完成（ONNX 文件未生成）",
                                File.Exists(onnxPath) ? Brushes.SeaGreen : Brushes.DarkOrange, "completed");
                        }
                        else if (e == "export_error")
                        {
                            string err = doc.RootElement.TryGetProperty("error", out var er)
                                ? er.GetString() ?? "" : "";
                            AppendLog("导出错误：" + err);
                            FinalizeTraining(runDir, "训练完成（ONNX 导出失败）", Brushes.DarkOrange, "completed");
                        }
                        else if (e == "export_started") AppendLog("ONNX 导出已启动");
                    }
                    else if (line != "WORKER_DONE") AppendLog(StripAnsi(line));
                }
                catch { /* 单行解析失败不应影响导出 */ }
            }, Dispatcher);

            exportProcess.OutputDataReceived += (s, ev) =>
            {
                if (ev.Data != null) exportBatcher.Enqueue(ev.Data);
            };
            exportProcess.ErrorDataReceived += (s, ev) =>
            {
                if (ev.Data != null) exportBatcher.Enqueue(ev.Data);
            };
            exportProcess.Exited += (s, ev) => Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    // 退出前排空批量日志，保证最后一批输出/事件已处理
                    exportBatcher.Flush();

                    int code = exportProcess.ExitCode;
                    AppendLog($"ONNX 导出进程退出，退出码：{code}");
                    // 以「文件是否真的生成」为准，而不是只信 export_completed 事件：
                    // stdout 读取线程与 Exited 事件线程存在先后竞态，导出完成的行
                    // 有可能比 Exited 晚到，直接依赖 exportOk 会误判成「导出失败」。
                    bool onnxExists = File.Exists(onnxPath) && new FileInfo(onnxPath).Length > 0;
                    if (code == 0 && (exportOk || onnxExists))
                        FinalizeTraining(runDir, "训练完成（含 ONNX 导出）", Brushes.SeaGreen, "completed");
                    else if (!_trainingFinalized)
                        FinalizeTraining(runDir, "训练完成（ONNX 导出失败）", Brushes.DarkOrange, "completed");
                }
                catch { }
                finally
                {
                    exportBatcher.Dispose();
                    try { exportProcess.Dispose(); } catch { }
                }
            });

            exportProcess.Start();
            exportProcess.BeginOutputReadLine();
            exportProcess.BeginErrorReadLine();

            // 兜底轮询：即使 Exited 事件和完成事件都丢失，也能依据 onnx 文件自动收尾
            StartExportWatchdog(runDir, onnxPath);
        }
        catch (Exception ex)
        {
            AppendLog($"导出 ONNX 失败：{ex.Message}");
            FinalizeTraining(runDir, "训练完成（ONNX 导出失败）", Brushes.DarkOrange, "completed");
        }
    }

    /// <summary>
    /// ONNX 导出兜底轮询：每秒检查 best.onnx 是否稳定生成；超过 120 秒判定失败。
    /// 这样即使事件协议/Exited 事件因任何原因丢失，界面也不会卡在「正在导出」。
    /// </summary>
    private void StartExportWatchdog(string runDir, string onnxPath)
    {
        _exportWatchdogTimer?.Stop();
        _exportStartTime = DateTime.Now;
        _lastOnnxSize = 0;
        _exportWatchdogTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _exportWatchdogTimer.Tick += (s, e) =>
        {
            if (_trainingFinalized)
            {
                _exportWatchdogTimer?.Stop();
                return;
            }
            try
            {
                if (File.Exists(onnxPath))
                {
                    var info = new FileInfo(onnxPath);
                    if (info.Length > 0 && info.Length == _lastOnnxSize)
                    {
                        // 文件大小连续两次一致，认为写入完成
                        FinalizeTraining(runDir, "训练完成（含 ONNX 导出）", Brushes.SeaGreen, "completed");
                        return;
                    }
                    _lastOnnxSize = info.Length;
                }
                if ((DateTime.Now - _exportStartTime).TotalSeconds > 120)
                    FinalizeTraining(runDir, "训练完成（ONNX 导出超时）", Brushes.DarkOrange, "completed");
            }
            catch { /* 文件正在写入时忽略 */ }
        };
        _exportWatchdogTimer.Start();
    }

    /// <summary>统一的训练收尾：幂等，保证状态更新、按钮恢复、日志归档只执行一次。</summary>
    private void FinalizeTraining(string runDir, string stateText, Brush stateColor, string logStatus)
    {
        if (_trainingFinalized) return;
        _trainingFinalized = true;

        _exportWatchdogTimer?.Stop();
        _exportWatchdogTimer = null;
        StopProgressPolling();
        StopTrainImagePolling();
        PollTrainImages(runDir);

        TrainingStateTextBlock.Text = stateText;
        TrainingStateTextBlock.Foreground = stateColor;
        if (stateText.Contains("含 ONNX 导出") && stateColor == Brushes.SeaGreen)
        {
            string onnx = Path.Combine(runDir, "weights", "best.onnx");
            AppendLog($"ONNX 已导出：{onnx}");
            // 生成 X-AnyLabeling 推理模型配置 <Name>.yaml（加载 best.onnx 做自动标注）
            WriteInferenceConfig(runDir);
        }
        _trainingInProgress = false;
        StartTrainingButton.IsEnabled = true;
        StopTrainingButton.IsEnabled = false;
        FinalizeLogFile(runDir, logStatus);

        // M2.3：训练成功后自动生成 Markdown 训练报告；失败只记录日志，不阻断完成流程
        string? reportPath = null;
        try
        {
            reportPath = TrainingReportBuilder.Build(runDir);
            AppendLog("训练报告已生成：" + reportPath);
        }
        catch (Exception ex)
        {
            App.LogError("TrainingReportBuilder.Build", ex);
            AppendLog("训练报告生成失败：" + ex.Message);
        }

        // 训练（含导出）完成后弹窗告知用户结果
        if (stateText.StartsWith("训练完成", StringComparison.Ordinal))
            ShowTrainingCompletedDialog(runDir, stateText, reportPath);
    }

    /// <summary>
    /// 训练完成后弹出的结果对话框：列出权重、导出的 ONNX 与推理配置的位置。
    /// </summary>
    private void ShowTrainingCompletedDialog(string runDir, string stateText, string? reportPath = null)
    {
        string message = BuildTrainingCompletedMessage(runDir, stateText, reportPath);

        void Show()
        {
            try
            {
                MessageBox.Show(message, "训练完成",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch { }

            // 新产出的推理配置 yaml 刷新验证页模型下拉框（自动标注页不再自动扫描）
            try { RefreshVerifyModels(); } catch (Exception ex) { App.LogError("Training.RefreshVerifyModels", ex); }
        }

        if (Dispatcher.CheckAccess()) Show();
        else Dispatcher.BeginInvoke(new Action(Show));
    }

    /// <summary>拼出训练完成提示框的正文。</summary>
    private string BuildTrainingCompletedMessage(string runDir, string stateText, string? reportPath = null)
    {
        string bestPt = Path.Combine(runDir, "weights", "best.pt");
        string onnx = Path.Combine(runDir, "weights", "best.onnx");
        string yaml = Path.Combine(runDir, Path.GetFileName(runDir) + ".yaml");

        var sb = new StringBuilder();
        sb.AppendLine(stateText);
        sb.AppendLine();
        sb.AppendLine($"输出目录：{runDir}");
        if (File.Exists(bestPt))
            sb.AppendLine($"训练权重：{bestPt}");
        if (File.Exists(onnx))
            sb.AppendLine($"ONNX 模型：{onnx}");
        if (File.Exists(yaml))
            sb.AppendLine($"推理配置：{yaml}");
        if (!string.IsNullOrEmpty(reportPath) && File.Exists(reportPath))
            sb.AppendLine($"训练报告：{reportPath}");
        sb.AppendLine();
        sb.AppendLine("可直接在「截图 / 标注」页用「选择模型」挑这个 yaml 做自动标注。");
        return sb.ToString();
    }

    /// <summary>
    /// 训练成功后生成 X-AnyLabeling 推理模型配置：detect/&lt;Name&gt;/&lt;Name&gt;.yaml。
    /// 格式对齐 X-AnyLabeling 的 yolo11 配置（type/provider/display_name/model_path/阈值/classes），
    /// 供 X-AnyLabeling 直接加载 best.onnx 做自动标注。类别取当前工作区标签（与训练 data.yaml 一致）。
    /// </summary>
    private void WriteInferenceConfig(string runDir)
    {
        string name = TrainingNameTextBox.Text.Trim();
        string model = TrainingModelTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;

        // Detect/Segment/OBB 三任务均生成推理配置：Python 推理侧按模型实际输出自动探测几何，
        // type 后缀对齐 X-AnyLabeling（yolo11_seg / yolo11_obb），并额外写 task 字段供本软件识别。
        TrainingTaskKind taskKind = GetSelectedTrainingTask();
        string taskKey = TrainingTaskKinds.ToKey(taskKind);

        string configPath = Path.Combine(runDir, name + ".yaml");
        var sb = new StringBuilder();
        sb.AppendLine("classes:");
        var labels = _labelManager.Labels;
        if (labels.Count > 0)
        {
            foreach (string label in labels)
                sb.AppendLine($"- {YamlScalar(label)}");
        }
        else
        {
            // 兜底：标签面板未加载时，从生成的 data.yaml 读取 names.{index}
            AppendClassesFromDataYaml(sb, Path.Combine(runDir, "dataset", "data.yaml"));
        }
        // 推理阈值取训练配置页当前值（非法/为空回退 0.45，并钳制到合法区间）
        double inferConf = ParseDouble(TrainInferConfTextBox.Text, 0.45, 0.01, 1.0);
        double inferIou = ParseDouble(TrainInferIouTextBox.Text, 0.45, 0.0, 1.0);
        sb.AppendLine($"conf_threshold: {inferConf.ToString("0.##", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"display_name: {YamlScalar(name)}");
        sb.AppendLine($"iou_threshold: {inferIou.ToString("0.##", CultureInfo.InvariantCulture)}");
        sb.AppendLine("max_det: 300");
        sb.AppendLine("model_path: weights/best.onnx");
        sb.AppendLine($"name: {YamlScalar(name)}");
        sb.AppendLine("provider: Ultralytics");
        sb.AppendLine($"task: {taskKey}");
        string baseType = InferYoloType(model);
        string inferenceType = taskKind switch
        {
            TrainingTaskKind.Segment => baseType + "_seg",
            TrainingTaskKind.Obb => baseType + "_obb",
            _ => baseType,
        };
        sb.AppendLine($"type: {inferenceType}");

        try
        {
            File.WriteAllText(configPath, sb.ToString(), new UTF8Encoding(false));
            AppendLog($"已生成 X-AnyLabeling 推理配置：{configPath}");
        }
        catch (Exception ex)
        {
            AppendLog($"生成 {name}.yaml 失败：{ex.Message}");
        }
    }

    /// <summary>从 data.yaml 的 names: 段读取类别（兜底用）。</summary>
    private static void AppendClassesFromDataYaml(StringBuilder sb, string dataYaml)
    {
        if (!File.Exists(dataYaml)) return;
        try
        {
            bool inNames = false;
            var found = new SortedDictionary<int, string>();
            foreach (string raw in File.ReadLines(dataYaml))
            {
                string line = raw.TrimEnd();
                if (line.StartsWith("names:", StringComparison.Ordinal)) { inNames = true; continue; }
                if (!inNames) continue;
                var m = Regex.Match(line, @"^\s*(\d+)\s*:\s*(.*)$");
                if (m.Success)
                {
                    string val = m.Groups[2].Value.Trim().Trim('"', '\'');
                    found[int.Parse(m.Groups[1].Value)] = val;
                }
                else if (!string.IsNullOrWhiteSpace(line)) break;
            }
            foreach (var kv in found) sb.AppendLine($"- {YamlScalar(kv.Value)}");
        }
        catch { }
    }

    /// <summary>根据模型文件名推断 X-AnyLabeling 的 type（yolo11 / yolov8 / yolov5）。</summary>
    private static string InferYoloType(string model)
    {
        string m = Path.GetFileNameWithoutExtension(model).ToLowerInvariant();
        if (m.Contains("yolo11") || m.Contains("yolo12")) return "yolo11";
        if (m.Contains("yolov8")) return "yolov8";
        if (m.Contains("yolov5")) return "yolov5";
        return "yolo11";
    }

    /// <summary>生成 YAML 标量：含特殊字符或中文时用双引号包裹（System.Text.Json 负责转义）。</summary>
    private static string YamlScalar(string value)
    {
        if (string.IsNullOrEmpty(value)) return "\"\"";
        return PyStr(value);   // JSON 字符串字面量是合法的双引号 YAML 标量
    }

    /// <summary>打开训练结果目录（detect/&lt;Name&gt;）。</summary>
    private void OpenTrainDir_Click(object sender, RoutedEventArgs e)
    {
        string project = TrainingProjectTextBox.Text.Trim();
        string name = TrainingNameTextBox.Text.Trim();
        string target = string.IsNullOrWhiteSpace(name) ? project : Path.Combine(project, name);

        if (!Directory.Exists(target))
        {
            MessageBox.Show("训练结果目录尚不存在：" + target, "打开目录",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendLog($"打开目录失败：{ex.Message}");
        }
    }

    private void AppendLog(string line)
    {
        if (string.IsNullOrEmpty(line)) return;
        if (TrainingLogTextBlock.Text.Length > 200000)
            TrainingLogTextBlock.Text = TrainingLogTextBlock.Text.Substring(100000);
        TrainingLogTextBlock.Text += line + "\n";
        TrainingLogScrollViewer.ScrollToEnd();
    }

    /// <summary>
    /// 批量追加日志：避免逐行 Text += 触发文本块反复重排（推理输出量大时会卡住界面）。
    /// </summary>
    private void AppendLogBatch(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) return;

        var sb = new System.Text.StringBuilder();
        foreach (string line in lines)
        {
            if (string.IsNullOrEmpty(line)) continue;
            sb.Append(line).Append('\n');
        }

        string text = sb.ToString();
        if (text.Length == 0) return;

        string current = TrainingLogTextBlock.Text;
        if (current.Length > 200000)
            current = current.Substring(100000);

        // 一次性拼接整批：只触发一次文本块重排
        TrainingLogTextBlock.Text = current + text;
        TrainingLogScrollViewer.ScrollToEnd();
    }

    // ---- 辅助：生成 Python 字面量 ----

    private static string PyStr(string value) => JsonSerializer.Serialize(value ?? "");

    private static string PyNum(string value) => string.IsNullOrWhiteSpace(value) ? "0" : value;

    private static string PyBool(bool? value) => value == true ? "True" : "False";

    private static int ParseInt(string? text, int fallback)
        => int.TryParse(text?.Trim(), out int v) ? v : fallback;

    private static double DecText(string? text, double fallback)
        => double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
           ? v : fallback;
}
