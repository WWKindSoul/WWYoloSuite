using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WWYoloSuite;

/// <summary>
/// 数据集导入 / 导出窗口（M3.4 导出 + M3 导入接线）。
/// 导出：选择源数据集、目标格式（LabelMe/YOLO/COCO/VOC）与输出父目录，后台执行 <see cref="LabelmeIO.ExportDataset"/>；
/// 导入：选择 COCO JSON 或 VOC 目录与目标数据集根，后台执行 <see cref="LabelmeIO.ImportCoco"/> /
/// <see cref="LabelmeIO.ImportVoc"/>，把外部标注转换为 LabelMe JSON 并复制图片。
/// 两种模式均展示图片/框数、类别、跳过项与警告；导出过程可取消。
/// </summary>
public partial class DatasetExportWindow : Window
{
    private enum WindowMode { Export, Import }

    private string _sourceRoot;
    private readonly string _currentWorkspaceRoot;
    private readonly IReadOnlyList<string> _labels;
    private readonly IReadOnlyList<string> _imageExtensions;
    private CancellationTokenSource? _cts;
    private bool _running;
    private string? _lastOutputDir;
    private WindowMode _mode = WindowMode.Export;

    /// <summary>导入成功后的目标数据集根（供主窗刷新 / 切换）；未成功为 null。</summary>
    public string? LastImportedTargetRoot { get; private set; }

    /// <summary>导入结果收集到的类别名（供主窗合并进 tag.yaml）。</summary>
    public List<string> LastImportedCategories { get; private set; } = new();

    /// <summary>本次窗口是否成功完成了一次导入。</summary>
    public bool ImportSucceeded { get; private set; }

    public DatasetExportWindow(string datasetRoot, IReadOnlyList<string> labels,
                               IReadOnlyList<string> imageExtensions)
    {
        InitializeComponent();
        _sourceRoot = datasetRoot;
        _currentWorkspaceRoot = datasetRoot;
        _labels = labels;
        _imageExtensions = imageExtensions;
        SourceRootTextBox.Text = datasetRoot;
        ImportTargetTextBox.Text = datasetRoot;
        ApplyMode();
    }

    // ---------------- 模式切换 ----------------

    private void ModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // InitializeComponent 期间 XAML 选中项会触发本事件，此时后续控件尚未就绪
        if (!IsLoaded) return;
        _mode = ModeComboBox.SelectedIndex == 1 ? WindowMode.Import : WindowMode.Export;
        ApplyMode();
    }

    private void ApplyMode()
    {
        bool import = _mode == WindowMode.Import;

        TitleText.Text = import ? "导入数据集" : "导出数据集";
        SubtitleText.Text = import
            ? "把 COCO / Pascal VOC 标注导入为 LabelMe 数据集：复制图片到目标 images/ 并生成同名 JSON；不会修改源文件。"
            : "把当前标注工作区转换为 LabelMe / YOLO / COCO / Pascal VOC；导出为本地复制与格式转换，不会修改源数据。";

        ExportConfigPanel.Visibility = import ? Visibility.Collapsed : Visibility.Visible;
        ImportConfigPanel.Visibility = import ? Visibility.Visible : Visibility.Collapsed;
        ExportButton.Content = import ? "开始导入" : "开始导出";
        FooterHintText.Text = import
            ? "导入为复制与格式转换，不会修改源 COCO/VOC 文件；目标目录同名图片/JSON 会被覆盖。"
            : "导出不会修改源数据集；重复导出会覆盖同名产物。";

        ResultSummaryText.Text = import
            ? "选择导入格式、源数据与目标数据集目录后，点击右下角「开始导入」。"
            : "选择导出格式与输出目录后，点击右下角「开始导出」。";
        ResultSummaryText.Foreground = (Brush)FindResource("TextSecondaryBrush");
        ResultPlaceholderText.Text = import
            ? "导入完成后，这里会显示图片数、标注框数、类别与警告；目标目录内生成 images/ 与同名 LabelMe JSON。"
            : "导出完成后，这里会显示图片数、标注框数、跳过的未登记标签与警告；输出目录内同时生成 classes.txt、export-report.txt，YOLO 格式额外生成 data.yaml。";

        WarningListBox.Visibility = Visibility.Collapsed;
        WarningListBox.ItemsSource = null;
        ResultPlaceholderText.Visibility = Visibility.Visible;
        OpenOutputButton.IsEnabled = false;
        _lastOutputDir = null;
        ProgressRow.Visibility = Visibility.Collapsed;
    }

    // ---------------- 导出（M3.4，行为保持不变） ----------------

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

        if (_mode == WindowMode.Import)
        {
            await RunImportAsync();
            return;
        }

        await RunExportAsync();
    }

    private async Task RunExportAsync()
    {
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
            lines.Add($"审核过滤：仅导出合格，已跳过 {result.SkippedReviewCount} 张未验收/不合格图片");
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

    // ---------------- 导入（M3 接线） ----------------

    private void BrowseImportSource_Click(object sender, RoutedEventArgs e)
    {
        if (ImportFormatComboBox.SelectedIndex == 0)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择 COCO instances.json",
                Filter = "COCO JSON (*.json)|*.json|所有文件 (*.*)|*.*",
                CheckFileExists = true
            };
            if (dlg.ShowDialog(this) == true)
                ImportSourceTextBox.Text = dlg.FileName;
        }
        else
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "选择 VOC 数据集根目录（含 Annotations / JPEGImages）",
                InitialDirectory = Directory.Exists(ImportSourceTextBox.Text) ? ImportSourceTextBox.Text : ""
            };
            if (dlg.ShowDialog(this) == true)
                ImportSourceTextBox.Text = dlg.FolderName;
        }
    }

    private void BrowseImportTarget_Click(object sender, RoutedEventArgs e)
    {
        string start = !string.IsNullOrWhiteSpace(ImportTargetTextBox.Text) && Directory.Exists(ImportTargetTextBox.Text)
            ? ImportTargetTextBox.Text
            : Directory.Exists(_sourceRoot) ? _sourceRoot : "";

        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择导入目标数据集根目录（将在其下创建 images）",
            InitialDirectory = start
        };
        if (dlg.ShowDialog(this) == true)
            ImportTargetTextBox.Text = dlg.FolderName;
    }

    /// <summary>
    /// 导入到当前工作区时沿用其标签顺序（YOLO class_id 与 tag.yaml 对齐）；
    /// 导入到其他目录时返回 null，由后端按源类别顺序建立索引，避免带入无关类别。
    /// </summary>
    private IReadOnlyList<string>? ResolveImportLabelOrder(string target)
    {
        if (string.IsNullOrWhiteSpace(_currentWorkspaceRoot) || string.IsNullOrWhiteSpace(target))
            return null;
        try
        {
            bool same = string.Equals(
                Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(_currentWorkspaceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
            return same ? _labels : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task RunImportAsync()
    {
        bool isCoco = ImportFormatComboBox.SelectedIndex == 0;
        string source = ImportSourceTextBox.Text.Trim();
        string target = ImportTargetTextBox.Text.Trim();

        if (isCoco)
        {
            if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
            {
                MessageBox.Show(this, "请选择有效的 COCO instances.json 文件。", "导入数据集",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(source) || !Directory.Exists(source))
            {
                MessageBox.Show(this, "请选择有效的 Pascal VOC 数据集根目录（含 Annotations）。", "导入数据集",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            MessageBox.Show(this, "请先选择导入目标数据集目录。", "导入数据集",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _running = true;
        ImportSucceeded = false;
        LastImportedTargetRoot = null;
        LastImportedCategories = new List<string>();
        SetBusy(true);
        ResultPlaceholderText.Visibility = Visibility.Collapsed;
        WarningListBox.Visibility = Visibility.Collapsed;
        WarningListBox.ItemsSource = null;
        ResultSummaryText.Foreground = (Brush)FindResource("TextSecondaryBrush");
        ResultSummaryText.Text = "正在导入…";
        StatusTextBlock.Text = "准备导入…";

        var progress = new Progress<string>(s => StatusTextBlock.Text = s);
        IReadOnlyList<string>? labelOrder = ResolveImportLabelOrder(target);

        try
        {
            if (isCoco)
            {
                var r = await Task.Run(() => LabelmeIO.ImportCoco(source, target, labelOrder, progress));
                ApplyImportResult(r.Success, r.OutputDatasetRoot, r.ImageCount, r.AnnotationCount,
                                  r.CategoryNames, r.Warnings, r.Message);
            }
            else
            {
                var r = await Task.Run(() => LabelmeIO.ImportVoc(source, target, labelOrder, progress));
                ApplyImportResult(r.Success, r.OutputDatasetRoot, r.ImageCount, r.AnnotationCount,
                                  r.CategoryNames, r.Warnings, r.Message);
            }
        }
        catch (Exception ex)
        {
            ResultSummaryText.Text = "导入失败：" + ex.Message;
            ResultSummaryText.Foreground = (Brush)FindResource("DangerBrush");
            StatusTextBlock.Text = "导入失败：" + ex.Message;
        }
        finally
        {
            _running = false;
            SetBusy(false);
        }
    }

    private void ApplyImportResult(bool success, string outputRoot, int imageCount, int annotationCount,
                                   List<string> categories, List<string> warnings, string message)
    {
        if (!success)
        {
            ResultSummaryText.Text = "导入失败：" + message;
            ResultSummaryText.Foreground = (Brush)FindResource("DangerBrush");
            StatusTextBlock.Text = message;
            OpenOutputButton.IsEnabled = false;
            return;
        }

        ImportSucceeded = true;
        LastImportedTargetRoot = outputRoot;
        LastImportedCategories = categories ?? new List<string>();
        _lastOutputDir = outputRoot;

        ResultSummaryText.Text = message;
        ResultSummaryText.Foreground = (Brush)FindResource("SuccessBrush");
        StatusTextBlock.Text = message;

        var lines = new List<string>
        {
            $"图片 {imageCount} 张、标注 {annotationCount} 个、类别 {categories?.Count ?? 0} 个"
        };
        if (categories is { Count: > 0 })
            lines.Add("类别：" + string.Join("、", categories));
        foreach (string w in warnings ?? new List<string>())
            lines.Add("警告：" + w);
        if (warnings is null || warnings.Count == 0)
            lines.Add("导入过程无警告。");

        WarningListBox.ItemsSource = lines;
        WarningListBox.Visibility = Visibility.Visible;
        OpenOutputButton.IsEnabled = true;

        if (ImportOpenAfterCheckBox.IsChecked == true && Directory.Exists(outputRoot))
            TryOpenExplorer(outputRoot);
    }

    // ---------------- 通用 ----------------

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
            /* 自动打开资源管理器失败不影响导入/导出结果 */
        }
    }

    private void SetBusy(bool busy)
    {
        ExportButton.IsEnabled = !busy;
        ModeComboBox.IsEnabled = !busy;
        ProgressRow.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

        if (_mode == WindowMode.Export)
        {
            BrowseSourceButton.IsEnabled = !busy;
            BrowseOutputButton.IsEnabled = !busy;
            FormatComboBox.IsEnabled = !busy;
            OpenAfterCheckBox.IsEnabled = !busy;
            OnlyApprovedCheckBox.IsEnabled = !busy;
            CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            ImportFormatComboBox.IsEnabled = !busy;
            BrowseImportSourceButton.IsEnabled = !busy;
            BrowseImportTargetButton.IsEnabled = !busy;
            ImportOpenAfterCheckBox.IsEnabled = !busy;
            // 导入后端不支持中途取消，导入期间隐藏取消按钮
            CancelButton.Visibility = Visibility.Collapsed;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // 导入不可中途取消：导入进行中拦截关闭，避免后台回调操作已关闭窗口
        if (_running && _mode == WindowMode.Import)
        {
            e.Cancel = true;
            StatusTextBlock.Text = "正在导入，请等待完成…";
        }

        try { _cts?.Cancel(); } catch { /* 关闭时取消后台导出 */ }
        base.OnClosing(e);
    }
}
