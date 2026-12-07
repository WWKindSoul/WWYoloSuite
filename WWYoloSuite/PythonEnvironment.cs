using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace WWYoloSuite;

/// <summary>
/// Python 解释器候选。</summary>
public sealed class PythonCandidate
{
    /// <summary>解释器绝对路径。</summary>
    public string Path { get; set; } = "";

    /// <summary>来源说明（例如「环境变量 PATH」「CONDA_PREFIX」）。</summary>
    public string Source { get; set; } = "";

    /// <summary>文件是否存在。</summary>
    public bool Exists { get; set; }

    /// <summary>是否装有 ultralytics。</summary>
    public bool HasUltralytics { get; set; }

    /// <summary>是否装有 torch。</summary>
    public bool HasTorch { get; set; }

    /// <summary>是否装有 opencv（cv2，视频抽帧需要）。</summary>
    public bool HasCv2 { get; set; }
}

/// <summary>
/// Python 环境解析结果。
/// </summary>
public sealed class PythonEnvironmentResult
{
    /// <summary>最终选中的解释器（空表示没找到）。</summary>
    public string? Path { get; set; }

    /// <summary>选中项的来源说明。</summary>
    public string Source { get; set; } = "";

    /// <summary>选中项是否装有 ultralytics。</summary>
    public bool HasUltralytics { get; set; }

    /// <summary>选中项是否装有 torch。</summary>
    public bool HasTorch { get; set; }

    /// <summary>选中项是否装有 opencv（视频抽帧需要）。</summary>
    public bool HasCv2 { get; set; }

    /// <summary>全部候选（按优先级排序），用于界面提示。</summary>
    public List<PythonCandidate> Candidates { get; } = new();

    /// <summary>是否找到可用解释器。</summary>
    public bool Found => !string.IsNullOrEmpty(Path);
}

/// <summary>
/// Python 解释器探测：默认使用「环境变量里的 Python」。
///
/// 候选来源按优先级排列：
///   1. WWYOLO_PYTHON            —— 应用级显式覆盖
///   2. CONDA_PREFIX             —— 已 activate 的 conda 环境
///   3. VIRTUAL_ENV              —— Python 虚拟环境
///   4. PATH                     —— 系统 PATH 中的 python.exe / python3.exe
///   5. 常见安装位置             —— %LOCALAPPDATA%\Programs\Python\Python*、Anaconda、Miniconda 等
///
/// 每个候选都用 importlib.util.find_spec 做一次「只查找不导入」的探测
/// （不执行 ultralytics / torch 的模块代码，因此单次只要几百毫秒），
/// 优先选择同时装有 ultralytics + torch 的解释器。
/// </summary>
public static class PythonEnvironment
{
    /// <summary>应用级覆盖环境变量：指定后优先使用它。</summary>
    public const string OverrideVariable = "WWYOLO_PYTHON";

    /// <summary>探测单个解释器的超时时间（秒）。</summary>
    private const int ProbeTimeoutSeconds = 30;

    /// <summary>探测脚本：只查找模块位置，不真正 import。</summary>
    private const string ProbeScript = """
        import importlib.util, json, sys


        def has(name):
            try:
                return importlib.util.find_spec(name) is not None
            except Exception:
                return False


        print("__WWYOLO_PYENV__=" + json.dumps({
            "ultralytics": has("ultralytics"),
            "torch": has("torch"),
            "cv2": has("cv2"),
            "version": sys.version.split()[0],
        }))
        """;

    /// <summary>
    /// 解析当前环境可用的 Python 解释器。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    /// <returns>解析结果（找不到解释器时 Path 为空）。</returns>
    public static async Task<PythonEnvironmentResult> ResolveAsync(CancellationToken ct = default)
    {
        var result = new PythonEnvironmentResult();

        // ① 先筛掉不存在的文件与应用商店存根（WindowsApps 下的 python.exe 是个 0 字节转发器，
        //    运行会弹应用商店，必须跳过）
        var existing = new List<PythonCandidate>();
        foreach (var candidate in EnumerateCandidates())
        {
            if (ct.IsCancellationRequested) break;

            candidate.Exists = File.Exists(candidate.Path);
            if (!candidate.Exists) continue;
            if (IsWindowsStoreStub(candidate.Path)) continue;

            existing.Add(candidate);
        }

        // ② 并行探测：PATH 里往往有多个 python，串行会明显拖慢启动
        await Task.WhenAll(existing.Select(c => ProbeAsync(c, ct))).ConfigureAwait(false);
        result.Candidates.AddRange(existing);

        // ③ 按优先级挑选：第一个同时具备 ultralytics + torch 的解释器就是最佳选择
        foreach (var candidate in existing)
        {
            if (!candidate.HasUltralytics || !candidate.HasTorch) continue;

            result.Path = candidate.Path;
            result.Source = candidate.Source;
            result.HasUltralytics = true;
            result.HasTorch = true;
            result.HasCv2 = candidate.HasCv2;
            return result;
        }

        // 没有装齐 ultralytics + torch 的：退而求其次，用第一个能跑的解释器，
        // 并在界面上提示缺什么（例如「未安装 ultralytics」）
        var fallback = existing.FirstOrDefault();
        if (fallback != null)
        {
            result.Path = fallback.Path;
            result.Source = fallback.Source;
            result.HasUltralytics = fallback.HasUltralytics;
            result.HasTorch = fallback.HasTorch;
            result.HasCv2 = fallback.HasCv2;
        }

        return result;
    }

    /// <summary>
    /// 判断是否是 Microsoft Store 的 python 存根（0 字节转发器，运行会弹商店）。
    /// </summary>
    private static bool IsWindowsStoreStub(string path)
    {
        if (path.IndexOf("WindowsApps", StringComparison.OrdinalIgnoreCase) < 0) return false;

        try
        {
            var info = new FileInfo(path);
            return !info.Exists || info.Length == 0;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// 按优先级列出所有候选解释器路径（已去重，未过滤不存在的文件）。
    /// </summary>
    public static List<PythonCandidate> EnumerateCandidates()
    {
        var list = new List<PythonCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? path, string source)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string trimmed = path.Trim().Trim('"');
            if (trimmed.Length == 0) return;

            string full;
            try { full = Path.GetFullPath(trimmed); }
            catch { return; }

            if (!seen.Add(full)) return;
            list.Add(new PythonCandidate { Path = full, Source = source });
        }

        // ① 应用级显式覆盖
        Add(Environment.GetEnvironmentVariable(OverrideVariable), $"环境变量 {OverrideVariable}");
        Add(Environment.GetEnvironmentVariable("PYTHON_EXECUTABLE"), "环境变量 PYTHON_EXECUTABLE");
        Add(Environment.GetEnvironmentVariable("PYTHON"), "环境变量 PYTHON");

        // ② conda 环境
        string? conda = Environment.GetEnvironmentVariable("CONDA_PREFIX");
        if (!string.IsNullOrWhiteSpace(conda))
        {
            Add(Path.Combine(conda.Trim(), "python.exe"), "环境变量 CONDA_PREFIX");
            Add(Path.Combine(conda.Trim(), "Scripts", "python.exe"), "环境变量 CONDA_PREFIX");
        }

        // ③ 虚拟环境
        string? venv = Environment.GetEnvironmentVariable("VIRTUAL_ENV");
        if (!string.IsNullOrWhiteSpace(venv))
        {
            Add(Path.Combine(venv.Trim(), "Scripts", "python.exe"), "环境变量 VIRTUAL_ENV");
            Add(Path.Combine(venv.Trim(), "bin", "python"), "环境变量 VIRTUAL_ENV");
            Add(Path.Combine(venv.Trim(), "python.exe"), "环境变量 VIRTUAL_ENV");
        }

        // ④ PATH
        string? pathVar = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathVar))
        {
            foreach (string dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string d = dir.Trim().Trim('"');
                if (d.Length == 0) continue;
                Add(Path.Combine(d, "python.exe"), "环境变量 PATH");
                Add(Path.Combine(d, "python3.exe"), "环境变量 PATH");
            }
        }

        // ⑤ 常见安装位置
        string? localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            foreach (string dir in SafeEnumerateDirectories(Path.Combine(localAppData, "Programs", "Python")))
                Add(Path.Combine(dir, "python.exe"), "本机安装目录");
        }

        string? userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(userProfile))
        {
            Add(Path.Combine(userProfile, "anaconda3", "python.exe"), "本机安装目录");
            Add(Path.Combine(userProfile, "miniconda3", "python.exe"), "本机安装目录");
        }

        string? programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrEmpty(programData))
        {
            Add(Path.Combine(programData, "anaconda3", "python.exe"), "本机安装目录");
            Add(Path.Combine(programData, "miniconda3", "python.exe"), "本机安装目录");
        }

        string systemDrive = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
        try
        {
            foreach (string dir in SafeEnumerateDirectories(systemDrive + "\\", "Python3*"))
                Add(Path.Combine(dir, "python.exe"), "本机安装目录");

            // 形如 D:\python\python-3.10.8 的常见布局
            foreach (string outer in SafeEnumerateDirectories(systemDrive + "\\", "python"))
            {
                foreach (string dir in SafeEnumerateDirectories(outer, "python3*"))
                    Add(Path.Combine(dir, "python.exe"), "本机安装目录");
            }
        }
        catch (Exception ex)
        {
            App.LogError("PythonEnvironment.ScanInstallDirs", ex);
        }

        return list;
    }

    /// <summary>枚举子目录（失败返回空列表）。</summary>
    private static IEnumerable<string> SafeEnumerateDirectories(string root, string pattern = "*")
    {
        try
        {
            if (!Directory.Exists(root)) return Array.Empty<string>();
            return Directory.EnumerateDirectories(root, pattern)
                             .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// 探测单个解释器：检查是否装有 ultralytics / torch。
    /// </summary>
    private static async Task ProbeAsync(PythonCandidate candidate, CancellationToken ct)
    {
        string scriptPath;
        try
        {
            string dir = Path.Combine(Path.GetTempPath(), "wwyolo_pyenv");
            Directory.CreateDirectory(dir);
            scriptPath = Path.Combine(dir, "_wwyolo_pyenv_probe.py");
            File.WriteAllText(scriptPath, ProbeScript, new UTF8Encoding(false));
        }
        catch
        {
            return;
        }

        var psi = new ProcessStartInfo
        {
            FileName = candidate.Path,
            Arguments = $"-u \"{scriptPath}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
        psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var stdout = new StringBuilder();

        try
        {
            proc.OutputDataReceived += (_, e) =>
            {
                if (e.Data != null) lock (stdout) stdout.AppendLine(e.Data);
            };
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
        }
        catch
        {
            return;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(ProbeTimeoutSeconds));

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            try { proc.Kill(true); } catch { }
            return;
        }

        string text;
        lock (stdout) text = stdout.ToString();

        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            const string marker = "__WWYOLO_PYENV__=";
            if (!line.StartsWith(marker, StringComparison.Ordinal)) continue;

            try
            {
                using var doc = JsonDocument.Parse(line[marker.Length..]);
                var root = doc.RootElement;
                if (root.TryGetProperty("ultralytics", out var u))
                    candidate.HasUltralytics = u.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("torch", out var t))
                    candidate.HasTorch = t.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("cv2", out var c))
                    candidate.HasCv2 = c.ValueKind == JsonValueKind.True;
            }
            catch
            {
                // 解析失败按「未安装」处理
            }
            return;
        }
    }
}
