using System.IO;
using System.Text.Json.Nodes;

namespace WWYoloSuite;

/// <summary>
/// M3.1 格式互通的共享辅助：图片枚举、LabelMe JSON 尺寸读取。
/// 与 <see cref="LabelmeIO"/> 主文件同为 partial，便于按格式分文件维护。
/// </summary>
internal static partial class LabelmeIO
{
    /// <summary>
    /// 递归枚举图片目录下所有受支持的图片（按完整路径排序，保证导出顺序稳定）。
    /// 与训练切分只看 images 根目录不同，格式导出需要兼容 images/val 等分层布局。
    /// </summary>
    internal static List<string> EnumerateImages(string imagesDir, IReadOnlyList<string> imageExtensions)
    {
        var result = new List<string>();
        if (!Directory.Exists(imagesDir)) return result;

        var exts = new HashSet<string>(imageExtensions, StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.EnumerateFiles(imagesDir, "*", SearchOption.AllDirectories))
        {
            if (exts.Contains(Path.GetExtension(file)))
                result.Add(file);
        }

        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    /// <summary>
    /// 从 LabelMe JSON 读取图片原始宽高（导出 COCO/VOC 时需要）。
    /// 尺寸缺失或 JSON 损坏时返回 false，调用方据此跳过该图并给出警告。
    /// </summary>
    internal static bool TryReadLabelmeImageSize(string imagePath, string? datasetRoot,
                                                 out int width, out int height)
    {
        width = 0;
        height = 0;
        try
        {
            string jsonPath = GetLabelmePath(imagePath, datasetRoot);
            if (!File.Exists(jsonPath)) return false;

            var node = JsonNode.Parse(File.ReadAllText(jsonPath));
            if (node?["imageWidth"] is JsonValue wv && wv.TryGetValue<int>(out int w))
                width = w;
            if (node?["imageHeight"] is JsonValue hv && hv.TryGetValue<int>(out int h))
                height = h;

            return width > 0 && height > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>把源图片复制到目标目录（自动创建父目录，覆盖同名旧文件）；失败返回 false。</summary>
    internal static bool TryCopyImage(string sourcePath, string destPath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.Copy(sourcePath, destPath, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
