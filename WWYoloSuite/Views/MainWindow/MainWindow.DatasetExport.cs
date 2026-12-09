using System.IO;
using System.Windows;

namespace WWYoloSuite;

/// <summary>
/// M3.4 数据集导出入口 + M3 导入接线：标注页打开 <see cref="DatasetExportWindow"/>（导入/导出双模式），
/// 复用当前标注工作区根目录、标签管理器与图片扩展名集合。
/// 导入成功后：目标为当前工作区则合并类别并刷新文件树；目标为其他目录则询问是否切换打开。
/// </summary>
public partial class MainWindow
{
    private void OpenDatasetExport_Click(object sender, RoutedEventArgs e)
    {
        // 未打开工作区时也允许开窗：导出模式可在窗内浏览源目录，导入模式可选择任意目标目录。
        string currentRoot = _datasetRoot ?? "";

        var dlg = new DatasetExportWindow(currentRoot, _labelManager.Labels.ToList(), ImageExtensions)
        {
            Owner = this
        };
        dlg.ShowDialog();

        HandleImportedDataset(dlg);
    }

    /// <summary>
    /// 导入窗口关闭后的主窗联动：
    /// 目标 == 当前工作区 → 合并类别到 tag.yaml、刷新标签面板/下拉与文件树；
    /// 目标为其他目录 → 询问是否立即在标注页切换打开该数据集。
    /// </summary>
    private void HandleImportedDataset(DatasetExportWindow dlg)
    {
        if (!dlg.ImportSucceeded || string.IsNullOrWhiteSpace(dlg.LastImportedTargetRoot))
            return;

        string target = LabelmeIO.ResolveRoot(dlg.LastImportedTargetRoot);
        if (string.IsNullOrWhiteSpace(target) || !Directory.Exists(target))
            return;

        bool sameAsCurrent = !string.IsNullOrWhiteSpace(_datasetRoot) &&
            string.Equals(
                Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(_datasetRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);

        if (sameAsCurrent)
        {
            int added = _labelManager.Import(dlg.LastImportedCategories);
            RefreshLabelPanel();
            RefreshLabelCombo();
            LoadFileTree();

            StatusTextBlock.Text = added > 0
                ? $"已导入 {dlg.LastImportedCategories.Count} 个类别（新增 {added} 个），文件列表已刷新。"
                : $"已导入 {dlg.LastImportedCategories.Count} 个类别（均已存在），文件列表已刷新。";
            return;
        }

        var choice = MessageBox.Show(this,
            $"数据集已导入到：\n{target}\n\n是否立即在标注页打开该数据集？",
            "导入完成", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (choice == MessageBoxResult.Yes)
            SwitchDirectory(target);
    }
}
