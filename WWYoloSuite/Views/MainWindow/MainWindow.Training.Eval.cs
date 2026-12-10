using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace WWYoloSuite;

/// <summary>
/// 训练页「训练曲线/评估」入口（M2.1）：解析当前训练 run 目录并打开训练评估窗口。
/// runDir 优先级：本次会话训练目录 _trainRunDir → 训练页 Project/Name 拼出的目录 → null（窗口内手动选 CSV）。
/// </summary>
public partial class MainWindow
{
    private void OpenTrainingEval_Click(object sender, RoutedEventArgs e)
    {
        string? runDir = ResolveTrainingRunDir();
        var dlg = new TrainingEvalWindow(runDir) { Owner = this };
        dlg.OpenInAnnotationRequested = OpenImageInAnnotation;
        dlg.ImportNegativeSamplesRequested = ImportNegativeSamples;
        dlg.UndoNegativeSamplesRequested = UndoNegativeSamples;
        dlg.ShowDialog();
    }

    private string? ResolveTrainingRunDir()
    {
        // 本次会话刚训练过：_trainRunDir 最可靠（训练开始时即创建）
        if (!string.IsNullOrWhiteSpace(_trainRunDir) && Directory.Exists(_trainRunDir))
            return _trainRunDir;

        // 应用重启后查看历史 run：与 OpenTrainDir_Click 同一套 project/name 拼法
        string project = TrainingProjectTextBox.Text.Trim();
        string name = TrainingNameTextBox.Text.Trim();
        string target = string.IsNullOrWhiteSpace(name) ? project : Path.Combine(project, name);
        if (!string.IsNullOrWhiteSpace(target) && Directory.Exists(target))
            return target;

        return null;
    }

    /// <summary>
    /// M2.4：从训练评估错例跳回标注页并选中该图片，同时在画布上高亮该条模型误报框。
    /// 原则：不改变标注页当前工作目录。优先在当前文件列表中按完整路径/文件名定位同名图片并选中打开
    /// （训练数据集通常由当前工作区 images 复制/划分而来，文件名一致、像素尺寸一致，PredBox 坐标通用）；
    /// 仅当当前未绑定目录（全新启动）或用户在提示中确认切换时，才切到图片所属数据集根。
    /// 目标图载入后由 ErrorHighlightCanvas 绘制红框并聚焦居中。
    /// </summary>
    public void OpenImageInAnnotation(TrainingErrorCase error)
    {
        if (error == null || string.IsNullOrWhiteSpace(error.ImagePath) || !File.Exists(error.ImagePath))
        {
            MessageBox.Show(this, "错例图片不存在：" + error?.ImagePath, "跳转标注页",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 规范化为绝对路径（worker JSON 可能含混合斜杠），后续选中匹配与状态栏展示都用规范形式
        string imagePath = Path.GetFullPath(error.ImagePath);
        string targetName = Path.GetFileName(imagePath);

        // 先切到标注 Tab，确保 FileListBox 等控件已实例化
        MainTabControl.SelectedItem = AnnotationTabItem;

        // 等标注 Tab 内容 Loaded 后再操作列表，避免控件尚未实例化
        Dispatcher.BeginInvoke(new Action(() =>
        {
            // 1) 优先：在当前标注目录的文件列表中定位（保持目录不变）
            FileTreeRow? target = FindCurrentFileRow(imagePath, targetName);
            if (target != null)
            {
                ActivateErrorHighlight(target.FullPath, error);

                bool alreadySelected = ReferenceEquals(FileListBox.SelectedItem, target);
                FileListBox.SelectedItem = target;
                FileListBox.ScrollIntoView(target);
                if (alreadySelected)
                {
                    // 选择未变化时不会触发 SelectionChanged/ShowImage，手动重载以激活高亮
                    ShowImage(target);
                }

                StatusTextBlock.Text = "已从评估错例跳转到标注页（红框为模型误报位置）：" + target.FullPath;
                return;
            }

            // 2) 当前未绑定工作目录（全新启动/未打开目录）：兜底切到图片所属数据集根
            bool noWorkspace = string.IsNullOrWhiteSpace(_datasetRoot) || !Directory.Exists(_datasetRoot);
            if (noWorkspace)
            {
                string root = ResolveDatasetRootFromImage(imagePath);
                SwitchToDatasetAndOpen(root, imagePath, error);
                return;
            }

            // 3) 已绑定目录但列表中没有该图：不自动改目录，由用户决定是否切换
            var answer = MessageBox.Show(this,
                $"当前标注目录「{_datasetRoot}」中未找到图片：\n{targetName}\n\n是否切换到图片所在目录打开？",
                "跳转标注页", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Yes)
            {
                string root = ResolveDatasetRootFromImage(imagePath);
                SwitchToDatasetAndOpen(root, imagePath, error);
            }
            else
            {
                StatusTextBlock.Text = "当前标注目录未找到该错例图片，已保持目录不变：" + targetName;
            }
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>在当前标注页文件列表中定位目标行：完整路径优先，文件名次之（兼容工作区与训练副本路径不同）。</summary>
    private FileTreeRow? FindCurrentFileRow(string imagePath, string targetName)
    {
        if (_fileRows.Count == 0) return null;

        string normTarget = NormalizePathForCompare(imagePath);
        foreach (var row in _fileRows)
        {
            if (!string.IsNullOrWhiteSpace(row.FullPath) &&
                string.Equals(NormalizePathForCompare(row.FullPath), normTarget, StringComparison.OrdinalIgnoreCase))
            {
                return row;
            }
        }

        foreach (var row in _fileRows)
        {
            if (!string.IsNullOrWhiteSpace(row.FullPath) &&
                string.Equals(Path.GetFileName(row.FullPath), targetName, StringComparison.OrdinalIgnoreCase))
            {
                return row;
            }
        }

        return null;
    }

    /// <summary>设置待激活的误报高亮；loadedImagePath 必须是实际载入的图片路径（画布守卫按它匹配）。</summary>
    private void ActivateErrorHighlight(string loadedImagePath, TrainingErrorCase error)
    {
        _errorHighlightPath = loadedImagePath;
        _errorHighlightBox = error.PredBox;
        _errorHighlightPoints = error.PredPolygon;
        _errorHighlightPending = true;
        _errorHighlightLabel = !string.IsNullOrWhiteSpace(error.PredClassName)
            ? $"模型误报 · {error.PredClassName} {error.Confidence:0.00}"
            : "模型误报框";
    }

    /// <summary>兜底/用户确认：切到图片所属数据集根并异步加载文件树（旧行为，仅在需要时使用）。</summary>
    private void SwitchToDatasetAndOpen(string root, string imagePath, TrainingErrorCase error)
    {
        ActivateErrorHighlight(imagePath, error);
        DirectoryTextBox.Text = root;
        SwitchDirectory(root);
        LoadFileTree(selectPath: imagePath);
        StatusTextBlock.Text = "已从评估错例跳转到标注页（红框为模型误报位置）：" + imagePath;
    }

    /// <summary>从图片绝对路径向上找名为 images 的目录，返回其父目录作为数据集根；找不到则返回图片所在目录。</summary>
    private static string ResolveDatasetRootFromImage(string imagePath)
    {
        string? dir = Path.GetDirectoryName(imagePath);
        while (!string.IsNullOrEmpty(dir))
        {
            if (string.Equals(Path.GetFileName(dir), "images", StringComparison.OrdinalIgnoreCase))
                return Path.GetDirectoryName(dir) ?? dir;
            dir = Path.GetDirectoryName(dir);
        }
        return Path.GetDirectoryName(imagePath) ?? "";
    }

    // ===================== M2.5 负样本导入 / 撤销桥接 =====================

    public NegativeImportOutcome ImportNegativeSamples(List<NegativeImageCase> cases)
    {
        if (cases == null || cases.Count == 0)
            return new NegativeImportOutcome { Success = false, Error = "没有选择要导入的误报图片。" };

        string? workspace = ResolveNegativeWorkspace();
        if (string.IsNullOrEmpty(workspace))
            return new NegativeImportOutcome { Success = false, Error = "未选择目标标注工作区。" };

        var paths = cases
            .Select(c => c.ImagePath)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();
        var meta = new Dictionary<string, NegativeImageCase>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in cases)
        {
            if (!string.IsNullOrEmpty(c.ImagePath))
                meta[c.ImagePath] = c;
        }

        NegativeImportOutcome outcome = NegativeSampleImporter.Import(paths, workspace, _trainRunDir, meta);

        if (outcome.Success && string.Equals(workspace, _datasetRoot, StringComparison.OrdinalIgnoreCase))
        {
            try { LoadFileTree(); } catch { /* 列表刷新失败不影响导入结果 */ }
            StatusTextBlock.Text = outcome.Message;
        }
        return outcome;
    }

    public NegativeImportOutcome UndoNegativeSamples()
    {
        string? workspace = ResolveNegativeWorkspace();
        if (string.IsNullOrEmpty(workspace))
            return new NegativeImportOutcome { Success = false, Error = "未选择标注工作区。" };

        NegativeImportOutcome outcome = NegativeSampleImporter.Undo(workspace);

        if (outcome.Success && string.Equals(workspace, _datasetRoot, StringComparison.OrdinalIgnoreCase))
        {
            try { LoadFileTree(); } catch { }
            StatusTextBlock.Text = outcome.Message;
        }
        return outcome;
    }

    /// <summary>
    /// 负样本导入 / 撤销的目标工作区：优先标注页当前工作区（_datasetRoot）；
    /// 若尚未打开目录，则弹窗让用户选择一个数据集目录（含 images / labels）。
    /// </summary>
    private string? ResolveNegativeWorkspace()
    {
        if (!string.IsNullOrWhiteSpace(_datasetRoot) && Directory.Exists(_datasetRoot))
            return _datasetRoot;

        var dlg = new OpenFolderDialog
        {
            Title = "选择负样本入库的标注工作区根目录（含 images、labels 文件夹）",
        };
        if (dlg.ShowDialog() != true) return null;

        string root = LabelmeIO.ResolveRoot(dlg.FolderName);
        return Directory.Exists(root) ? root : null;
    }
}
