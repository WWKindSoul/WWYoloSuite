using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows.Media;

namespace WWYoloSuite;

/// <summary>
/// 标签（类别）管理：维护一个有序的标签列表，每个标签分配一种固定颜色。
///
/// 标签以「目录」为作用域：切换截图目录时，加载该目录下的 tag.yaml；
/// 若目录里还没有 tag.yaml，则自动创建（先沿用目录中其它 YAML 的类别，
/// 再补上全局默认类别），创建后的 tag.yaml 即成为该目录的类别唯一来源。
/// 标签的增删改会同步写回 tag.yaml，保证类别顺序与 YOLO 的 class_id 一致。
/// </summary>
public sealed class LabelManager
{
    private static readonly string GlobalLabelsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WWYoloSuite",
        "labels.json");

    /// <summary>目录级标签文件名（X-AnyLabeling / Ultralytics 的习惯用法）。</summary>
    public const string TagFileName = "tag.yaml";

    /// <summary>预置调色板，循环取用，保证不同标签颜色可区分。</summary>
    private static readonly string[] Palette =
    {
        "#D32F2F", // 深红
        "#1565C0", // 深蓝
        "#2E7D32", // 深绿
        "#F9A825", // 深黄
        "#6A1B9A", // 深紫
        "#E65100", // 深橙
        "#00838F", // 深青
        "#4E342E", // 深棕
        "#AD1457", // 深玫红
        "#4527A0"  // 深紫罗兰
    };

    /// <summary>当前生效的标签集合（与目录的 tag.yaml 一致）。</summary>
    public ObservableCollection<string> Labels { get; } = new();

    /// <summary>全局默认标签集合：跨目录累积，作为新建 tag.yaml 时的种子。</summary>
    private readonly List<string> _globalLabels = new();

    /// <summary>当前作用域的标签文件路径（目录下的 tag.yaml）；未绑定目录时为空。</summary>
    public string? ScopeFile { get; private set; }

    /// <summary>当前绑定的目录；未绑定时为空。</summary>
    public string? ScopeDirectory { get; private set; }

    public LabelManager()
    {
        // 仅加载全局标签作为「新建目录」的种子，不预填到当前 Labels。
        // 当前生效的类别由打开目录时的 LoadForDirectory 读取 tag.yaml 决定；
        // 未打开目录前 Labels 为空，标签面板不显示任何内容。
        LoadGlobal();
    }

    /// <summary>标签的显示颜色（同一标签始终同色）。</summary>
    public Brush GetBrush(string label)
    {
        return new SolidColorBrush(GetColor(label));
    }

    /// <summary>取标签对应的颜色（同一标签始终同色）。</summary>
    public Color GetColor(string label)
    {
        int index = IndexOf(label);
        string hex = Palette[((index < 0 ? 0 : index) % Palette.Length)];
        return (Color)ColorConverter.ConvertFromString(hex);
    }

    public int IndexOf(string label)
    {
        for (int i = 0; i < Labels.Count; i++)
            if (string.Equals(Labels[i], label, StringComparison.Ordinal))
                return i;
        return -1;
    }

    public bool Contains(string label) => IndexOf(label) >= 0;

    /// <summary>新增标签；已存在则直接返回其索引。</summary>
    public int Add(string label)
    {
        label = label.Trim();
        if (label.Length == 0) return -1;

        int exist = IndexOf(label);
        if (exist >= 0) return exist;

        Labels.Add(label);
        AddGlobal(label);
        Save();
        return Labels.Count - 1;
    }

    public bool Rename(string oldLabel, string newLabel)
    {
        newLabel = newLabel.Trim();
        if (newLabel.Length == 0) return false;

        int index = IndexOf(oldLabel);
        if (index < 0) return false;

        int exist = IndexOf(newLabel);
        if (exist >= 0 && exist != index) return false;   // 目标名已存在，拒绝

        Labels[index] = newLabel;
        RenameGlobal(oldLabel, newLabel);
        Save();
        return true;
    }

    public bool Remove(string label)
    {
        int index = IndexOf(label);
        if (index < 0) return false;

        Labels.RemoveAt(index);
        RemoveGlobal(label);
        Save();
        return true;
    }

    /// <summary>批量导入（保持顺序，跳过已存在的）。</summary>
    public int Import(IEnumerable<string> labels)
    {
        int added = 0;
        foreach (string raw in labels)
        {
            string label = raw.Trim();
            if (label.Length == 0) continue;
            if (Contains(label)) continue;

            Labels.Add(label);
            AddGlobal(label);
            added++;
        }

        if (added > 0) Save();
        return added;
    }

    /// <summary>标签顺序的快照，用于 YOLO 类别索引。</summary>
    public string[] Snapshot() => Labels.ToArray();

    /// <summary>用外部列表整体替换当前标签集合（保持给定顺序）。</summary>
    public void ReplaceAll(IEnumerable<string> labels, bool save = true)
    {
        Labels.Clear();
        foreach (string raw in labels)
        {
            string label = raw.Trim();
            if (label.Length == 0) continue;
            if (Contains(label)) continue;

            Labels.Add(label);
        }

        if (save) Save();
    }

    /// <summary>
    /// 切换到指定目录并重新加载标签：
    ///   1) 目录已有 tag.yaml → 直接读取它的 names；
    ///   2) 目录没有 tag.yaml → 新建一个干净的 tag.yaml（path=当前目录、train/val=images），
    ///      类别沿用目录中其它 YAML 的 names（没有则为空，不掺入全局类别）。
    /// 返回 true 表示本次新建了 tag.yaml。
    /// </summary>
    public bool LoadForDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            ScopeFile = null;
            ScopeDirectory = null;
            ReplaceAll(_globalLabels);
            return false;
        }

        string tagPath = Path.Combine(directory, TagFileName);

        if (File.Exists(tagPath))
        {
            List<string> loaded = ReadYamlNames(tagPath);
            ScopeFile = tagPath;
            ScopeDirectory = directory;
            ReplaceAll(loaded, save: false);
            MergeGlobal(loaded);
            SaveGlobal();

            // 用规范格式重写一遍：修正 path / train / val，并去掉多余字段
            Save();
            return false;
        }

        // 新建 tag.yaml：
        //   · 目录中已有其它 YAML → 严格沿用它的类别（保持顺序，保证 class_id 与已有标注对齐），
        //     不追加全局默认，否则会改变 nc、破坏已有 txt 的类别索引；
        //   · 目录中没有任何 YAML → 类别为空（新文件「啥也没有」，由用户自行添加）。
        var names = new List<string>();

        foreach (string file in FindOtherYamlFiles(directory))
        {
            var parsed = ReadYamlNames(file);
            if (parsed.Count > 0)
            {
                names = parsed;
                break;
            }
        }

        ScopeFile = tagPath;
        ScopeDirectory = directory;
        ReplaceAll(names, save: false);

        // 落盘即创建 tag.yaml（固定最小结构）
        Save();
        return true;
    }

    /// <summary>
    /// 目录下可用于初始化的其它 YAML（排除 tag.yaml 本身）。
    /// 若当前目录没有，则向上看一层父目录——兼容「images / labels / xxx.yaml」这种数据集布局。
    /// </summary>
    private static List<string> FindOtherYamlFiles(string directory)
    {
        var result = new List<string>();

        result.AddRange(GetYamlFiles(directory));

        string? parent = Path.GetDirectoryName(directory.TrimEnd(Path.DirectorySeparatorChar,
                                                               Path.AltDirectorySeparatorChar));
        if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
            result.AddRange(GetYamlFiles(parent));

        return result;
    }

    private static List<string> GetYamlFiles(string directory)
    {
        var result = new List<string>();
        try
        {
            foreach (string file in Directory.GetFiles(directory, "*.y*ml", SearchOption.TopDirectoryOnly)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (string.Equals(Path.GetFileName(file), TagFileName, StringComparison.OrdinalIgnoreCase))
                    continue;
                result.Add(file);
            }
        }
        catch
        {
            // 目录不可读时按没有其它 YAML 处理
        }
        return result;
    }

    /// <summary>读取 YAML 中的 names 列表；文件缺失或损坏时返回空集合。</summary>
    private static List<string> ReadYamlNames(string path)
    {
        try
        {
            if (!File.Exists(path)) return new List<string>();
            return LabelmeIO.ParseYamlNames(File.ReadAllText(path));
        }
        catch
        {
            return new List<string>();
        }
    }

    /// <summary>保存当前标签：有作用域则写 tag.yaml，同时更新全局默认集合。</summary>
    private void Save()
    {
        if (!string.IsNullOrEmpty(ScopeFile))
        {
            try
            {
                LabelmeIO.WriteTagYaml(ScopeFile, Labels.ToArray());
            }
            catch
            {
                // 写入失败不影响标注
            }
        }

        SaveGlobal();
    }

    // ---------------- 全局默认集合 ----------------

    private void LoadGlobal()
    {
        try
        {
            if (!File.Exists(GlobalLabelsPath)) return;

            var names = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(GlobalLabelsPath));
            if (names == null) return;

            foreach (string name in names)
                if (!string.IsNullOrWhiteSpace(name) && !_globalLabels.Contains(name, StringComparer.Ordinal))
                    _globalLabels.Add(name.Trim());
        }
        catch
        {
            // 文件损坏时使用空列表
        }
    }

    private void SaveGlobal()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(GlobalLabelsPath)!);
            File.WriteAllText(GlobalLabelsPath, JsonSerializer.Serialize(_globalLabels.ToArray()));
        }
        catch
        {
            // 保存失败不影响标注
        }
    }

    private void AddGlobal(string label)
    {
        if (!_globalLabels.Contains(label, StringComparer.Ordinal))
            _globalLabels.Add(label);
    }

    private void MergeGlobal(IEnumerable<string> labels)
    {
        foreach (string label in labels)
            AddGlobal(label);
    }

    private void RenameGlobal(string oldLabel, string newLabel)
    {
        int index = _globalLabels.FindIndex(l => string.Equals(l, oldLabel, StringComparison.Ordinal));
        if (index >= 0) _globalLabels[index] = newLabel;
    }

    private void RemoveGlobal(string label)
    {
        _globalLabels.RemoveAll(l => string.Equals(l, label, StringComparison.Ordinal));
    }
}
