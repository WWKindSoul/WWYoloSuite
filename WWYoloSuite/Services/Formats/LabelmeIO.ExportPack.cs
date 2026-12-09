using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace WWYoloSuite;

/// <summary>数据集导出目标格式（M3.4）。</summary>
internal enum DatasetExportFormat
{
    LabelMe,
    Yolo,
    Coco,
    Voc
}

/// <summary>统一导出结果（M3.4）：四种格式共用，便于 UI 展示与报告落盘。</summary>
internal sealed class DatasetExportResult
{
    public bool Success;
    public string Format = "";
    public string OutputDir = "";
    public int ImageCount;
    public int AnnotationCount;

    /// <summary>未登记到类别表的标签（YOLO/COCO/VOC 中被跳过；LabelMe 中按原名保留）。</summary>
    public List<string> SkippedLabels = new();

    public List<string> Warnings = new();
    public string Message = "";
}

/// <summary>
/// M3.4 数据集整库导出打包：
/// LabelMe（图与 JSON 同目录）、YOLO（images/labels + data.yaml + classes.txt），
/// 并复用 M3.1 的 COCO/VOC 适配器；统一门面负责 classes.txt、data.yaml 与 export-report.txt 打包。
/// </summary>
internal static partial class LabelmeIO
{
    /// <summary>
    /// 统一导出入口：按格式调用对应适配器，成功后在输出目录打包 classes.txt；
    /// YOLO 额外写 data.yaml；最后写 export-report.txt。
    /// </summary>
    public static DatasetExportResult ExportDataset(string datasetRoot, string outDir,
                                                     DatasetExportFormat format,
                                                     IReadOnlyList<string>? labels,
                                                     IReadOnlyList<string> imageExtensions,
                                                     IProgress<string>? progress = null,
                                                     CancellationToken ct = default)
    {
        var result = new DatasetExportResult { Format = format.ToString() };

        string imagesDir = GetImagesDirectory(datasetRoot ?? "");
        if (!Directory.Exists(imagesDir))
        {
            result.Message = $"图片目录不存在：{imagesDir}";
            return result;
        }
        if (string.IsNullOrWhiteSpace(outDir))
        {
            result.Message = "未选择导出目标目录";
            return result;
        }

        Directory.CreateDirectory(outDir);

        // 显式类别表优先；为空时从标注自动收集（保证 YOLO class index 与 classes.txt 稳定）
        List<string> effectiveLabels = labels is { Count: > 0 }
            ? labels.ToList()
            : CollectLabels(datasetRoot!, imageExtensions, progress);

        DatasetExportResult r = format switch
        {
            DatasetExportFormat.LabelMe => ExportLabelMe(datasetRoot!, outDir, effectiveLabels, imageExtensions, progress, ct),
            DatasetExportFormat.Yolo => ExportYolo(datasetRoot!, outDir, effectiveLabels, imageExtensions, progress, ct),
            DatasetExportFormat.Coco => MapCoco(ExportCoco(datasetRoot!, outDir, effectiveLabels, imageExtensions, progress, ct)),
            DatasetExportFormat.Voc => MapVoc(ExportVoc(datasetRoot!, outDir, effectiveLabels, imageExtensions, progress, ct)),
            _ => new DatasetExportResult { Message = "未知导出格式" }
        };

        if (!r.Success)
            return r;

        ct.ThrowIfCancellationRequested();

        // 统一打包类别清单（四种格式都附带，便于核对类别）
        try { WriteClassesFile(r.OutputDir, effectiveLabels); }
        catch { /* 打包辅助文件失败不影响已生成的格式主体 */ }

        // YOLO 训练配置（Ultralytics 风格：path/train/val/nc/names）
        if (format == DatasetExportFormat.Yolo)
        {
            try { WriteTagYaml(Path.Combine(r.OutputDir, "data.yaml"), effectiveLabels); }
            catch { /* data.yaml 写入失败不阻断导出 */ }
        }

        try { WriteExportReport(r.OutputDir, r, effectiveLabels, format); }
        catch { /* 报告写入失败不阻断导出 */ }

        return r;
    }

    /// <summary>导出为 LabelMe 工作区：&lt;outDir&gt;/labelme/images/&lt;rel&gt;（图片与同名 JSON 同目录）。</summary>
    public static DatasetExportResult ExportLabelMe(string datasetRoot, string outDir,
                                                     IReadOnlyList<string> labels,
                                                     IReadOnlyList<string> imageExtensions,
                                                     IProgress<string>? progress = null,
                                                     CancellationToken ct = default)
    {
        var result = new DatasetExportResult { Format = nameof(DatasetExportFormat.LabelMe) };
        string imagesDir = GetImagesDirectory(datasetRoot);
        if (!Directory.Exists(imagesDir))
        {
            result.Message = $"图片目录不存在：{imagesDir}";
            return result;
        }

        var images = EnumerateImages(imagesDir, imageExtensions);
        if (images.Count == 0)
        {
            result.Message = "images 目录下没有可导出的图片";
            return result;
        }

        string labelmeDir = Path.Combine(outDir, "labelme");
        string destImagesDir = Path.Combine(labelmeDir, ImagesFolderName);
        Directory.CreateDirectory(destImagesDir);

        foreach (string imagePath in images)
        {
            ct.ThrowIfCancellationRequested();

            if (!TryReadLabelmeImageSize(imagePath, datasetRoot, out int w, out int h))
            {
                result.Warnings.Add($"跳过（缺少 LabelMe JSON 或尺寸）：{Path.GetFileName(imagePath)}");
                continue;
            }

            var shapes = LoadLabelme(imagePath, datasetRoot);
            string rel = Path.GetRelativePath(imagesDir, imagePath).Replace('\\', '/');
            string destImage = Path.Combine(destImagesDir, rel.Replace('/', Path.DirectorySeparatorChar));

            if (!TryCopyImage(imagePath, destImage))
            {
                result.Warnings.Add($"图片复制失败，已跳过：{rel}");
                continue;
            }

            // LabelMe JSON 与图片同目录同名（SaveLabelme 内部按图片目录推导）
            SaveLabelme(destImage, w, h, shapes, labelmeDir);

            result.ImageCount++;
            result.AnnotationCount += shapes.Count;
            foreach (var s in shapes)
            {
                if (!string.IsNullOrWhiteSpace(s.Label) &&
                    IndexOfLabel(labels, s.Label) < 0 &&
                    !result.SkippedLabels.Contains(s.Label))
                {
                    result.SkippedLabels.Add(s.Label);
                }
            }

            progress?.Report($"已导出 {result.ImageCount}/{images.Count} 张图片");
        }

        if (result.ImageCount == 0)
        {
            result.Message = "没有可导出的有效图片（均缺少标注 JSON 或尺寸）";
            return result;
        }

        result.Success = true;
        result.OutputDir = labelmeDir;
        result.Message = $"LabelMe 导出完成：{result.ImageCount} 张图片、{result.AnnotationCount} 个框";
        if (result.SkippedLabels.Count > 0)
            result.Message += $"；未登记标签已按原名保留：{string.Join("、", result.SkippedLabels)}";
        return result;
    }

    /// <summary>导出为 YOLO 检测格式：&lt;outDir&gt;/yolo/images/&lt;rel&gt; + yolo/labels/&lt;rel&gt;.txt（5 列归一化）。</summary>
    public static DatasetExportResult ExportYolo(string datasetRoot, string outDir,
                                                  IReadOnlyList<string> labels,
                                                  IReadOnlyList<string> imageExtensions,
                                                  IProgress<string>? progress = null,
                                                  CancellationToken ct = default)
    {
        var result = new DatasetExportResult { Format = nameof(DatasetExportFormat.Yolo) };
        string imagesDir = GetImagesDirectory(datasetRoot);
        if (!Directory.Exists(imagesDir))
        {
            result.Message = $"图片目录不存在：{imagesDir}";
            return result;
        }

        var images = EnumerateImages(imagesDir, imageExtensions);
        if (images.Count == 0)
        {
            result.Message = "images 目录下没有可导出的图片";
            return result;
        }

        string yoloDir = Path.Combine(outDir, "yolo");
        string destImagesDir = Path.Combine(yoloDir, ImagesFolderName);
        Directory.CreateDirectory(destImagesDir);

        foreach (string imagePath in images)
        {
            ct.ThrowIfCancellationRequested();

            if (!TryReadLabelmeImageSize(imagePath, datasetRoot, out int w, out int h))
            {
                result.Warnings.Add($"跳过（缺少 LabelMe JSON 或尺寸）：{Path.GetFileName(imagePath)}");
                continue;
            }

            var shapes = LoadLabelme(imagePath, datasetRoot);
            string rel = Path.GetRelativePath(imagesDir, imagePath).Replace('\\', '/');
            string destImage = Path.Combine(destImagesDir, rel.Replace('/', Path.DirectorySeparatorChar));

            if (!TryCopyImage(imagePath, destImage))
            {
                result.Warnings.Add($"图片复制失败，已跳过：{rel}");
                continue;
            }

            // SaveYolo 按 yoloDir/images/<rel> 推导 yoloDir/labels/<rel>.txt；返回未登记标签名
            List<string> skipped = SaveYolo(destImage, w, h, shapes, labels, yoloDir);
            foreach (string label in skipped)
                if (!result.SkippedLabels.Contains(label))
                    result.SkippedLabels.Add(label);

            result.ImageCount++;
            result.AnnotationCount += shapes.Count(s => IndexOfLabel(labels, s.Label) >= 0);
            progress?.Report($"已导出 {result.ImageCount}/{images.Count} 张图片");
        }

        if (result.ImageCount == 0)
        {
            result.Message = "没有可导出的有效图片（均缺少标注 JSON 或尺寸）";
            return result;
        }

        result.Success = true;
        result.OutputDir = yoloDir;
        result.Message = $"YOLO 导出完成：{result.ImageCount} 张图片、{result.AnnotationCount} 个框、{labels.Count} 个类别";
        if (result.SkippedLabels.Count > 0)
            result.Message += $"；跳过未登记标签：{string.Join("、", result.SkippedLabels)}";
        return result;
    }

    /// <summary>labels 为空时从全部 LabelMe 标注收集类别（去重排序），供 YOLO/COCO/VOC 建立索引。</summary>
    private static List<string> CollectLabels(string datasetRoot, IReadOnlyList<string> imageExtensions,
                                              IProgress<string>? progress)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var images = EnumerateImages(GetImagesDirectory(datasetRoot), imageExtensions);
        foreach (string imagePath in images)
        {
            foreach (var shape in LoadLabelme(imagePath, datasetRoot))
            {
                if (!string.IsNullOrWhiteSpace(shape.Label))
                    set.Add(shape.Label);
            }
        }
        progress?.Report($"已收集 {set.Count} 个类别");
        return set.OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    private static DatasetExportResult MapCoco(CocoExportResult c) => new()
    {
        Success = c.Success,
        Format = nameof(DatasetExportFormat.Coco),
        OutputDir = c.OutputDir,
        ImageCount = c.ImageCount,
        AnnotationCount = c.AnnotationCount,
        SkippedLabels = c.SkippedLabels,
        Warnings = c.Warnings,
        Message = c.Message
    };

    private static DatasetExportResult MapVoc(VocExportResult v) => new()
    {
        Success = v.Success,
        Format = nameof(DatasetExportFormat.Voc),
        OutputDir = v.OutputDir,
        ImageCount = v.ImageCount,
        AnnotationCount = v.AnnotationCount,
        SkippedLabels = v.SkippedLabels,
        Warnings = v.Warnings,
        Message = v.Message
    };

    private static void WriteClassesFile(string dir, IReadOnlyList<string> names)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllLines(Path.Combine(dir, "classes.txt"), names, new UTF8Encoding(false));
    }

    private static void WriteExportReport(string dir, DatasetExportResult r,
                                           IReadOnlyList<string> labels, DatasetExportFormat format)
    {
        var sb = new StringBuilder();
        sb.AppendLine("WWYoloSuite 数据集导出报告");
        sb.AppendLine("导出时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        sb.AppendLine("目标格式: " + format);
        sb.AppendLine("输出目录: " + r.OutputDir);
        sb.AppendLine("图片数: " + r.ImageCount);
        sb.AppendLine("标注框数: " + r.AnnotationCount);
        sb.AppendLine("类别数: " + labels.Count);
        sb.AppendLine("类别: " + string.Join(", ", labels));
        sb.AppendLine("跳过/未映射标签: " + (r.SkippedLabels.Count > 0 ? string.Join("、", r.SkippedLabels) : "无"));
        sb.AppendLine("警告:");
        if (r.Warnings.Count == 0)
            sb.AppendLine("  无");
        else
            foreach (string w in r.Warnings)
                sb.AppendLine("  - " + w);
        sb.AppendLine("消息: " + r.Message);

        File.WriteAllText(Path.Combine(dir, "export-report.txt"), sb.ToString(), new UTF8Encoding(false));
    }
}
