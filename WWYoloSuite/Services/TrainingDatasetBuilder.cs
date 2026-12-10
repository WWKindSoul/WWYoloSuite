using System.Globalization;
using System.IO;
using System.Text;

namespace WWYoloSuite;

/// <summary>训练任务类型（与 Ultralytics 的 task 参数对齐）。</summary>
internal enum TrainingTaskKind
{
    /// <summary>目标检测：5 列归一化 cx cy w h（矩形/外接框）。</summary>
    Detect,

    /// <summary>实例分割：class + 成对归一化多边形顶点。</summary>
    Segment,

    /// <summary>旋转框检测：class + 4 个归一化角点（9 列）。</summary>
    Obb
}

/// <summary>训练数据集构建选项。</summary>
internal sealed class TrainingBuildOptions
{
    /// <summary>跳过没有任何有效标注的图片（默认 false：保留空标签图作为背景负样本）。</summary>
    public bool SkipEmptyFiles { get; init; }

    /// <summary>仅纳入顶层 checked=true 的已审核图片（默认 false，向后兼容）。</summary>
    public bool OnlyApproved { get; init; }
}

/// <summary>任务类型与字符串/中文显示的转换（配置 JSON 与 worker 脚本共用）。</summary>
internal static class TrainingTaskKinds
{
    public static TrainingTaskKind Parse(string? key) => (key ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "segment" or "seg" => TrainingTaskKind.Segment,
        "obb" => TrainingTaskKind.Obb,
        _ => TrainingTaskKind.Detect
    };

    public static string ToKey(TrainingTaskKind task) => task switch
    {
        TrainingTaskKind.Segment => "segment",
        TrainingTaskKind.Obb => "obb",
        _ => "detect"
    };

    public static string DisplayName(TrainingTaskKind task) => task switch
    {
        TrainingTaskKind.Segment => "分割 Segment",
        TrainingTaskKind.Obb => "旋转框 OBB",
        _ => "检测 Detect"
    };
}

/// <summary>
/// 训练数据集准备：把当前工作区的「图片 + Labelme 标注」按指定比例随机切分成
/// train / val，输出到实验目录下的 dataset 子目录（Ultralytics 标准布局）：
///
///   detect/&lt;Name&gt;/dataset/
///     data.yaml
///     images/train/*.jpg   images/val/*.jpg
///     labels/train/*.txt   labels/val/*.txt
///
/// 图片用复制（Windows 下符号链接通常需要额外权限），标注从 Labelme JSON 按
/// 当前类别顺序转换为对应任务的 YOLO txt：
/// - Detect：归一化矩形框（class cx cy w h），polygon/rotation/quad/circle 取外接框；
/// - Segment：class + 成对归一化顶点，polygon/quad 保留真实顶点，circle 离散为圆弧多边形，rotation/rectangle 转外接四角；
/// - OBB：class + 4 个归一化角点（rotation 原生四点，quad 凸四边形取四点，其余取外接四角）。
/// 未登记类别的框会被跳过。
/// </summary>
internal static class TrainingDatasetBuilder
{
    /// <summary>切分结果。</summary>
    public sealed class Result
    {
        public bool Success;
        public string DataYamlPath = "";
        public string Message = "";
        public int TrainCount;
        public int ValCount;
        public int SkippedImages;
        public int TotalBoxes;

        /// <summary>因审核 / 空标注过滤选项导致候选图片为 0（训练入口应阻止静默回退到旧 data.yaml）。</summary>
        public bool FilteredToEmpty;

        /// <summary>本次构建使用的任务类型 key（detect/segment/obb）。</summary>
        public string TaskKey = "detect";

        /// <summary>构建过程中的非致命告警（降级几何、跳过图片等），供训练日志展示。</summary>
        public List<string> Warnings = new();

        /// <summary>按形状中文名累计的降级数量（非该任务原生几何被转成标准格式）。</summary>
        public Dictionary<string, int> DegradedByKind = new();

        /// <summary>Segment 构建中圆形被离散为圆弧多边形的数量（不再退化为外接方块）。</summary>
        public int CircleDiscretizedCount;
    }

    /// <summary>
    /// 构建切分数据集（旧签名：默认 Detect 任务、默认选项，保持向后兼容）。
    /// </summary>
    public static Result Build(string workspaceRoot, string outputDir, double ratio,
                               IReadOnlyList<string> labelOrder,
                               IReadOnlyList<string> imageExtensions)
        => Build(workspaceRoot, outputDir, ratio, labelOrder, imageExtensions,
                 TrainingTaskKind.Detect, new TrainingBuildOptions());

    /// <summary>
    /// 构建切分数据集。
    /// </summary>
    /// <param name="workspaceRoot">数据集根目录（含 images/ 与 tag.yaml）</param>
    /// <param name="outputDir">输出目录（detect/&lt;Name&gt;/dataset）</param>
    /// <param name="ratio">训练集比例（0~1），例如 0.8</param>
    /// <param name="labelOrder">类别顺序（tag.yaml 的 names，决定 class_id）</param>
    /// <param name="imageExtensions">识别为图片的扩展名</param>
    /// <param name="task">训练任务类型（Detect/Segment/Obb）</param>
    /// <param name="options">构建选项（跳过空标签、仅审核通过）</param>
    public static Result Build(string workspaceRoot, string outputDir, double ratio,
                               IReadOnlyList<string> labelOrder,
                               IReadOnlyList<string> imageExtensions,
                               TrainingTaskKind task, TrainingBuildOptions options)
    {
        var result = new Result { TaskKey = TrainingTaskKinds.ToKey(task) };
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            result.Message = "数据集根目录不存在";
            return result;
        }

        options ??= new TrainingBuildOptions();
        ratio = Math.Clamp(ratio, 0.05, 0.95);
        string imagesSrc = LabelmeIO.GetImagesDirectory(workspaceRoot);

        // 1. 收集工作区图片（只取 images 目录下、且有同名 Labelme JSON 的）
        var candidates = new List<ImageEntry>();
        if (Directory.Exists(imagesSrc))
        {
            foreach (string file in Directory.GetFiles(imagesSrc))
            {
                string ext = Path.GetExtension(file);
                if (string.IsNullOrEmpty(ext)) continue;
                bool isImage = false;
                foreach (string e in imageExtensions)
                {
                    if (string.Equals(ext, e, StringComparison.OrdinalIgnoreCase)) { isImage = true; break; }
                }
                if (!isImage) continue;

                string jsonPath = LabelmeIO.GetLabelmePath(file, workspaceRoot);
                if (!File.Exists(jsonPath)) continue;

                // 仅审核通过：复用导出侧同款读取（顶层 checked=true）
                if (options.OnlyApproved &&
                    LabelmeIO.TryReadLabelmeChecked(file, workspaceRoot) != true)
                {
                    continue;
                }

                // 跳过空标注：候选阶段先按 shapes 数量排除，保证 train/val 切分基数不含空图；
                // WriteSplit 阶段还会按「是否生成有效 YOLO 行」兜底（类别未登记 / 几何转换失败）。
                if (options.SkipEmptyFiles &&
                    LabelmeIO.LoadLabelme(file, workspaceRoot).Count == 0)
                {
                    result.SkippedImages++;
                    continue;
                }

                candidates.Add(new ImageEntry(file, jsonPath));
            }
        }

        if (candidates.Count == 0)
        {
            result.FilteredToEmpty = options.OnlyApproved || options.SkipEmptyFiles;
            result.Message = options.OnlyApproved
                ? "工作区没有找到「已审核通过」且带标注的图片，请先在标注页审核或关闭「仅训练合格」"
                : "工作区没有找到带标注的图片，请先在截图/标注页完成标注";
            return result;
        }

        // 2. 按固定种子确定性洗牌后按比例切分。
        //    用固定种子是为了让「继续训练」时 train/val 划分保持一致，
        //    否则每次划分都不同，验证指标无法与上一轮对比。
        //    先按文件名排序，保证文件枚举顺序变化时结果依旧稳定。
        candidates.Sort((a, b) => string.Compare(
            Path.GetFileName(a.ImagePath), Path.GetFileName(b.ImagePath),
            StringComparison.OrdinalIgnoreCase));
        var shuffled = Shuffle(candidates, SplitSeed);
        int trainCount = Math.Clamp((int)Math.Round(shuffled.Count * ratio), 1, Math.Max(1, shuffled.Count - 1));
        var trainSet = shuffled.Take(trainCount).ToList();
        var valSet = shuffled.Skip(trainCount).ToList();

        // 3. 准备输出目录（先清空旧切分结果，避免上一轮的残留文件造成 train/val 数据泄漏）
        string imgTrain = Path.Combine(outputDir, "images", "train");
        string imgVal = Path.Combine(outputDir, "images", "val");
        string lblTrain = Path.Combine(outputDir, "labels", "train");
        string lblVal = Path.Combine(outputDir, "labels", "val");
        foreach (string d in new[] { imgTrain, imgVal, lblTrain, lblVal })
        {
            Directory.CreateDirectory(d);
            ClearDirectoryFiles(d);
        }

        // 4. 复制图片 + 生成对应任务的 YOLO txt
        int totalBoxes = 0;
        int trainWritten = 0, valWritten = 0;
        WriteSplit(trainSet, imgTrain, lblTrain, workspaceRoot, labelOrder, task, options, ref totalBoxes, ref result, ref trainWritten);
        WriteSplit(valSet, imgVal, lblVal, workspaceRoot, labelOrder, task, options, ref totalBoxes, ref result, ref valWritten);

        // 5. 生成 data.yaml（Detect/Segment/OBB 的目录结构与 names 一致，任务由 worker 的 task= 区分）
        string dataYaml = Path.Combine(outputDir, "data.yaml");
        var sb = new StringBuilder();
        sb.Append("path: ").Append(NormalizePath(outputDir)).Append('\n');
        sb.Append("train: images/train\n");
        sb.Append("val: images/val\n");
        sb.Append("nc: ").Append(labelOrder.Count).Append('\n');
        sb.Append("names:\n");
        for (int i = 0; i < labelOrder.Count; i++)
            sb.Append("  ").Append(i).Append(": ").Append(labelOrder[i]).Append('\n');
        File.WriteAllText(dataYaml, sb.ToString(), new UTF8Encoding(false));

        result.Success = true;
        result.DataYamlPath = dataYaml;
        // 以实际复制/写入成功的图片数为准（SkipEmptyFiles / 尺寸缺失 / 复制失败会在 WriteSplit 内跳过）
        result.TrainCount = trainWritten;
        result.ValCount = valWritten;
        result.TotalBoxes = totalBoxes;

        string unit = task switch
        {
            TrainingTaskKind.Segment => "个分割多边形",
            TrainingTaskKind.Obb => "个旋转框",
            _ => "个检测框"
        };
        result.Message = $"数据集已准备（{TrainingTaskKinds.DisplayName(task)}）：训练 {result.TrainCount} 张，验证 {result.ValCount} 张，共 {totalBoxes} {unit}";

        // 降级几何汇总（非该任务原生的形状被转成标准格式）
        if (result.DegradedByKind.Count > 0)
        {
            var parts = result.DegradedByKind
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => $"{kv.Value} 个{kv.Key}");
            result.Warnings.Add("以下几何已按当前任务格式转换：" + string.Join("、", parts));
        }
        if (result.CircleDiscretizedCount > 0)
        {
            result.Warnings.Add($"分割任务中 {result.CircleDiscretizedCount} 个圆形已按 {LabelmeIO.CircleSegmentCount} 点圆弧多边形离散为分割顶点（非外接方块）。");
        }
        if (result.SkippedImages > 0)
            result.Warnings.Add($"跳过 {result.SkippedImages} 张图片（复制失败、尺寸缺失或无有效标注）");
        if (result.ValCount == 0)
            result.Warnings.Add("验证集为空：当前合格/有效图片过少，无法划分验证集，建议先审核更多图片或调低训练比例。");

        return result;
    }

    private static void WriteSplit(List<ImageEntry> entries, string imgDir, string lblDir,
                                   string workspaceRoot, IReadOnlyList<string> labelOrder,
                                   TrainingTaskKind task, TrainingBuildOptions options,
                                   ref int totalBoxes, ref Result result, ref int written)
    {
        foreach (var entry in entries)
        {
            string name = Path.GetFileNameWithoutExtension(entry.ImagePath);
            string ext = Path.GetExtension(entry.ImagePath);

            // 读取图片尺寸（LabelMe JSON 的 imageWidth/imageHeight）；失败则无法归一化，跳过该图
            if (!LabelmeIO.TryReadLabelmeImageSize(entry.ImagePath, workspaceRoot, out int imgW, out int imgH)
                || imgW <= 0 || imgH <= 0)
            {
                result.SkippedImages++;
                result.Warnings.Add($"跳过（缺少有效尺寸）：{Path.GetFileName(entry.ImagePath)}");
                continue;
            }

            var shapes = LabelmeIO.LoadLabelme(entry.ImagePath, workspaceRoot);
            var lines = new List<string>();

            foreach (var s in shapes)
            {
                int classId = IndexOf(labelOrder, s.Label);
                if (classId < 0) continue;              // 未登记类别跳过

                string? line = task switch
                {
                    TrainingTaskKind.Segment => BuildSegmentLine(s, classId, imgW, imgH, result),
                    TrainingTaskKind.Obb => BuildObbLine(s, classId, imgW, imgH, result),
                    _ => BuildDetectLine(s, classId, imgW, imgH, result)
                };
                if (line != null)
                {
                    lines.Add(line);
                    totalBoxes++;
                }
            }

            // 跳过空标签：无任何有效行时不复制图片、不写 txt
            if (options.SkipEmptyFiles && lines.Count == 0)
            {
                result.SkippedImages++;
                continue;
            }

            // 复制图片（覆盖同名旧文件）
            string destImg = Path.Combine(imgDir, name + ext);
            try
            {
                File.Copy(entry.ImagePath, destImg, overwrite: true);
            }
            catch
            {
                result.SkippedImages++;
                continue;
            }

            // 写 YOLO txt（lines 为空时写 0 字节文件，作为背景负样本；Ultralytics 支持空标签）
            string destLbl = Path.Combine(lblDir, name + ".txt");
            File.WriteAllText(destLbl,
                lines.Count == 0 ? "" : string.Join("\n", lines) + "\n",
                new UTF8Encoding(false));
            written++;
        }
    }

    /// <summary>Detect：class cx cy w h（外接框归一化）。</summary>
    private static string? BuildDetectLine(AnnotationShape s, int classId, int imgW, int imgH, Result result)
    {
        double cx = (s.X + s.Width / 2) / imgW;
        double cy = (s.Y + s.Height / 2) / imgH;
        double w = s.Width / imgW;
        double h = s.Height / imgH;

        // 非矩形几何在检测通道统一取外接框，记录降级
        if (!string.Equals(s.ShapeType, "rectangle", StringComparison.OrdinalIgnoreCase))
            AccumulateDegraded(result, ShapeDisplayName(s));

        return string.Create(CultureInfo.InvariantCulture,
            $"{classId} {Fmt(cx)} {Fmt(cy)} {Fmt(w)} {Fmt(h)}");
    }

    /// <summary>Segment：class + 成对归一化顶点（polygon/quad 真实顶点，circle 圆弧离散，rotation/rectangle 外接四角）。</summary>
    private static string? BuildSegmentLine(AnnotationShape s, int classId, int imgW, int imgH, Result result)
    {
        // rotation 在分割通道丢失角度，转外接四角并记录降级；
        // circle 离散为圆弧多边形（保留圆形轮廓），不计降级；
        // rectangle 转四角是 seg 格式的标准要求，polygon/quad 保留真实顶点，均不告警。
        if (s.IsRotation)
            AccumulateDegraded(result, ShapeDisplayName(s));
        if (s.IsCircle && LabelmeIO.GetCirclePolygonPoints(s) is { Count: >= 3 })
            result.CircleDiscretizedCount++;

        var pts = LabelmeIO.GetSegmentationPoints(s);
        if (pts == null || pts.Count < 3) return null;

        var sb = new StringBuilder();
        sb.Append(classId);
        foreach (var p in pts)
        {
            double nx = Math.Clamp(p[0] / imgW, 0.0, 1.0);
            double ny = Math.Clamp(p[1] / imgH, 0.0, 1.0);
            sb.Append(' ').Append(Fmt(nx)).Append(' ').Append(Fmt(ny));
        }
        return sb.ToString();
    }

    /// <summary>OBB：class + 4 个归一化角点（9 列）。</summary>
    private static string? BuildObbLine(AnnotationShape s, int classId, int imgW, int imgH, Result result)
    {
        bool native = false;
        List<List<double>>? corners = null;

        if (s.IsRotation && s.PolygonPoints is { Count: >= 4 })
        {
            // 旋转框：原生 4 角点（左上、右上、右下、左下，顺时针）
            corners = s.PolygonPoints.Take(4)
                .Select(p => new List<double> { p[0], p[1] }).ToList();
            native = true;
        }
        else if (s.IsQuadrilateral && s.PolygonPoints is { Count: >= 4 })
        {
            var quad = s.PolygonPoints.Take(4)
                .Select(p => new List<double> { p[0], p[1] }).ToList();
            if (IsConvexQuad(quad))
            {
                corners = quad;
                native = true;
            }
            else
            {
                // 凹/自交四边形无法作为 OBB，降级为轴对齐外接框四角
                corners = AxisAlignedCorners(s);
                AccumulateDegraded(result, "凹四边形");
            }
        }
        else
        {
            // rectangle/circle/polygon：统一取轴对齐外接框四角
            corners = AxisAlignedCorners(s);
        }

        if (!native && !string.Equals(s.ShapeType, "rectangle", StringComparison.OrdinalIgnoreCase))
            AccumulateDegraded(result, ShapeDisplayName(s));
        else if (!native && string.Equals(s.ShapeType, "rectangle", StringComparison.OrdinalIgnoreCase))
            AccumulateDegraded(result, "矩形");

        if (corners == null || corners.Count < 4) return null;

        var sb = new StringBuilder();
        sb.Append(classId);
        for (int i = 0; i < 4; i++)
        {
            double nx = Math.Clamp(corners[i][0] / imgW, 0.0, 1.0);
            double ny = Math.Clamp(corners[i][1] / imgH, 0.0, 1.0);
            sb.Append(' ').Append(Fmt(nx)).Append(' ').Append(Fmt(ny));
        }
        return sb.ToString();
    }

    /// <summary>轴对齐外接框的 4 个角点（左上、右上、右下、左下）。</summary>
    private static List<List<double>> AxisAlignedCorners(AnnotationShape s) => new()
    {
        new List<double> { s.X, s.Y },
        new List<double> { s.Right, s.Y },
        new List<double> { s.Right, s.Bottom },
        new List<double> { s.X, s.Bottom }
    };

    /// <summary>判断 4 点是否为凸四边形（相邻边叉积同号且面积非零）；凹/自交返回 false。</summary>
    private static bool IsConvexQuad(IReadOnlyList<List<double>> pts)
    {
        if (pts == null || pts.Count < 4) return false;
        int sign = 0;
        for (int i = 0; i < 4; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % 4];
            var c = pts[(i + 2) % 4];
            double cross = (b[0] - a[0]) * (c[1] - b[1]) - (b[1] - a[1]) * (c[0] - b[0]);
            if (Math.Abs(cross) < 1e-6) continue;
            int s = cross > 0 ? 1 : -1;
            if (sign == 0) sign = s;
            else if (sign != s) return false;
        }
        return sign != 0;
    }

    private static void AccumulateDegraded(Result result, string kindName)
    {
        result.DegradedByKind.TryGetValue(kindName, out int n);
        result.DegradedByKind[kindName] = n + 1;
    }

    private static string ShapeDisplayName(AnnotationShape s) =>
        LabelmeIO.GetShapeExportKind(s) switch
        {
            LabelmeIO.ShapeExportKind.Polygon => "多边形",
            LabelmeIO.ShapeExportKind.Quadrilateral => "四边形",
            LabelmeIO.ShapeExportKind.Rotation => "旋转框",
            LabelmeIO.ShapeExportKind.Circle => "圆形",
            _ => "矩形"
        };

    private sealed record ImageEntry(string ImagePath, string JsonPath);

    /// <summary>切分使用的固定随机种子，保证同样输入得到同样划分。</summary>
    private const int SplitSeed = 20261205;

    /// <summary>
    /// 确定性洗牌（Fisher-Yates + 固定种子）。
    /// 与 Random.Next() 的 OrderBy 排序不同，这里不依赖比较器的稳定性，
    /// 相同输入必定得到完全相同的顺序。
    /// </summary>
    private static List<ImageEntry> Shuffle(List<ImageEntry> source, int seed)
    {
        var list = new List<ImageEntry>(source);
        var rng = new Random(seed);
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
        return list;
    }

    /// <summary>
    /// 清空目录下的旧文件（只删文件，不删目录本身）。
    /// 切分复用同一输出目录时必须调用，否则上一轮的残留图片会留在 train/val 里，
    /// 造成同一张图同时出现在训练集和验证集（数据泄漏）。
    /// </summary>
    private static void ClearDirectoryFiles(string dir)
    {
        try
        {
            foreach (string file in Directory.GetFiles(dir))
            {
                try { File.Delete(file); } catch { /* 单个文件删不掉不影响整体 */ }
            }
        }
        catch { /* 目录不可访问时跳过 */ }
    }

    private static int IndexOf(IReadOnlyList<string> labels, string label)
    {
        for (int i = 0; i < labels.Count; i++)
            if (string.Equals(labels[i], label, StringComparison.Ordinal)) return i;
        return -1;
    }

    private static string Fmt(double v) => v.ToString("0.000000", CultureInfo.InvariantCulture);

    private static string NormalizePath(string path) => path.Replace('\\', '/');
}
