using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace WWYoloSuite;

/// <summary>体检问题类型（M3.2）。</summary>
internal enum DatasetIssueType
{
    /// <summary>有图片但没有有效标注（无 JSON 或 shapes 为空；可能是合法负样本）。</summary>
    EmptyAnnotation,

    /// <summary>存在 LabelMe JSON 但找不到对应图片（孤儿标注）。</summary>
    MissingImage,

    /// <summary>标注框坐标超出图片范围。</summary>
    OutOfBounds,

    /// <summary>多张图片字节完全相同（SHA256 一致，训练/验证泄漏风险）。</summary>
    DuplicateImage,

    /// <summary>类别零样本或最大/最小类比值过大（类别不平衡）。</summary>
    ClassImbalance,

    /// <summary>标注里出现未登记到 tag.yaml 的标签（导出 YOLO 时会被跳过）。</summary>
    UnmappedLabel,

    /// <summary>图片尚未标记为已通过审核（checked!=true）；审核流程提示，非数据错误（M4.4c）。</summary>
    PendingReview
}

internal enum IssueSeverity
{
    Error,
    Warning,
    Info
}

/// <summary>一条体检问题；<see cref="ImagePath"/> 定位到具体图片或标注文件。</summary>
internal sealed class DatasetIssue
{
    public DatasetIssueType Type { get; set; }
    public IssueSeverity Severity { get; set; }
    public string ImagePath { get; set; } = "";
    public string ImageName { get; set; } = "";
    public string Detail { get; set; } = "";
    public string? Suggestion { get; set; }
}

/// <summary>数据集体检报告（M3.2）。</summary>
internal sealed class DatasetHealthReport
{
    public bool Success { get; set; }
    public string DatasetRoot { get; set; } = "";
    public int ImageCount { get; set; }
    public int AnnotatedImageCount { get; set; }
    public int EmptyImageCount { get; set; }

    /// <summary>已标记为审核通过（LabelMe checked=true）的图片数（M4.4c）。</summary>
    public int ApprovedImageCount { get; set; }

    /// <summary>未验收图片数（含无 JSON 的未标注/负样本，M4.4c/M8）。</summary>
    public int PendingReviewCount { get; set; }

    /// <summary>被标记为不合格（checked="failed"）的图片数（M8）。</summary>
    public int FailedReviewCount { get; set; }

    public int OrphanAnnotationCount { get; set; }
    public int OutOfBoundsCount { get; set; }
    public int DuplicateGroupCount { get; set; }
    public int DuplicateImageCount { get; set; }

    /// <summary>标签名 → 标注框数量（仅统计有框图片）。</summary>
    public Dictionary<string, int> ClassCounts { get; set; } = new(StringComparer.Ordinal);

    public List<DatasetIssue> Issues { get; set; } = new();
    public string Message { get; set; } = "";
}

/// <summary>体检阈值选项；不平衡比值为待真实数据集校准的参数，默认值仅作起点。</summary>
internal sealed class HealthCheckOptions
{
    /// <summary>最大非零类框数 / 最小非零类框数 超过该比值时告警（&lt;=0 关闭比值检查）。</summary>
    public double ClassImbalanceRatio { get; set; } = 10.0;

    public bool CheckDuplicates { get; set; } = true;
    public bool CheckOutOfBounds { get; set; } = true;
    public bool CheckClassBalance { get; set; } = true;
}

/// <summary>
/// 数据集体检（M3.2）：只读扫描 images 目录，输出可定位到具体文件的问题清单。
/// 不修改、不删除任何数据集文件；空标注按 Info 处理（M2.5 负样本是合法的空标注）。
/// </summary>
internal static class DatasetHealthChecker
{
    /// <summary>坐标越界判定容差（像素），吸收 LabelMe 两位小数舍入误差。</summary>
    private const double BoundsEpsilon = 0.01;

    public static DatasetHealthReport Check(string datasetRoot, IReadOnlyList<string>? labels,
                                            IReadOnlyList<string> imageExtensions,
                                            HealthCheckOptions? options = null,
                                            IProgress<string>? progress = null,
                                            CancellationToken ct = default)
    {
        var report = new DatasetHealthReport { DatasetRoot = datasetRoot ?? "" };
        options ??= new HealthCheckOptions();
        labels ??= Array.Empty<string>();
        imageExtensions ??= new[] { ".jpg", ".jpeg", ".png", ".bmp", ".webp" };

        string imagesDir = LabelmeIO.GetImagesDirectory(datasetRoot ?? "");
        if (!Directory.Exists(imagesDir))
        {
            report.Message = $"图片目录不存在：{imagesDir}";
            return report;
        }

        var images = LabelmeIO.EnumerateImages(imagesDir, imageExtensions);
        report.ImageCount = images.Count;
        if (images.Count == 0)
        {
            report.Success = true;
            report.Message = "images 目录下没有图片";
            return report;
        }

        var issues = new List<DatasetIssue>();
        var classCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var reportedUnmapped = new HashSet<string>(StringComparer.Ordinal);
        var pendingSampleNames = new List<string>();

        // 1. 逐图：空标注 / 越界 / 类别计数 / 未登记标签 / 审核状态
        foreach (string imagePath in images)
        {
            ct.ThrowIfCancellationRequested();
            string imageName = Path.GetFileName(imagePath);
            string jsonPath = LabelmeIO.GetLabelmePath(imagePath, datasetRoot);
            bool jsonExists = File.Exists(jsonPath);
            List<AnnotationShape> shapes = jsonExists
                ? LabelmeIO.LoadLabelme(imagePath, datasetRoot)
                : new List<AnnotationShape>();

            // 审核状态（M8 三态）：合格 approved / 不合格 failed / 未验收 pending
            string reviewStatus = LabelmeIO.GetReviewStatus(imagePath, datasetRoot);
            if (reviewStatus == LabelmeIO.ReviewApproved)
                report.ApprovedImageCount++;
            else if (reviewStatus == LabelmeIO.ReviewFailed)
                report.FailedReviewCount++;
            else if (pendingSampleNames.Count < 10)
                pendingSampleNames.Add(imageName);

            if (shapes.Count == 0)
            {
                report.EmptyImageCount++;
                issues.Add(new DatasetIssue
                {
                    Type = DatasetIssueType.EmptyAnnotation,
                    Severity = IssueSeverity.Info,
                    ImagePath = imagePath,
                    ImageName = imageName,
                    Detail = jsonExists
                        ? "标注文件 shapes 为空（可能是有意导入的无目标负样本）"
                        : "缺少 LabelMe 标注文件（未标注图片或负样本）",
                    Suggestion = "若为无目标负样本可忽略；否则请在标注页补标"
                });
                continue;
            }

            report.AnnotatedImageCount++;

            foreach (var shape in shapes)
            {
                if (string.IsNullOrWhiteSpace(shape.Label)) continue;
                classCounts.TryGetValue(shape.Label, out int c);
                classCounts[shape.Label] = c + 1;

                if (labels.Count > 0 &&
                    !labels.Contains(shape.Label, StringComparer.Ordinal) &&
                    reportedUnmapped.Add(shape.Label))
                {
                    issues.Add(new DatasetIssue
                    {
                        Type = DatasetIssueType.UnmappedLabel,
                        Severity = IssueSeverity.Warning,
                        ImagePath = imagePath,
                        ImageName = imageName,
                        Detail = $"标签「{shape.Label}」未登记到 tag.yaml，导出 YOLO 时该标签的框会被跳过",
                        Suggestion = "在标注页标签面板登记该类别，或导出前确认是否保留"
                    });
                }
            }

            if (options.CheckOutOfBounds &&
                LabelmeIO.TryReadLabelmeImageSize(imagePath, datasetRoot, out int w, out int h) && w > 0 && h > 0)
            {
                var bad = new List<string>();
                foreach (var s in shapes)
                {
                    if (s.X < -BoundsEpsilon || s.Y < -BoundsEpsilon ||
                        s.Right > w + BoundsEpsilon || s.Bottom > h + BoundsEpsilon)
                    {
                        bad.Add($"{s.Label}({s.X:0.##},{s.Y:0.##},{s.Right:0.##},{s.Bottom:0.##})");
                    }
                }

                if (bad.Count > 0)
                {
                    report.OutOfBoundsCount++;
                    issues.Add(new DatasetIssue
                    {
                        Type = DatasetIssueType.OutOfBounds,
                        Severity = IssueSeverity.Error,
                        ImagePath = imagePath,
                        ImageName = imageName,
                        Detail = $"有 {bad.Count} 个框超出图片 {w}×{h} 范围：{string.Join("；", bad.Take(3))}",
                        Suggestion = "在标注页把框拖回画面内，或检查图片尺寸/坐标是否匹配"
                    });
                }
            }
        }

        // 1.5 审核进度汇总（M8 三态）：未验收 / 不合格合并为一条提示，避免逐图刷屏
        report.PendingReviewCount = report.ImageCount - report.ApprovedImageCount - report.FailedReviewCount;
        if (report.PendingReviewCount > 0 || report.FailedReviewCount > 0)
        {
            issues.Add(new DatasetIssue
            {
                Type = DatasetIssueType.PendingReview,
                Severity = report.FailedReviewCount > 0 ? IssueSeverity.Warning : IssueSeverity.Info,
                ImagePath = "",
                ImageName = "审核进度",
                Detail = $"合格 {report.ApprovedImageCount} 张、不合格 {report.FailedReviewCount} 张、未验收 {report.PendingReviewCount} 张；未验收示例：{string.Join("、", pendingSampleNames)}{(report.PendingReviewCount > pendingSampleNames.Count ? " 等" : "")}",
                Suggestion = "在标注页用左侧审核筛选逐张检查，点工具栏单选组设置「合格 / 不合格 / 未验收」；导出时可勾选「仅导出合格」"
            });
        }

        // 2. 孤儿标注：有 JSON 但无对应图片
        var extSet = new HashSet<string>(imageExtensions, StringComparer.OrdinalIgnoreCase);
        foreach (string jsonPath in Directory.EnumerateFiles(imagesDir, "*.json", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            string stem = Path.GetFileNameWithoutExtension(jsonPath);
            string? dir = Path.GetDirectoryName(jsonPath);
            if (string.IsNullOrEmpty(dir)) continue;

            bool hasImage = extSet.Any(ext => File.Exists(Path.Combine(dir, stem + ext)));
            if (!hasImage)
            {
                report.OrphanAnnotationCount++;
                issues.Add(new DatasetIssue
                {
                    Type = DatasetIssueType.MissingImage,
                    Severity = IssueSeverity.Error,
                    ImagePath = jsonPath,
                    ImageName = Path.GetFileName(jsonPath),
                    Detail = "标注文件存在，但同目录找不到对应图片（扩展名：" + string.Join("/", extSet) + "）",
                    Suggestion = "恢复对应图片，或删除该孤儿标注文件"
                });
            }
        }

        // 3. 重复图片：SHA256 字节哈希分组
        if (options.CheckDuplicates)
        {
            var hashToPaths = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (string imagePath in images)
            {
                ct.ThrowIfCancellationRequested();
                string hash = ComputeSha256(imagePath);
                if (!hashToPaths.TryGetValue(hash, out var list))
                {
                    list = new List<string>();
                    hashToPaths[hash] = list;
                }
                list.Add(imagePath);
            }

            foreach (var kv in hashToPaths.Where(k => k.Value.Count > 1))
            {
                report.DuplicateGroupCount++;
                report.DuplicateImageCount += kv.Value.Count - 1;
                var paths = kv.Value;
                issues.Add(new DatasetIssue
                {
                    Type = DatasetIssueType.DuplicateImage,
                    Severity = IssueSeverity.Warning,
                    ImagePath = paths[0],
                    ImageName = Path.GetFileName(paths[0]),
                    Detail = $"重复图片（SHA256 相同，共 {paths.Count} 张）：{string.Join("、", paths.Select(Path.GetFileName))}",
                    Suggestion = "重复图片会造成 train/val 数据泄漏，建议只保留一张"
                });
            }
        }

        // 4. 类别不平衡 / 零样本
        if (options.CheckClassBalance && labels.Count > 0)
        {
            foreach (string label in labels)
            {
                int count = classCounts.TryGetValue(label, out int c) ? c : 0;
                if (count == 0)
                {
                    issues.Add(new DatasetIssue
                    {
                        Type = DatasetIssueType.ClassImbalance,
                        Severity = IssueSeverity.Warning,
                        ImagePath = images[0],
                        ImageName = label,
                        Detail = $"类别「{label}」在数据集中没有任何标注框（零样本）",
                        Suggestion = "补充该类别标注，或在训练配置中移除该类别"
                    });
                }
            }

            var nonzero = classCounts.Where(kv => labels.Contains(kv.Key, StringComparer.Ordinal) && kv.Value > 0)
                                    .Select(kv => kv.Value).ToList();
            if (nonzero.Count >= 2 && options.ClassImbalanceRatio > 0)
            {
                int max = nonzero.Max();
                int min = nonzero.Min();
                if (min > 0 && (double)max / min > options.ClassImbalanceRatio)
                {
                    string maxLabel = classCounts.First(kv => kv.Value == max).Key;
                    string minLabel = classCounts.First(kv => kv.Value == min).Key;
                    issues.Add(new DatasetIssue
                    {
                        Type = DatasetIssueType.ClassImbalance,
                        Severity = IssueSeverity.Warning,
                        ImagePath = "",
                        ImageName = "类别不平衡",
                        Detail = $"最多类「{maxLabel}」{max} 框，最少类「{minLabel}」{min} 框，比值 {max / (double)min:0.0} 超过阈值 {options.ClassImbalanceRatio:0.0}",
                        Suggestion = "对少样本类别补充标注或采用过采样/数据增强"
                    });
                }
            }
        }

        report.ClassCounts = classCounts;
        report.Issues = issues
            .OrderBy(i => i.Type)
            .ThenBy(i => i.ImageName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int errors = issues.Count(i => i.Severity == IssueSeverity.Error);
        int warnings = issues.Count(i => i.Severity == IssueSeverity.Warning);
        int infos = issues.Count(i => i.Severity == IssueSeverity.Info);
        report.Success = true;
        report.Message = $"体检完成：{report.ImageCount} 张图片、{report.AnnotatedImageCount} 张已标注；" +
                         $"合格 {report.ApprovedImageCount} / 不合格 {report.FailedReviewCount} / 未验收 {report.PendingReviewCount}；" +
                         $"问题 {issues.Count} 项（错误 {errors} / 警告 {warnings} / 提示 {infos}）";
        progress?.Report(report.Message);
        return report;
    }

    private static string ComputeSha256(string path)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        byte[] hash = sha.ComputeHash(fs);
        return Convert.ToHexString(hash);
    }
}
