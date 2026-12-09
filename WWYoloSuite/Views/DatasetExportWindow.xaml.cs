using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;

namespace WWYoloSuite;

/// <summary>
/// 数据集导出窗口（M3.4）：选择源数据集、目标格式（LabelMe/YOLO/COCO/VOC）与输出父目录，
/// 后台执行 <see cref="LabelmeIO.ExportDataset"/>，展示图片/框数、跳过标签与警告，
/// 成功后可一键打开输出目录；导出过程可取消。
/// </summary>
public partial class DatasetExportWindow : Window
{
    private string _sourceRoot;
    private readonly IReadOnlyList<string> _labels;
    private readonly IReadOnlyList<string> _imageExtensions;
    private CancellationTokenSource? _cts;
    private bool _running;
    private string? _lastOutputDir;

    public DatasetExportWindow(string datasetRoot, IReadOnlyList<string> labels,
                               IReadOnlyList<string> imageExtensions)
    {
        InitializeComponent();
        _sourceRoot = datasetRoot;
        _labels = labels;
        _imageExtensions = imageExtensions;
        SourceRootTextBox.Text = datasetRoot;
    }

    private void BrowseSource_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择源数据集根目录（含 images 文件夹）",
            InitialDirectory = Directory.Exists(_sourceRoot) ? _sourceRoot : ""
        };
        if (dlg.ShowDialog(this) == true)
        {
            _sourceRoot = LabelmeIO.ResolveRoot(dlg.FolderName);
            SourceRootTextBox.Text = _sourceRoot;
        }
    }

    private void BrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        string start = !string.IsNullOrWhiteSpace(OutputDirTextBox.Text) && Directory.Exists(OutputDirTextBox.Text)
            ? OutputDirTextBox.Text
            : Directory.Exists(_sourceRoot) ? _sourceRoot : "";

        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择导出目标父目录（将在其下创建格式子目录）",
            InitialDirectory = start
        };
        if (dlg.ShowDialog(this) == true)
            OutputDirTextBox.Text = dlg.FolderName;
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;

        if (string.IsNullOrWhiteSpace(_sourceRoot) || !Directory.Exists(Path.Combine(_sourceRoot, "images")))
        {
            MessageBox.Show(this, "源数据集目录无效（缺少 images 文件夹），请重新选择。",
                "导出数据集", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string outParent = OutputDirTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(outParent))
        {
            MessageBox.Show(this, "请先选择导出目标目录。", "导出数据集",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var format = FormatComboBox.SelectedIndex switch
        {
            0 => DatasetExportFormat.LabelMe,
            1 => DatasetExportFormat.Yolo,
            2 => DatasetExportFormat.Coco,
            3 => DatasetExportFormat.Voc,
            _ => DatasetExportFormat.Yolo
        };

        _running = true;
        SetBusy(true);
        ResultPlaceholderText.Visibility = Visibility.Collapsed;
        WarningListBox.Visibility = Visibility.Collapsed;
        WarningListBox.ItemsSource = null;
        ResultSummaryText.Foreground = (Brush)FindResource("TextSecondaryBrush");
        ResultSummaryText.Text = "正在导出…";
        StatusTextBlock.Text = "准备导出…";

        _cts = new CancellationTokenSource();
        var progress = new Progress<string>(s => StatusTextBlock.Text = s);
        bool onlyApproved = OnlyApprovedCheckBox.IsChecked == true;

        try
        {
            var result = await Task.Run(() => LabelmeIO.ExportDataset(
                _sourceRoot, outParent, format, _labels, _imageExtensions, progress, onlyApproved, _cts.Token), _cts.Token);

            if (_cts.IsCancellationRequested)
            {
                StatusTextBlock.Text = "已取消导出。";
                return;
            }

            ApplyResult(result);
        }
        catch (OperationCanceledException)
        {
            StatusTextBlock.Text = "已取消导出。";
            ResultSummaryText.Text = "导出已取消。";
            ResultSummaryText.Foreground = (Brush)FindResource("WarningBrush");
        }
        catch (Exception ex)
        {
            ResultSummaryText.Text = "导出失败：" + ex.Message;
            ResultSummaryText.Foreground = (Brush)FindResource("DangerBrush");
            StatusTextBlock.Text = "导出失败：" + ex.Message;
        }
        finally
        {
            _running = false;
            SetBusy(false);
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void ApplyResult(DatasetExportResult result)
    {
        if (!result.Success)
        {
            ResultSummaryText.Text = "导出失败：" + result.Message;
            ResultSummaryText.Foreground = (Brush)FindResource("DangerBrush");
            StatusTextBlock.Text = result.Message;
            OpenOutputButton.IsEnabled = false;
            return;
        }

        _lastOutputDir = result.OutputDir;
        ResultSummaryText.Text = result.Message;
        ResultSummaryText.Foreground = (Brush)FindResource("SuccessBrush");
        StatusTextBlock.Text = result.Message;

        var lines = new List<string>();
        if (result.OnlyApproved && result.SkippedReviewCount > 0)
            lines.Add($"审核过滤：仅导出已通过，已跳过 {result.SkippedReviewCount} 张待复核/未审核图片");
        foreach (string label in result.SkippedLabels)
        {
            string disposition = result.Format == nameof(DatasetExportFormat.LabelMe) ? "已按原名保留" : "已跳过";
            lines.Add($"未登记标签：{label}（{disposition}）");
        }
        foreach (string w in result.Warnings)
            lines.Add("警告：" + w);
        if (lines.Count == 0)
            lines.Add("导出过程无跳过标签、无警告。");

        WarningListBox.ItemsSource = lines;
        WarningListBox.Visibility = Visibility.Visible;
        OpenOutputButton.IsEnabled = true;

        if (OpenAfterCheckBox.IsChecked == true && Directory.Exists(result.OutputDir))
        {
            TryOpenExplorer(result.OutputDir);
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        StatusTextBlock.Text = "正在取消…";
    }

    private void OpenOutput_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_lastOutputDir) && Directory.Exists(_lastOutputDir))
            TryOpenExplorer(_lastOutputDir);
    }

    private static void TryOpenExplorer(string dir)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch
        {
            /* 自动打开资源管理器失败不影响导出结果 */
        }
    }

    private void SetBusy(bool busy)
    {
        ExportButton.IsEnabled = !busy;
        BrowseSourceButton.IsEnabled = !busy;
        BrowseOutputButton.IsEnabled = !busy;
        FormatComboBox.IsEnabled = !busy;
        OpenAfterCheckBox.IsEnabled = !busy;
        OnlyApprovedCheckBox.IsEnabled = !busy;
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ProgressRow.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        try { _cts?.Cancel(); } catch { /* 关闭时取消后台导出 */ }
        base.OnClosing(e);
    }
}
