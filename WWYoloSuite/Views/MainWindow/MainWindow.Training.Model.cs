using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;

namespace WWYoloSuite;

/// <summary>
/// 「配置」页的已有模型检测：
/// 进入配置页时检查 detect/&lt;Name&gt; 下是否已有训练模型（best.pt / last.pt / best.onnx / 推理 yaml），
/// 若有则提示用户「已有」并允许选择用已有模型继续训练，或忽略已有模型从头训练。
/// </summary>
public partial class MainWindow
{
    /// <summary>当前检测到的已有模型信息；null 表示没有已有产物。</summary>
    private ExistingModelInfo? _existingModelInfo;

    /// <summary>用户已就当前 Name 做过选择（避免每次进配置页都重复弹窗）。</summary>
    private string _existingModelAcknowledgedKey = "";

    /// <summary>用户是否选择「用已有模型继续训练」。</summary>
    private bool _continueFromExistingModel;

    /// <summary>选择「继续训练」之前的原始 Model 值，Name 变更后需要还原。</summary>
    private string _modelBeforeExistingChoice = "";

    /// <summary>
    /// 检测 detect/&lt;Name&gt; 下是否已有训练产物。
    /// </summary>
    /// <param name="project">训练输出根目录（Project 输入框）</param>
    /// <param name="name">训练名称（Name 输入框）</param>
    private ExistingModelInfo? DetectExistingModel(string project, string name)
    {
        if (string.IsNullOrWhiteSpace(project) || string.IsNullOrWhiteSpace(name))
            return null;

        string runDir;
        try
        {
            runDir = Path.Combine(project.Trim(), name.Trim());
        }
        catch
        {
            return null;
        }

        if (!Directory.Exists(runDir))
            return null;

        string weightsDir = Path.Combine(runDir, "weights");
        string bestPt = Path.Combine(weightsDir, "best.pt");
        string lastPt = Path.Combine(weightsDir, "last.pt");
        string bestOnnx = Path.Combine(weightsDir, "best.onnx");
        string inferYaml = Path.Combine(runDir, name.Trim() + ".yaml");
        string resultsCsv = Path.Combine(runDir, "results.csv");
        string argsYaml = Path.Combine(runDir, "args.yaml");

        bool hasBest = File.Exists(bestPt);
        bool hasLast = File.Exists(lastPt);
        bool hasOnnx = File.Exists(bestOnnx);
        bool hasYaml = File.Exists(inferYaml);

        // 一个产物都没有 → 不算「已有训练模型」
        if (!hasBest && !hasLast && !hasOnnx && !hasYaml)
            return null;

        return new ExistingModelInfo
        {
            RunDir = runDir,
            BestPt = hasBest ? bestPt : "",
            LastPt = hasLast ? lastPt : "",
            BestOnnx = hasOnnx ? bestOnnx : "",
            InferYaml = hasYaml ? inferYaml : "",
            ResultsCsv = File.Exists(resultsCsv) ? resultsCsv : "",
            TrainedEpochs = CountTrainedEpochs(resultsCsv),
            ConfiguredEpochs = ReadConfiguredEpochs(argsYaml),
            Classes = ReadYamlClasses(inferYaml),
        };
    }

    /// <summary>统计 results.csv 中已完成的 epoch 数（去掉表头）。</summary>
    private static int CountTrainedEpochs(string resultsCsv)
    {
        if (string.IsNullOrEmpty(resultsCsv) || !File.Exists(resultsCsv))
            return 0;
        try
        {
            int lines = File.ReadLines(resultsCsv).Count();
            return Math.Max(0, lines - 1);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>从 args.yaml 读取上次配置的总轮数（读不到返回 0）。</summary>
    private static int ReadConfiguredEpochs(string argsYaml)
    {
        if (string.IsNullOrEmpty(argsYaml) || !File.Exists(argsYaml))
            return 0;
        try
        {
            foreach (string line in File.ReadLines(argsYaml))
            {
                var m = Regex.Match(line, @"^\s*epochs\s*:\s*(\d+)\s*$");
                if (m.Success)
                {
                    return int.TryParse(m.Groups[1].Value, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out int v) ? v : 0;
                }
            }
        }
        catch { /* 读取失败按未知处理 */ }
        return 0;
    }

    /// <summary>从推理 yaml 读取类别列表（读不到返回空）。</summary>
    private static IReadOnlyList<string> ReadYamlClasses(string inferYaml)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(inferYaml) || !File.Exists(inferYaml))
            return list;
        try
        {
            bool inClasses = false;
            foreach (string raw in File.ReadLines(inferYaml))
            {
                string line = raw.TrimEnd();
                if (line.StartsWith("classes:", StringComparison.Ordinal))
                {
                    inClasses = true;
                    continue;
                }
                if (!inClasses) continue;
                if (line.Length == 0) continue;
                if (!line.StartsWith('-'))
                {
                    // 进入下一个键，类别段结束
                    break;
                }
                string v = line[1..].Trim();
                if (v.Length > 0) list.Add(v);
            }
        }
        catch { /* 读取失败按未知处理 */ }
        return list;
    }

    /// <summary>
    /// 进入「配置」页时调用：检查已有模型并按需提示用户。
    /// </summary>
    private void CheckExistingModelOnConfigEnter()
    {
        string project = TrainingProjectTextBox.Text.Trim();
        string name = TrainingNameTextBox.Text.Trim();
        _existingModelInfo = DetectExistingModel(project, name);
        UpdateExistingModelHint();

        if (_existingModelInfo == null || !_existingModelInfo.HasAnyArtifact)
            return;

        // 同一组产物只提示一次，避免反复打扰
        string key = _existingModelInfo.RunDir + "|" +
                    (_existingModelInfo.BestPt.Length > 0 ? _existingModelInfo.BestPt : "-");
        if (key == _existingModelAcknowledgedKey)
            return;
        _existingModelAcknowledgedKey = key;

        var dialog = new ExistingModelWindow(_existingModelInfo) { Owner = this };
        bool? result = dialog.ShowDialog();

        switch (dialog.Choice)
        {
            case ExistingModelWindow.ExistingModelChoice.ContinueWithExisting:
                _continueFromExistingModel = true;
                // 用已有 best.pt 作为基座：把 Model 指向它（先记住原值，便于 Name 变更时还原）
                _modelBeforeExistingChoice = TrainingModelTextBox.Text.Trim();
                TrainingModelTextBox.Text = _existingModelInfo.BestPt;
                AppendLog($"检测到已有训练模型，将以 {_existingModelInfo.BestPt} 为基座继续训练。");
                break;

            case ExistingModelWindow.ExistingModelChoice.TrainFresh:
                _continueFromExistingModel = false;
                _modelBeforeExistingChoice = "";
                AppendLog("已选择忽略已有模型，从头重新训练。");
                break;

            default:
                _continueFromExistingModel = false;
                _modelBeforeExistingChoice = "";
                break;
        }

        // 弹窗处理完后再刷新一次提示条，让「继续训练」状态反映到界面顶部提示上
        UpdateExistingModelHint();
    }

    /// <summary>刷新配置页顶部的「已有模型」状态提示条。</summary>
    private void UpdateExistingModelHint()
    {
        if (ExistingModelHintTextBlock == null) return;

        if (_existingModelInfo == null || !_existingModelInfo.HasAnyArtifact)
        {
            ExistingModelHintTextBlock.Visibility = Visibility.Collapsed;
            return;
        }

        var sb = new System.Text.StringBuilder();
        sb.Append("该名称下已有训练产物：");
        var parts = new List<string>();
        foreach (var (label, _) in _existingModelInfo.Artifacts)
            parts.Add(label);
        sb.Append(string.Join("、", parts));
        sb.Append("。重新训练会覆盖这些文件。");
        if (_continueFromExistingModel)
            sb.Append(" 当前将以已有 best.pt 为基座继续训练。");

        ExistingModelHintTextBlock.Text = sb.ToString();
        ExistingModelHintTextBlock.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 训练开始前把已有的 best.pt 备份一份，避免覆盖后无法回退。
    /// </summary>
    /// <returns>备份文件路径；没有需要备份的旧权重时返回空串。</returns>
    private string BackupExistingWeights(string runDir)
    {
        try
        {
            string bestPt = Path.Combine(runDir, "weights", "best.pt");
            if (!File.Exists(bestPt)) return "";

            string backupDir = Path.Combine(runDir, "weights", "backup");
            Directory.CreateDirectory(backupDir);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string backup = Path.Combine(backupDir, $"best_{stamp}.pt");
            File.Copy(bestPt, backup, overwrite: true);
            return backup;
        }
        catch
        {
            return "";
        }
    }
}
