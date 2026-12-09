using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace WWYoloSuite;

/// <summary>
/// M3.1 COCO JSON 格式互通（整库导入 / 导出）。
/// 导出产物为自包含目录：&lt;outDir&gt;/coco/instances.json + coco/images/&lt;相对路径&gt;。
/// 导入时把 COCO bbox 还原为像素矩形并写回 LabelMe JSON（与图片同目录同名）。
/// </summary>
internal static partial class LabelmeIO
{
    public sealed class CocoExportResult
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

    public sealed class CocoImportResult
    {
        public bool Success;
        public string OutputDatasetRoot = "";
        public int ImageCount;
        public int AnnotationCount;
        public List<string> CategoryNames = new();
        public List<string> Warnings = new();
        public string Message = "";
    }

    private sealed record CocoImageRecord(string ImagePath, string RelPath, int Width, int Height,
                                          List<AnnotationShape> Shapes);

    /// <summary>
    /// 把当前数据集（images + LabelMe JSON）导出为 COCO 格式。
    /// labels 非空时以其顺序作为 category_id；为空时自动从标注收集类别（去重排序）。
    /// 未登记在 labels 中的标签会被跳过并记入 <see cref="CocoExportResult.SkippedLabels"/>。
    /// </summary>
    public static CocoExportResult ExportCoco(string datasetRoot, string outDir,
                                              IReadOnlyList<string> labels,
                                              IReadOnlyList<string> imageExtensions,
                                              IProgress<string>? progress = null,
                                              bool onlyApproved = false,
                                              CancellationToken ct = default)
    {
        var result = new CocoExportResult();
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

        // 1. 读取每张图的标注与尺寸（只读一次）
        var records = new List<CocoImageRecord>();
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
            records.Add(new CocoImageRecord(imagePath, rel, w, h, shapes));
        }

        if (records.Count == 0)
        {
            result.Message = "没有可导出的有效图片（均缺少标注 JSON 或尺寸）";
            return result;
        }

        // 2. 类别表：显式 labels 优先；否则从标注自动收集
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

        // 3. 组装 COCO 节点
        var imagesArr = new JsonArray();
        var annotationsArr = new JsonArray();
        var categoriesArr = new JsonArray();
        for (int i = 0; i < categoryNames.Count; i++)
        {
            categoriesArr.Add(new JsonObject
            {
                ["id"] = i,
                ["name"] = categoryNames[i],
                ["supercategory"] = ""
            });
        }

        string cocoDir = Path.Combine(outDir, "coco");
        string cocoImagesDir = Path.Combine(cocoDir, "images");
        int annId = 0;
        var cocoConverted = new Dictionary<ShapeExportKind, int>();

        for (int imgId = 1; imgId <= records.Count; imgId++)
        {
            var rec = records[imgId - 1];
            string destImage = Path.Combine(cocoImagesDir, rec.RelPath.Replace('/', Path.DirectorySeparatorChar));
            if (!TryCopyImage(rec.ImagePath, destImage))
            {
                result.Warnings.Add($"图片复制失败，已跳过：{rec.RelPath}");
                continue;
            }

            imagesArr.Add(new JsonObject
            {
                ["id"] = imgId,
                ["file_name"] = rec.RelPath,
                ["width"] = rec.Width,
                ["height"] = rec.Height
            });

            foreach (var shape in rec.Shapes)
            {
                int cid = IndexOfLabel(categoryNames, shape.Label);
                if (cid < 0)
                {
                    if (!result.SkippedLabels.Contains(shape.Label))
                        result.SkippedLabels.Add(shape.Label);
                    continue;
                }

                double[] bbox = AnnotationFormatConverter.ToCocoBbox(shape, rec.Width, rec.Height);
                var cocoKind = GetShapeExportKind(shape);
                if (cocoKind is ShapeExportKind.Rotation or ShapeExportKind.Circle)
                    cocoConverted[cocoKind] = cocoConverted.TryGetValue(cocoKind, out int cn) ? cn + 1 : 1;
                annId++;

                JsonArray segmentation;
                double area;
                if (IsVertexPreservingGeometry(shape))
                {
                    // COCO polygon：外层为部件数组，内层为扁平像素坐标 [x1,y1,x2,y2,...]；polygon/quadrilateral 均保留顶点
                    var flat = new JsonArray();
                    foreach (var p in shape.PolygonPoints!)
                    {
                        flat.Add(AnnotationFormatConverter.Round(p[0]));
                        flat.Add(AnnotationFormatConverter.Round(p[1]));
                    }
                    segmentation = new JsonArray { flat };
                    area = GeometryHelper.PolygonArea(shape.PolygonPoints);
                }
                else
                {
                    // 矩形检测框：segmentation 留空，area 与 bbox 面积一致
                    segmentation = new JsonArray();
                    area = bbox[2] * bbox[3];
                }

                annotationsArr.Add(new JsonObject
                {
                    ["id"] = annId,
                    ["image_id"] = imgId,
                    ["category_id"] = cid,
                    ["bbox"] = new JsonArray(bbox[0], bbox[1], bbox[2], bbox[3]),
                    ["area"] = area,
                    ["iscrowd"] = 0,
                    ["segmentation"] = segmentation
                });
                result.AnnotationCount++;
            }

            result.ImageCount++;
            progress?.Report($"已导出 {result.ImageCount}/{records.Count} 张图片");
        }

        var root = new JsonObject
        {
            ["info"] = new JsonObject
            {
                ["description"] = "WWYoloSuite COCO export",
                ["version"] = "1.0",
                ["date_created"] = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            },
            ["licenses"] = new JsonArray(),
            ["images"] = imagesArr,
            ["annotations"] = annotationsArr,
            ["categories"] = categoriesArr
        };

        Directory.CreateDirectory(cocoDir);
        string jsonPath = Path.Combine(cocoDir, "instances.json");
        File.WriteAllText(jsonPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                          new UTF8Encoding(false));

        string? cocoConvertedText = FormatConvertedCounts(cocoConverted);
        if (!string.IsNullOrEmpty(cocoConvertedText))
            result.Warnings.Add($"COCO 中旋转框/圆形无原生分割表示，已按轴对齐外接框导出：{cocoConvertedText}（旋转角度/圆形轮廓未保留）");

        result.Success = true;
        result.OutputDir = cocoDir;
        result.Message = $"COCO 导出完成：{result.ImageCount} 张图片、{result.AnnotationCount} 个框、{categoryNames.Count} 个类别";
        if (!string.IsNullOrEmpty(cocoConvertedText))
            result.Message += $"；{cocoConvertedText}已按外接框导出";
        if (result.SkippedLabels.Count > 0)
            result.Message += $"；跳过未登记标签：{string.Join("、", result.SkippedLabels)}";
        return result;
    }

    /// <summary>
    /// 从 COCO instances.json 导入到目标数据集：复制图片到 outputDatasetRoot/images，
    /// 把 bbox 还原为矩形并写回 LabelMe JSON。labels 非空时用于校验类别名（不丢弃 COCO 原名）。
    /// </summary>
    public static CocoImportResult ImportCoco(string cocoJsonPath, string outputDatasetRoot,
                                               IReadOnlyList<string>? labels = null,
                                               IProgress<string>? progress = null)
    {
        var result = new CocoImportResult { OutputDatasetRoot = outputDatasetRoot };
        if (!File.Exists(cocoJsonPath))
        {
            result.Message = $"COCO 文件不存在：{cocoJsonPath}";
            return result;
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(cocoJsonPath));
        }
        catch (Exception ex)
        {
            result.Message = $"COCO JSON 解析失败：{ex.Message}";
            return result;
        }

        // 类别 id → 名称
        var catIdToName = new Dictionary<int, string>();
        if (root?["categories"] is JsonArray cats)
        {
            foreach (var c in cats)
            {
                if (c is not JsonObject co) continue;
                int cid = co["id"]?.GetValue<int>() ?? -1;
                string cname = co["name"]?.GetValue<string>() ?? "";
                if (cid >= 0 && !string.IsNullOrEmpty(cname))
                {
                    catIdToName[cid] = cname;
                    if (!result.CategoryNames.Contains(cname)) result.CategoryNames.Add(cname);
                }
            }
        }

        // 图片 id → 元信息
        var imageById = new Dictionary<int, (string FileName, int Width, int Height)>();
        if (root?["images"] is JsonArray imgs)
        {
            foreach (var im in imgs)
            {
                if (im is not JsonObject io) continue;
                int iid = io["id"]?.GetValue<int>() ?? -1;
                string fileName = io["file_name"]?.GetValue<string>() ?? "";
                int w = io["width"]?.GetValue<int>() ?? 0;
                int h = io["height"]?.GetValue<int>() ?? 0;
                if (iid >= 0 && !string.IsNullOrEmpty(fileName))
                    imageById[iid] = (fileName, w, h);
            }
        }

        // YOLO class_id 顺序：优先沿用目标类别表（导入当前工作区时与 tag.yaml 对齐），
        // 否则按 COCO categories 顺序；源类别中未登记的按序追加到末尾。
        var effectiveLabels = new List<string>();
        if (labels is { Count: > 0 }) effectiveLabels.AddRange(labels);
        foreach (string name in result.CategoryNames)
            if (!effectiveLabels.Contains(name, StringComparer.Ordinal))
                effectiveLabels.Add(name);

        // 标注按 image_id 分组
        var annByImage = new Dictionary<int, List<JsonObject>>();
        if (root?["annotations"] is JsonArray anns)
        {
            foreach (var a in anns)
            {
                if (a is not JsonObject ao) continue;
                int iid = ao["image_id"]?.GetValue<int>() ?? -1;
                if (iid < 0) continue;
                if (!annByImage.TryGetValue(iid, out var list))
                {
                    list = new List<JsonObject>();
                    annByImage[iid] = list;
                }
                list.Add(ao);
            }
        }

        string? cocoDir = Path.GetDirectoryName(Path.GetFullPath(cocoJsonPath));
        string srcImagesDir = cocoDir is not null && Directory.Exists(Path.Combine(cocoDir, "images"))
            ? Path.Combine(cocoDir, "images")
            : cocoDir ?? "";
        string destImagesDir = GetImagesDirectory(outputDatasetRoot);
        Directory.CreateDirectory(destImagesDir);

        foreach (var kv in imageById.OrderBy(k => k.Key))
        {
            int imageId = kv.Key;
            var info = kv.Value;
            string rel = info.FileName.Replace('/', Path.DirectorySeparatorChar);
            string srcImage = Path.Combine(srcImagesDir, rel);
            if (!File.Exists(srcImage))
            {
                string? found = Directory.EnumerateFiles(srcImagesDir, Path.GetFileName(rel), SearchOption.AllDirectories)
                                        .FirstOrDefault();
                if (found is not null) srcImage = found;
            }

            string destImage = Path.Combine(destImagesDir, rel);
            if (!File.Exists(srcImage) || !TryCopyImage(srcImage, destImage))
            {
                result.Warnings.Add($"找不到图片，已跳过：{info.FileName}");
                continue;
            }

            var shapes = new List<AnnotationShape>();
            if (annByImage.TryGetValue(imageId, out var annsForImage))
            {
                foreach (var ao in annsForImage)
                {
                    if (ao["bbox"] is not JsonArray ba || ba.Count < 4) continue;
                    var bbox = new double[4];
                    for (int i = 0; i < 4; i++)
                        bbox[i] = ba[i]!.GetValue<double>();

                    int cid = ao["category_id"]?.GetValue<int>() ?? -1;
                    string label = catIdToName.TryGetValue(cid, out string? name) ? name : "";
                    if (string.IsNullOrEmpty(label))
                    {
                        result.Warnings.Add($"图片 {info.FileName} 存在未知 category_id={cid}，该框已跳过");
                        continue;
                    }

                    if (labels is { Count: > 0 } && IndexOfLabel(labels, label) < 0)
                        result.Warnings.Add($"类别「{label}」不在目标类别表中，已按原名保留");

                    AnnotationShape imported;
                    if (TryParseCocoPolygon(ao["segmentation"], out var poly) && poly.Count >= 3)
                    {
                        // 有 polygon segmentation：原样还原为多边形（外接框由顶点回填）
                        imported = new AnnotationShape
                        {
                            Label = label,
                            ShapeType = "polygon",
                            PolygonPoints = poly
                        };
                        imported.EnsureBoundsFromPolygon();
                    }
                    else
                    {
                        // 仅 bbox（矩形检测框或 RLE 等不支持的 segmentation）：还原为矩形
                        var (x, y, w, h) = AnnotationFormatConverter.FromCocoBbox(bbox);
                        imported = new AnnotationShape { Label = label, X = x, Y = y, Width = w, Height = h };
                    }
                    shapes.Add(imported);
                }
            }

            SaveLabelme(destImage, info.Width, info.Height, shapes, outputDatasetRoot);

            // 同步写 YOLO 检测标签 <root>/labels/<同名>.txt（class_id 与 effectiveLabels 对齐）
            var yoloSkipped = SaveYolo(destImage, info.Width, info.Height, shapes, effectiveLabels, outputDatasetRoot);
            foreach (string skippedLabel in yoloSkipped)
                result.Warnings.Add($"类别「{skippedLabel}」未分配 YOLO 索引，该框未写入 txt");

            result.ImageCount++;
            result.AnnotationCount += shapes.Count;
            progress?.Report($"已导入 {result.ImageCount}/{imageById.Count} 张图片");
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
            ? $"COCO 导入完成：{result.ImageCount} 张图片、{result.AnnotationCount} 个框、{result.CategoryNames.Count} 个类别"
            : "COCO 导入失败：没有可导入的图片";
        return result;
    }

    /// <summary>
    /// 解析 COCO segmentation 的 polygon 部件（[[x1,y1,x2,y2,...]]）。
    /// RLE 字符串、空数组或结构不符时返回 false（调用方回退 bbox 矩形）。
    /// </summary>
    private static bool TryParseCocoPolygon(JsonNode? segmentation, out List<List<double>> polygon)
    {
        polygon = new List<List<double>>();
        if (segmentation is not JsonArray parts || parts.Count == 0) return false;
        if (parts[0] is not JsonArray flat || flat.Count < 6 || flat.Count % 2 != 0) return false;

        var pts = new List<List<double>>();
        for (int k = 0; k + 1 < flat.Count; k += 2)
        {
            if (flat[k] is not JsonValue vx || !vx.TryGetValue<double>(out double px) ||
                flat[k + 1] is not JsonValue vy || !vy.TryGetValue<double>(out double py))
                return false;
            pts.Add(new List<double> { px, py });
        }

        polygon = pts;
        return pts.Count >= 3;
    }
}
