using System.Globalization;
using System.IO;
using System.Text;

namespace WWYoloSuite;

/// <summary>
/// 自动标注用的「推理配置」，对应 X-AnyLabeling 的模型配置文件（*.yaml）：
///
///   classes:
///   - "向日葵"
///   - "豌豆射手"
///   conf_threshold: 0.25
///   display_name: "test1"
///   iou_threshold: 0.45
///   max_det: 300
///   model_path: weights/best.onnx
///   name: "test1"
///   provider: Ultralytics
///   type: yolo11
///
/// model_path 相对配置文件所在目录解析，因此这个 yaml 指向
/// detect/test1/weights/best.onnx。
/// </summary>
public sealed class AutoLabelConfig
{
    /// <summary>配置文件自身的路径。</summary>
    public string ConfigPath { get; init; } = "";

    /// <summary>解析后的模型文件绝对路径（.pt / .onnx）。</summary>
    public string ModelPath { get; init; } = "";

    /// <summary>显示名称（display_name 优先，其次 name，最后用文件名）。</summary>
    public string DisplayName { get; init; } = "";

    /// <summary>配置里的 name 字段。</summary>
    public string Name { get; init; } = "";

    /// <summary>模型类型（yolo11、yolo11_seg、yolo11_obb 等）。</summary>
    public string Type { get; init; } = "";

    /// <summary>训练/推理任务：detect / segment / obb（缺省时由 type 后缀推断）。</summary>
    public string Task { get; init; } = "detect";

    /// <summary>推理提供方（Ultralytics 等）。</summary>
    public string Provider { get; init; } = "";

    /// <summary>置信度阈值。</summary>
    public double ConfThreshold { get; init; } = 0.25;

    /// <summary>NMS 的 IoU 阈值。</summary>
    public double IouThreshold { get; init; } = 0.45;

    /// <summary>单张图最多检测多少目标。</summary>
    public int MaxDet { get; init; } = 300;

    /// <summary>类别名列表（顺序即类别索引顺序）。</summary>
    public List<string> Classes { get; init; } = new();
}

/// <summary>
/// 极简 YAML 读取器：只解析推理配置需要的那几种结构
/// （顶层 key: value、key: 后面跟 - 列表项、以及行内 [a, b] 列表）。
/// 不引入第三方依赖，容错优先——解析不出来就返回 null，由调用方降级。
/// </summary>
public static class AutoLabelConfigLoader
{
    /// <summary>
    /// 读取并解析一个推理配置 yaml。
    /// </summary>
    /// <param name="yamlPath">yaml 文件路径。</param>
    /// <returns>解析结果；文件不存在或内容不像推理配置时返回 null。</returns>
    public static AutoLabelConfig? Load(string yamlPath)
    {
        if (string.IsNullOrWhiteSpace(yamlPath) || !File.Exists(yamlPath))
            return null;

        string[] lines;
        try { lines = File.ReadAllLines(yamlPath, Encoding.UTF8); }
        catch { return null; }

        var scalars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lists = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        string? currentListKey = null;

        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            // 列表项：- "xxx"
            if (line.StartsWith("- ", StringComparison.Ordinal) || line == "-")
            {
                if (currentListKey == null) continue;
                string item = line.Length > 1 ? line[1..].Trim() : "";
                lists[currentListKey].Add(Unquote(item));
                continue;
            }

            int colon = line.IndexOf(':');
            if (colon <= 0) continue;

            string key = line[..colon].Trim();
            string value = line[(colon + 1)..].Trim();

            if (value.Length == 0)
            {
                // key: 后面是列表（值在后面的行里）
                currentListKey = key;
                if (!lists.ContainsKey(key)) lists[key] = new List<string>();
                continue;
            }

            currentListKey = null;

            // 行内列表：[a, b, c]
            if (value.StartsWith('[') && value.EndsWith(']'))
            {
                string inner = value[1..^1];
                var items = new List<string>();
                foreach (string part in SplitTopLevel(inner))
                {
                    string itemText = part.Trim();
                    if (itemText.Length > 0) items.Add(Unquote(itemText));
                }
                lists[key] = items;
                continue;
            }

            scalars[key] = Unquote(value);
        }

        // 必须有 model_path，否则不是可用的推理配置
        if (!scalars.TryGetValue("model_path", out string? rawModelPath) ||
            string.IsNullOrWhiteSpace(rawModelPath))
            return null;

        string baseDir = Path.GetDirectoryName(Path.GetFullPath(yamlPath)) ?? "";
        string modelPath = rawModelPath.Trim();
        if (!Path.IsPathRooted(modelPath))
            modelPath = Path.GetFullPath(Path.Combine(baseDir, modelPath));

        double conf = ParseDouble(scalars, "conf_threshold", 0.25);
        double iou = ParseDouble(scalars, "iou_threshold", 0.45);
        int maxDet = (int)ParseDouble(scalars, "max_det", 300);

        string display = FirstNonEmpty(
            scalars.TryGetValue("display_name", out string? dn) ? dn : null,
            scalars.TryGetValue("name", out string? nm) ? nm : null,
            Path.GetFileNameWithoutExtension(yamlPath));

        var classes = new List<string>();
        if (lists.TryGetValue("classes", out var cls))
        {
            foreach (string c in cls)
                if (!string.IsNullOrWhiteSpace(c)) classes.Add(c);
        }

        string type = scalars.TryGetValue("type", out string? t) ? t : "";
        string task = ResolveTask(
            scalars.TryGetValue("task", out string? tk) ? tk : null, type);

        return new AutoLabelConfig
        {
            ConfigPath = Path.GetFullPath(yamlPath),
            ModelPath = modelPath,
            DisplayName = display,
            Name = scalars.TryGetValue("name", out string? n) ? n : "",
            Type = type,
            Task = task,
            Provider = scalars.TryGetValue("provider", out string? p) ? p : "",
            ConfThreshold = conf,
            IouThreshold = iou,
            MaxDet = maxDet,
            Classes = classes,
        };
    }

    /// <summary>
    /// 归一化任务类型：优先显式 task 字段；缺省时从 type 后缀（_seg/_obb）推断；
    /// 都无法识别时按 detect 处理（Python 推理侧仍会按模型实际输出自动探测几何）。
    /// </summary>
    private static string ResolveTask(string? explicitTask, string type)
    {
        string? raw = explicitTask?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(raw))
        {
            if (raw.Contains("seg")) return "segment";
            if (raw.Contains("obb")) return "obb";
            if (raw.Contains("detect") || raw == "det") return "detect";
        }

        string t = (type ?? "").ToLowerInvariant();
        if (t.Contains("seg")) return "segment";
        if (t.Contains("obb")) return "obb";
        return "detect";
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (string? v in values)
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        return "";
    }

    private static double ParseDouble(Dictionary<string, string> map, string key, double fallback)
    {
        if (!map.TryGetValue(key, out string? raw)) return fallback;
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
            return v;
        return fallback;
    }

    /// <summary>按逗号切分，但不吃掉引号里的逗号。</summary>
    private static IEnumerable<string> SplitTopLevel(string s)
    {
        bool inQuote = false;
        char quote = '\0';
        var buf = new StringBuilder();
        foreach (char c in s)
        {
            if (inQuote)
            {
                if (c == quote) inQuote = false;
                buf.Append(c);
                continue;
            }
            if (c == '"' || c == '\'')
            {
                inQuote = true; quote = c; buf.Append(c); continue;
            }
            if (c == ',') { yield return buf.ToString(); buf.Clear(); continue; }
            buf.Append(c);
        }
        if (buf.Length > 0) yield return buf.ToString();
    }

    /// <summary>
    /// 去掉 YAML 标量的引号，并解码 \uXXXX / \n / \t 等转义。
    /// Python 的 yaml.dump 默认会把中文写成 "\u5411\u65E5\u8475"，必须还原。
    /// </summary>
    private static string Unquote(string value)
    {
        string v = value.Trim();
        if (v.Length >= 2 && v[0] == '"' && v[^1] == '"')
            return DecodeDoubleQuoted(v[1..^1]);
        if (v.Length >= 2 && v[0] == '\'' && v[^1] == '\'')
            return v[1..^1].Replace("''", "'");
        return v;
    }

    private static string DecodeDoubleQuoted(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c != '\\' || i + 1 >= s.Length)
            {
                sb.Append(c);
                continue;
            }

            char n = s[++i];
            switch (n)
            {
                case 'u':
                    if (i + 4 < s.Length &&
                        ushort.TryParse(s.Substring(i + 1, 4), NumberStyles.HexNumber,
                                        CultureInfo.InvariantCulture, out ushort code))
                    {
                        sb.Append((char)code);
                        i += 4;
                    }
                    else sb.Append("\\u");
                    break;
                case 'x':
                    if (i + 2 < s.Length &&
                        byte.TryParse(s.Substring(i + 1, 2), NumberStyles.HexNumber,
                                      CultureInfo.InvariantCulture, out byte b))
                    {
                        sb.Append((char)b);
                        i += 2;
                    }
                    else sb.Append("\\x");
                    break;
                case 'n': sb.Append('\n'); break;
                case 't': sb.Append('\t'); break;
                case 'r': sb.Append('\r'); break;
                case '0': sb.Append('\0'); break;
                case '\\': sb.Append('\\'); break;
                case '"': sb.Append('"'); break;
                case '\'': sb.Append('\''); break;
                default: sb.Append('\\').Append(n); break;
            }
        }
        return sb.ToString();
    }
}
