using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace WWYoloSuite;

/// <summary>
/// 数据体检窗口（M3.3）：后台只读扫描当前数据集，DataGrid 展示可定位到图片的问题；
/// 双击行或点「在标注页打开」经 <see cref="OpenImageRequested"/> 回调主窗跳转（保持目录）。
/// </summary>
public partial class DatasetHealthWindow : Window
{
    private readonly string _datasetRoot;
    private readonly IReadOnlyList<string> _labels;
    private readonly IReadOnlyList<string> _imageExtensions;
    private CancellationTokenSource? _cts;
    private bool _running;
    private List<DatasetHealthIssueRow> _rows = new();

    /// <summary>点击「在标注页打开」时由主窗注入：打开指定图片（不画误报高亮）。</summary>
    public Action<string>? OpenImageRequested { get; set; }

    public DatasetHealthWindow(string datasetRoot, IReadOnlyList<string> labels,
                               IReadOnlyList<string> imageExtensions)
    {
        InitializeComponent();
        _datasetRoot = datasetRoot;
        _labels = labels;
        _imageExtensions = imageExtensions;
        DatasetPathTextBlock.Text = datasetRoot;
        IssueDataGrid.ItemsSource = _rows;
        Loaded += (_, _) => StartCheck();
    }

    private async void StartCheck()
    {
        if (_running) return;

        _running = true;
        RecheckButton.IsEnabled = false;
        CancelButton.Visibility = Visibility.Visible;
        StatusTextBlock.Text = "正在体检…";
        IssueEmptyPanel.Visibility = Visibility.Collapsed;

        _cts = new CancellationTokenSource();
        var progress = new Progress<string>(s => StatusTextBlock.Text = s);

        try
        {
            var report = await Task.Run(() => DatasetHealthChecker.Check(
                _datasetRoot, _labels, _imageExtensions,
                new HealthCheckOptions(), progress, _cts.Token), _cts.Token);

            if (!_cts.IsCancellationRequested)
                ApplyReport(report);
        }
        catch (OperationCanceledException)
        {
            StatusTextBlock.Text = "已取消体检。";
        }
        catch (Exception ex)
        {
            ShowFailure("体检失败：" + ex.Message);
        }
        finally
        {
            _running = false;
            if (IsLoaded)
            {
                RecheckButton.IsEnabled = true;
                CancelButton.Visibility = Visibility.Collapsed;
            }
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void ApplyReport(DatasetHealthReport report)
    {
        if (!report.Success)
        {
            ShowFailure(report.Message);
            return;
        }

        SummaryImagesText.Text = report.ImageCount.ToString();
        SummaryAnnotatedText.Text = report.AnnotatedImageCount.ToString();
        SummaryEmptyText.Text = report.EmptyImageCount.ToString();
        SummaryApprovedText.Text = report.ApprovedImageCount.ToString();
        SummaryPendingText.Text = report.PendingReviewCount.ToString();
        SummaryFailedText.Text = report.FailedReviewCount.ToString();
        SummaryErrorText.Text = report.Issues.Count(i => i.Severity == IssueSeverity.Error).ToString();
        SummaryWarningText.Text = report.Issues.Count(i => i.Severity == IssueSeverity.Warning).ToString();
        SummaryInfoText.Text = report.Issues.Count(i => i.Severity == IssueSeverity.Info).ToString();

        _rows = report.Issues.Select(ToRow).ToList();
        IssueDataGrid.ItemsSource = _rows;
        IssueEmptyPanel.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        IssueEmptyTitle.Text = "未发现问题";
        IssueEmptyTitle.Foreground = (Brush)FindResource("SuccessBrush");
        IssueEmptyHint.Text = "当前数据集未发现空标注、孤儿标注、越界、重复图片或类别不平衡等问题。";
        StatusTextBlock.Text = report.Message;
    }

    /// <summary>扫描失败（目录不存在 / 读取异常）：清空表格并以错误空状态呈现，避免伪装成“未发现问题”。</summary>
    private void ShowFailure(string message)
    {
        _rows = new List<DatasetHealthIssueRow>();
        IssueDataGrid.ItemsSource = _rows;
        foreach (var tb in new[]
                 {
                     SummaryImagesText, SummaryAnnotatedText, SummaryEmptyText,
                     SummaryApprovedText, SummaryPendingText,
                     SummaryErrorText, SummaryWarningText, SummaryInfoText
                 })
        {
            tb.Text = "—";
        }

        IssueEmptyPanel.Visibility = Visibility.Visible;
        IssueEmptyTitle.Text = "体检未能完成";
        IssueEmptyTitle.Foreground = (Brush)FindResource("DangerBrush");
        IssueEmptyHint.Text = message;
        StatusTextBlock.Text = message;
    }

    private static DatasetHealthIssueRow ToRow(DatasetIssue i)
    {
        bool canOpen = i.Type != DatasetIssueType.MissingImage
                       && !string.IsNullOrEmpty(i.ImagePath)
                       && File.Exists(i.ImagePath);
        return new DatasetHealthIssueRow
        {
            Type = i.Type,
            Severity = i.Severity,
            SeverityText = SeverityText(i.Severity),
            TypeText = TypeText(i.Type),
            ImagePath = i.ImagePath,
            ImageName = string.IsNullOrEmpty(i.ImageName) ? Path.GetFileName(i.ImagePath) : i.ImageName,
            Detail = i.Detail,
            Suggestion = i.Suggestion ?? "",
            CanOpen = canOpen
        };
    }

    private static string SeverityText(IssueSeverity severity) => severity switch
    {
        IssueSeverity.Error => "错误",
        IssueSeverity.Warning => "警告",
        IssueSeverity.Info => "提示",
        _ => ""
    };

    private static string TypeText(DatasetIssueType type) => type switch
    {
        DatasetIssueType.EmptyAnnotation => "空标注",
        DatasetIssueType.MissingImage => "孤儿标注",
        DatasetIssueType.OutOfBounds => "标注越界",
        DatasetIssueType.DuplicateImage => "重复图片",
        DatasetIssueType.ClassImbalance => "类别不平衡",
        DatasetIssueType.UnmappedLabel => "未登记标签",
        DatasetIssueType.PendingReview => "待复核",
        _ => type.ToString()
    };

    private void Recheck_Click(object sender, RoutedEventArgs e) => StartCheck();

    private void CancelCheck_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        StatusTextBlock.Text = "正在取消…";
    }

    private void OpenIssue_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is DatasetHealthIssueRow row)
            OpenRow(row);
    }

    private void IssueDataGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (IssueDataGrid.SelectedItem is DatasetHealthIssueRow row)
            OpenRow(row);
    }

    private void OpenRow(DatasetHealthIssueRow row)
    {
        if (!row.CanOpen || string.IsNullOrEmpty(row.ImagePath) || !File.Exists(row.ImagePath))
        {
            MessageBox.Show(this, "该问题没有可打开的图片（孤儿标注或类别汇总行），请先恢复对应图片。",
                "在标注页打开", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (OpenImageRequested == null)
        {
            MessageBox.Show(this, "当前窗口未接入标注页跳转。", "在标注页打开",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            OpenImageRequested.Invoke(row.ImagePath);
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
        try { _cts?.Cancel(); } catch { /* 关闭时取消后台扫描 */ }
        base.OnClosing(e);
    }

    /// <summary>DataGrid 行视图模型（把服务层枚举翻译为中文并携带可打开标志）。</summary>
    private sealed class DatasetHealthIssueRow
    {
        public DatasetIssueType Type { get; set; }
        public IssueSeverity Severity { get; set; }
        public string SeverityText { get; set; } = "";
        public string TypeText { get; set; } = "";
        public string ImagePath { get; set; } = "";
        public string ImageName { get; set; } = "";
        public string Detail { get; set; } = "";
        public string Suggestion { get; set; } = "";
        public bool CanOpen { get; set; }
    }
}
