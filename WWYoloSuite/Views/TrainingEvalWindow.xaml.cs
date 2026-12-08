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
    private string? _dataYamlPath;
    private string? _reportPath;
    private CancellationTokenSource? _evalCts;
    private bool _evalRunning;
    private List<TrainingErrorCase> _errors = new();

    /// <summary>点击错例「在标注页打开」时由主窗注入：跳转到标注页并选中图片。</summary>
    public Action<string>? OpenInAnnotationRequested { get; set; }

    public TrainingEvalWindow(string? runDir)
    {
        InitializeComponent();
        _runDir = runDir;
        ClassDataGrid.ItemsSource = new List<ClassMetricRow>();
        LoadRun(runDir);
        TryLoadExistingEval();
        TryLoadExistingReport();
        TryLoadExistingErrors();
    }

    private void LoadRun(string? runDir)
    {
        _runDir = runDir;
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

        try
        {
            TrainingEvalResult result = await TrainingEvaluator.RunAsync(
                _runDir, null, _dataYamlPath, progress, _evalCts.Token);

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
        ClassDataGrid.ItemsSource = result.Classes;
        ApplyErrors(result.Errors);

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

        EvalStatusText.Text = fromCache
            ? "已加载上次验证结果（可重新运行）"
            : $"验证完成 · mAP50 {FormatMetric(result.Map50)} · mAP50-95 {FormatMetric(result.Map5095)}";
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
            ApplyErrors(cached.Errors);
    }

    private void ApplyErrors(List<TrainingErrorCase>? errors)
    {
        _errors = errors ?? new List<TrainingErrorCase>();
        LoadErrorThumbnails(_errors);
        ErrorDataGrid.ItemsSource = _errors;
        ErrorEmptyPanel.Visibility = _errors.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ErrorStatusText.Text = _errors.Count == 0
            ? "本次验证未采集到错例（或尚未运行验证）"
            : $"共 {_errors.Count} 条错例（Top-N）；双击行或点「在标注页打开选中错例」跳转修正";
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
        ApplyErrors(cached.Errors);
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
            OpenInAnnotationRequested.Invoke(error.ImagePath);
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "跳转标注页失败：" + ex.Message, "在标注页打开",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        try { _evalCts?.Cancel(); } catch { }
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
