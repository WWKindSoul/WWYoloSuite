using System.IO;
using System.Windows;

namespace WWYoloSuite;

/// <summary>
/// M3.4 数据集导出入口：标注页打开 <see cref="DatasetExportWindow"/>，
/// 复用当前标注工作区根目录、标签管理器与图片扩展名集合。
/// </summary>
public partial class MainWindow
{
    private void OpenDatasetExport_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_datasetRoot) || !Directory.Exists(_datasetRoot))
        {
            MessageBox.Show(this, "请先在标注页打开数据集目录（含 images 文件夹），再导出数据集。",
                "导出数据集", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new DatasetExportWindow(_datasetRoot, _labelManager.Labels.ToList(), ImageExtensions)
        {
            Owner = this
        };
        dlg.ShowDialog();
    }
}
