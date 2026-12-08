using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace WWYoloSuite;

/// <summary>
/// M3.3 数据体检入口与跳转桥接：
/// 标注页打开 <see cref="DatasetHealthWindow"/>，体检问题行经
/// <see cref="OpenImageInAnnotationFromHealth"/> 跳回标注页（不画误报高亮，保持当前目录）。
/// </summary>
public partial class MainWindow
{
    private void OpenDatasetHealth_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_datasetRoot) || !Directory.Exists(_datasetRoot))
        {
            MessageBox.Show(this, "请先在标注页打开数据集目录（含 images 文件夹），再进行数据体检。",
                "数据体检", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var labels = _labelManager.Labels.ToList();
        var dlg = new DatasetHealthWindow(_datasetRoot, labels, ImageExtensions) { Owner = this };
        dlg.OpenImageRequested = OpenImageInAnnotationFromHealth;
        dlg.ShowDialog();
    }

    /// <summary>
    /// 从数据体检跳回标注页打开指定图片（体检不是模型错例，不需要红框高亮）。
    /// 复用 M2.4 的 <see cref="FindCurrentFileRow"/> 定位策略：当前列表命中即选中打开并保持目录；
    /// 未命中且已绑定目录时由用户决定是否切换；全新启动未绑定目录时兜底切到图片所属数据集根。
    /// </summary>
    public void OpenImageInAnnotationFromHealth(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            MessageBox.Show(this, "图片不存在：" + imagePath, "跳转标注页",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string fullPath = Path.GetFullPath(imagePath);
        string targetName = Path.GetFileName(fullPath);

        MainTabControl.SelectedItem = AnnotationTabItem;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            FileTreeRow? target = FindCurrentFileRow(fullPath, targetName);
            if (target != null)
            {
                bool alreadySelected = ReferenceEquals(FileListBox.SelectedItem, target);
                FileListBox.SelectedItem = target;
                FileListBox.ScrollIntoView(target);
                if (alreadySelected)
                    ShowImage(target);

                StatusTextBlock.Text = "已从数据体检跳转到标注页：" + target.FullPath;
                return;
            }

            bool noWorkspace = string.IsNullOrWhiteSpace(_datasetRoot) || !Directory.Exists(_datasetRoot);
            if (noWorkspace)
            {
                string root = ResolveDatasetRootFromImage(fullPath);
                SwitchToDatasetAndOpenPlain(root, fullPath);
                return;
            }

            var answer = MessageBox.Show(this,
                $"当前标注目录「{_datasetRoot}」中未找到图片：\n{targetName}\n\n是否切换到图片所在目录打开？",
                "跳转标注页", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Yes)
            {
                string root = ResolveDatasetRootFromImage(fullPath);
                SwitchToDatasetAndOpenPlain(root, fullPath);
            }
            else
            {
                StatusTextBlock.Text = "当前标注目录未找到该图片，已保持目录不变：" + targetName;
            }
        }), DispatcherPriority.Loaded);
    }

    /// <summary>无高亮兜底：切到图片所属数据集根并加载文件树（体检跳转不需要误报红框）。</summary>
    private void SwitchToDatasetAndOpenPlain(string root, string imagePath)
    {
        DirectoryTextBox.Text = root;
        SwitchDirectory(root);
        LoadFileTree(selectPath: imagePath);
        StatusTextBlock.Text = "已从数据体检跳转到标注页：" + imagePath;
    }
}
