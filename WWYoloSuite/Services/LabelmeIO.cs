using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WWYoloSuite;

/// <summary>
/// 标注文件的读写：Labelme JSON（与 labelme 工具兼容）与 YOLO txt。
/// </summary>
internal static partial class LabelmeIO
{
    /// <summary>数据集图片子目录名（截图与 Labelme JSON 都放在这里）。</summary>
    public const string ImagesFolderName = "images";

    /// <summary>数据集标签子目录名（YOLO txt 放在这里）。</summary>
    public const string LabelsFolderName = "labels";

    // ---------------- 数据集布局 ----------------

    /// <summary>
    /// 由截图目录推导「数据集根目录」：
    /// 若选中的目录本身名为 images，且其父目录里已有 tag.yaml 或 labels 目录，
    /// 则认为它属于某个数据集，根目录取父目录；否则根目录就是选中的目录本身。
    /// </summary>
    public static string ResolveRoot(string? directory)
    {
        string dir = (directory ?? "").Trim();
        if (dir.Length == 0) return "";

        try
        {
            string trimmed = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (string.Equals(Path.GetFileName(trimmed), ImagesFolderName, StringComparison.OrdinalIgnoreCase))
            {
                string? parent = Path.GetDirectoryName(trimmed);
                if (!string.IsNullOrEmpty(parent) && LooksLikeDatasetRoot(parent))
                    return parent;
            }

            return trimmed;
        }
        catch
        {
            return dir;
        }
    }

    /// <summary>判断某个目录是否像一个数据集根目录（含 tag.yaml 或 labels 子目录）。</summary>
    private static bool LooksLikeDatasetRoot(string directory)
    {
        try
        {
            if (File.Exists(Path.Combine(directory, "tag.yaml"))) return true;
            return Directory.Exists(Path.Combine(directory, LabelsFolderName));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>数据集的图片目录（截图与 Labelme JSON 都放这里）。</summary>
    public static string GetImagesDirectory(string root)
    {
        return Path.Combine(root, ImagesFolderName);
    }

    /// <summary>数据集的标签目录（YOLO txt 放这里）。</summary>
    public static string GetLabelsDirectory(string root)
    {
        return Path.Combine(root, LabelsFolderName);
    }

    // ---------------- Labelme JSON ----------------

    /// <summary>
    /// Labelme JSON 的存放路径：与图片同目录、同名（扩展名改为 .json）。
    /// 截图本身保存在 &lt;根&gt;/images 下，因此 JSON 也自然落在 images 里。
    /// </summary>
    public static string GetLabelmePath(string imagePath, string? datasetRoot = null)
    {
        string dir = Path.GetDirectoryName(imagePath) ?? "";
        string name = Path.GetFileNameWithoutExtension(imagePath);

        if (string.IsNullOrWhiteSpace(dir)) dir = datasetRoot ?? "";

        return Path.Combine(dir, name + ".json");
    }

    /// <summary>审核状态：未验收（LabelMe 顶层 checked=false 或缺省，默认）。</summary>
    public const string ReviewPending = "pending";

    /// <summary>审核状态：合格（LabelMe 顶层 checked=true）。</summary>
    public const string ReviewApproved = "approved";

    /// <summary>审核状态：不合格（LabelMe 顶层 checked="failed"，与 X-AnyLabeling 互通）。</summary>
    public const string ReviewFailed = "failed";

    /// <summary>
    /// 写出 Labelme 格式的标注文件。
    /// checkedState 为 null 时保留已有 JSON 的 checked（避免编辑标注 / 自动标注重写文件时把「已通过」重置为「待复核」）；
    /// 显式传入 true/false 时采用指定审核状态。
    /// </summary>
    public static void SaveLabelme(string imagePath, int imageWidth, int imageHeight,
                                   IReadOnlyList<AnnotationShape> shapes,
                                   string? datasetRoot = null,
                                   bool? checkedState = null)
    {
        bool checkedValue = checkedState ?? TryReadLabelmeChecked(imagePath, datasetRoot) ?? false;

        var root = new JsonObject
        {
            ["version"] = "4.3.4",
            ["flags"] = new JsonObject(),
            ["checked"] = checkedValue,
            ["shapes"] = new JsonArray(),
            ["imagePath"] = Path.GetFileName(imagePath),
            ["imageData"] = null,
            ["imageHeight"] = imageHeight,
            ["imageWidth"] = imageWidth
        };

        var arr = (JsonArray)root["shapes"]!;
        foreach (var s in shapes)
        {
            var points = new JsonArray();
            foreach (var p in s.ToLabelmePoints())
            {
                points.Add(new JsonArray(p[0], p[1]));
            }

            var shapeObj = new JsonObject
            {
                ["label"] = s.Label,
                ["score"] = s.Score.HasValue ? JsonValue.Create(s.Score.Value) : null,
                ["points"] = points,
                ["group_id"] = null,
                ["description"] = null,
                ["difficult"] = false,
                ["shape_type"] = NormalizeShapeType(s.ShapeType),
                ["flags"] = new JsonObject(),
                ["attributes"] = new JsonObject(),
                ["kie_linking"] = new JsonArray()
            };

            // 旋转框额外写 direction（弧度，与 X-AnyLabeling LabelMe 格式一致）；缺角度时由角点对角线推导
            if (s.IsRotation)
            {
                double angleDeg = s.AngleDegrees
                    ?? AnnotationShape.CalculateRotationAngleDegrees(s.PolygonPoints ?? new List<List<double>>());
                shapeObj["direction"] = Math.Round(angleDeg * Math.PI / 180.0, 6);
            }

            arr.Add(shapeObj);
        }

        string path = GetLabelmePath(imagePath, datasetRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
    }

    /// <summary>把内部形状类型规范化为 LabelMe shape_type；不支持的类型回退 rectangle。</summary>
    private static string NormalizeShapeType(string? shapeType) => shapeType switch
    {
        "polygon" or "rotation" or "quadrilateral" or "circle" => shapeType,
        _ => "rectangle"
    };

    /// <summary>判断该图片是否已有 Labelme 标注文件（不区分内容是否为空）。</summary>
    public static bool LabelmeExists(string imagePath, string? datasetRoot = null)
    {
        try { return File.Exists(GetLabelmePath(imagePath, datasetRoot)); }
        catch { return false; }
    }

    /// <summary>读取 Labelme 标注文件；文件不存在或损坏时返回空集合。</summary>
    public static List<AnnotationShape> LoadLabelme(string imagePath, string? datasetRoot = null)
    {
        var result = new List<AnnotationShape>();
        string path = GetLabelmePath(imagePath, datasetRoot);
        if (!File.Exists(path)) return result;

        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path));
            if (node?["shapes"] is not JsonArray shapes) return result;

            foreach (var shape in shapes)
            {
                if (shape is not JsonObject obj) continue;

                string label = obj["label"]?.GetValue<string>() ?? "";
                if (obj["points"] is not JsonArray pts || pts.Count < 2) continue;

                string? shapeType = obj["shape_type"]?.GetValue<string>();

                double? score = null;
                if (obj["score"] is JsonValue sv && sv.TryGetValue<double>(out double sd))
                    score = sd;

                double? direction = null;
                if (obj["direction"] is JsonValue dv && dv.TryGetValue<double>(out double dr))
                    direction = dr;

                var points = new List<List<double>>();
                foreach (var p in pts)
                {
                    if (p is not JsonArray pa || pa.Count < 2) continue;
                    points.Add(new List<double>
                    {
                        pa[0]!.GetValue<double>(),
                        pa[1]!.GetValue<double>()
                    });
                }

                if (points.Count < 2) continue;
                result.Add(AnnotationShape.FromLabelmePoints(label, points, score, shapeType, direction));
            }
        }
        catch
        {
            // 文件损坏时按空标注处理
        }

        return result;
    }

    /// <summary>
    /// 读取图片级审核状态（LabelMe 顶层 checked）。
    /// true=已通过(approved)，false=待复核(pending)；文件不存在 / 损坏 / 缺字段时返回 null（调用方按 pending 处理）。
    /// </summary>
    public static bool? TryReadLabelmeChecked(string imagePath, string? datasetRoot = null)
    {
        try
        {
            string path = GetLabelmePath(imagePath, datasetRoot);
            if (!File.Exists(path)) return null;

            var node = JsonNode.Parse(File.ReadAllText(path));
            if (node?["checked"] is JsonValue cv && cv.TryGetValue<bool>(out bool value))
                return value;

            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把 JSON 顶层 checked 节点归一化为三态：true→approved，"failed"→failed，false/缺省→pending。</summary>
    public static string NormalizeReviewStatus(JsonNode? checkedNode)
    {
        if (checkedNode is JsonValue cv)
        {
            if (cv.TryGetValue<bool>(out bool boolValue))
                return boolValue ? ReviewApproved : ReviewPending;
            if (cv.TryGetValue<string>(out string? stringValue) &&
                string.Equals(stringValue?.Trim(), ReviewFailed, StringComparison.OrdinalIgnoreCase))
                return ReviewFailed;
        }
        return ReviewPending;
    }

    /// <summary>图片级审核状态字符串：approved（合格）/ failed（不合格）/ pending（未验收，含无文件 / 缺字段）。</summary>
    public static string GetReviewStatus(string imagePath, string? datasetRoot = null)
    {
        try
        {
            string path = GetLabelmePath(imagePath, datasetRoot);
            if (!File.Exists(path)) return ReviewPending;
            var node = JsonNode.Parse(File.ReadAllText(path));
            return NormalizeReviewStatus(node?["checked"]);
        }
        catch
        {
            return ReviewPending;
        }
    }

    /// <summary>
    /// 设置图片级审核状态（checked），只更新该字段、保留 shapes 与其他字段。
    /// status 取 <see cref="ReviewApproved"/>（写 true）/ <see cref="ReviewFailed"/>（写 "failed"）/
    /// <see cref="ReviewPending"/>（写 false），与 X-AnyLabeling 三态格式互通。
    /// 若图片尚无 LabelMe JSON（例如无目标的负样本），则创建一个空 shapes 的最小 JSON，
    /// 使审核状态与「有无标注框」解耦：空标注图也可标记为合格（确认无目标）。
    /// </summary>
    public static void SetReviewStatus(string imagePath, string? datasetRoot, string status,
                                       int imageWidth = 0, int imageHeight = 0)
    {
        string path = GetLabelmePath(imagePath, datasetRoot);

        JsonObject root;
        if (File.Exists(path))
        {
            try
            {
                root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject();
            }
            catch
            {
                root = new JsonObject();
            }
        }
        else
        {
            root = new JsonObject
            {
                ["version"] = "4.3.4",
                ["flags"] = new JsonObject(),
                ["shapes"] = new JsonArray(),
                ["imagePath"] = Path.GetFileName(imagePath),
                ["imageData"] = null,
                ["imageHeight"] = imageHeight,
                ["imageWidth"] = imageWidth
            };
        }

        root["checked"] = status == ReviewApproved ? JsonValue.Create(true)
            : status == ReviewFailed ? JsonValue.Create(ReviewFailed)
            : JsonValue.Create(false);
        if (root["version"] is null) root["version"] = "4.3.4";
        if (root["flags"] is null) root["flags"] = new JsonObject();
        if (root["shapes"] is null) root["shapes"] = new JsonArray();
        if (root["imagePath"] is null) root["imagePath"] = Path.GetFileName(imagePath);
        if (root["imageData"] is null) root["imageData"] = null;
        if (root["imageHeight"] is null) root["imageHeight"] = imageHeight;
        if (root["imageWidth"] is null) root["imageWidth"] = imageWidth;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                          new UTF8Encoding(false));
    }

    /// <summary>兼容旧调用：以布尔值设置审核状态（true=合格，false=未验收）。</summary>
    public static void SetLabelmeChecked(string imagePath, string? datasetRoot, bool approved,
                                        int imageWidth = 0, int imageHeight = 0)
        => SetReviewStatus(imagePath, datasetRoot,
            approved ? ReviewApproved : ReviewPending, imageWidth, imageHeight);

    /// <summary>
    /// 判断该图片是否已有实际标注（至少一个框）。
    /// 优先看 Labelme JSON 的 shapes 数组；没有 JSON 时再看 YOLO txt 是否含有效行。
    /// 用于文件列表里「已标注 → 文件名显示为绿色」的判断。
    /// </summary>
    public static bool HasAnnotations(string imagePath, string? datasetRoot = null)
    {
        try
        {
            string jsonPath = GetLabelmePath(imagePath, datasetRoot);
            if (File.Exists(jsonPath))
            {
                // 有 JSON 就以它为准（即使 shapes 为空也不算已标注，
                // 与 LoadAnnotationFromDisk 的读取规则保持一致）
                return ShapesArrayNotEmpty(File.ReadAllText(jsonPath));
            }

            // 没有 JSON：退而看 YOLO txt 是否存在有效行
            string txtPath = Path.Combine(GetYoloDirectory(imagePath, datasetRoot),
                                          Path.GetFileNameWithoutExtension(imagePath) + ".txt");
            if (!File.Exists(txtPath)) return false;

            foreach (string line in File.ReadLines(txtPath))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 5) return true;
            }

            return false;
        }
        catch
        {
            // 文件损坏或读不到时按「未标注」处理
            return false;
        }
    }

    /// <summary>
    /// 统计该图片的标注框数量（Labelme JSON 的 shapes 条数；无 JSON 时退回数 YOLO txt 的有效行数）。
    /// 用于文件列表里显示「已标注 N 项」。文件读不到时返回 0。
    /// </summary>
    public static int CountAnnotations(string imagePath, string? datasetRoot = null)
    {
        try
        {
            string jsonPath = GetLabelmePath(imagePath, datasetRoot);
            if (File.Exists(jsonPath))
            {
                return CountShapesInJson(File.ReadAllText(jsonPath));
            }

            string txtPath = Path.Combine(GetYoloDirectory(imagePath, datasetRoot),
                                          Path.GetFileNameWithoutExtension(imagePath) + ".txt");
            if (!File.Exists(txtPath)) return 0;

            int count = 0;
            foreach (string line in File.ReadLines(txtPath))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 5) count++;
            }

            return count;
        }
        catch
        {
            // 文件损坏或读不到时按「未标注」处理
            return 0;
        }
    }

    /// <summary>
    /// 一次性读取图片的标注状态：是否有标注 + 框数量。
    /// 有 Labelme JSON 时只读一次 JSON（shapes 计数）；否则回退数 YOLO txt 有效行。
    /// 供文件列表构建使用，避免 HasAnnotations + CountAnnotations 各读/解析一遍。
    /// </summary>
    public static (bool HasAnnotation, int Count, string ReviewStatus) GetAnnotationSummary(string imagePath, string? datasetRoot = null)
    {
        try
        {
            string jsonPath = GetLabelmePath(imagePath, datasetRoot);
            if (File.Exists(jsonPath))
            {
                var (count, review) = ParseJsonSummary(File.ReadAllText(jsonPath));
                return (count > 0, count, review);
            }

            string txtPath = Path.Combine(GetYoloDirectory(imagePath, datasetRoot),
                                          Path.GetFileNameWithoutExtension(imagePath) + ".txt");
            if (!File.Exists(txtPath)) return (false, 0, ReviewPending);

            int txtCount = 0;
            foreach (string line in File.ReadLines(txtPath))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 5) txtCount++;
            }
            // YOLO txt 不承载审核状态，默认待复核
            return (txtCount > 0, txtCount, ReviewPending);
        }
        catch
        {
            // 文件损坏或读不到时按「未标注 / 待复核」处理
            return (false, 0, ReviewPending);
        }
    }

    /// <summary>一次解析 LabelMe JSON，同时得到 shapes 数量与顶层 checked 审核状态。</summary>
    private static (int Count, string ReviewStatus) ParseJsonSummary(string jsonText)
    {
        try
        {
            var node = JsonNode.Parse(jsonText);
            int count = node?["shapes"] is JsonArray shapes ? shapes.Count : 0;
            return (count, NormalizeReviewStatus(node?["checked"]));
        }
        catch
        {
            return (0, ReviewPending);
        }
    }

    /// <summary>
    /// 统计 Labelme JSON 里 shapes 数组的元素个数。
    /// 用 JsonNode.Parse 走正式 DOM，避免嵌套结构的文本扫描逻辑出错。
    /// </summary>
    private static int CountShapesInJson(string jsonText)
    {
        try
        {
            var node = JsonNode.Parse(jsonText);
            if (node?["shapes"] is JsonArray shapes) return shapes.Count;
        }
        catch
        {
            // JSON 损坏：返回 0
        }
        return 0;
    }

    /// <summary>
    /// 快速判断 Labelme JSON 里的 shapes 数组是否非空。
    /// </summary>
    private static bool ShapesArrayNotEmpty(string jsonText)
    {
        try
        {
            var node = JsonNode.Parse(jsonText);
            return node?["shapes"] is JsonArray shapes && shapes.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    // ---------------- YOLO txt ----------------

    /// <summary>
    /// YOLO 标签目录：统一放在「数据集根目录 / labels」下，并保留图片相对 images 的子目录，
    /// 例如 images/val/x.png → labels/val（支持训练集 train/val 分层布局）；
    /// 图片直接位于 images 根时映射到 labels 根（兼容扁平截图工作区）。
    /// 未给出根目录时，退回旧的推导规则（images 同级 labels，否则图片目录下 labels）。
    /// </summary>
    public static string GetYoloDirectory(string imagePath, string? datasetRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(datasetRoot))
        {
            string labelsRoot = GetLabelsDirectory(datasetRoot);
            string? subDir = TryGetRelativeImageSubDir(imagePath, GetImagesDirectory(datasetRoot));
            return string.IsNullOrEmpty(subDir) ? labelsRoot : Path.Combine(labelsRoot, subDir);
        }

        string imgDir = Path.GetDirectoryName(imagePath) ?? "";
        string parent = Path.GetDirectoryName(imgDir.TrimEnd(Path.DirectorySeparatorChar,
                                                                Path.AltDirectorySeparatorChar)) ?? "";

        if (string.Equals(Path.GetFileName(imgDir), ImagesFolderName, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(parent))
            return Path.Combine(parent, LabelsFolderName);

        return Path.Combine(imgDir, LabelsFolderName);
    }

    /// <summary>
    /// 返回 imagePath 所在目录相对 imagesRoot 的子目录（images/val/x.png → "val"；images/x.png → ""）。
    /// 图片不在 imagesRoot 之下时返回 null，调用方据此回退到扁平 labels 目录。
    /// </summary>
    private static string? TryGetRelativeImageSubDir(string imagePath, string imagesRoot)
    {
        try
        {
            string? fullImgDir = Path.GetDirectoryName(Path.GetFullPath(imagePath));
            string fullRoot = Path.GetFullPath(imagesRoot)
                                      .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.IsNullOrEmpty(fullImgDir)) return null;

            if (string.Equals(fullImgDir, fullRoot, StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            string prefix = fullRoot + Path.DirectorySeparatorChar;
            if (!fullImgDir.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return null;

            string rel = Path.GetRelativePath(fullRoot, fullImgDir);
            return rel == "." ? string.Empty : rel;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 写出 YOLO 格式的标注文件（每行：class_id cx cy w h，均为归一化值）。
    /// 未登记在类别表中的标签会被跳过（避免污染类别索引），其名称通过 skippedLabels 返回。
    /// </summary>
    public static List<string> SaveYolo(string imagePath, int imageWidth, int imageHeight,
                                        IReadOnlyList<AnnotationShape> shapes,
                                        IReadOnlyList<string> labelOrder,
                                        string? datasetRoot = null)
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
                // 未登记的标签不写入，避免污染类别索引
                if (!skipped.Contains(s.Label)) skipped.Add(s.Label);
                continue;
            }

            double cx = (s.X + s.Width / 2) / imageWidth;
            double cy = (s.Y + s.Height / 2) / imageHeight;
            double w = s.Width / imageWidth;
            double h = s.Height / imageHeight;

            sb.Append(classId).Append(' ')
              .Append(Fmt(cx)).Append(' ')
              .Append(Fmt(cy)).Append(' ')
              .Append(Fmt(w)).Append(' ')
              .Append(Fmt(h)).Append('\n');
        }

        string name = Path.GetFileNameWithoutExtension(imagePath) + ".txt";
        File.WriteAllText(Path.Combine(dir, name), sb.ToString(), new UTF8Encoding(false));

        return skipped;
    }

    /// <summary>读取 YOLO 标注文件；labels 为「类别索引 → 名称」的映射。</summary>
    public static List<AnnotationShape> LoadYolo(string imagePath, int imageWidth, int imageHeight,
                                                 IReadOnlyList<string> labelOrder,
                                                 string? datasetRoot = null)
    {
        var result = new List<AnnotationShape>();
        if (imageWidth <= 0 || imageHeight <= 0) return result;

        string dir = GetYoloDirectory(imagePath, datasetRoot);
        string name = Path.GetFileNameWithoutExtension(imagePath) + ".txt";
        string path = Path.Combine(dir, name);
        if (!File.Exists(path)) return result;

        try
        {
            foreach (string line in File.ReadAllLines(path))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 5) continue;
                if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cid)) continue;
                if (cid < 0 || cid >= labelOrder.Count) continue;

                // YOLO seg：class + 成对归一化顶点（1 + 2n 列，n>=3），还原为多边形
                if (parts.Length >= 7 && (parts.Length - 1) % 2 == 0)
                {
                    var poly = new List<List<double>>();
                    bool ok = true;
                    for (int k = 1; k + 1 < parts.Length; k += 2)
                    {
                        if (!double.TryParse(parts[k], NumberStyles.Float, CultureInfo.InvariantCulture, out double nx) ||
                            !double.TryParse(parts[k + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out double ny))
                        {
                            ok = false;
                            break;
                        }
                        poly.Add(new List<double> { nx * imageWidth, ny * imageHeight });
                    }

                    if (ok && poly.Count >= 3)
                    {
                        var polyShape = new AnnotationShape
                        {
                            Label = labelOrder[cid],
                            ShapeType = "polygon",
                            PolygonPoints = poly
                        };
                        polyShape.EnsureBoundsFromPolygon();
                        result.Add(polyShape);
                    }
                    continue;
                }

                // YOLO 检测：class cx cy w h（恰好 5 列）
                if (parts.Length != 5) continue;
                if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double cx)) continue;
                if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double cy)) continue;
                if (!double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double w)) continue;
                if (!double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double h)) continue;

                double bw = w * imageWidth;
                double bh = h * imageHeight;
                double bx = cx * imageWidth - bw / 2;
                double by = cy * imageHeight - bh / 2;

                result.Add(new AnnotationShape
                {
                    Label = labelOrder[cid],
                    X = bx,
                    Y = by,
                    Width = bw,
                    Height = bh
                });
            }
        }
        catch
        {
            // 忽略无法解析的行
        }

        return result;
    }

    private static int IndexOfLabel(IReadOnlyList<string> labelOrder, string label)
    {
        for (int i = 0; i < labelOrder.Count; i++)
            if (string.Equals(labelOrder[i], label, StringComparison.Ordinal))
                return i;
        return -1;
    }

    /// <summary>
    /// 找出尚未登记到类别表里的标签（去重）。
    /// 这些标签无法映射为 YOLO 的 class_id，写 txt 时会被跳过。
    /// </summary>
    public static List<string> FindUnmappedLabels(IReadOnlyList<AnnotationShape> shapes,
                                                   IReadOnlyList<string> labelOrder)
    {
        var result = new List<string>();
        foreach (var s in shapes)
        {
            if (IndexOfLabel(labelOrder, s.Label) < 0 && !result.Contains(s.Label))
                result.Add(s.Label);
        }
        return result;
    }

    private static string Fmt(double v) =>
        v.ToString("0.000000", CultureInfo.InvariantCulture);

    /// <summary>
    /// 批量从数据集所有标注文件中删除指定标签：
    ///   遍历 images 目录下的 Labelme JSON，删除 shapes 里 label == labelToRemove 的项，
    ///   然后用剩余标签列表重写 JSON 与 YOLO txt（YOLO 的 class index 会根据 remainingLabels 重新映射）。
    /// </summary>
    /// <returns>实际删到了该标签框的图片文件数（即被影响的图片数）。</returns>
    public static int RemoveLabelFromAllAnnotations(string labelToRemove, string datasetRoot,
                                                    IReadOnlyList<string> remainingLabels)
    {
        int affected = 0;
        if (string.IsNullOrWhiteSpace(labelToRemove) || string.IsNullOrWhiteSpace(datasetRoot))
            return 0;
        if (!Directory.Exists(GetImagesDirectory(datasetRoot)))
            return 0;

        var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".bmp", ".webp" };

        foreach (string imgPath in Directory.EnumerateFiles(GetImagesDirectory(datasetRoot)))
        {
            if (!exts.Contains(Path.GetExtension(imgPath))) continue;

            string jsonPath = GetLabelmePath(imgPath, datasetRoot);
            if (!File.Exists(jsonPath)) continue;

            List<AnnotationShape> shapes;
            int imgW = 0, imgH = 0;
            try
            {
                var node = JsonNode.Parse(File.ReadAllText(jsonPath));
                imgW = node?["imageWidth"]?.GetValue<int>() ?? 0;
                imgH = node?["imageHeight"]?.GetValue<int>() ?? 0;
                shapes = LoadLabelme(imgPath, datasetRoot);
            }
            catch
            {
                continue;
            }

            int before = shapes.Count;
            shapes.RemoveAll(s => string.Equals(s.Label, labelToRemove, StringComparison.Ordinal));
            if (shapes.Count == before) continue; // 这张图没用到这个标签

            SaveLabelme(imgPath, imgW, imgH, shapes, datasetRoot);
            SaveYolo(imgPath, imgW, imgH, shapes, remainingLabels, datasetRoot);
            affected++;
        }

        return affected;
    }

    /// <summary>
    /// 批量从数据集所有标注文件中重命名指定标签：
    ///   遍历 images 目录下的 Labelme JSON，把 shapes 里 label == oldName 改成 newName，
    ///   然后重写 JSON 与 YOLO txt（YOLO class index 根据 remainingLabels 重新映射）。
    /// </summary>
    /// <returns>实际改到了该标签框的图片文件数。</returns>
    public static int RenameLabelInAllAnnotations(string oldName, string newName, string datasetRoot,
                                                    IReadOnlyList<string> allLabels)
    {
        int affected = 0;
        if (string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName) || string.IsNullOrWhiteSpace(datasetRoot))
            return 0;
        if (!Directory.Exists(GetImagesDirectory(datasetRoot)))
            return 0;

        var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".bmp", ".webp" };

        foreach (string imgPath in Directory.EnumerateFiles(GetImagesDirectory(datasetRoot)))
        {
            if (!exts.Contains(Path.GetExtension(imgPath))) continue;

            string jsonPath = GetLabelmePath(imgPath, datasetRoot);
            if (!File.Exists(jsonPath)) continue;

            List<AnnotationShape> shapes;
            int imgW = 0, imgH = 0;
            try
            {
                var node = JsonNode.Parse(File.ReadAllText(jsonPath));
                imgW = node?["imageWidth"]?.GetValue<int>() ?? 0;
                imgH = node?["imageHeight"]?.GetValue<int>() ?? 0;
                shapes = LoadLabelme(imgPath, datasetRoot);
            }
            catch
            {
                continue;
            }

            int before = shapes.Count(s => string.Equals(s.Label, oldName, StringComparison.Ordinal));
            if (before == 0) continue;

            foreach (var s in shapes.Where(s => string.Equals(s.Label, oldName, StringComparison.Ordinal)))
                s.Label = newName;

            SaveLabelme(imgPath, imgW, imgH, shapes, datasetRoot);
            SaveYolo(imgPath, imgW, imgH, shapes, allLabels, datasetRoot);
            affected++;
        }

        return affected;
    }

    // ---------------- YAML 类别导入 ----------------

    /// <summary>
    /// 从 Ultralytics 风格的 YAML 解析类别列表。
    /// 支持三种写法：
    ///   names: [a, b, c]          —— 行内列表
    ///   names:                    —— 换行后用 "0: a" 映射（YOLO 训练配置的标准写法）
    ///   names:                    —— 换行后用 "- a" 列表
    /// </summary>
    public static List<string> ParseYamlNames(string yamlText)
    {
        var result = new List<string>();
        bool inNames = false;

        foreach (string raw in yamlText.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            string trimmed = line.Trim();

            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            // 尚未进入 names 段
            if (!inNames)
            {
                if (!trimmed.StartsWith("names:", StringComparison.Ordinal)) continue;

                string rest = trimmed["names:".Length..].Trim();
                inNames = true;

                if (rest.StartsWith('[') && rest.EndsWith(']'))
                {
                    // 行内列表：names: [a, b, c]
                    foreach (string part in rest[1..^1].Split(','))
                    {
                        string value = part.Trim().Trim('"', '\'');
                        if (value.Length > 0) result.Add(value);
                    }
                    inNames = false;
                }
                else if (rest.Length > 0)
                {
                    // 行内单值：names: a
                    result.Add(rest.Trim('"', '\''));
                    inNames = false;
                }
                // rest 为空：继续读取后续缩进行
                continue;
            }

            // names 段内的列表写法：- a
            if (trimmed == "-" || trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                string value = trimmed.TrimStart('-').Trim().Trim('"', '\'');
                if (value.Length > 0) result.Add(value);
                continue;
            }

            // names 段内的映射写法：0: a
            int colon = trimmed.IndexOf(':');
            if (colon < 0)
            {
                inNames = false;
                continue;
            }

            string key = trimmed[..colon].Trim();
            string name = trimmed[(colon + 1)..].Trim().Trim('"', '\'');

            if (key.Length == 0 || !int.TryParse(key, out _) || name.Length == 0)
            {
                inNames = false;
                continue;
            }

            result.Add(name);
        }

        return result;
    }

    /// <summary>
    /// 写出目录级标签文件 tag.yaml，结构固定为：
    ///   path: &lt;标签文件所在目录&gt;
    ///   train: images
    ///   val: images
    ///   nc: &lt;类别数&gt;
    ///   names: 0: xxx ...
    /// 原文件里其它自定义字段会原样保留，避免破坏用户已有的训练配置。
    /// </summary>
    public static void WriteTagYaml(string path, IReadOnlyList<string> names)
    {
        string root = Path.GetDirectoryName(path) ?? "";

        var sb = new StringBuilder();

        // 保留原文件里的其它自定义字段（path / train / val / nc / names 除外）
        string? existing = TryReadText(path);
        if (!string.IsNullOrEmpty(existing))
        {
            bool inNames = false;

            foreach (string raw in existing.Replace("\r\n", "\n").Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                string trimmed = line.Trim();

                if (inNames)
                {
                    // names 块内的缩进行整体丢弃，直到遇到非缩进的顶层字段
                    if (trimmed.Length == 0) continue;
                    if (char.IsWhiteSpace(line[0])) continue;
                    inNames = false;
                }

                if (trimmed.StartsWith("names:", StringComparison.OrdinalIgnoreCase))
                {
                    inNames = true;
                    continue;
                }

                if (trimmed.StartsWith("nc:", StringComparison.OrdinalIgnoreCase)) continue;
                if (trimmed.StartsWith("path:", StringComparison.OrdinalIgnoreCase)) continue;
                if (trimmed.StartsWith("train:", StringComparison.OrdinalIgnoreCase)) continue;
                if (trimmed.StartsWith("val:", StringComparison.OrdinalIgnoreCase)) continue;

                sb.Append(line).Append('\n');
            }
        }

        sb.Append("path: ").Append(NormalizePath(root)).Append('\n');
        sb.Append("train: images\n");
        sb.Append("val: images\n");
        sb.Append("nc: ").Append(names.Count).Append('\n');
        sb.Append("names:\n");

        for (int i = 0; i < names.Count; i++)
            sb.Append("  ").Append(i).Append(": ").Append(names[i]).Append('\n');

        if (!string.IsNullOrEmpty(root)) Directory.CreateDirectory(root);

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    /// <summary>把路径统一成正斜杠形式（与 Ultralytics 的写法一致）。</summary>
    private static string NormalizePath(string path)
    {
        return path.Replace('\\', '/');
    }

    /// <summary>读取文本文件；不存在或失败时返回 null。</summary>
    private static string? TryReadText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch
        {
            return null;
        }
    }
}
