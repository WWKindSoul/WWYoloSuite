using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;

namespace WWYoloSuite;

/// <summary>
/// 自动标注的「常驻推理服务」。
///
/// 背景：每次点击「运行」都新起一个 Python 进程，会反复付出
///   import torch        ≈ 2.2s
///   import ultralytics ≈ 0.2s
///   加载权重            ≈ 0.06s
///   首次推理（建 CUDA 上下文 + cudnn 预热）≈ 3.1s
/// 的固定开销，单次约 5.6 秒。而 X-AnyLabeling 把模型常驻内存
/// （loaded_model_config），这些成本只在启动时付一次。
///
/// 本模块的做法与 X-AnyLabeling 对齐：启动一个长驻的 Python worker，
/// 模型加载后一直驻留在显存里，之后每次推理只付模型前向的时间
/// （本机实测 0.03~0.06 秒）。
///
/// 通信协议：stdin 收 JSON 命令（load / predict / quit），
/// stdout 回带 EventPrefix 前缀的 JSON 事件。
/// </summary>
public partial class MainWindow
{
    /// <summary>常驻服务进程。</summary>
    private Process? _autoLabelServer;

    /// <summary>常驻服务里当前已加载的模型路径（空=还没加载）。</summary>
    private string _autoLabelServerModel = "";

    /// <summary>常驻服务是否已经就绪（可以接收命令）。</summary>
    private bool _autoLabelServerReady;

    /// <summary>常驻服务启动脚本的路径。</summary>
    private string _autoLabelServerScriptPath = "";

    /// <summary>等待服务就绪的请求编号。</summary>
    private int _autoLabelServerRequestId;

    /// <summary>常驻服务的空闲回收计时器。</summary>
    private System.Windows.Threading.DispatcherTimer? _autoLabelServerIdleTimer;

    /// <summary>常驻服务最后一次使用的时间。</summary>
    private DateTime _autoLabelServerLastUse = DateTime.Now;

    /// <summary>常驻服务空闲多久后自动退出（释放显存）。</summary>
    private static readonly TimeSpan AutoLabelServerIdleTimeout = TimeSpan.FromMinutes(10);

    /// <summary>常驻服务的启动脚本内容。</summary>
    private static string BuildAutoLabelServerScript()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# -*- coding: utf-8 -*-");
        sb.AppendLine("# 由 WWYoloSuite 自动生成：常驻自动标注服务（模型常驻显存）");
        sb.AppendLine("import sys, json, traceback, time");
        sb.AppendLine();
        sb.AppendLine("PREFIX = " + PyStr(EventPrefix));
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("def emit(event, **data):");
        sb.AppendLine("    payload = {\"event\": event, **data}");
        sb.AppendLine("    stream = sys.__stdout__ or sys.stdout");
        sb.AppendLine("    stream.write(PREFIX + json.dumps(payload, ensure_ascii=False) + \"\\n\")");
        sb.AppendLine("    stream.flush()");
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("STATE = {\"model\": None, \"path\": \"\", \"device\": \"\", \"names\": []}");
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("def load_model(path, device):");
        sb.AppendLine("    global STATE");
        sb.AppendLine("    # 同一个模型 + 同一个设备已驻留：直接复用，不再重新加载");
        sb.AppendLine("    if STATE[\"model\"] is not None and STATE[\"path\"] == path \\");
        sb.AppendLine("            and STATE[\"device\"] == device:");
        sb.AppendLine("        return STATE[\"names\"], False");
        sb.AppendLine("    from ultralytics import YOLO");
        sb.AppendLine("    m = YOLO(path)");
        sb.AppendLine("    raw_names = m.names");
        sb.AppendLine("    if isinstance(raw_names, dict):");
        sb.AppendLine("        names = [str(raw_names[k]) for k in sorted(raw_names.keys())]");
        sb.AppendLine("    else:");
        sb.AppendLine("        names = [str(n) for n in raw_names]");
        sb.AppendLine("    STATE[\"model\"] = m");
        sb.AppendLine("    STATE[\"path\"] = path");
        sb.AppendLine("    STATE[\"device\"] = device");
        sb.AppendLine("    STATE[\"names\"] = names");
        sb.AppendLine("    # 预热：建立 CUDA 上下文并让 cudnn 选好算法，");
        sb.AppendLine("    # 否则第一次推理要多花 3 秒左右。");
        sb.AppendLine("    try:");
        sb.AppendLine("        import numpy as np");
        sb.AppendLine("        m.predict(source=np.zeros((64, 64, 3), dtype=np.uint8),");
        sb.AppendLine("                  device=device, verbose=False)");
        sb.AppendLine("    except Exception:");
        sb.AppendLine("        pass");
        sb.AppendLine("    return names, True");
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("def do_predict(model, image, conf, iou, device):");
        sb.AppendLine("    names, changed = load_model(model, device)");
        sb.AppendLine("    if changed:");
        sb.AppendLine("        emit(\"auto_label_model_info\", names=names, changed=True)");
        sb.AppendLine("        emit(\"auto_label_model_loaded\", model=model)");
        sb.AppendLine("    t0 = time.perf_counter()");
        sb.AppendLine("    results = STATE[\"model\"].predict(source=image, conf=conf, iou=iou,");
        sb.AppendLine("                                     device=device, verbose=False)");
        sb.AppendLine("    shapes = []");
        sb.AppendLine("    for r in results:");
        sb.AppendLine("        boxes = getattr(r, \"boxes\", None)");
        sb.AppendLine("        if boxes is None or len(boxes) == 0:");
        sb.AppendLine("            continue");
        sb.AppendLine("        for i in range(len(boxes)):");
        sb.AppendLine("            cls = int(boxes.cls[i].item())");
        sb.AppendLine("            score = float(boxes.conf[i].item())");
        sb.AppendLine("            xyxy = [float(v) for v in boxes.xyxy[i].tolist()]");
        sb.AppendLine("            label = names[cls] if 0 <= cls < len(names) else str(cls)");
        sb.AppendLine("            shapes.append({");
        sb.AppendLine("                \"label\": label,");
        sb.AppendLine("                \"score\": round(score, 4),");
        sb.AppendLine("                \"x\": xyxy[0], \"y\": xyxy[1],");
        sb.AppendLine("                \"w\": xyxy[2] - xyxy[0], \"h\": xyxy[3] - xyxy[1],");
        sb.AppendLine("            })");
        sb.AppendLine("    elapsed = time.perf_counter() - t0");
        sb.AppendLine("    emit(\"auto_label_result\", shapes=shapes, elapsed=round(elapsed, 3))");
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("try:");
        sb.AppendLine("    import matplotlib");
        sb.AppendLine("    matplotlib.use(\"Agg\")");
        sb.AppendLine("    emit(\"auto_label_ready\")");
        sb.AppendLine("    while True:");
        sb.AppendLine("        line = sys.stdin.readline()");
        sb.AppendLine("        if not line:");
        sb.AppendLine("            break");
        sb.AppendLine("        line = line.strip()");
        sb.AppendLine("        if not line:");
        sb.AppendLine("            continue");
        sb.AppendLine("        try:");
        sb.AppendLine("            cmd = json.loads(line)");
        sb.AppendLine("        except Exception:");
        sb.AppendLine("            continue");
        sb.AppendLine("        try:");
        sb.AppendLine("            action = cmd.get(\"cmd\")");
        sb.AppendLine("            if action == \"quit\":");
        sb.AppendLine("                break");
        sb.AppendLine("            elif action == \"load\":");
        sb.AppendLine("                names, changed = load_model(cmd[\"model\"], cmd.get(\"device\", \"0\"))");
        sb.AppendLine("                emit(\"auto_label_model_info\", names=names, changed=changed)");
        sb.AppendLine("                emit(\"auto_label_model_loaded\", model=cmd[\"model\"])");
        sb.AppendLine("            elif action == \"predict\":");
        sb.AppendLine("                do_predict(cmd[\"model\"], cmd[\"image\"], cmd.get(\"conf\", 0.25),");
        sb.AppendLine("                            cmd.get(\"iou\", 0.45), cmd.get(\"device\", \"0\"))");
        sb.AppendLine("        except Exception:");
        sb.AppendLine("            emit(\"auto_label_error\", error=traceback.format_exc())");
        sb.AppendLine("except Exception:");
        sb.AppendLine("    emit(\"auto_label_error\", error=traceback.format_exc())");
        sb.AppendLine("finally:");
        sb.AppendLine("    try:");
        sb.AppendLine("        sys.__stdout__.write(\"WORKER_DONE\\n\")");
        sb.AppendLine("        sys.__stdout__.flush()");
        sb.AppendLine("    except Exception:");
        sb.AppendLine("        pass");

        string dir = Path.Combine(Path.GetTempPath(), "wwyolo_autolabel");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "_wwyolo_autolabel_server.py");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        return path;
    }

    /// <summary>
    /// 确保常驻服务已启动并就绪。
    /// </summary>
    /// <param name="pythonExe">Python 解释器路径。</param>
    /// <returns>服务是否可用。</returns>
    private bool EnsureAutoLabelServer(string pythonExe)
    {
        if (_autoLabelServer != null)
        {
            try
            {
                // 进程还活着就复用：命令写进 stdin 管道，脚本就绪后会立刻读到
                if (!_autoLabelServer.HasExited)
                    return true;
            }
            catch
            {
                // 进程对象已失效
            }
        }

        StopAutoLabelServer();

        try
        {
            string scriptPath = BuildAutoLabelServerScript();
            _autoLabelServerScriptPath = scriptPath;

            var psi = new ProcessStartInfo
            {
                FileName = pythonExe,
                Arguments = $"-u \"{scriptPath}\"",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";
            // 关键：禁止 Ultralytics 在运行时自动 pip 安装缺失依赖。
            // 否则加载 .onnx 时它会尝试装 onnxruntime-gpu，而 pip 继承了本进程的 stdin
            //（正是命令通道），pip 等待交互确认 → 服务再也不回包，界面永远停在「正在推理」。
            psi.EnvironmentVariables["YOLO_AUTOINSTALL"] = "false";

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += AutoLabelServerOutput_Handler;
            proc.ErrorDataReceived += AutoLabelServerOutput_Handler;
            proc.Exited += AutoLabelServerExited_Handler;

            _autoLabelServer = proc;
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            _autoLabelServerReady = false;
            _autoLabelServerModel = "";

            AppendLog("[自动标注] 已启动常驻推理服务（模型常驻显存，后续标注不再重复加载）");
            return true;
        }
        catch (Exception ex)
        {
            _autoLabelServer = null;
            AppendLog("[自动标注] 常驻服务启动失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>终止常驻服务（释放显存）。</summary>
    private void StopAutoLabelServer()
    {
        var proc = _autoLabelServer;
        _autoLabelServer = null;
        _autoLabelServerReady = false;
        _autoLabelServerModel = "";

        if (proc == null) return;

        // 先礼貌地发 quit，超时再强杀进程树
        ProcessRunner.StopAndDispose(proc, gracefulWaitMs: 1500, gracefulQuit: p =>
        {
            p.StandardInput.WriteLine("{\"cmd\":\"quit\"}");
            p.StandardInput.Flush();
            p.StandardInput.Close();
        });
    }

    /// <summary>向常驻服务发送一条命令。</summary>
    private bool SendAutoLabelServerCommand(string json)
    {
        var proc = _autoLabelServer;
        if (proc == null) return false;

        try
        {
            if (proc.HasExited) return false;

            proc.StandardInput.WriteLine(json);
            proc.StandardInput.Flush();
            _autoLabelServerLastUse = DateTime.Now;
            return true;
        }
        catch (Exception ex)
        {
            AppendLog("[自动标注] 发送命令失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>常驻服务的输出处理：识别事件，普通日志照旧进队列。</summary>
    private void AutoLabelServerOutput_Handler(object sender, DataReceivedEventArgs e)
    {
        if (e.Data == null) return;
        string line = e.Data;

        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;

        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!line.StartsWith(EventPrefix, StringComparison.Ordinal))
                {
                    string text = line.Trim();
                    if (text.Length > 0 && text != "WORKER_DONE")
                    {
                        QueueAutoLabelLog(text);

                        // ONNX 缺 onnxruntime-gpu 时会退回 CPU 推理，提醒一句免得以为程序卡住
                        if (text.Contains("CPUExecutionProvider", StringComparison.OrdinalIgnoreCase))
                        {
                            AppendLog("[自动标注] 当前 Python 环境缺少 onnxruntime-gpu，ONNX 模型改用 CPU 推理" +
                                      "（速度较慢）。需要显卡加速可执行：pip install \"onnxruntime-gpu[cuda]<1.27\"");
                        }
                    }
                    return;
                }

                try
                {
                    using var doc = JsonDocument.Parse(line[EventPrefix.Length..]);
                    var root = doc.RootElement;
                    string ev = root.GetProperty("event").GetString() ?? "";

                    switch (ev)
                    {
                        case "auto_label_ready":
                            _autoLabelServerReady = true;
                            AppendLog("[自动标注] 常驻服务就绪");
                            UpdateAutoLabelStatus();
                            break;

                        case "auto_label_model_info":
                            _autoLabelModelClasses.Clear();
                            if (root.TryGetProperty("names", out var namesEl) &&
                                namesEl.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var n in namesEl.EnumerateArray())
                                {
                                    string? name = n.GetString();
                                    if (!string.IsNullOrWhiteSpace(name))
                                        _autoLabelModelClasses.Add(name);
                                }
                            }

                            // 服务端回报：模型是否真的换过
                            bool changed = root.TryGetProperty("changed", out var ch) &&
                                           ch.ValueKind == JsonValueKind.True;

                            // Probe 任务就是等这条事件：拿到类别即可收尾
                            if (_autoLabelRunning && _autoLabelTask == AutoLabelTask.Probe)
                            {
                                CompleteAutoLabel();
                            }
                            else
                            {
                                // 预热完成：模型确实驻留了，更新状态提示
                                UpdateAutoLabelStatus();
                            }

                            if (changed)
                                AppendLog("[自动标注] 模型已加载到显存：" +
                                          Path.GetFileName(GetSelectedAutoLabelModel()));
                            break;

                        case "auto_label_model_loaded":
                            // 服务端确认模型已驻留显存：此刻起运行才是秒回
                            _autoLabelServerModel = root.TryGetProperty("model", out var mm)
                                ? mm.GetString() ?? "" : _autoLabelServerModel;
                            UpdateAutoLabelStatus();
                            break;

                        case "auto_label_result":
                            HandleAutoLabelServerResult(root);
                            break;

                        case "auto_label_error":
                            string err = root.TryGetProperty("error", out var er) ? er.GetString() ?? "" : "";
                            AppendLog("[自动标注] 常驻服务报错：" + err);
                            SetAutoLabelStatus("自动标注失败");
                            break;
                    }
                }
                catch
                {
                    // 单行解析失败不影响其它行
                }
            }));
        }
        catch
        {
            // 窗口关闭过程中投递失败属正常情况，忽略
        }
    }

    /// <summary>常驻服务进程意外退出：清状态，下次运行会自动重启。</summary>
    private void AutoLabelServerExited_Handler(object? sender, EventArgs e)
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _autoLabelServerReady = false;
                _autoLabelServerModel = "";
                _autoLabelServer = null;

                // 请求还在飞：服务半路挂掉 → 用一次性脚本把这一轮补完
                if (_autoLabelRunning && _autoLabelUseServer)
                {
                    AppendLog("[自动标注] 常驻服务中断，本次改用一次性脚本完成");
                    _autoLabelRunning = false;
                    _autoLabelUseServer = false;
                    _autoLabelWatchdog?.Stop();

                    string model = _autoLabelPendingModel;
                    string? image = _autoLabelPendingImage;
                    double conf = _autoLabelPendingConf;
                    double iou = _autoLabelPendingIou;
                    string pythonExe = _autoLabelPendingPython;
                    var task = _autoLabelTask;

                    if (model.Length > 0 && pythonExe.Length > 0 && File.Exists(pythonExe))
                    {
                        _ = RunAutoLabelWithScriptAsync(task, model, image, conf, iou, pythonExe);
                        return;
                    }
                }

                AppendLog("[自动标注] 常驻服务已退出（下次运行会自动重启）");
            }));
        }
        catch (Exception ex)
        {
            App.LogError("AutoLabelServer.Exited", ex);
        }
    }

    /// <summary>处理常驻服务回传的检测结果。</summary>
    private void HandleAutoLabelServerResult(JsonElement root)
    {
        _autoLabelShapes.Clear();

        if (root.TryGetProperty("shapes", out var shapesEl) &&
            shapesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in shapesEl.EnumerateArray())
            {
                _autoLabelShapes.Add(new AutoLabelShape
                {
                    Label = s.TryGetProperty("label", out var l) ? l.GetString() ?? "" : "",
                    Score = s.TryGetProperty("score", out var sc) ? sc.GetDouble() : 0,
                    X = s.TryGetProperty("x", out var x) ? x.GetDouble() : 0,
                    Y = s.TryGetProperty("y", out var y) ? y.GetDouble() : 0,
                    Width = s.TryGetProperty("w", out var w) ? w.GetDouble() : 0,
                    Height = s.TryGetProperty("h", out var h) ? h.GetDouble() : 0,
                });
            }
        }

        double elapsed = root.TryGetProperty("elapsed", out var el) ? el.GetDouble() : 0;
        AppendLog($"[自动标注] 推理耗时 {elapsed:F3}s，检测到 {_autoLabelShapes.Count} 个目标");

        // 结果直接落地（不再等进程退出）
        CompleteAutoLabel();
    }

    /// <summary>
    /// 后台预热常驻服务：提前加载模型并建好 CUDA 上下文，
    /// 让第一次点击「运行」也能秒回。
    /// </summary>
    private void PrewarmAutoLabelServer()
    {
        string pythonExe = GetPythonOrEmpty();

        // 还没探测出 Python（启动初期）：先探测，探测完再预热
        if (string.IsNullOrWhiteSpace(pythonExe) && !_pythonDetectDone)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await DetectPythonAsync().ConfigureAwait(false);
                    await Dispatcher.InvokeAsync(() =>
                    {
                        ApplyDetectedPythonToUi();
                        PrewarmAutoLabelServer();
                    });
                }
                catch (Exception ex)
                {
                    App.LogError("PrewarmAutoLabelServer", ex);
                }
            });
            return;
        }

        if (string.IsNullOrWhiteSpace(pythonExe)) return;

        string model = GetSelectedAutoLabelModel();
        if (model.Length == 0 || !File.Exists(model)) return;

        if (_autoLabelServer != null && _autoLabelServerModel == model) return;

        try
        {
            if (!EnsureAutoLabelServer(pythonExe)) return;

            _autoLabelServerRequestId++;
            string json = JsonSerializer.Serialize(new
            {
                cmd = "load",
                model,
                device = GetAutoLabelDevice(),
                id = _autoLabelServerRequestId
            });

            SendAutoLabelServerCommand(json);
            // _autoLabelServerModel 由服务端的 auto_label_model_loaded 事件确认
        }
        catch
        {
            // 预热失败不影响正常使用
        }
    }

    /// <summary>
    /// 常驻服务空闲回收：长时间不用就退出，释放显存。
    /// </summary>
    private void EnsureAutoLabelServerIdleTimer()
    {
        if (_autoLabelServerIdleTimer != null) return;

        _autoLabelServerIdleTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(1)
        };
        _autoLabelServerIdleTimer.Tick += (_, _) =>
        {
            if (_autoLabelServer == null) return;
            if (_autoLabelRunning) return;

            if (DateTime.Now - _autoLabelServerLastUse > AutoLabelServerIdleTimeout)
            {
                AppendLog("[自动标注] 常驻服务空闲超时，已退出以释放显存");
                StopAutoLabelServer();
                _autoLabelServerIdleTimer?.Stop();
                _autoLabelServerIdleTimer = null;
            }
        };
        _autoLabelServerIdleTimer.Start();
    }
}
