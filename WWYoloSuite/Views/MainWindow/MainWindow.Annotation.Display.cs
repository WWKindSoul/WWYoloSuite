using System.Windows;

namespace WWYoloSuite;

/// <summary>
/// M6.1 标注画布显示开关：半透明填充（对应 X-AnyLabeling 的 show_masks）
/// 与对象内置信度（对应 show_scores，分数并入框上方标签条）。
/// 开关状态持久化到 AppSettings，切换后全量重绘。
/// </summary>
public partial class MainWindow
{
    /// <summary>是否以半透明填充显示所有形状（M6.1，持久化到 AppSettings）。</summary>
    private bool _showMasks = true;

    /// <summary>是否在标签条中显示模型置信度（M6.1，持久化到 AppSettings）。</summary>
    private bool _showScores = true;

    /// <summary>工具栏「半透明填充」开关：切换填充显示并保存偏好。</summary>
    private void ShowMasksToggle_Click(object sender, RoutedEventArgs e)
    {
        _showMasks = ShowMasksToggle.IsChecked == true;
        _settings.AnnotationShowMasks = _showMasks;
        _settings.Save();
        RenderAnnotations();
        StatusTextBlock.Text = _showMasks ? "已开启半透明填充" : "已关闭半透明填充（未选中形状仅显示线框）";
    }

    /// <summary>工具栏「置信度」开关：切换标签条中的置信度文本并保存偏好。</summary>
    private void ShowScoresToggle_Click(object sender, RoutedEventArgs e)
    {
        _showScores = ShowScoresToggle.IsChecked == true;
        _settings.AnnotationShowScores = _showScores;
        _settings.Save();
        RenderAnnotations();
        StatusTextBlock.Text = _showScores ? "已开启标签内置信度显示" : "已关闭置信度显示";
    }
}
