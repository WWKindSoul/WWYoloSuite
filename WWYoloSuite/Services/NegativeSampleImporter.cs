using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Media.Imaging;

namespace WWYoloSuite;

/// <summary>
/// M2.5 负样本一键入库：把「无目标误报测试」选中的图片复制到标注工作区 images/ 根，
/// 写入空 Labelme JSON（shapes=[]）与空 YOLO txt，使其能被 TrainingDatasetBuilder 识别为
/// 负样本（空标注）参与下一轮训练；同时在工作区写 negative_imported.json 清单，支持撤销。
/// 训练构建器只收集 images/ 顶层且存在 Labelme JSON 的图片，因此空 JSON 是必需的；
/// 仅写空 YOLO txt 会被构建器跳过。
/// </summary>
internal static class NegativeSampleImporter
{
    public const string ManifestFileName = "negative_imported.json";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string GetManifestPath(string workspaceRoot) =>
        Path.Combine(workspaceRoot, ManifestFileName);

    public static NegativeImportManifest LoadManifest(string workspaceRoot)
    {
        try
        {
            string path = GetManifestPath(workspaceRoot);
            if (!File.Exists(path))
                return new NegativeImportManifest
                {
                    WorkspaceRoot = workspaceRoot,
                    CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                };

            var manifest = JsonSerializer.Deserialize<NegativeImportManifest>(File.ReadAllText(path), JsonOpts);
            return manifest ?? new NegativeImportManifest { WorkspaceRoot = workspaceRoot };
        }
        catch
        {
            return new NegativeImportManifest { WorkspaceRoot = workspaceRoot };
        }
    }

    public static void SaveManifest(NegativeImportManifest manifest)
    {
        string path = GetManifestPath(manifest.WorkspaceRoot);
        File.WriteAllText(path, JsonSerializer.Serialize(manifest, JsonOpts), new UTF8Encoding(false));
    }

    /// <summary>
    /// 把源图片导入工作区。metaByPath 可选（源绝对路径 → 误报摘要，写入清单）。
    /// </summary>
    public static NegativeImportOutcome Import(
        IReadOnlyList<string> sourceImagePaths,
        string workspaceRoot,
        string? sourceRunDir = null,
        IReadOnlyDictionary<string, NegativeImageCase>? metaByPath = null)
    {
        var outcome = new NegativeImportOutcome();

        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            outcome.Error = "目标标注工作区不存在，请先在标注页打开数据集目录。";
            return outcome;
        }
        if (sourceImagePaths == null || sourceImagePaths.Count == 0)
        {
            outcome.Error = "没有选择要导入的误报图片。";
            return outcome;
        }

        string imagesDir = LabelmeIO.GetImagesDirectory(workspaceRoot);
        string labelsDir = LabelmeIO.GetLabelsDirectory(workspaceRoot);
        Directory.CreateDirectory(imagesDir);
        Directory.CreateDirectory(labelsDir);

        var manifest = LoadManifest(workspaceRoot);
        manifest.WorkspaceRoot = workspaceRoot;
        var existing = new HashSet<string>(
            manifest.Records.Select(r => r.ImportedImagePath),
            StringComparer.OrdinalIgnoreCase);

        // 幂等去重：同一工作区清单内按源图片绝对路径记录已导入项；
        // 若目标图片仍存在，重复导入同一源图时直接跳过，避免生成 _1 副本。
        var sourceMap = new Dictionary<string, NegativeImportRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in manifest.Records)
        {
            if (!string.IsNullOrWhiteSpace(r.SourcePath))
                sourceMap[Path.GetFullPath(r.SourcePath)] = r;
        }

        int imported = 0;
        int skipped = 0;
        int failed = 0;

        foreach (string src in sourceImagePaths)
        {
            try
            {
                if (!File.Exists(src)) { failed++; continue; }

                string srcFull = Path.GetFullPath(src);

                // 同一源图已在本工作区导入过且目标文件仍在 → 幂等跳过
                if (sourceMap.TryGetValue(srcFull, out var prior) && File.Exists(prior.ImportedImagePath))
                {
                    skipped++;
                    continue;
                }

                string baseName = Path.GetFileNameWithoutExtension(srcFull);
                string ext = Path.GetExtension(srcFull);
                if (string.IsNullOrEmpty(ext)) ext = ".png";

                // neg_ 前缀避免与工作区已有图冲突；重名追加序号
                string destName = "neg_" + baseName + ext;
                string destImg = Path.Combine(imagesDir, destName);
                int seq = 1;
                while (File.Exists(destImg) || existing.Contains(destImg))
                {
                    destName = $"neg_{baseName}_{seq}{ext}";
                    destImg = Path.Combine(imagesDir, destName);
                    seq++;
                }

                File.Copy(srcFull, destImg, overwrite: false);

                // 读取像素尺寸（WPF BitmapImage，OnLoad 后 Freeze，不依赖 UI 线程）
                int width = 0;
                int height = 0;
                try
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.UriSource = new Uri(destImg);
                    bmp.EndInit();
                    bmp.Freeze();
                    width = bmp.PixelWidth;
                    height = bmp.PixelHeight;
                }
                catch
                {
                    // 尺寸读取失败不阻断：空 shapes 的 JSON 不依赖宽高
                }

                // 空 Labelme JSON：训练构建器据此把该图纳入候选，shapes 为空 → 生成空 YOLO txt（负样本）
                string jsonPath = LabelmeIO.GetLabelmePath(destImg, workspaceRoot);
                var json = new JsonObject
                {
                    ["version"] = "4.3.4",
                    ["flags"] = new JsonObject(),
                    ["checked"] = false,
                    ["shapes"] = new JsonArray(),
                    ["imagePath"] = destName,
                    ["imageData"] = null,
                    ["imageHeight"] = height,
                    ["imageWidth"] = width
                };
                File.WriteAllText(jsonPath, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                    new UTF8Encoding(false));

                // 空 YOLO txt：显式负样本标记，兼容标注页与外部训练流程
                string labelPath = Path.Combine(labelsDir, Path.GetFileNameWithoutExtension(destName) + ".txt");
                File.WriteAllText(labelPath, string.Empty, new UTF8Encoding(false));

                NegativeImageCase? meta = null;
                if (metaByPath != null)
                {
                    foreach (var kv in metaByPath)
                    {
                        if (string.Equals(Path.GetFullPath(kv.Key), srcFull, StringComparison.OrdinalIgnoreCase))
                        {
                            meta = kv.Value;
                            break;
                        }
                    }
                }

                manifest.Records.Add(new NegativeImportRecord
                {
                    SourcePath = srcFull,
                    ImportedImagePath = destImg,
                    ImportedJsonPath = jsonPath,
                    ImportedLabelPath = labelPath,
                    ImportedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    SourceRunDir = sourceRunDir,
                    FalsePositiveCount = meta?.FalsePositiveCount ?? 0,
                    MaxConfidence = meta?.MaxConfidence,
                    ClassSummary = meta?.ClassSummary ?? ""
                });
                existing.Add(destImg);
                imported++;
            }
            catch
            {
                failed++;
            }
        }

        try
        {
            SaveManifest(manifest);
        }
        catch (Exception ex)
        {
            outcome.Error = "清单写入失败：" + ex.Message;
        }

        outcome.WorkspaceRoot = workspaceRoot;
        outcome.ImportedCount = imported;
        outcome.SkippedCount = skipped;
        outcome.Success = imported > 0 || skipped > 0;

        if (imported > 0)
        {
            outcome.Message = $"已导入 {imported} 张负样本到 {workspaceRoot}";
            if (skipped > 0) outcome.Message += $"，跳过已导入 {skipped} 张";
            if (failed > 0) outcome.Message += $"，{failed} 张失败";
        }
        else if (skipped > 0)
        {
            outcome.Message = $"所选图片均已导入过（{skipped} 张跳过），无需重复导入。";
            if (failed > 0) outcome.Message += $"，{failed} 张失败";
        }
        else
        {
            outcome.Message = $"导入失败：{failed} 张图片不可用。";
        }
        return outcome;
    }

    /// <summary>
    /// 撤销导入：删除清单记录对应的图片 / 空 JSON / 空 txt（仅删除位于工作区内且由清单记录的文件）。
    /// recordImagePaths 为空时撤销全部；否则只撤销指定导入图片。
    /// </summary>
    public static NegativeImportOutcome Undo(string workspaceRoot, IReadOnlyCollection<string>? recordImagePaths = null)
    {
        var outcome = new NegativeImportOutcome();

        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            outcome.Error = "目标工作区不存在。";
            return outcome;
        }

        var manifest = LoadManifest(workspaceRoot);
        if (manifest.Records.Count == 0)
        {
            outcome.Success = true;
            outcome.Message = "没有可撤销的负样本导入记录。";
            return outcome;
        }

        string rootFull = Path.GetFullPath(workspaceRoot).TrimEnd(Path.DirectorySeparatorChar);
        var removed = new List<NegativeImportRecord>();
        int undone = 0;

        foreach (var rec in manifest.Records)
        {
            if (recordImagePaths != null && recordImagePaths.Count > 0 &&
                !recordImagePaths.Any(p => string.Equals(
                    Path.GetFullPath(p), rec.ImportedImagePath, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            // 安全校验：待删文件必须位于工作区内，防止清单被篡改后越界删除
            if (!IsInside(rootFull, rec.ImportedImagePath) ||
                !IsInside(rootFull, rec.ImportedJsonPath) ||
                !IsInside(rootFull, rec.ImportedLabelPath))
            {
                continue;
            }

            TryDelete(rec.ImportedImagePath);
            TryDelete(rec.ImportedJsonPath);
            TryDelete(rec.ImportedLabelPath);
            removed.Add(rec);
            undone++;
        }

        foreach (var r in removed) manifest.Records.Remove(r);
        try { SaveManifest(manifest); } catch { /* 清单写回失败不影响已删文件 */ }

        outcome.Success = true;
        outcome.WorkspaceRoot = workspaceRoot;
        outcome.UndoneCount = undone;
        outcome.Message = $"已撤销 {undone} 张负样本导入（删除图片与空标注文件）。";
        return outcome;
    }

    private static bool IsInside(string rootFull, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            string full = Path.GetFullPath(path);
            return full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || string.Equals(full, rootFull, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* 文件被占用或无权限时忽略，避免阻断其余撤销 */ }
    }
}
