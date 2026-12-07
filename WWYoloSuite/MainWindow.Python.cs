using System.IO;
using System.Windows;

namespace WWYoloSuite;

/// <summary>
/// Python 解释器的统一解析入口。
///
/// 规则（优先级从高到低）：
///   1. 「训练 → 配置」页 Env 输入框里手动填写的路径（存在即可用）；
///   2. 环境变量探测结果：WWYOLO_PYTHON / PYTHON_EXECUTABLE / PYTHON →
///      CONDA_PREFIX → VIRTUAL_ENV → PATH → 常见安装目录，
///      并在其中挑选真正装了 ultralytics + torch 的那一个。
///
/// 结果会被缓存，避免每次点「运行」都重新探测一遍。
/// </summary>
public partial class MainWindow
{
    /// <summary>探测到的解释器路径（空表示还没探测或没找到）。</summary>
    private string _detectedPython = "";

    /// <summary>探测到的解释器来源说明。</summary>
    private string _detectedPythonSource = "";

    /// <summary>探测到的解释器是否装了 ultralytics。</summary>
    private bool _detectedPythonHasUltralytics;

    /// <summary>探测到的解释器是否装了 torch。</summary>
    private bool _detectedPythonHasTorch;

    /// <summary>探测到的解释器是否装了 opencv（视频抽帧需要）。</summary>
    private bool _detectedPythonHasCv2;

    /// <summary>探测是否已经完成（成功或失败都算完成）。</summary>
    private bool _pythonDetectDone;

    /// <summary>正在进行的探测任务（避免并发重复探测）。</summary>
    private Task? _pythonDetectTask;

    /// <summary>自动回填 Env 输入框时不触发显卡探测（避免启动就拉起 torch 探针）。</summary>
    private bool _suppressEnvProbe;

    /// <summary>最近一次探测得到的日志文本（由 UI 线程输出，避免跨线程操作控件）。</summary>
    private string _pythonDetectLog = "";

    /// <summary>是否有尚未输出的探测日志。</summary>
    private bool _pythonDetectLogPending;

    /// <summary>
    /// 取当前可用的 Python 解释器：优先用 Env 输入框里手动填的，
    /// 否则回退到环境变量探测到的那个。
    /// </summary>
    /// <returns>解释器路径；找不到时返回空字符串。</returns>
    public async Task<string> EnsurePythonAsync(bool force = false)
    {
        // ① 用户手动指定的解释器优先
        string manual = TrainingEnvTextBox.Text.Trim();
        if (manual.Length > 0 && File.Exists(manual))
            return manual;

        // ② 环境变量探测结果（带缓存）
        if (!force && _pythonDetectDone)
            return _detectedPython;

        _pythonDetectTask ??= DetectPythonAsync();
        try
        {
            await _pythonDetectTask.ConfigureAwait(true);
        }
        finally
        {
            _pythonDetectTask = null;
        }

        // 探测刚完成：把结果刷到界面（EnsurePythonAsync 在 UI 线程调用）
        ApplyDetectedPythonToUi();

        return _detectedPython;
    }

    /// <summary>同步取当前可用的 Python 解释器（不触发探测，仅用已有结果）。</summary>
    private string GetPythonOrEmpty()
    {
        string manual = TrainingEnvTextBox.Text.Trim();
        if (manual.Length > 0 && File.Exists(manual))
            return manual;

        return _detectedPython;
    }

    /// <summary>
    /// 执行环境变量探测。只做纯数据采集与缓存，**不触碰任何界面控件**，
    /// 因此可以在后台线程安全调用。
    /// </summary>
    private async Task DetectPythonAsync()
    {
        PythonEnvironmentResult result;
        try
        {
            result = await PythonEnvironment.ResolveAsync().ConfigureAwait(false);
        }
        catch
        {
            _pythonDetectDone = true;
            return;
        }

        _pythonDetectDone = true;
        _detectedPython = result.Path ?? "";
        _detectedPythonSource = result.Source;
        _detectedPythonHasUltralytics = result.HasUltralytics;
        _detectedPythonHasTorch = result.HasTorch;
        _detectedPythonHasCv2 = result.HasCv2;

        if (_detectedPython.Length == 0)
        {
            _pythonDetectLog = "未在环境变量中找到可用的 Python 解释器（已检查 PATH / CONDA_PREFIX / VIRTUAL_ENV）";
            _pythonDetectLogPending = true;
            return;
        }

        string detail = $"{_detectedPython}（来源：{_detectedPythonSource}）";
        if (!_detectedPythonHasUltralytics)
            detail += "｜注意：该解释器未安装 ultralytics";
        else if (!_detectedPythonHasTorch)
            detail += "｜注意：该解释器未安装 torch";
        else if (!_detectedPythonHasCv2)
            detail += "｜注意：该解释器未安装 opencv（视频抽帧不可用）";

        _pythonDetectLog = "Python 环境：" + detail;
        _pythonDetectLogPending = true;
    }

    /// <summary>
    /// 把探测结果应用到界面（必须在 UI 线程调用）：
    /// 自动回填到「训练 → 配置」页的 Env 输入框（用户可再手动改）。
    /// </summary>
    private void ApplyDetectedPythonToUi()
    {
        // 探测日志统一在这里输出（UI 线程）
        if (_pythonDetectLogPending)
        {
            _pythonDetectLogPending = false;
            AppendLog(_pythonDetectLog);
        }

        if (_detectedPython.Length == 0)
        {
            UpdatePythonHint();
            return;
        }

        // 回填到配置页（不覆盖用户已填的内容，也不触发显卡探针）
        if (TrainingEnvTextBox.Text.Trim().Length == 0)
        {
            _suppressEnvProbe = true;
            try
            {
                TrainingEnvTextBox.Text = _detectedPython;
            }
            finally
            {
                _suppressEnvProbe = false;
            }
        }

        UpdatePythonHint();
    }

    /// <summary>启动时后台探测一次环境变量里的 Python。</summary>
    private void PreDetectPython()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await DetectPythonAsync().ConfigureAwait(false);

                // 回到 UI 线程刷新界面
                await Dispatcher.InvokeAsync(() => ApplyDetectedPythonToUi());
            }
            catch (Exception ex)
            {
                App.LogError("PreDetectPython", ex);
            }
        });
    }

    /// <summary>在配置页 Env 输入框下方提示当前使用的解释器来源。</summary>
    private void UpdatePythonHint()
    {
        if (PythonHintTextBlock == null) return;

        if (_detectedPython.Length == 0)
        {
            PythonHintTextBlock.Text = "未检测到可用的 Python（可手动填写路径，或设置环境变量 WWYOLO_PYTHON）";
            return;
        }

        string text = $"自动使用：{_detectedPython}（{_detectedPythonSource}）";
        if (!_detectedPythonHasUltralytics) text += "｜缺少 ultralytics";
        if (!_detectedPythonHasTorch) text += "｜缺少 torch";
        if (!_detectedPythonHasCv2) text += "｜缺少 opencv（无法抽帧）";
        PythonHintTextBlock.Text = text;
    }

    /// <summary>
    /// 取不到解释器时给用户的统一提示：说明去哪儿设置，而不是只让用户去某个页面找。
    /// </summary>
    private void ShowNoPythonMessage(string title)
    {
        MessageBox.Show(
            "未找到可用的 Python 解释器。\n\n" +
            "程序会自动从环境变量中查找（PATH / CONDA_PREFIX / VIRTUAL_ENV / WWYOLO_PYTHON），" +
            "请确认已安装 Python 且已安装 ultralytics、torch；\n" +
            "也可以在「训练 → 配置」页的 Env 中手动填写 python.exe 的完整路径。",
            title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
