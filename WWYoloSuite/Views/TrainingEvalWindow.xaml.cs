using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using WWYoloSuite.Controls;
using WWYoloSuite.Models;
using WWYoloSuite.Services;

namespace WWYoloSuite;

/// <summary>
/// 训练评估窗口（M2.1）：解析 results.csv，展示训练损失与 mAP/P/R 曲线及最佳指标摘要。
/// 混淆矩阵、逐类指标、错例与负样本在 M2.2/M2.4/M2.5 扩展到本窗口。
/// </summary>
public partial class TrainingEvalWindow : Window
{
    private string? _runDir;
    private string? _csvPath;

    public TrainingEvalWindow(string? runDir)
    {
        InitializeComponent();
        _runDir = runDir;
        LoadRun(runDir);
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

    private static string FormatPercent(double? value)
        => value.HasValue
            ? (value.Value * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%"
            : "—";
}
