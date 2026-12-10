using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using WWYoloSuite.Controls;
using WWYoloSuite.Models;
using WWYoloSuite.Services;

namespace WWYoloSuite;

/// <summary>
/// 训练评估窗口（M2.1 曲线 + M2.2 离线验证）：
/// 解析 results.csv 展示损失/mAP 曲线与最佳摘要；在「验证评估」页用 best.pt 跑 model.val，
/// 展示整体/逐类指标与混淆矩阵。错例与负样本在 M2.4/M2.5 扩展。
/// </summary>
public partial class TrainingEvalWindow : Window
{
    private string? _runDir;
    private string? _csvPath;
    private string? _task;
    private string? _dataYamlPath;
    private string? _reportPath;
    private CancellationTokenSource? _evalCts;
    private bool _evalRunning;
    private List<TrainingErrorCase> _errors = new();

    // M2.5 负样本测试
    private List<NegativeImageCase> _negativeCases = new();
    private CancellationTokenSource? _negativeCts;
    private bool _negativeRunning;
    private string? _negativeSourceDir;

    /// <summary>点击错例「在标注页打开」时由主窗注入：跳转到标注页、选中图片并高亮该误报框。</summary>
    public Action<TrainingErrorCase>? OpenInAnnotationRequested { get; set; }

    /// <summary>M2.5：把选中的误报图片导入标注工作区为负样本（由主窗执行复制/写空标注/刷新文件树）。</summary>
    public Func<List<NegativeImageCase>, NegativeImportOutcome>? ImportNegativeSamplesRequested { get; set; }

    /// <summary>M2.5：撤销最近的负样本导入（由主窗执行删除与刷新）。</summary>
    public Func<NegativeImportOutcome>? UndoNegativeSamplesRequested { get; set; }

    public TrainingEvalWindow(string? runDir)
    {
        InitializeComponent();
        _runDir = runDir;
        ClassDataGrid.ItemsSource = new List<ClassMetricRow>();
        LoadRun(runDir);
        TryLoadExistingEval();
        TryLoadExistingReport();
        TryLoadExistingErrors();
        TryLoadExistingNegative();
    }

    private void LoadRun(string? runDir)
    {
        _runDir = runDir;
        _task = TrainingTaskDetector.Resolve(runDir);
        string? csv = null;
        if (!string.IsNullOrWhiteSpace(runDir))
        {
            string candidate = Path.Combine(runDir, "results.csv");
            if (File.Exists(candidate))
                csv = candidate;
        }

        if (csv != null)
            LoadCsv(csv);
        else
            ShowEmpty("未找到训练曲线数据",
                "训练完成后会在 detect\\<名称>\\results.csv 生成曲线；也可点右上角「选择 results.csv」手动加载。");
    }

    private void LoadCsv(string csvPath)
    {
        TrainingRunSummary? summary = ResultsCsvReader.Read(csvPath);
        if (summary == null || summary.EpochCount == 0)
        {
            _csvPath = csvPath;
            ShowEmpty("无法读取 results.csv",
                "文件可能为空、正在写入或格式不受支持。可重新选择其它 results.csv。");
            return;
        }

        _csvPath = csvPath;
        _runDir = summary.RunDir;
        _task = TrainingTaskDetector.Resolve(summary.RunDir, csvPath);
        RunDirTextBlock.Text = csvPath;

        string runName = string.IsNullOrWhiteSpace(summary.RunDir)
            ? Path.GetFileName(Path.GetDirectoryName(csvPath) ?? "")
            : Path.GetFileName(summary.RunDir.TrimEnd('\\', '/'));
        Title = "训练评估 - " + runName;

        SummaryEpochsText.Text = summary.EpochCount.ToString(CultureInfo.InvariantCulture);
        SummaryBestMap50Text.Text = FormatPercent(summary.BestMap50);
        SummaryBestMap5095Text.Text = FormatPercent(summary.BestMap5095);
        SummaryBestEpochText.Text = summary.BestEpochMap50.HasValue
            ? $"第 {summary.BestEpochMap50.Value} 轮"
            : "—";

        // seg 任务：顶部追加 Mask 口径历史最佳卡（detect/obb 隐藏）
        bool isSegSummary = string.Equals(_task, TrainingTaskDetector.Segment, StringComparison.OrdinalIgnoreCase);
        SegBestPanel.Visibility = isSegSummary ? Visibility.Visible : Visibility.Collapsed;
        if (isSegSummary)
        {
            SummaryBestSegMap50Text.Text = FormatPercent(summary.BestSegMap50);
            SummaryBestSegMap5095Text.Text = FormatPercent(summary.BestSegMap5095);
            SummaryBestSegEpochText.Text = summary.BestEpochSegMap50.HasValue
                ? $"第 {summary.BestEpochSegMap50.Value} 轮"
                : "—";
            SummaryBestSegMap5095EpochText.Text = summary.BestEpochSegMap5095.HasValue
                ? $"第 {summary.BestEpochSegMap5095.Value} 轮"
                : "—";
        }

        List<EpochMetric> epochs = summary.Epochs;

        LossChart.Series = new List<ChartSeries>
        {
            new("train/box_loss", new SolidColorBrush(Color.FromRgb(0x2F, 0x7D, 0xD1)),
                epochs.Select(e => e.TrainBoxLoss).ToList()),
            new("train/cls_loss", new SolidColorBrush(Color.FromRgb(0xD9, 0x82, 0x0B)),
                epochs.Select(e => e.TrainClsLoss).ToList()),
            new("train/dfl_loss", new SolidColorBrush(Color.FromRgb(0x1E, 0x9E, 0x62)),
                epochs.Select(e => e.TrainDflLoss).ToList()),
        };

        MapChart.Series = new List<ChartSeries>
        {
            new("mAP50", new SolidColorBrush(Color.FromRgb(0x2F, 0x7D, 0xD1)),
                epochs.Select(e => e.Map50).ToList()),
            new("mAP50-95", new SolidColorBrush(Color.FromRgb(0x1E, 0x9E, 0x62)),
                epochs.Select(e => e.Map5095).ToList()),
            new("Precision", new SolidColorBrush(Color.FromRgb(0xD9, 0x82, 0x0B)),
                epochs.Select(e => e.Precision).ToList()),
            new("Recall", new SolidColorBrush(Color.FromRgb(0xD6, 0x45, 0x45)),
                epochs.Select(e => e.Recall).ToList()),
        };

        // seg 任务追加 mask 口径曲线（与框指标对照）
        if (_task == TrainingTaskDetector.Segment)
        {
            var segSeries = new List<ChartSeries>();
            if (epochs.Any(e => e.SegMap50.HasValue))
                segSeries.Add(new ChartSeries("Mask mAP50", new SolidColorBrush(Color.FromRgb(0x8E, 0x44, 0xAD)),
                    epochs.Select(e => e.SegMap50).ToList()));
            if (epochs.Any(e => e.SegMap5095.HasValue))
                segSeries.Add(new ChartSeries("Mask mAP50-95", new SolidColorBrush(Color.FromRgb(0x00, 0x8B, 0x8B)),
                    epochs.Select(e => e.SegMap5095).ToList()));
            if (segSeries.Count > 0)
                MapChart.Series = MapChart.Series.Concat(segSeries).ToList();
        }

        EmptyStatePanel.Visibility = Visibility.Collapsed;
    }

    private void ShowEmpty(string title, string hint)
    {
        EmptyStateTitle.Text = title;
        EmptyStateHint.Text = hint;
        EmptyStatePanel.Visibility = Visibility.Visible;

        RunDirTextBlock.Text = _runDir ?? "";
        SummaryEpochsText.Text = "—";
        SummaryBestMap50Text.Text = "—";
        SummaryBestMap5095Text.Text = "—";
        SummaryBestEpochText.Text = "—";
        SegBestPanel.Visibility = Visibility.Collapsed;
        SummaryBestSegMap50Text.Text = "—";
        SummaryBestSegMap5095Text.Text = "—";
        SummaryBestSegEpochText.Text = "—";
        SummaryBestSegMap5095EpochText.Text = "—";
        LossChart.Series = null;
        MapChart.Series = null;
    }

    private void SelectCsv_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择训练 results.csv",
            Filter = "CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (!string.IsNullOrWhiteSpace(_runDir) && Directory.Exists(_runDir))
            dlg.InitialDirectory = _runDir;

        if (dlg.ShowDialog(this) == true)
            LoadCsv(dlg.FileName);
    }

    private void OpenDir_Click(object sender, RoutedEventArgs e)
    {
        string? dir = _runDir;
        if (string.IsNullOrWhiteSpace(dir) && !string.IsNullOrEmpty(_csvPath))
            dir = Path.GetDirectoryName(_csvPath);

        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            MessageBox.Show("尚未确定训练输出目录，请先选择 results.csv。", "打开输出目录",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("打开目录失败：" + ex.Message, "打开输出目录",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ===================== M2.3 训练报告 =====================

    private void TryLoadExistingReport()
    {
        if (string.IsNullOrWhiteSpace(_runDir)) return;
        string reportPath = Path.Combine(_runDir, "report", "training-report.md");
        if (File.Exists(reportPath))
        {
            _reportPath = reportPath;
            OpenReportButton.Visibility = Visibility.Visible;
        }
    }

    private void GenerateReport_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_runDir) || !Directory.Exists(_runDir))
        {
            MessageBox.Show(this, "请先选择有效的训练 results.csv，以确定训练输出目录。", "生成训练报告",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            _reportPath = TrainingReportBuilder.Build(_runDir);
            OpenReportButton.Visibility = Visibility.Visible;
            GenerateReportButton.Content = "重新生成报告";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "生成训练报告失败：" + ex.Message, "生成训练报告",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenReport_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_reportPath) || !File.Exists(_reportPath)) return;
        try
        {
            Process.Start(new ProcessStartInfo(_reportPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "打开报告失败：" + ex.Message, "打开报告",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ===================== M2.2 离线验证 =====================

    private void TryLoadExistingEval()
    {
        if (string.IsNullOrWhiteSpace(_runDir)) return;
        TrainingEvalResult? cached = TrainingEvaluator.LoadExistingResult(_runDir);
        if (cached is { Ok: true })
            ApplyEvalResult(cached, fromCache: true);
    }

    private async void RunEval_Click(object sender, RoutedEventArgs e)
    {
        if (_evalRunning) return;

        if (string.IsNullOrWhiteSpace(_runDir) || !Directory.Exists(_runDir))
        {
            MessageBox.Show(this, "请先选择有效的训练 results.csv，以确定训练输出目录。", "运行验证",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _evalRunning = true;
        RunEvalButton.IsEnabled = false;
        CancelEvalButton.Visibility = Visibility.Visible;
        EvalStatusText.Text = "正在启动验证…";
        EvalLogBox.Clear();
        _evalCts = new CancellationTokenSource();
        var progress = new Progress<string>(AppendEvalLog);

        double errorConf = 0.25;
        if (double.TryParse(ErrorConfTextBox.Text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedErrorConf))
            errorConf = Math.Clamp(parsedErrorConf, 0.01, 0.99);

        int errorTopN = 50;
        if (int.TryParse(ErrorTopNTextBox.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedErrorTopN))
            errorTopN = Math.Clamp(parsedErrorTopN, 1, 500);

        try
        {
            TrainingEvalResult result = await TrainingEvaluator.RunAsync(
                _runDir, null, _dataYamlPath, progress, task: _task,
                errorConf: errorConf, errorTopN: errorTopN, ct: _evalCts.Token);

            if (!_evalCts.IsCancellationRequested)
                ApplyEvalResult(result, fromCache: false);
        }
        catch (Exception ex)
        {
            AppendEvalLog("验证异常：" + ex.Message);
            EvalStatusText.Text = "验证异常：" + ex.Message;
        }
        finally
        {
            _evalRunning = false;
            if (IsLoaded)
            {
                RunEvalButton.IsEnabled = true;
                CancelEvalButton.Visibility = Visibility.Collapsed;
                if (_evalCts?.IsCancellationRequested == true)
                    EvalStatusText.Text = "已取消验证。";
            }
            _evalCts?.Dispose();
            _evalCts = null;
        }
    }

    private void CancelEval_Click(object sender, RoutedEventArgs e)
    {
        if (_evalRunning && _evalCts != null)
        {
            _evalCts.Cancel();
            EvalStatusText.Text = "正在取消…";
        }
    }

    private void SelectData_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择验证数据集 data.yaml",
            Filter = "YAML 文件 (*.yaml;*.yml)|*.yaml;*.yml|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (!string.IsNullOrWhiteSpace(_runDir) && Directory.Exists(_runDir))
            dlg.InitialDirectory = Path.Combine(_runDir, "dataset");

        if (dlg.ShowDialog(this) == true)
        {
            _dataYamlPath = dlg.FileName;
            EvalStatusText.Text = "已指定 data.yaml：" + dlg.FileName;
        }
    }

    private void ApplyEvalResult(TrainingEvalResult result, bool fromCache)
    {
        if (!result.Ok)
        {
            if (!fromCache)
            {
                EvalStatusText.Text = "验证失败";
                if (!string.IsNullOrWhiteSpace(result.Error))
                    AppendEvalLog(result.Error);
                MessageBox.Show(this, result.Error ?? "验证失败。", "离线验证",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        EvalPrecisionText.Text = FormatMetric(result.Precision);
        EvalRecallText.Text = FormatMetric(result.Recall);
        EvalMap50Text.Text = FormatMetric(result.Map50);
        EvalMap5095Text.Text = FormatMetric(result.Map5095);

        bool isSeg = string.Equals(result.Task, TrainingTaskDetector.Segment, StringComparison.OrdinalIgnoreCase);
        _task = result.Task ?? _task;
        SegMetricsPanel.Visibility = isSeg ? Visibility.Visible : Visibility.Collapsed;
        SegPrecisionText.Text = FormatMetric(result.SegPrecision);
        SegRecallText.Text = FormatMetric(result.SegRecall);
        SegMap50Text.Text = FormatMetric(result.SegMap50);
        SegMap5095Text.Text = FormatMetric(result.SegMap5095);
        SegMap50Column.Visibility = isSeg ? Visibility.Visible : Visibility.Collapsed;
        SegMap5095Column.Visibility = isSeg ? Visibility.Visible : Visibility.Collapsed;

        ClassDataGrid.ItemsSource = result.Classes;
        ApplyErrors(result.Errors, result);

        if (!string.IsNullOrWhiteSpace(result.ConfusionMatrixPath) && File.Exists(result.ConfusionMatrixPath))
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(result.ConfusionMatrixPath, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                ConfusionImage.Source = bmp;
                ConfusionImage.Visibility = Visibility.Visible;
                ConfusionPlaceholder.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                AppendEvalLog("混淆矩阵加载失败：" + ex.Message);
            }
        }

        string statusText = fromCache
            ? "已加载上次验证结果（可重新运行）"
            : $"验证完成 · mAP50 {FormatMetric(result.Map50)} · mAP50-95 {FormatMetric(result.Map5095)}";
        if (isSeg && result.SegMap50.HasValue)
            statusText += $" · Mask mAP50 {FormatMetric(result.SegMap50)}";
        EvalStatusText.Text = statusText;
    }

    private void AppendEvalLog(string? line)
    {
        if (string.IsNullOrEmpty(line)) return;
        // 剥离 ultralytics 进度条/颜色的 ANSI 转义序列与残留回车，避免日志框出现 [K[34m 等乱码
        line = System.Text.RegularExpressions.Regex.Replace(line, @"\x1b\[[0-9;?]*[ -/]*[@-~]", string.Empty);
        line = line.Replace('\r', ' ');
        EvalLogBox.AppendText(line + Environment.NewLine);
        EvalLogBox.ScrollToEnd();
    }

    // ===================== M2.4 错例分析 =====================

    private void TryLoadExistingErrors()
    {
        if (string.IsNullOrWhiteSpace(_runDir)) return;
        TrainingEvalResult? cached = TrainingEvaluator.LoadExistingResult(_runDir);
        if (cached != null)
            ApplyErrors(cached.Errors, cached);
    }

    private void ApplyErrors(List<TrainingErrorCase>? errors, TrainingEvalResult? result = null)
    {
        _errors = errors ?? new List<TrainingErrorCase>();
        LoadErrorThumbnails(_errors);
        ErrorDataGrid.ItemsSource = _errors;
        ErrorEmptyPanel.Visibility = _errors.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ErrorStatusText.Text = BuildErrorStatusText(_errors.Count, result?.ErrorCounts);
    }

    /// <summary>错例 Tab 顶部状态：展示选中条数、各类型分布，以及配额截断提示。</summary>
    private static string BuildErrorStatusText(int shown, Dictionary<string, int>? counts)
    {
        if (shown == 0)
            return "本次验证未采集到错例（或尚未运行验证）";

        var parts = new List<string> { $"共 {shown} 条错例" };
        if (counts is { Count: > 0 })
        {
            int? CountOf(string key) => counts.TryGetValue(key, out var v) ? v : null;
            var seg = new List<string>();
            if (CountOf("漏检") is int fn) seg.Add($"漏检 {fn}");
            if (CountOf("分类错误") is int cls) seg.Add($"分类 {cls}");
            if (CountOf("定位偏差") is int loc) seg.Add($"定位 {loc}");
            if (CountOf("误检") is int fp) seg.Add($"误检 {fp}");
            if (seg.Count > 0) parts.Add("（" + string.Join(" · ", seg) + "）");
            if (CountOf("total") is int total && CountOf("selected") is int selected && total > selected)
                parts.Add($"全量 {total} 条，已按类型配额展示前 {selected} 条");
        }
        parts.Add("双击行或点「在标注页打开选中错例」跳转修正");
        return string.Join("；", parts);
    }

    private void LoadErrorThumbnails(List<TrainingErrorCase> errors)
    {
        var cache = new Dictionary<string, ImageSource?>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in errors)
        {
            if (string.IsNullOrEmpty(e.ImagePath)) continue;
            if (!cache.TryGetValue(e.ImagePath, out var thumb))
            {
                thumb = TryLoadThumbnail(e.ImagePath);
                cache[e.ImagePath] = thumb;
            }
            e.Thumbnail = thumb;
        }
    }

    private static ImageSource? TryLoadThumbnail(string path)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 160;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private void ReloadErrors_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_runDir))
        {
            MessageBox.Show(this, "请先选择有效的训练 results.csv。", "重新加载错例",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        TrainingEvalResult? cached = TrainingEvaluator.LoadExistingResult(_runDir);
        if (cached == null)
        {
            MessageBox.Show(this, "尚未找到验证结果，请先在「验证评估」页运行 best.pt 验证。", "重新加载错例",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ApplyErrors(cached.Errors, cached);
    }

    private void ViewErrorDetail_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is TrainingErrorCase error)
        {
            // 详情窗内「在标注页打开」：执行主窗跳转并关闭评估窗（Owner 关闭连带关闭详情窗）
            var dlg = new ErrorDetailWindow(error, err =>
            {
                OpenInAnnotationRequested?.Invoke(err);
                Close();
            })
            { Owner = this };
            dlg.ShowDialog();
        }
    }

    private void OpenInAnnotation_Click(object sender, RoutedEventArgs e) => OpenSelectedErrorInAnnotation();

    private void ErrorDataGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e) => OpenSelectedErrorInAnnotation();

    private void OpenSelectedErrorInAnnotation()
    {
        if (ErrorDataGrid.SelectedItem is not TrainingErrorCase error || string.IsNullOrEmpty(error.ImagePath))
        {
            MessageBox.Show(this, "请先选择一条错例。", "在标注页打开",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!File.Exists(error.ImagePath))
        {
            MessageBox.Show(this, "错例图片不存在：" + error.ImagePath, "在标注页打开",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (OpenInAnnotationRequested == null)
        {
            MessageBox.Show(this, "当前窗口未接入标注页跳转。", "在标注页打开",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            OpenInAnnotationRequested.Invoke(error);
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "跳转标注页失败：" + ex.Message, "在标注页打开",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ===================== M2.5 负样本测试 =====================

    private void TryLoadExistingNegative()
    {
        if (string.IsNullOrWhiteSpace(_runDir)) return;
        NegativeTestResult? cached = NegativeSampleTester.LoadExistingResult(_runDir);
        ApplyNegativeResult(cached);
    }

    private void ApplyNegativeResult(NegativeTestResult? result)
    {
        _negativeCases = result?.Images ?? new List<NegativeImageCase>();
        LoadNegativeThumbnails(_negativeCases);
        NegativeDataGrid.ItemsSource = _negativeCases;
        NegativeEmptyPanel.Visibility = _negativeCases.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (result == null || !result.Ok)
        {
            NegativeStatusText.Text = "选择无目标图片目录后运行误报测试";
            return;
        }

        NegativeStatusText.Text =
            $"测试 {result.TotalImages} 张 · {result.Images.Count} 张有误报 · 共 {result.TotalFalsePositives} 个误报框 · 阈值 {result.Conf:0.00}";
        if (!string.IsNullOrWhiteSpace(result.SourceDir))
            NegativeDirText.Text = result.SourceDir;
    }

    private void LoadNegativeThumbnails(List<NegativeImageCase> cases)
    {
        var cache = new Dictionary<string, ImageSource?>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in cases)
        {
            if (string.IsNullOrEmpty(c.ImagePath)) continue;
            if (!cache.TryGetValue(c.ImagePath, out var thumb))
            {
                thumb = TryLoadThumbnail(c.ImagePath);
                cache[c.ImagePath] = thumb;
            }
            c.Thumbnail = thumb;
        }
    }

    private void SelectNegativeDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择【无目标图片】所在文件夹（纯背景 / 空场景截图，勿选训练 run 目录）",
        };
        if (!string.IsNullOrWhiteSpace(_negativeSourceDir) && Directory.Exists(_negativeSourceDir))
            dlg.InitialDirectory = _negativeSourceDir;

        if (dlg.ShowDialog(this) == true)
        {
            _negativeSourceDir = dlg.FolderName;
            NegativeDirText.Text = _negativeSourceDir;
        }
    }

    private async void RunNegative_Click(object sender, RoutedEventArgs e)
    {
        if (_negativeRunning) return;

        if (string.IsNullOrWhiteSpace(_runDir) || !Directory.Exists(_runDir))
        {
            MessageBox.Show(this, "请先选择有效的训练 results.csv，以确定训练输出目录（best.pt）。", "负样本测试",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (string.IsNullOrWhiteSpace(_negativeSourceDir) || !Directory.Exists(_negativeSourceDir))
        {
            MessageBox.Show(this, "请先选择一个确认无目标的图片目录。", "负样本测试",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!double.TryParse(NegativeConfTextBox.Text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double conf))
            conf = 0.25;
        conf = Math.Clamp(conf, 0.01, 0.99);

        _negativeRunning = true;
        RunNegativeButton.IsEnabled = false;
        CancelNegativeButton.Visibility = Visibility.Visible;
        NegativeStatusText.Text = "正在启动误报测试…";
        _negativeCts = new CancellationTokenSource();
        var progress = new Progress<string>(line => NegativeStatusText.Text = line);

        try
        {
            NegativeTestResult result = await NegativeSampleTester.RunAsync(
                _runDir, null, _negativeSourceDir, conf, progress, _negativeCts.Token);

            if (!_negativeCts.IsCancellationRequested)
                ApplyNegativeResult(result);
            else
                NegativeStatusText.Text = "已取消误报测试。";
        }
        catch (Exception ex)
        {
            NegativeStatusText.Text = "误报测试异常：" + ex.Message;
        }
        finally
        {
            _negativeRunning = false;
            if (IsLoaded)
            {
                RunNegativeButton.IsEnabled = true;
                CancelNegativeButton.Visibility = Visibility.Collapsed;
            }
            _negativeCts?.Dispose();
            _negativeCts = null;
        }
    }

    private void CancelNegative_Click(object sender, RoutedEventArgs e)
    {
        if (_negativeRunning && _negativeCts != null)
        {
            _negativeCts.Cancel();
            NegativeStatusText.Text = "正在取消…";
        }
    }

    private void ImportNegative_Click(object sender, RoutedEventArgs e)
    {
        var selected = NegativeDataGrid.SelectedItems?
            .Cast<NegativeImageCase>()
            .Where(c => !string.IsNullOrEmpty(c.ImagePath))
            .ToList() ?? new List<NegativeImageCase>();

        if (selected.Count == 0)
        {
            MessageBox.Show(this, "请先在表格中选择要导入的误报图片（可按住 Ctrl/Shift 多选）。", "导入负样本",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        InvokeImport(selected);
    }

    private void ImportAllNegative_Click(object sender, RoutedEventArgs e)
    {
        if (_negativeCases.Count == 0)
        {
            MessageBox.Show(this, "暂无误报结果，请先运行误报测试。", "全部导入",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        InvokeImport(_negativeCases.ToList());
    }

    private void InvokeImport(List<NegativeImageCase> cases)
    {
        if (ImportNegativeSamplesRequested == null)
        {
            MessageBox.Show(this, "当前窗口未接入数据集导入。", "导入负样本",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            NegativeImportOutcome outcome = ImportNegativeSamplesRequested.Invoke(cases);
            NegativeImportStatusText.Text = outcome.Message;
            if (outcome.Success)
                MessageBox.Show(this, outcome.Message, "导入负样本", MessageBoxButton.OK, MessageBoxImage.Information);
            else
                MessageBox.Show(this, outcome.Error ?? "导入失败。", "导入负样本",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导入负样本失败：" + ex.Message, "导入负样本",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void UndoNegative_Click(object sender, RoutedEventArgs e)
    {
        if (UndoNegativeSamplesRequested == null)
        {
            MessageBox.Show(this, "当前窗口未接入撤销。", "撤销导入",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            NegativeImportOutcome outcome = UndoNegativeSamplesRequested.Invoke();
            NegativeImportStatusText.Text = outcome.Message;
            if (!outcome.Success)
                MessageBox.Show(this, outcome.Error ?? "撤销失败。", "撤销导入",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "撤销导入失败：" + ex.Message, "撤销导入",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        try { _evalCts?.Cancel(); } catch { }
        try { _negativeCts?.Cancel(); } catch { }
        base.OnClosing(e);
    }

    private static string FormatPercent(double? value)
        => value.HasValue
            ? (value.Value * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%"
            : "—";

    private static string FormatMetric(double? value)
        => value.HasValue
            ? (value.Value * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%"
            : "—";
}
