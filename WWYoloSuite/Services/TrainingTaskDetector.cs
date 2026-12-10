using System.IO;

namespace WWYoloSuite;

/// <summary>
/// 推断训练 run 的任务类型（detect / segment / obb）。
/// 优先读 runDir/args.yaml 的 task 字段；回退 results.csv 表头是否含 (M) mask 列判定 segment；
/// 仍无法判定时回退 detect。纯静态、无 WPF 依赖，便于自检工程链接。
/// </summary>
public static class TrainingTaskDetector
{
    public const string Detect = "detect";
    public const string Segment = "segment";
    public const string Obb = "obb";

    /// <summary>推断任务类型；runDir 与 csvPath 均可为空，此时回退 detect。</summary>
    public static string Resolve(string? runDir, string? csvPath = null)
    {
        // ① args.yaml 的 task 字段最可靠（Ultralytics 训练时写入 detect/segment/obb）
        if (!string.IsNullOrWhiteSpace(runDir) && Directory.Exists(runDir))
        {
            string argsPath = Path.Combine(runDir, "args.yaml");
            if (File.Exists(argsPath))
            {
                foreach (string raw in File.ReadAllLines(argsPath))
                {
                    string line = raw.Trim();
                    if (!line.StartsWith("task:", StringComparison.OrdinalIgnoreCase)) continue;
                    string val = line.Substring(5).Trim().Trim('"', '\'').ToLowerInvariant();
                    if (val is Detect or Segment or Obb) return val;
                }
            }
        }

        // ② 回退：results.csv 表头含 (M) mask 指标列 → segment
        string? csv = csvPath;
        if (string.IsNullOrWhiteSpace(csv) && !string.IsNullOrWhiteSpace(runDir))
            csv = Path.Combine(runDir, "results.csv");
        if (!string.IsNullOrWhiteSpace(csv) && File.Exists(csv))
        {
            try
            {
                using var fs = new FileStream(csv, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs, detectEncodingFromByteOrderMarks: true);
                string? header = sr.ReadLine();
                if (!string.IsNullOrEmpty(header) &&
                    header.Contains("(M)", StringComparison.OrdinalIgnoreCase))
                    return Segment;
            }
            catch
            {
                // 表头读取失败时忽略，回退 detect
            }
        }

        return Detect;
    }

    /// <summary>任务类型的中文展示名。</summary>
    public static string DisplayName(string? task) => task switch
    {
        Segment => "分割 Segment",
        Obb => "旋转框 OBB",
        _ => "检测 Detect",
    };
}
