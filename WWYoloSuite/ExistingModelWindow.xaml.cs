using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WWYoloSuite;

/// <summary>
/// 「已存在训练模型」提示对话框。
/// 进入「配置」页时若 detect/&lt;Name&gt; 下已有训练产物，则弹出本窗口，
/// 让用户选择：用已有模型继续训练，或忽略已有模型从头训练。
/// </summary>
public partial class ExistingModelWindow : Window
{
    /// <summary>用户的选择结果。</summary>
    public enum ExistingModelChoice
    {
        /// <summary>取消，不做任何改动。</summary>
        Cancel,
        /// <summary>用已有 best.pt 作为基座继续训练。</summary>
        ContinueWithExisting,
        /// <summary>忽略已有模型，从头训练。</summary>
        TrainFresh,
    }

    private readonly ExistingModelInfo _info;

    /// <summary>用户选定的结果。</summary>
    public ExistingModelChoice Choice { get; private set; } = ExistingModelChoice.Cancel;

    public ExistingModelWindow(ExistingModelInfo info)
    {
        _info = info;
        InitializeComponent();

        TitleText.Text = $"「{System.IO.Path.GetFileName(info.RunDir)}」下已存在训练模型";
        PathText.Text = info.RunDir;

        // 概要：已训练轮数 / 配置轮数
        var sb = new System.Text.StringBuilder();
        if (info.TrainedEpochs > 0)
        {
            sb.Append($"已训练 {info.TrainedEpochs} 轮");
            if (info.ConfiguredEpochs > 0)
                sb.Append($"，原计划 {info.ConfiguredEpochs} 轮");
        }
        else
        {
            sb.Append("检测到已有训练产物");
        }
        if (info.Classes.Count > 0)
            sb.Append($"；共 {info.Classes.Count} 个类别");
        SummaryText.Text = sb.ToString();

        // 产物明细
        foreach (var (label, path) in info.Artifacts)
        {
            string sizeText = "";
            string timeText = "";
            try
            {
                var fi = new FileInfo(path);
                if (fi.Exists)
                {
                    sizeText = fi.Length >= 1024 * 1024
                        ? $"{fi.Length / 1024.0 / 1024.0:F1} MB"
                        : $"{fi.Length / 1024.0:F0} KB";
                    timeText = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm");
                }
            }
            catch { /* 文件正在写入时忽略 */ }

            var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
            panel.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = new SolidColorBrush(Color.FromRgb(51, 51, 51)),
                FontWeight = FontWeights.SemiBold
            });
            panel.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(sizeText)
                    ? path
                    : $"{path}    {sizeText}    {timeText}",
                Foreground = new SolidColorBrush(Color.FromRgb(120, 120, 120)),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap
            });
            ArtifactPanel.Children.Add(panel);
        }

        // 没有 best.pt 就无法作为基座，只能从头训练
        if (!info.HasTrainedModel)
        {
            ContinueRadio.IsChecked = false;
            ContinueRadio.IsEnabled = false;
            ContinueRadio.Content = "使用已有模型继续训练（未找到 best.pt，无法使用）";
            FreshRadio.IsChecked = true;
        }

        Loaded += (s, e) => ContinueRadio.Focus();
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        Choice = ContinueRadio.IsChecked == true
            ? ExistingModelChoice.ContinueWithExisting
            : ExistingModelChoice.TrainFresh;
        DialogResult = true;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        Choice = ExistingModelChoice.Cancel;
        DialogResult = false;
        Close();
    }

    /// <summary>打开已有模型的输出目录，方便用户查看或备份。</summary>
    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Directory.Exists(_info.RunDir))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = "\"" + _info.RunDir + "\"",
                    UseShellExecute = true
                });
            }
        }
        catch
        {
            MessageBox.Show("无法打开目录：" + _info.RunDir, "提示",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
