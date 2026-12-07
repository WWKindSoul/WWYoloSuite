using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace WWYoloSuite;

/// <summary>
/// 「配置」页的显卡（Device）探测，参考 X-AnyLabeling 的做法：
/// 1. 用 nvidia-smi 快速拿到物理显卡型号 / 显存 / 驱动版本（毫秒级，无需 Python）；
/// 2. 用训练环境里的 python.exe 跑一个探针脚本，通过 PyTorch 判定 CUDA 是否可用、
///    显卡数量与型号，并逐卡做一次张量运算验证是否真的能用；
/// 3. 结果合并后刷新界面：动态生成 GPU 复选框、状态下拉框选项，
///    训练时把勾选的显卡序号传给 Ultralytics 的 device 参数（cpu / 0 / 0,1）。
/// </summary>
public partial class MainWindow
{
    /// <summary>探针脚本最长等待时间（秒）：首次 import torch 可能较慢。</summary>
    private const int DeviceProbeTimeoutSeconds = 180;

    /// <summary>已探测到的显卡列表。</summary>
    private readonly List<GpuDeviceInfo> _gpuDevices = new();

    /// <summary>探测进行中标记，避免重复启动。</summary>
    private bool _deviceProbeRunning;

    /// <summary>取消上一次探测（切换 Python 环境时立即掐掉旧进程）。</summary>
    private CancellationTokenSource? _deviceProbeCts;

    /// <summary>Env 文本变化后的防抖计时器：停止输入 1.2 秒后再探测。</summary>
    private DispatcherTimer? _envProbeTimer;

    /// <summary>刷新设备下拉框期间抑制事件（避免清空 Items 时误触发联动）。</summary>
    private bool _suppressDeviceEvents;

    /// <summary>导入配置时待恢复的 GPU 序号（如 "0,1"），探测完成后套用。</summary>
    private string? _pendingGpuSelection;

    /// <summary>探测脚本：输出 PyTorch / CUDA / 每张显卡的可用性。</summary>
    private const string DeviceProbeScript = """
        import sys, json

        PREFIX = "__WWYOLO_EVENT__="


        def emit(event, **data):
            payload = {"event": event, **data}
            stream = sys.__stdout__ or sys.stdout
            stream.write(PREFIX + json.dumps(payload, ensure_ascii=False) + "\n")
            stream.flush()


        def main():
            result = {
                "torch_version": None,
                "cuda_version": None,
                "cpu_available": False,
                "cuda_available": False,
                "gpus": [],
                "error": None,
                "error_type": None,
            }

            try:
                import torch
            except Exception as exc:
                result["error"] = "PyTorch 不可用: %s" % exc
                result["error_type"] = "torch_missing"
                emit("device_detected", **result)
                return

            result["torch_version"] = str(torch.__version__)
            result["cuda_version"] = getattr(torch.version, "cuda", None)

            try:
                t = torch.tensor([1.0], device="cpu") + 1
                result["cpu_available"] = bool(t.item() == 2.0)
            except Exception as exc:
                result["error"] = "CPU 张量验证失败: %s" % exc
                result["error_type"] = "cpu_unavailable"

            try:
                if not torch.cuda.is_available():
                    result["error_type"] = "cuda_unavailable"
                    if result["cuda_version"]:
                        result["error"] = "已安装 CUDA %s，但没有可用显卡或驱动不可用" % result["cuda_version"]
                else:
                    for index in range(torch.cuda.device_count()):
                        gpu = {
                            "index": index,
                            "name": "GPU %d" % index,
                            "available": False,
                            "error": None,
                            "memory_mb": 0,
                        }
                        try:
                            gpu["name"] = torch.cuda.get_device_name(index)
                            props = torch.cuda.get_device_properties(index)
                            gpu["memory_mb"] = int(getattr(props, "total_memory", 0) // (1024 * 1024))
                            t = torch.tensor([1.0], device="cuda:%d" % index) + 1
                            torch.cuda.synchronize(index)
                            if t.item() != 2.0:
                                raise RuntimeError("CUDA 张量运算结果异常")
                            gpu["available"] = True
                        except Exception as exc:
                            gpu["error"] = str(exc)
                        result["gpus"].append(gpu)
                    result["cuda_available"] = any(g["available"] for g in result["gpus"])
            except Exception as exc:
                result["error"] = str(exc)
                result["error_type"] = "cuda_probe_failed"

            emit("device_detected", **result)


        main()
        """;

    /// <summary>探针返回的数据结构。</summary>
    private sealed class ProbePayload
    {
        [JsonPropertyName("torch_version")] public string? TorchVersion { get; set; }
        [JsonPropertyName("cuda_version")] public string? CudaVersion { get; set; }
        [JsonPropertyName("cpu_available")] public bool CpuAvailable { get; set; }
        [JsonPropertyName("cuda_available")] public bool CudaAvailable { get; set; }
        [JsonPropertyName("gpus")] public List<ProbeGpu> Gpus { get; set; } = new();
        [JsonPropertyName("error")] public string? Error { get; set; }
        [JsonPropertyName("error_type")] public string? ErrorType { get; set; }
    }

    /// <summary>探针返回的单张显卡。</summary>
    private sealed class ProbeGpu
    {
        [JsonPropertyName("index")] public int Index { get; set; }
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("available")] public bool Available { get; set; }
        [JsonPropertyName("error")] public string? Error { get; set; }
        [JsonPropertyName("memory_mb")] public int MemoryMB { get; set; }
    }

    /// <summary>nvidia-smi 查询到的一条显卡信息。</summary>
    private sealed class NvidiaSmiInfo
    {
        public int Index { get; set; }
        public string Name { get; set; } = "";
        public int MemoryMB { get; set; }
        public string Driver { get; set; } = "";
    }

    // ------------------------------------------------------------------
    // 入口
    // ------------------------------------------------------------------

    /// <summary>初始化设备下拉框与防抖计时器（窗口构造时调用）。</summary>
    private void InitDeviceControls()
    {
        _envProbeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        _envProbeTimer.Tick += EnvProbeTimer_Tick;

        // 未探测前先给出可用的默认值，探测完成后再按真实环境收敛
        _suppressDeviceEvents = true;
        DeviceComboBox.Items.Clear();
        DeviceComboBox.Items.Add(new ComboBoxItem { Content = "cuda" });
        DeviceComboBox.Items.Add(new ComboBoxItem { Content = "cpu" });
        DeviceComboBox.SelectedIndex = 0;
        _suppressDeviceEvents = false;

        UpdateGpuPanelVisibility();
        SetDeviceStatus("尚未检测显卡：选择 Python 解释器后点「检测」。", warn: true);
    }

    /// <summary>「检测」按钮：重新探测当前 Python 环境下的显卡。</summary>
    private void DetectDevice_Click(object sender, RoutedEventArgs e)
    {
        _ = DetectDevicesAsync();
    }

    /// <summary>进入「配置」页时自动探测一次。</summary>
    private void DetectDevicesOnConfigEnter()
    {
        _ = DetectDevicesAsync();
    }

    /// <summary>Env 文本变化后的防抖触发。</summary>
    private void EnvProbeTimer_Tick(object? sender, EventArgs e)
    {
        _envProbeTimer?.Stop();
        _ = DetectDevicesAsync();
    }

    /// <summary>Env 输入框变化：停手 1.2 秒后自动重新探测。</summary>
    private void TrainingEnvTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;

        // 程序自动回填时不触发探测（避免启动就拉起 torch 探针）
        if (_suppressEnvProbe) return;

        string env = TrainingEnvTextBox.Text.Trim();
        if (env.Length == 0)
        {
            // 用户清空了：说明想回到「用环境变量里的 Python」
            SetDeviceStatus("Env 已清空，将使用环境变量中的 Python。", warn: true);
            _ = DetectDevicesAsync();
            return;
        }

        UpdatePythonHint();

        _envProbeTimer?.Stop();
        _envProbeTimer?.Start();
    }

    /// <summary>设备下拉框变化：显卡复选框只在 cuda 时显示。</summary>
    private void DeviceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDeviceEvents) return;
        UpdateGpuPanelVisibility();
        UpdateDeviceStatusFromState();
    }

    /// <summary>
    /// 取当前选中的设备名（cuda / cpu）。
    /// 不能直接读 ComboBox.Text：WPF 在 SelectionChanged 触发时内部文本框还没同步，
    /// 此时 Text 仍是上一次的值，必须以选中项内容为准。
    /// </summary>
    private string GetSelectedDeviceText()
    {
        if (DeviceComboBox.SelectedItem is ComboBoxItem item)
            return (item.Content?.ToString() ?? "").Trim();
        return DeviceComboBox.Text.Trim();
    }

    // ------------------------------------------------------------------
    // 探测流程
    // ------------------------------------------------------------------

    /// <summary>
    /// 探测当前 Python 环境下的显卡与 CUDA 状态，并刷新界面。
    /// </summary>
    private async Task DetectDevicesAsync()
    {
        if (_deviceProbeRunning) return;

        // Python 解释器：优先配置页 Env 手动指定的，其次自动用环境变量里的
        string pythonExe = await EnsurePythonAsync();
        if (string.IsNullOrWhiteSpace(pythonExe))
        {
            SetDeviceStatus("未找到可用的 Python 解释器（已检查 PATH / CONDA_PREFIX / VIRTUAL_ENV），请手动填写 Env。", warn: true);
            return;
        }

        _deviceProbeRunning = true;
        SetDeviceStatus("正在检测显卡…（首次导入 PyTorch 可能需要十几秒）", warn: false);

        try
        {
            // nvidia-smi 是本地命令，很快，放后台线程避免卡界面
            List<NvidiaSmiInfo> nvidia = await Task.Run(QueryNvidiaSmi);

            _deviceProbeCts?.Cancel();
            _deviceProbeCts = new CancellationTokenSource();
            ProbePayload? payload = await RunTorchProbeAsync(pythonExe, _deviceProbeCts.Token);

            if (payload == null)
            {
                ApplyNvidiaOnlyResult(nvidia, "无法在当前 Python 环境中完成 CUDA 探测。");
                return;
            }

            ApplyProbeResult(payload, nvidia);
        }
        catch (Exception ex)
        {
            SetDeviceStatus($"显卡检测失败：{ex.Message}", warn: true);
        }
        finally
        {
            _deviceProbeRunning = false;
        }
    }

    /// <summary>
    /// 用训练环境的 python.exe 执行探针脚本，解析 device_detected 事件。
    /// </summary>
    private async Task<ProbePayload?> RunTorchProbeAsync(string pythonExe, CancellationToken ct)
    {
        string scriptPath;
        try
        {
            string dir = Path.Combine(Path.GetTempPath(), "wwyolo_device_probe");
            Directory.CreateDirectory(dir);
            scriptPath = Path.Combine(dir, "_wwyolo_probe.py");
            File.WriteAllText(scriptPath, DeviceProbeScript, new UTF8Encoding(false));
        }
        catch
        {
            return null;
        }

        var psi = new ProcessStartInfo
        {
            FileName = pythonExe,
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

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null) lock (stdout) stdout.AppendLine(e.Data);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null) lock (stderr) stderr.AppendLine(e.Data);
        };

        try
        {
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
        }
        catch
        {
            return null;
        }

        var exited = new TaskCompletionSource<bool>();
        proc.Exited += (_, _) => exited.TrySetResult(true);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(DeviceProbeTimeoutSeconds));

        await Task.WhenAny(exited.Task, Task.Delay(Timeout.Infinite, timeoutCts.Token))
                  .ConfigureAwait(false);

        if (!exited.Task.IsCompleted)
        {
            try { proc.Kill(true); } catch { }
            return null;
        }

        try { proc.WaitForExit(5000); } catch { }

        string text;
        lock (stdout) text = stdout.ToString();

        foreach (var raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (!line.StartsWith(EventPrefix, StringComparison.Ordinal)) continue;

            string json = line[EventPrefix.Length..].Trim();
            try
            {
                var payload = JsonSerializer.Deserialize<ProbePayload>(json);
                if (payload != null) return payload;
            }
            catch
            {
                // 单行解析失败不影响其它行
            }
        }

        return null;
    }

    /// <summary>
    /// 用 nvidia-smi 查询物理显卡：序号、型号、显存、驱动版本。
    /// 命令不存在或失败时返回空列表（不影响 torch 探测）。
    /// </summary>
    private static List<NvidiaSmiInfo> QueryNvidiaSmi()
    {
        var list = new List<NvidiaSmiInfo>();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = "--query-gpu=index,name,memory.total,driver_version --format=csv,noheader,nounits",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };

            using Process? proc = Process.Start(psi);
            if (proc == null) return list;

            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(5000);

            foreach (var raw in output.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;

                var parts = line.Split(',');
                if (parts.Length < 4) continue;
                if (!int.TryParse(parts[0].Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out int index)) continue;

                int.TryParse(parts[2].Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out int memoryMb);

                list.Add(new NvidiaSmiInfo
                {
                    Index = index,
                    Name = parts[1].Trim(),
                    MemoryMB = memoryMb,
                    Driver = parts[3].Trim(),
                });
            }
        }
        catch
        {
            // 没有 nvidia-smi（或调用失败）时忽略，torch 探测仍可独立工作
        }

        return list;
    }

    // ------------------------------------------------------------------
    // 结果落地
    // ------------------------------------------------------------------

    /// <summary>把探测结果应用到界面。</summary>
    private void ApplyProbeResult(ProbePayload payload, List<NvidiaSmiInfo> nvidia)
    {
        var gpus = new List<GpuDeviceInfo>();

        foreach (var g in payload.Gpus)
        {
            var info = new GpuDeviceInfo
            {
                Index = g.Index,
                Name = string.IsNullOrWhiteSpace(g.Name) ? $"GPU {g.Index}" : g.Name,
                Available = g.Available,
                Error = g.Error,
                MemoryMB = g.MemoryMB,
            };

            var smi = nvidia.FirstOrDefault(n => n.Index == g.Index);
            if (smi != null)
            {
                // torch 有时只返回 "GPU 0" 这种占位名，用 nvidia-smi 的真实型号覆盖
                if (info.Name.StartsWith("GPU ", StringComparison.Ordinal))
                    info.Name = smi.Name;
                if (info.MemoryMB <= 0) info.MemoryMB = smi.MemoryMB;
                info.DriverVersion = smi.Driver;
            }

            gpus.Add(info);
        }

        // torch 一张卡都没报，但 nvidia-smi 有卡：说明当前 env 的 torch 是 CPU 版或没装
        if (gpus.Count == 0 && nvidia.Count > 0)
        {
            foreach (var smi in nvidia)
            {
                gpus.Add(new GpuDeviceInfo
                {
                    Index = smi.Index,
                    Name = smi.Name,
                    MemoryMB = smi.MemoryMB,
                    DriverVersion = smi.Driver,
                    Available = false,
                    Error = payload.ErrorType == "torch_missing"
                        ? "当前 Python 环境未安装 PyTorch，无法使用 GPU 训练"
                        : "当前 Python 环境的 PyTorch 未启用 CUDA（可能是 CPU 版）",
                });
            }
        }

        bool cudaAvailable = gpus.Any(g => g.Available);

        _gpuDevices.Clear();
        _gpuDevices.AddRange(gpus);

        // 记住探测前的选择，尽量保持用户的原选择
        string previousDevice = GetSelectedDeviceText();
        var previousGpus = GetSelectedGpuIndices();

        _suppressDeviceEvents = true;
        DeviceComboBox.Items.Clear();
        if (cudaAvailable)
            DeviceComboBox.Items.Add(new ComboBoxItem { Content = "cuda" });
        DeviceComboBox.Items.Add(new ComboBoxItem { Content = "cpu" });

        string target = previousDevice;
        if (string.IsNullOrWhiteSpace(target) ||
            (target.Equals("cuda", StringComparison.OrdinalIgnoreCase) && !cudaAvailable))
            target = cudaAvailable ? "cuda" : "cpu";
        SelectDeviceItem(target);
        _suppressDeviceEvents = false;

        BuildGpuCheckBoxes(previousGpus);
        UpdateGpuPanelVisibility();

        // 导入配置指定的显卡：探测完成后套用（只在确实存在时）
        if (!string.IsNullOrWhiteSpace(_pendingGpuSelection))
        {
            ApplyGpuSelection(_pendingGpuSelection);
            _pendingGpuSelection = null;
        }

        string driver = gpus.FirstOrDefault(g => g.DriverVersion.Length > 0)?.DriverVersion ?? "";
        SetDeviceStatus(BuildDeviceStatusText(payload, driver), warn: !cudaAvailable);

        AppendLog($"显卡检测：{BuildDeviceStatusText(payload, driver)}");
    }

    /// <summary>torch 探测整体失败时，只用 nvidia-smi 的结果提示用户。</summary>
    private void ApplyNvidiaOnlyResult(List<NvidiaSmiInfo> nvidia, string reason)
    {
        var gpus = new List<GpuDeviceInfo>();
        foreach (var smi in nvidia)
        {
            gpus.Add(new GpuDeviceInfo
            {
                Index = smi.Index,
                Name = smi.Name,
                MemoryMB = smi.MemoryMB,
                DriverVersion = smi.Driver,
                Available = false,
                Error = reason,
            });
        }

        _gpuDevices.Clear();
        _gpuDevices.AddRange(gpus);

        _suppressDeviceEvents = true;
        DeviceComboBox.Items.Clear();
        DeviceComboBox.Items.Add(new ComboBoxItem { Content = "cpu" });
        DeviceComboBox.SelectedIndex = 0;
        _suppressDeviceEvents = false;

        BuildGpuCheckBoxes(new List<int>());
        UpdateGpuPanelVisibility();

        string driver = nvidia.FirstOrDefault()?.Driver ?? "";
        string text = nvidia.Count > 0
            ? $"检测到 {nvidia.Count} 张显卡，但{reason}将使用 CPU 训练。"
            : $"{reason}将使用 CPU 训练。";
        if (driver.Length > 0) text += $" 驱动 {driver}。";
        SetDeviceStatus(text, warn: true);
        AppendLog($"显卡检测：{text}");
    }

    /// <summary>拼接状态行文本。</summary>
    private string BuildDeviceStatusText(ProbePayload payload, string driver)
    {
        var parts = new List<string>();

        if (!string.IsNullOrWhiteSpace(payload.TorchVersion))
            parts.Add($"PyTorch {payload.TorchVersion}");
        if (!string.IsNullOrWhiteSpace(payload.CudaVersion))
            parts.Add($"CUDA {payload.CudaVersion}");
        if (driver.Length > 0) parts.Add($"驱动 {driver}");

        int usable = _gpuDevices.Count(g => g.Available);
        if (_gpuDevices.Count > 0)
            parts.Add($"显卡 {usable}/{_gpuDevices.Count} 可用");
        else
            parts.Add("未检测到显卡");

        string text = string.Join(" · ", parts);

        if (!string.IsNullOrWhiteSpace(payload.Error))
            text += "｜" + payload.Error;

        return text;
    }

    /// <summary>刷新状态下方的提示文本（切换设备时用）。</summary>
    private void UpdateDeviceStatusFromState()
    {
        if (_gpuDevices.Count == 0) return;

        int usable = _gpuDevices.Count(g => g.Available);
        string device = GetSelectedDeviceText();
        string text = device.Equals("cuda", StringComparison.OrdinalIgnoreCase)
            ? $"显卡 {usable}/{_gpuDevices.Count} 可用，将使用：{GetDeviceArgument()}"
            : "将使用 CPU 训练（速度较慢）";
        SetDeviceStatus(text, warn: false);
    }

    /// <summary>设置状态行文本。</summary>
    private void SetDeviceStatus(string text, bool warn)
    {
        if (DeviceStatusTextBlock == null) return;
        DeviceStatusTextBlock.Text = text;
        DeviceStatusTextBlock.Foreground = warn
            ? new SolidColorBrush(Color.FromRgb(0xB0, 0x6A, 0x00))
            : new SolidColorBrush(Color.FromRgb(0x77, 0x77, 0x77));
    }

    // ------------------------------------------------------------------
    // 界面构建与选择
    // ------------------------------------------------------------------

    /// <summary>按探测结果重建显卡复选框。</summary>
    private void BuildGpuCheckBoxes(IReadOnlyList<int> preferredIndices)
    {
        GpuCheckBoxPanel.Children.Clear();

        foreach (var gpu in _gpuDevices)
        {
            var box = new CheckBox
            {
                Content = gpu.DisplayName,
                IsChecked = gpu.Available &&
                            (preferredIndices.Count == 0 || preferredIndices.Contains(gpu.Index)),
                IsEnabled = gpu.Available,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0),
                Foreground = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55)),
                Tag = gpu.Index,
            };

            string tip = gpu.Available
                ? $"显存 {gpu.MemoryText}"
                : (gpu.Error ?? "该显卡不可用");
            if (gpu.MemoryText.Length > 0 && gpu.Available)
                tip = $"显存 {gpu.MemoryText}";
            box.ToolTip = tip;

            GpuCheckBoxPanel.Children.Add(box);
        }
    }

    /// <summary>显卡列表只在 cuda 模式下显示。</summary>
    private void UpdateGpuPanelVisibility()
    {
        bool show = GetSelectedDeviceText()
            .Equals("cuda", StringComparison.OrdinalIgnoreCase) && _gpuDevices.Count > 0;
        GpuCheckBoxPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>按名称选中设备下拉框项。</summary>
    private void SelectDeviceItem(string device)
    {
        foreach (var item in DeviceComboBox.Items)
        {
            if (item is ComboBoxItem cbi &&
                string.Equals(cbi.Content?.ToString(), device, StringComparison.OrdinalIgnoreCase))
            {
                DeviceComboBox.SelectedItem = cbi;
                return;
            }
        }
        if (DeviceComboBox.Items.Count > 0)
            DeviceComboBox.SelectedIndex = 0;
    }

    /// <summary>取当前勾选的显卡序号。</summary>
    private List<int> GetSelectedGpuIndices()
    {
        var list = new List<int>();
        foreach (var obj in GpuCheckBoxPanel.Children)
        {
            if (obj is CheckBox box && box.IsChecked == true && box.Tag is int index)
                list.Add(index);
        }
        list.Sort();
        return list;
    }

    /// <summary>套用指定的显卡选择（如从配置文件恢复）。</summary>
    private void ApplyGpuSelection(string indices)
    {
        var wanted = new List<int>();
        foreach (var part in indices.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(part.Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out int index))
                wanted.Add(index);
        }
        if (wanted.Count == 0) return;

        foreach (var obj in GpuCheckBoxPanel.Children)
        {
            if (obj is CheckBox box && box.Tag is int index)
                box.IsChecked = wanted.Contains(index);
        }
    }

    /// <summary>
    /// 训练用的 device 参数：cpu / "0" / "0,1"。
    /// Ultralytics 接受逗号分隔的多卡序号（自动走 DDP）。
    /// </summary>
    private string GetDeviceArgument()
    {
        if (GetSelectedDeviceText().Equals("cpu", StringComparison.OrdinalIgnoreCase))
            return "cpu";

        var indices = GetSelectedGpuIndices();
        if (indices.Count == 0)
        {
            var first = _gpuDevices.FirstOrDefault(g => g.Available);
            return first != null
                ? first.Index.ToString(CultureInfo.InvariantCulture)
                : "0";
        }

        return string.Join(",", indices.Select(i => i.ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>把当前显卡选择写进配置（保存时用）。</summary>
    private string GetDeviceSelectionText()
    {
        if (GetSelectedDeviceText().Equals("cpu", StringComparison.OrdinalIgnoreCase))
            return "";
        return string.Join(",", GetSelectedGpuIndices());
    }

    /// <summary>从配置恢复显卡选择（导入时用）。</summary>
    private void RestoreDeviceSelection(string device, string gpuIndices)
    {
        // 下拉框里没有该选项（例如当前环境没有可用显卡却写了 cuda）时保持原值
        if (!string.IsNullOrWhiteSpace(device) && DeviceComboBoxHasItem(device))
            SelectDeviceItem(device);

        if (string.IsNullOrWhiteSpace(gpuIndices))
            return;

        // 显卡列表还没探测出来时先记下，探测完成后自动套用
        if (GpuCheckBoxPanel.Children.Count == 0)
        {
            _pendingGpuSelection = gpuIndices;
            return;
        }
        ApplyGpuSelection(gpuIndices);
    }

    /// <summary>判断设备下拉框里是否存在指定选项。</summary>
    private bool DeviceComboBoxHasItem(string device)
    {
        foreach (var item in DeviceComboBox.Items)
        {
            if (item is ComboBoxItem cbi &&
                string.Equals(cbi.Content?.ToString(), device, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
