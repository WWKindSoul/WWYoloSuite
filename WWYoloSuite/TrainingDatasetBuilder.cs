using System.Globalization;
using System.IO;
using System.Text;

namespace WWYoloSuite;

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
/// 当前类别顺序转换为 YOLO txt（归一化矩形框），未登记类别的框会被跳过。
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
    }

    /// <summary>
    /// 构建切分数据集。
    /// </summary>
    /// <param name="workspaceRoot">数据集根目录（含 images/ 与 tag.yaml）</param>
    /// <param name="outputDir">输出目录（detect/&lt;Name&gt;/dataset）</param>
    /// <param name="ratio">训练集比例（0~1），例如 0.8</param>
    /// <param name="labelOrder">类别顺序（tag.yaml 的 names，决定 class_id）</param>
    /// <param name="imageExtensions">识别为图片的扩展名</param>
    public static Result Build(string workspaceRoot, string outputDir, double ratio,
                               IReadOnlyList<string> labelOrder,
                               IReadOnlyList<string> imageExtensions)
    {
        var result = new Result();
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            result.Message = "数据集根目录不存在";
            return result;
        }

        ratio = Math.Clamp(ratio, 0.05, 0.95);
        string imagesSrc = LabelmeIO.GetImagesDirectory(workspaceRoot);

        // 1. 收集工作区图片（只取 images 目录下、且有有效标注的）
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

                candidates.Add(new ImageEntry(file, jsonPath));
            }
        }

        if (candidates.Count == 0)
        {
            result.Message = "工作区没有找到带标注的图片，请先在截图/标注页完成标注";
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

        // 4. 复制图片 + 生成 YOLO txt
        int totalBoxes = 0;
        WriteSplit(trainSet, imgTrain, lblTrain, labelOrder, ref totalBoxes, ref result);
        WriteSplit(valSet, imgVal, lblVal, labelOrder, ref totalBoxes, ref result);

        // 5. 生成 data.yaml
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
        result.TrainCount = trainSet.Count;
        result.ValCount = valSet.Count;
        result.TotalBoxes = totalBoxes;
        result.Message = $"数据集已准备：训练 {trainSet.Count} 张，验证 {valSet.Count} 张，共 {totalBoxes} 个矩形框";
        return result;
    }

    private static void WriteSplit(List<ImageEntry> entries, string imgDir, string lblDir,
                                   IReadOnlyList<string> labelOrder, ref int totalBoxes,
                                   ref Result result)
    {
        foreach (var entry in entries)
        {
            string name = Path.GetFileNameWithoutExtension(entry.ImagePath);
            string ext = Path.GetExtension(entry.ImagePath);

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

            // 读取标注并生成 YOLO txt（矩形框 → 归一化 cx cy w h）
            int imgW = 0, imgH = 0;
            try
            {
                var doc = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(entry.JsonPath));
                if (doc?["imageWidth"] is System.Text.Json.Nodes.JsonValue wv) imgW = wv.GetValue<int>();
                if (doc?["imageHeight"] is System.Text.Json.Nodes.JsonValue hv) imgH = hv.GetValue<int>();
            }
            catch { /* 尺寸读取失败则跳过该图标注 */ }

            var shapes = LabelmeIO.LoadLabelme(entry.ImagePath);
            var sb = new StringBuilder();
            foreach (var s in shapes)
            {
                int classId = IndexOf(labelOrder, s.Label);
                if (classId < 0) continue;              // 未登记类别跳过
                if (imgW <= 0 || imgH <= 0) continue;

                double cx = (s.X + s.Width / 2) / imgW;
                double cy = (s.Y + s.Height / 2) / imgH;
                double w = s.Width / imgW;
                double h = s.Height / imgH;

                sb.Append(classId).Append(' ')
                  .Append(Fmt(cx)).Append(' ')
                  .Append(Fmt(cy)).Append(' ')
                  .Append(Fmt(w)).Append(' ')
                  .Append(Fmt(h)).Append('\n');
                totalBoxes++;
            }

            string destLbl = Path.Combine(lblDir, name + ".txt");
            File.WriteAllText(destLbl, sb.ToString(), new UTF8Encoding(false));
        }
    }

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
