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
}
