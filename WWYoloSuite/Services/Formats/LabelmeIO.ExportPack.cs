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

    /// <summary>仅导出已通过审核时，因 checked!=true 被跳过的图片数（M4.4c）。</summary>
    public int SkippedReviewCount;

    /// <summary>本次导出是否启用了「仅导出已通过审核」（M4.4c）。</summary>
    public bool OnlyApproved;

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
                                                     bool onlyApproved = false,
                                                     CancellationToken ct = default)
    {
        var result = new DatasetExportResult { Format = format.ToString(), OnlyApproved = onlyApproved };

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
            DatasetExportFormat.LabelMe => ExportLabelMe(datasetRoot!, outDir, effectiveLabels, imageExtensions, progress, onlyApproved, ct),
            DatasetExportFormat.Yolo => ExportYolo(datasetRoot!, outDir, effectiveLabels, imageExtensions, progress, onlyApproved, ct),
            DatasetExportFormat.Coco => MapCoco(ExportCoco(datasetRoot!, outDir, effectiveLabels, imageExtensions, progress, onlyApproved, ct)),
            DatasetExportFormat.Voc => MapVoc(ExportVoc(datasetRoot!, outDir, effectiveLabels, imageExtensions, progress, onlyApproved, ct)),
            _ => new DatasetExportResult { Message = "未知导出格式" }
        };
        r.OnlyApproved = onlyApproved;

        if (!r.Success)
        {
            // 仅导出已通过但一张都没导出：给出可操作提示，避免误以为导出为空是 bug
            if (onlyApproved && r.ImageCount == 0 && r.SkippedReviewCount > 0)
                r.Message = $"没有合格的图片可导出（{r.SkippedReviewCount} 张未验收/不合格图片被跳过）。可取消「仅导出合格」以全量导出。";
            return r;
        }

        if (onlyApproved && r.SkippedReviewCount > 0)
            r.Message += $"；审核过滤跳过 {r.SkippedReviewCount} 张未验收/不合格图片";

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
                                                     bool onlyApproved = false,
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

            if (!PassesReviewFilter(imagePath, datasetRoot, onlyApproved))
            {
                result.SkippedReviewCount++;
                continue;
            }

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

    /// <summary>
    /// 导出为 YOLO 格式：&lt;outDir&gt;/yolo/images/&lt;rel&gt; + yolo/labels/&lt;rel&gt;.txt。
    /// 数据集全为矩形时写检测格式（5 列归一化 cx cy w h）；
    /// 只要含多边形，统一写分割格式（seg：class + 成对归一化顶点，矩形转四角点），避免同目录混列。
    /// </summary>
    public static DatasetExportResult ExportYolo(string datasetRoot, string outDir,
                                                  IReadOnlyList<string> labels,
                                                  IReadOnlyList<string> imageExtensions,
                                                  IProgress<string>? progress = null,
                                                  bool onlyApproved = false,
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

        // 预读全部标注：既用于判断是否含多边形（决定检测/分割格式），也避免边读边写导致格式不一致
        var records = new List<(string ImagePath, string RelPath, int Width, int Height, List<AnnotationShape> Shapes)>();
        foreach (string imagePath in images)
        {
            ct.ThrowIfCancellationRequested();
            if (!PassesReviewFilter(imagePath, datasetRoot, onlyApproved))
            {
                result.SkippedReviewCount++;
                continue;
            }
            if (!TryReadLabelmeImageSize(imagePath, datasetRoot, out int w, out int h))
            {
                result.Warnings.Add($"跳过（缺少 LabelMe JSON 或尺寸）：{Path.GetFileName(imagePath)}");
                continue;
            }

            var shapes = LoadLabelme(imagePath, datasetRoot);
            string rel = Path.GetRelativePath(imagesDir, imagePath).Replace('\\', '/');
            records.Add((imagePath, rel, w, h, shapes));
        }

        if (records.Count == 0)
        {
            result.Message = "没有可导出的有效图片（均缺少标注 JSON 或尺寸）";
            return result;
        }

        // polygon 与 quadrilateral 都属于可保留顶点的多边形几何，触发 seg 格式；
        // rotation 不触发 seg（走检测外接框）；circle 在 seg 通道离散为圆弧多边形，seg 导出时保留轮廓。
        bool hasPolygon = records.Any(r => r.Shapes.Any(s => IsVertexPreservingGeometry(s)));

        // 预统计被转成外接框的形状：检测通道统计全部非矩形；seg 通道仅 rotation（circle 已离散为圆弧多边形）。
        var allShapes = records.SelectMany(r => r.Shapes).ToList();
        var convertedAll = CountConvertedShapes(allShapes);
        var convertedInSeg = new Dictionary<ShapeExportKind, int>();
        if (convertedAll.TryGetValue(ShapeExportKind.Rotation, out int rotationN))
            convertedInSeg[ShapeExportKind.Rotation] = rotationN;
        int segCircleCount = convertedAll.TryGetValue(ShapeExportKind.Circle, out int circleN) ? circleN : 0;

        string yoloDir = Path.Combine(outDir, "yolo");
        string destImagesDir = Path.Combine(yoloDir, ImagesFolderName);
        Directory.CreateDirectory(destImagesDir);

        foreach (var rec in records)
        {
            ct.ThrowIfCancellationRequested();

            string destImage = Path.Combine(destImagesDir, rec.RelPath.Replace('/', Path.DirectorySeparatorChar));
            if (!TryCopyImage(rec.ImagePath, destImage))
            {
                result.Warnings.Add($"图片复制失败，已跳过：{rec.RelPath}");
                continue;
            }

            // SaveYolo 按 yoloDir/images/<rel> 推导 yoloDir/labels/<rel>.txt；返回未登记标签名
            List<string> skipped = hasPolygon
                ? SaveYoloSegExport(destImage, rec.Width, rec.Height, rec.Shapes, labels, yoloDir)
                : SaveYolo(destImage, rec.Width, rec.Height, rec.Shapes, labels, yoloDir);

            foreach (string label in skipped)
                if (!result.SkippedLabels.Contains(label))
                    result.SkippedLabels.Add(label);

            result.ImageCount++;
            result.AnnotationCount += rec.Shapes.Count(s => IndexOfLabel(labels, s.Label) >= 0);
            progress?.Report($"已导出 {result.ImageCount}/{records.Count} 张图片");
        }

        result.Success = true;
        result.OutputDir = yoloDir;
        string? convertedText = hasPolygon
            ? FormatConvertedCounts(convertedInSeg)
            : FormatConvertedCounts(convertedAll);

        result.Message = hasPolygon
            ? $"YOLO 分割(seg)导出完成：{result.ImageCount} 张图片、{result.AnnotationCount} 个标注、{labels.Count} 个类别（含多边形/四边形，矩形已转为四角点）"
            : $"YOLO 检测导出完成：{result.ImageCount} 张图片、{result.AnnotationCount} 个框、{labels.Count} 个类别";
        if (hasPolygon)
        {
            result.Warnings.Add("数据集含多边形/四边形标注，已统一按 YOLO 分割格式（seg）导出；矩形标注已转为四角点。");
            if (segCircleCount > 0)
                result.Warnings.Add($"YOLO 分割(seg)中 {segCircleCount} 个圆形已按 {LabelmeIO.CircleSegmentCount} 点圆弧多边形离散导出。");
            if (!string.IsNullOrEmpty(convertedText))
                result.Warnings.Add($"YOLO 分割(seg)中旋转框不保留角度，{convertedText}已按轴对齐外接框转为四角点。");
        }
        else if (!string.IsNullOrEmpty(convertedText))
        {
            result.Warnings.Add($"YOLO 检测格式仅支持轴对齐矩形框，{convertedText}已按外接框导出（不保留旋转角度/圆形轮廓）。");
        }
        if (!string.IsNullOrEmpty(convertedText))
            result.Message += $"；{convertedText}已按外接框导出";
        if (result.SkippedLabels.Count > 0)
            result.Message += $"；跳过未登记标签：{string.Join("、", result.SkippedLabels)}";
        return result;
    }

    /// <summary>
    /// 写出 YOLO 分割（seg）标注：每行 class_id + 成对归一化顶点（x1 y1 x2 y2 ...）。
    /// 多边形用原始顶点；矩形转四角点，保证整库列数一致。未登记标签跳过并经 skippedLabels 返回。
    /// </summary>
    private static List<string> SaveYoloSegExport(string imagePath, int imageWidth, int imageHeight,
                                                  IReadOnlyList<AnnotationShape> shapes,
                                                  IReadOnlyList<string> labelOrder,
                                                  string datasetRoot)
    {
        var skipped = new List<string>();
        if (imageWidth <= 0 || imageHeight <= 0) return skipped;

        string dir = GetYoloDirectory(imagePath, datasetRoot);
        Directory.CreateDirectory(dir);

        var sb = new StringBuilder();
        foreach (var s in shapes)
        {
            int classId = IndexOfLabel(labelOrder, s.Label);
            if (classId < 0)
            {
                if (!skipped.Contains(s.Label)) skipped.Add(s.Label);
                continue;
            }

            // polygon/quadrilateral 保留真实顶点；circle 离散为圆弧多边形；rotation/rectangle 用轴对齐外接框四角，保证 seg 列数一致。
            List<List<double>> pts = GetSegmentationPoints(s);
            if (pts.Count < 3) continue;

            sb.Append(classId);
            foreach (var p in pts)
            {
                double nx = Math.Clamp(p[0] / imageWidth, 0.0, 1.0);
                double ny = Math.Clamp(p[1] / imageHeight, 0.0, 1.0);
                sb.Append(' ').Append(Fmt(nx)).Append(' ').Append(Fmt(ny));
            }
            sb.Append('\n');
        }

        string name = Path.GetFileNameWithoutExtension(imagePath) + ".txt";
        File.WriteAllText(Path.Combine(dir, name), sb.ToString(), new UTF8Encoding(false));
        return skipped;
    }

    /// <summary>
    /// 审核过滤（M4.4c）：onlyApproved=true 时仅保留 LabelMe JSON 顶层 checked=true 的图片；
    /// onlyApproved=false 时直接放行，保持 M4.3 全量导出行为不变。
    /// </summary>
    private static bool PassesReviewFilter(string imagePath, string datasetRoot, bool onlyApproved)
        => !onlyApproved || TryReadLabelmeChecked(imagePath, datasetRoot) == true;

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
        SkippedReviewCount = c.SkippedReviewCount,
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
        SkippedReviewCount = v.SkippedReviewCount,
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
        if (r.OnlyApproved)
        {
            sb.AppendLine("审核过滤: 仅导出合格（LabelMe checked=true）");
            sb.AppendLine("因未通过审核跳过图片数: " + r.SkippedReviewCount);
        }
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
