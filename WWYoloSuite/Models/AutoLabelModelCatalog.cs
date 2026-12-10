using System.IO;

namespace WWYoloSuite;

/// <summary>
/// 自动标注工具条里的模型项。
/// </summary>
public sealed class AutoLabelModelItem
{
    /// <summary>实际用于推理的模型文件（只可能是 .onnx）。</summary>
    public string Path { get; set; } = "";

    /// <summary>下拉框里显示的文字（只显示模型名）。</summary>
    public string Display { get; set; } = "";

    /// <summary>完整路径等补充信息（鼠标悬停提示用）。</summary>
    public string Detail { get; set; } = "";

    /// <summary>来源的推理配置 yaml（空 = 直接选的权重文件）。</summary>
    public string ConfigPath { get; set; } = "";

    /// <summary>配置里的置信度阈值（null = 不覆盖界面上的值）。</summary>
    public double? Conf { get; set; }

    /// <summary>配置里的 IoU 阈值（null = 不覆盖界面上的值）。</summary>
    public double? Iou { get; set; }

    /// <summary>配置里的类别列表（null = 以模型探测到的类别为准）。</summary>
    public List<string>? Classes { get; set; }

    /// <summary>任务类型：detect / segment / obb；裸权重为 auto（由推理侧自动探测）。</summary>
    public string Task { get; set; } = "detect";

    public override string ToString() => Display;
}

/// <summary>
/// 自动标注模型列表的构建规则（与界面无关，方便单独验证）：
///
///   1. 只收录 ONNX：.pt 一律不进列表；
///   2. 推理配置 yaml 优先：yaml 的 model_path 指向 .pt 时，自动换成同目录同名 .onnx；
///   3. 去重：选了 yaml 就等于选了它指向的那个模型，
///      同一个模型不会既以「name1」出现、又多出一条「best.onnx」。
/// </summary>
public static class AutoLabelModelCatalog
{
    /// <summary>
    /// 把模型路径解析成可用的 ONNX 文件：
    ///   本身就是 .onnx → 直接用；
    ///   是 .pt → 找同目录下的同名 .onnx（best.pt → best.onnx）；
    ///   都没有 → 返回 null（表示这个模型不可用于自动标注）。
    /// </summary>
    public static string? ResolveOnnxModelPath(string? modelPath)
    {
        if (string.IsNullOrWhiteSpace(modelPath)) return null;

        if (modelPath.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase))
            return File.Exists(modelPath) ? modelPath : null;

        if (!modelPath.EndsWith(".pt", StringComparison.OrdinalIgnoreCase))
            return null;

        string onnx = Path.ChangeExtension(modelPath, ".onnx");
        return File.Exists(onnx) ? onnx : null;
    }

    /// <summary>
    /// 扫描工作区，生成自动标注模型列表。
    /// </summary>
    /// <param name="datasetRoot">工作区根目录（其下的 detect/ 是训练输出目录）。</param>
    /// <param name="extraModel">额外要收录的模型路径（通常是训练配置里填的模型）。</param>
    public static List<AutoLabelModelItem> Build(string? datasetRoot, string? extraModel)
    {
        var items = new List<AutoLabelModelItem>();

        // 已经出现在列表里的推理配置文件
        var seenConfigs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 已经出现在列表里的模型文件（.onnx）：
        // 选过 yaml 就等于选了该 yaml 指向的模型，裸权重不再重复列出
        var seenModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>加入一个裸 ONNX 权重（.pt 一律不收）。</summary>
        void AddRaw(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (!File.Exists(path)) return;
            if (!path.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)) return;
            if (!seenModels.Add(path)) return;

            items.Add(new AutoLabelModelItem
            {
                Path = path,
                Display = Path.GetFileName(path),
                Detail = path,
                Task = "auto"
            });
        }

        /// <summary>把一个推理配置 yaml 加进列表（X-AnyLabeling 风格）。</summary>
        bool AddConfig(string? yamlPath)
        {
            if (string.IsNullOrWhiteSpace(yamlPath) || !File.Exists(yamlPath)) return false;

            var cfg = AutoLabelConfigLoader.Load(yamlPath);
            if (cfg == null) return false;

            // 只用 ONNX：yaml 指向 .pt 时自动换成同目录的同名 .onnx
            string? onnx = ResolveOnnxModelPath(cfg.ModelPath);
            if (onnx == null) return false;
            if (!seenConfigs.Add(cfg.ConfigPath)) return false;

            // 同一个模型只列一次：前一个 yaml 已经代表这个模型了
            if (!seenModels.Add(onnx)) return false;

            string taskLabel = cfg.Task switch
            {
                "segment" => "分割 Segment",
                "obb" => "旋转框 OBB",
                _ => "检测 Detect",
            };
            items.Add(new AutoLabelModelItem
            {
                Path = onnx,
                ConfigPath = cfg.ConfigPath,
                Display = cfg.DisplayName.Length > 0
                    ? cfg.DisplayName
                    : Path.GetFileNameWithoutExtension(yamlPath),
                Detail = $"{cfg.ConfigPath}\n模型：{onnx}\n任务：{taskLabel}",
                Conf = cfg.ConfThreshold,
                Iou = cfg.IouThreshold,
                Classes = cfg.Classes.Count > 0 ? cfg.Classes : null,
                Task = cfg.Task,
            });

            return true;
        }

        // 1) 工作区中训练产出的推理配置：<根目录>/<任务目录>/<名称>/<名称>.yaml
        //    本软件训练默认统一写到 detect/<名称>，这里同时兼容 segment/obb 目录，
        //    以及用户把训练 project 改到其它任务目录的情况。
        try
        {
            if (!string.IsNullOrWhiteSpace(datasetRoot))
            {
                foreach (string taskDirName in new[] { "detect", "segment", "obb" })
                {
                    string taskDir = Path.Combine(datasetRoot, taskDirName);
                    if (!Directory.Exists(taskDir)) continue;

                    foreach (string dir in Directory.GetDirectories(taskDir)
                                                 .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                    {
                        bool hasConfig = false;
                        foreach (string yaml in Directory.GetFiles(dir, "*.yaml")
                                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                        {
                            if (AddConfig(yaml)) hasConfig = true;
                        }

                        // 该目录没有任何推理配置时才退回裸 ONNX 权重
                        // （有 yaml 时 yaml 已经代表那个模型，不再重复列出 best.onnx）
                        if (!hasConfig)
                            AddRaw(Path.Combine(dir, "weights", "best.onnx"));
                    }
                }
            }
        }
        catch
        {
            // 目录不可读时忽略
        }

        // 3) 训练配置里当前填写的模型（只有 ONNX 才会进列表）
        AddRaw(extraModel);

        // 4) 兜底去重：凡是已经被某个 yaml 代表的模型，裸权重条目不再单列
        var coveredByConfig = new HashSet<string>(
            items.Where(i => i.ConfigPath.Length > 0).Select(i => i.Path),
            StringComparer.OrdinalIgnoreCase);
        items.RemoveAll(i => i.ConfigPath.Length == 0 && coveredByConfig.Contains(i.Path));

        return items;
    }
}
