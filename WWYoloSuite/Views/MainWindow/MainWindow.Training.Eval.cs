using System.IO;
using System.Windows;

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
    /// M2.4：从训练评估错例跳回标注页并选中该图片。
    /// 先切到标注 Tab（实例化画布/列表控件），再把目录切到图片所属数据集根，
    /// 异步加载文件树；LoadFileTree(selectPath) 完成后自动选中并 ShowImage 载入标注。
    /// </summary>
    public void OpenImageInAnnotation(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            MessageBox.Show(this, "错例图片不存在：" + imagePath, "跳转标注页",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 规范化为绝对路径（worker JSON 可能含混合斜杠），后续选中匹配与状态栏展示都用规范形式
        imagePath = Path.GetFullPath(imagePath);
        string root = ResolveDatasetRootFromImage(imagePath);

        // 先切到标注页，确保 AnnotationCanvas / FileListBox 等控件已实例化
        MainTabControl.SelectedItem = AnnotationTabItem;

        // 等标注 Tab 内容 Loaded 后再切换目录与加载列表，避免控件尚未实例化
        Dispatcher.BeginInvoke(new Action(() =>
        {
            DirectoryTextBox.Text = root;
            SwitchDirectory(root);
            LoadFileTree(selectPath: imagePath);
            StatusTextBlock.Text = "已从评估错例跳转到标注页：" + imagePath;
        }), System.Windows.Threading.DispatcherPriority.Loaded);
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
}
