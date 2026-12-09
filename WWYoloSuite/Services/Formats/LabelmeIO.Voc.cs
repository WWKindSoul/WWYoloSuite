using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Xml;
using System.Xml.Linq;

namespace WWYoloSuite;

/// <summary>
/// M3.1 Pascal VOC XML 格式互通（整库导入 / 导出）。
/// 导出产物：&lt;outDir&gt;/voc/Annotations/&lt;相对路径&gt;.xml + voc/JPEGImages/&lt;相对路径&gt;。
/// VOC 标准只支持矩形 bndbox；多边形在 M4 导出 VOC 时取外接矩形并在报告中告警。
/// </summary>
internal static partial class LabelmeIO
{
    public sealed class VocExportResult
    {
        public bool Success;
        public string OutputDir = "";
        public int ImageCount;
        public int AnnotationCount;
        public List<string> SkippedLabels = new();
        public int SkippedReviewCount;
        public List<string> Warnings = new();
        public string Message = "";
    }

    public sealed class VocImportResult
    {
        public bool Success;
        public string OutputDatasetRoot = "";
        public int ImageCount;
        public int AnnotationCount;
        public List<string> CategoryNames = new();
        public List<string> Warnings = new();
        public string Message = "";
    }

    /// <summary>
    /// 把当前数据集导出为 Pascal VOC 格式（每图一个 XML，bndbox 为像素坐标）。
    /// </summary>
    public static VocExportResult ExportVoc(string datasetRoot, string outDir,
                                            IReadOnlyList<string> labels,
                                            IReadOnlyList<string> imageExtensions,
                                            IProgress<string>? progress = null,
                                            bool onlyApproved = false,
                                            CancellationToken ct = default)
    {
        var result = new VocExportResult();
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

        List<string> categoryNames;
        if (labels is { Count: > 0 })
        {
            categoryNames = labels.ToList();
        }
        else
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rec in records)
                foreach (var s in rec.Shapes)
                    if (!string.IsNullOrWhiteSpace(s.Label)) set.Add(s.Label);
            categoryNames = set.OrderBy(n => n, StringComparer.Ordinal).ToList();
        }

        string vocDir = Path.Combine(outDir, "voc");
        string annDir = Path.Combine(vocDir, "Annotations");
        string imgDir = Path.Combine(vocDir, "JPEGImages");
        Directory.CreateDirectory(annDir);
        Directory.CreateDirectory(imgDir);

        var convertedCounts = new Dictionary<ShapeExportKind, int>();

        var xmlSettings = new XmlWriterSettings
        {
            Indent = true,
            Encoding = new UTF8Encoding(false),
            OmitXmlDeclaration = false
        };

        foreach (var rec in records)
        {
            string relOs = rec.RelPath.Replace('/', Path.DirectorySeparatorChar);
            string destImage = Path.Combine(imgDir, relOs);
            if (!TryCopyImage(rec.ImagePath, destImage))
            {
                result.Warnings.Add($"图片复制失败，已跳过：{rec.RelPath}");
                continue;
            }

            var objects = new List<XElement>();
            foreach (var shape in rec.Shapes)
            {
                int cid = IndexOfLabel(categoryNames, shape.Label);
                if (cid < 0)
                {
                    if (!result.SkippedLabels.Contains(shape.Label))
                        result.SkippedLabels.Add(shape.Label);
                    continue;
                }

                var exportKind = GetShapeExportKind(shape);
                if (exportKind != ShapeExportKind.Rectangle)
                    convertedCounts[exportKind] = convertedCounts.TryGetValue(exportKind, out int cn) ? cn + 1 : 1;

                double[] b = AnnotationFormatConverter.ToVocBndbox(shape, rec.Width, rec.Height);
                objects.Add(new XElement("object",
                    new XElement("name", shape.Label),
                    new XElement("pose", "Unspecified"),
                    new XElement("truncated", 0),
                    new XElement("difficult", 0),
                    new XElement("bndbox",
                        new XElement("xmin", AnnotationFormatConverter.Fmt(b[0], 2)),
                        new XElement("ymin", AnnotationFormatConverter.Fmt(b[1], 2)),
                        new XElement("xmax", AnnotationFormatConverter.Fmt(b[2], 2)),
                        new XElement("ymax", AnnotationFormatConverter.Fmt(b[3], 2)))));
                result.AnnotationCount++;
            }

            var doc = new XDocument(
                new XElement("annotation",
                    new XElement("folder", "JPEGImages"),
                    new XElement("filename", rec.RelPath),
                    new XElement("size",
                        new XElement("width", rec.Width),
                        new XElement("height", rec.Height),
                        new XElement("depth", 3)),
                    objects));

            string xmlPath = Path.Combine(annDir,
                Path.ChangeExtension(relOs, ".xml"));
            string? xmlParent = Path.GetDirectoryName(xmlPath);
            if (!string.IsNullOrEmpty(xmlParent)) Directory.CreateDirectory(xmlParent);
            using (var writer = XmlWriter.Create(xmlPath, xmlSettings))
                doc.Save(writer);

            result.ImageCount++;
            progress?.Report($"已导出 {result.ImageCount}/{records.Count} 张图片");
        }

        string? convertedText = FormatConvertedCounts(convertedCounts);
        if (!string.IsNullOrEmpty(convertedText))
        {
            result.Warnings.Add($"VOC 仅支持矩形 bndbox：{convertedText}已按轴对齐外接矩形导出（顶点/旋转角度/圆形轮廓未保留）");
        }

        result.Success = true;
        result.OutputDir = vocDir;
        result.Message = $"VOC 导出完成：{result.ImageCount} 张图片、{result.AnnotationCount} 个框、{categoryNames.Count} 个类别";
        if (!string.IsNullOrEmpty(convertedText))
            result.Message += $"；{convertedText}已按外接矩形导出（VOC 不支持多边形/旋转/圆形）";
        if (result.SkippedLabels.Count > 0)
            result.Message += $"；跳过未登记标签：{string.Join("、", result.SkippedLabels)}";
        return result;
    }

    /// <summary>
    /// 从 VOC 目录（Annotations/*.xml + JPEGImages/）导入到目标数据集，
    /// 解析 object/bndbox 还原矩形并写回 LabelMe JSON。
    /// </summary>
    public static VocImportResult ImportVoc(string vocDir, string outputDatasetRoot,
                                            IReadOnlyList<string>? labels = null,
                                            IProgress<string>? progress = null)
    {
        var result = new VocImportResult { OutputDatasetRoot = outputDatasetRoot };
        // YOLO class_id 顺序：优先沿用目标类别表（导入当前工作区时与 tag.yaml 对齐），源类别按首次出现追加
        var effectiveLabels = new List<string>();
        if (labels is { Count: > 0 }) effectiveLabels.AddRange(labels);
        if (!Directory.Exists(vocDir))
        {
            result.Message = $"VOC 目录不存在：{vocDir}";
            return result;
        }

        string annDir = Directory.Exists(Path.Combine(vocDir, "Annotations"))
            ? Path.Combine(vocDir, "Annotations")
            : vocDir;
        string jpegDir = Directory.Exists(Path.Combine(vocDir, "JPEGImages"))
            ? Path.Combine(vocDir, "JPEGImages")
            : vocDir;

        var xmlFiles = Directory.EnumerateFiles(annDir, "*.xml", SearchOption.AllDirectories)
                                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                                .ToList();
        if (xmlFiles.Count == 0)
        {
            result.Message = $"Annotations 目录下没有 XML：{annDir}";
            return result;
        }

        string destImagesDir = GetImagesDirectory(outputDatasetRoot);
        Directory.CreateDirectory(destImagesDir);

        foreach (string xmlPath in xmlFiles)
        {
            XDocument doc;
            try
            {
                doc = XDocument.Load(xmlPath);
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"XML 解析失败，已跳过：{Path.GetFileName(xmlPath)}（{ex.Message}）");
                continue;
            }

            XElement? root = doc.Root?.Name.LocalName == "annotation" ? doc.Root : doc.Root?.Element("annotation");
            if (root is null) continue;

            string fileName = root.Element("filename")?.Value?.Trim() ?? "";
            int imgW = ParseIntElement(root, "width");
            int imgH = ParseIntElement(root, "height");

            if (string.IsNullOrEmpty(fileName))
                fileName = Path.GetFileNameWithoutExtension(xmlPath) + ".jpg";

            string relOs = fileName.Replace('/', Path.DirectorySeparatorChar);
            string srcImage = Path.Combine(jpegDir, relOs);
            if (!File.Exists(srcImage))
            {
                string? found = Directory.EnumerateFiles(jpegDir, Path.GetFileName(relOs), SearchOption.AllDirectories)
                                        .FirstOrDefault();
                if (found is not null) srcImage = found;
            }

            string destImage = Path.Combine(destImagesDir, relOs);
            if (!File.Exists(srcImage) || !TryCopyImage(srcImage, destImage))
            {
                result.Warnings.Add($"找不到图片，已跳过：{fileName}");
                continue;
            }

            var shapes = new List<AnnotationShape>();
            foreach (var obj in root.Elements("object"))
            {
                string name = obj.Element("name")?.Value?.Trim() ?? "";
                XElement? box = obj.Element("bndbox");
                if (string.IsNullOrEmpty(name) || box is null) continue;

                if (!TryParseDouble(box.Element("xmin")?.Value, out double xmin) ||
                    !TryParseDouble(box.Element("ymin")?.Value, out double ymin) ||
                    !TryParseDouble(box.Element("xmax")?.Value, out double xmax) ||
                    !TryParseDouble(box.Element("ymax")?.Value, out double ymax))
                {
                    result.Warnings.Add($"图片 {fileName} 存在无法解析的 bndbox，该框已跳过");
                    continue;
                }

                if (labels is { Count: > 0 } && IndexOfLabel(labels, name) < 0)
                    result.Warnings.Add($"类别「{name}」不在目标类别表中，已按原名保留");

                var (x, y, w, h) = AnnotationFormatConverter.FromVocBndbox(new[] { xmin, ymin, xmax, ymax });
                shapes.Add(new AnnotationShape { Label = name, X = x, Y = y, Width = w, Height = h });
                if (!result.CategoryNames.Contains(name)) result.CategoryNames.Add(name);
                if (!effectiveLabels.Contains(name, StringComparer.Ordinal)) effectiveLabels.Add(name);
            }

            SaveLabelme(destImage, imgW, imgH, shapes, outputDatasetRoot);

            // 同步写 YOLO 检测标签 <root>/labels/<同名>.txt（class_id 与 effectiveLabels 对齐）
            var yoloSkipped = SaveYolo(destImage, imgW, imgH, shapes, effectiveLabels, outputDatasetRoot);
            foreach (string skippedLabel in yoloSkipped)
                result.Warnings.Add($"类别「{skippedLabel}」未分配 YOLO 索引，该框未写入 txt");

            result.ImageCount++;
            result.AnnotationCount += shapes.Count;
            progress?.Report($"已导入 {result.ImageCount}/{xmlFiles.Count} 张图片");
        }

        result.Success = result.ImageCount > 0;
        if (result.Success)
        {
            // 类别清单（与 labels txt 的 class_id 行号对应）；目标尚无 tag.yaml 时补写，避免覆盖当前工作区已有类别作用域
            try { WriteClassesFile(outputDatasetRoot, effectiveLabels); } catch { /* 清单写入失败不影响导入 */ }
            string tagPath = Path.Combine(outputDatasetRoot, LabelManager.TagFileName);
            if (!File.Exists(tagPath))
            {
                try { WriteTagYaml(tagPath, effectiveLabels); } catch { /* tag.yaml 写入失败不影响导入 */ }
            }
        }

        result.Message = result.Success
            ? $"VOC 导入完成：{result.ImageCount} 张图片、{result.AnnotationCount} 个框、{result.CategoryNames.Count} 个类别"
            : "VOC 导入失败：没有可导入的图片";
        return result;
    }

    private static int ParseIntElement(XElement parent, string name)
        => int.TryParse(parent.Element("size")?.Element(name)?.Value, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out int v) ? v : 0;

    private static bool TryParseDouble(string? text, out double value)
        => double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}
