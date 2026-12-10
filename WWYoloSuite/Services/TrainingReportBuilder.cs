using System.Globalization;
using System.IO;
using System.Text;
using WWYoloSuite.Models;
using WWYoloSuite.Services;

namespace WWYoloSuite;

/// <summary>
/// 训练报告生成（M2.3）：汇总 results.csv 曲线摘要、best.pt 离线验证结果（eval_result.json）、
/// args.yaml 训练参数与数据集统计，在 runDir\report\training-report.md 产出 Markdown 报告。
/// 训练完成时由 FinalizeTraining 自动调用；评估窗也提供手动入口为历史 run 重新生成。
/// </summary>
public static class TrainingReportBuilder
{
    private static readonly string[] KeyArgs =
    {
        "model", "data", "epochs", "batch", "imgsz", "device", "optimizer",
        "lr0", "lrf", "momentum", "weight_decay", "warmup_epochs", "patience",
        "amp", "close_mosaic", "cos_lr", "seed", "workers", "single_cls", "rect", "cache",
    };

    /// <summary>
    /// 生成报告文件，返回报告绝对路径；失败时抛出异常由调用方记录/提示。
    /// </summary>
    public static string Build(string runDir)
    {
        if (string.IsNullOrWhiteSpace(runDir) || !Directory.Exists(runDir))
            throw new DirectoryNotFoundException("训练输出目录不存在：" + runDir);

        string reportDir = Path.Combine(runDir, "report");
        Directory.CreateDirectory(reportDir);
        string reportPath = Path.Combine(reportDir, "training-report.md");

        // ① 训练曲线摘要
        TrainingRunSummary? summary = null;
        string csvPath = Path.Combine(runDir, "results.csv");
        if (File.Exists(csvPath))
            summary = ResultsCsvReader.Read(csvPath);

        // ② 离线验证结果（M2.2）
        TrainingEvalResult? eval = TrainingEvaluator.LoadExistingResult(runDir);

        // ③ 训练参数
        Dictionary<string, string> args = ParseArgsYaml(Path.Combine(runDir, "args.yaml"));

        // ④ 数据集统计
        int trainImages = CountImages(Path.Combine(runDir, "dataset", "images", "train"));
        int valImages = CountImages(Path.Combine(runDir, "dataset", "images", "val"));
        List<string> classNames = ParseDataYamlNames(Path.Combine(runDir, "dataset", "data.yaml"));

        string runName = Path.GetFileName(runDir.TrimEnd('\\', '/'));
        var sb = new StringBuilder();

        sb.AppendLine($"# 训练报告 · {runName}");
        sb.AppendLine();
        sb.AppendLine($"> 由 WWYoloSuite 自动生成于 {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"> 训练输出目录：`{runDir}`");
        sb.AppendLine();

        AppendOverview(sb, summary, trainImages, valImages, classNames, args);
        AppendCurves(sb, runDir, reportDir);
        AppendEvaluation(sb, eval, reportDir);
        AppendConfig(sb, args);
        AppendConclusion(sb, summary, eval);

        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine("*本报告由 WWYoloSuite 训练评估模块自动生成；可在「训练评估」窗口重新生成。*");

        File.WriteAllText(reportPath, sb.ToString(), new UTF8Encoding(false));
        return reportPath;
    }

    private static void AppendOverview(StringBuilder sb, TrainingRunSummary? s,
        int trainImages, int valImages, List<string> classNames, Dictionary<string, string> args)
    {
        sb.AppendLine("## 一、训练概览");
        sb.AppendLine();
        sb.AppendLine("| 指标 | 数值 |");
        sb.AppendLine("|---|---|");

        if (s != null && s.EpochCount > 0)
        {
            sb.AppendLine($"| 训练轮次 | {s.EpochCount} |");
            sb.AppendLine($"| 最佳 mAP50 | {Pct(s.BestMap50)}（第 {s.BestEpochMap50?.ToString(CultureInfo.InvariantCulture) ?? "—"} 轮） |");
            sb.AppendLine($"| 最佳 mAP50-95 | {Pct(s.BestMap5095)}（第 {s.BestEpochMap5095?.ToString(CultureInfo.InvariantCulture) ?? "—"} 轮） |");
            sb.AppendLine($"| 末轮 mAP50 | {Pct(s.LastMap50)} |");
            sb.AppendLine($"| 末轮 mAP50-95 | {Pct(s.LastMap5095)} |");
            sb.AppendLine($"| 末轮 train/box_loss | {F4(s.LastTrainBoxLoss)} |");
        }
        else
        {
            sb.AppendLine("| 训练轮次 | 未找到 results.csv 或内容为空 |");
        }

        sb.AppendLine($"| 训练集图片 | {trainImages} 张 |");
        sb.AppendLine($"| 验证集图片 | {valImages} 张 |");
        sb.AppendLine($"| 类别数 | {classNames.Count} |");
        if (args.TryGetValue("model", out var model))
            sb.AppendLine($"| 起始模型 | `{model}` |");
        if (args.TryGetValue("data", out var data))
            sb.AppendLine($"| 数据集配置 | `{data}` |");
        sb.AppendLine();

        if (classNames.Count > 0)
        {
            sb.AppendLine("**类别清单**：" + string.Join("、", classNames.Select((n, i) => $"{i}:{n}")));
            sb.AppendLine();
        }
    }

    private static void AppendCurves(StringBuilder sb, string runDir, string reportDir)
    {
        sb.AppendLine("## 二、训练曲线");
        sb.AppendLine();

        var images = new (string File, string Caption)[]
        {
            ("results.png", "训练总览（loss / mAP 曲线）"),
            ("BoxPR_curve.png", "Precision-Recall 曲线"),
            ("BoxF1_curve.png", "F1 曲线"),
            ("BoxP_curve.png", "Precision 曲线"),
            ("BoxR_curve.png", "Recall 曲线"),
            ("confusion_matrix.png", "训练末轮混淆矩阵"),
        };

        bool any = false;
        foreach (var (file, caption) in images)
        {
            string abs = Path.Combine(runDir, file);
            string? rel = RelativeImage(reportDir, abs);
            if (rel == null) continue;
            any = true;
            sb.AppendLine($"**{caption}**");
            sb.AppendLine();
            sb.AppendLine($"![{caption}]({rel})");
            sb.AppendLine();
        }

        if (!any)
            sb.AppendLine("未找到训练曲线图片（results.png / BoxPR_curve.png 等）。");
        sb.AppendLine();
    }

    private static void AppendEvaluation(StringBuilder sb, TrainingEvalResult? eval, string reportDir)
    {
        sb.AppendLine("## 三、离线验证（best.pt）");
        sb.AppendLine();

        if (eval is not { Ok: true })
        {
            sb.AppendLine("未找到有效的 `eval/eval_result.json`。可在「训练评估 → 验证评估」页用 best.pt 运行离线验证后，重新生成本报告。");
            sb.AppendLine();
            return;
        }

        sb.AppendLine("| 指标 | 数值 |");
        sb.AppendLine("|---|---|");
        sb.AppendLine($"| Precision | {Pct(eval.Precision)} |");
        sb.AppendLine($"| Recall | {Pct(eval.Recall)} |");
        sb.AppendLine($"| mAP50 | {Pct(eval.Map50)} |");
        sb.AppendLine($"| mAP50-95 | {Pct(eval.Map5095)} |");
        if (string.Equals(eval.Task, TrainingTaskDetector.Segment, StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine($"| Mask Precision | {Pct(eval.SegPrecision)} |");
            sb.AppendLine($"| Mask Recall | {Pct(eval.SegRecall)} |");
            sb.AppendLine($"| Mask mAP50 | {Pct(eval.SegMap50)} |");
            sb.AppendLine($"| Mask mAP50-95 | {Pct(eval.SegMap5095)} |");
        }
        sb.AppendLine();

        string? cmRel = RelativeImage(reportDir, eval.ConfusionMatrixPath ?? "");
        if (cmRel != null)
        {
            sb.AppendLine("**混淆矩阵**");
            sb.AppendLine();
            sb.AppendLine($"![混淆矩阵]({cmRel})");
            sb.AppendLine();
        }

        if (eval.Classes.Count > 0)
        {
            sb.AppendLine("**逐类指标**");
            sb.AppendLine();
            bool seg = string.Equals(eval.Task, TrainingTaskDetector.Segment, StringComparison.OrdinalIgnoreCase);
            if (seg)
            {
                sb.AppendLine("| 类别 | Precision | Recall | mAP50 | mAP50-95 | Mask mAP50 | Mask mAP50-95 |");
                sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|");
                foreach (var c in eval.Classes)
                {
                    sb.AppendLine($"| {c.Index}:{c.Name} | {F3(c.Precision)} | {F3(c.Recall)} | {F3(c.Map50)} | {F3(c.Map5095)} | {F3(c.SegMap50)} | {F3(c.SegMap5095)} |");
                }
            }
            else
            {
                sb.AppendLine("| 类别 | Precision | Recall | mAP50 | mAP50-95 |");
                sb.AppendLine("|---|---:|---:|---:|---:|");
                foreach (var c in eval.Classes)
                {
                    sb.AppendLine($"| {c.Index}:{c.Name} | {F3(c.Precision)} | {F3(c.Recall)} | {F3(c.Map50)} | {F3(c.Map5095)} |");
                }
            }
            sb.AppendLine();
        }
    }

    private static void AppendConfig(StringBuilder sb, Dictionary<string, string> args)
    {
        sb.AppendLine("## 四、训练配置（args.yaml）");
        sb.AppendLine();

        if (args.Count == 0)
        {
            sb.AppendLine("未找到 args.yaml。");
            sb.AppendLine();
            return;
        }

        sb.AppendLine("| 参数 | 值 |");
        sb.AppendLine("|---|---|");
        foreach (string key in KeyArgs)
        {
            if (args.TryGetValue(key, out var val))
                sb.AppendLine($"| {key} | `{val.Replace("|", "\\|")}` |");
        }
        sb.AppendLine();
    }

    private static void AppendConclusion(StringBuilder sb, TrainingRunSummary? s, TrainingEvalResult? eval)
    {
        sb.AppendLine("## 五、自动结论与建议");
        sb.AppendLine();

        var tips = new List<string>();

        if (s is { EpochCount: > 0 })
        {
            if (s.BestMap5095.HasValue && s.LastMap5095.HasValue && s.BestEpochMap5095.HasValue)
            {
                double gap = s.BestMap5095.Value - s.LastMap5095.Value;
                if (gap > 0.02)
                    tips.Add($"最佳 mAP50-95 为 {Pct(s.BestMap5095)}（第 {s.BestEpochMap5095.Value} 轮），高于末轮 {Pct(s.LastMap5095)} 约 {gap * 100:F1} 个百分点，后期可能波动或过拟合，部署优先选用 best.pt。");
                else
                    tips.Add($"末轮 mAP50-95（{Pct(s.LastMap5095)}）与最佳（{Pct(s.BestMap5095)}）接近，训练收敛稳定。");
            }

            if (s.Epochs.Count >= 2)
            {
                double? first = s.Epochs[0].TrainBoxLoss;
                double? last = s.Epochs[^1].TrainBoxLoss;
                if (first.HasValue && last.HasValue && first.Value > 0)
                {
                    double drop = (first.Value - last.Value) / first.Value;
                    if (drop > 0.1)
                        tips.Add($"train/box_loss 从首轮 {first.Value:F3} 降至末轮 {last.Value:F3}（下降 {drop * 100:F0}%），损失收敛正常。");
                }
            }
        }

        if (eval is { Ok: true } && eval.Classes.Count > 0)
        {
            var weak = eval.Classes
                .Where(c => c.Map5095.HasValue)
                .OrderBy(c => c.Map5095)
                .Take(3)
                .ToList();
            if (weak.Count > 0)
                tips.Add("mAP50-95 较低的类别：" + string.Join("、", weak.Select(c => $"{c.Name}（{Pct(c.Map5095)}）")) + "，建议补充该类标注或核对标注质量。");
        }
        else
        {
            tips.Add("尚未运行 best.pt 离线验证；建议在「训练评估 → 验证评估」页运行后重新生成报告，以获得逐类指标与混淆矩阵。");
        }

        if (tips.Count == 0)
            tips.Add("各项指标未见明显异常，可结合混淆矩阵与错例分析进一步优化。");

        foreach (var t in tips)
            sb.AppendLine($"- {t}");
        sb.AppendLine();
    }

    private static Dictionary<string, string> ParseArgsYaml(string path)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return dict;

        foreach (string raw in File.ReadAllLines(path))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string key = line[..colon].Trim();
            string val = line[(colon + 1)..].Trim().Trim('"', '\'');
            if (key.Length > 0) dict[key] = val;
        }
        return dict;
    }

    private static List<string> ParseDataYamlNames(string path)
    {
        var names = new List<string>();
        if (!File.Exists(path)) return names;

        bool inNames = false;
        foreach (string raw in File.ReadAllLines(path))
        {
            string line = raw.TrimEnd();
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            if (trimmed.StartsWith("names:", StringComparison.OrdinalIgnoreCase))
            {
                inNames = true;
                // 行内形式 names: [a, b]
                int bracket = trimmed.IndexOf('[');
                if (bracket >= 0 && trimmed.EndsWith(']'))
                {
                    string inner = trimmed[(bracket + 1)..^1];
                    names.AddRange(inner.Split(',').Select(x => x.Trim().Trim('"', '\'')).Where(x => x.Length > 0));
                    inNames = false;
                }
                continue;
            }

            if (inNames)
            {
                // 顶层新键（无缩进）结束 names 块
                if (!char.IsWhiteSpace(line[0]))
                {
                    inNames = false;
                    continue;
                }
                int colon = trimmed.IndexOf(':');
                if (colon > 0)
                {
                    string val = trimmed[(colon + 1)..].Trim().Trim('"', '\'');
                    if (val.Length > 0) names.Add(val);
                }
            }
        }
        return names;
    }

    private static int CountImages(string dir)
    {
        if (!Directory.Exists(dir)) return 0;
        string[] exts = { ".jpg", ".jpeg", ".png", ".bmp", ".webp" };
        try
        {
            return Directory.EnumerateFiles(dir).Count(f => exts.Contains(Path.GetExtension(f).ToLowerInvariant()));
        }
        catch
        {
            return 0;
        }
    }

    private static string? RelativeImage(string reportDir, string absPath)
    {
        if (string.IsNullOrWhiteSpace(absPath) || !File.Exists(absPath)) return null;
        try
        {
            return Path.GetRelativePath(reportDir, absPath).Replace('\\', '/');
        }
        catch
        {
            return absPath.Replace('\\', '/');
        }
    }

    private static string Pct(double? v)
        => v.HasValue ? (v.Value * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%" : "—";

    private static string F3(double? v)
        => v.HasValue ? v.Value.ToString("0.000", CultureInfo.InvariantCulture) : "—";

    private static string F4(double? v)
        => v.HasValue ? v.Value.ToString("0.0000", CultureInfo.InvariantCulture) : "—";
}
