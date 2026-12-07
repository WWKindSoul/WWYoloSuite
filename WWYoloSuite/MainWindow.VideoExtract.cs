using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WWYoloSuite;

/// <summary>
/// 视频抽帧功能。
///
/// 设计要点（与自动标注的常驻服务同构）：
///   1. 抽帧用常驻 Python worker，而不是一次性脚本 ——
///      预览要能随时 seek（拖时间轴），一次性脚本做不到交互；
///      而且常驻 worker 能复用同一个 VideoCapture，避免预览帧与实际抽出的帧对不上。
///   2. 抽帧任务跑在 Python 的后台线程里，主线程继续读 stdin ——
///      这样「停止」命令能立刻送达，响应在一帧之内。
///   3. 进度 / 预览帧通过 stdout 的 __WWYOLO_EVENT__= 前缀回传，
///      与自动标注服务用同一套协议。
///
/// 输出规则：文件名 = <视频名>-<序号>.<格式>，序号从已有文件的最大值续号，
/// 绝不覆盖已抽好的帧。
/// </summary>
public partial class MainWindow
{
    // ------------------------------------------------------------------
    // 状态
    // ------------------------------------------------------------------

    /// <summary>抽帧常驻 worker 进程。</summary>
    private Process? _videoWorker;
    private UiLogBatcher? _videoLogBatcher;   // 抽帧 worker 普通日志批量刷新到 UI

    /// <summary>worker 启动脚本路径。</summary>
    private string _videoWorkerScriptPath = "";

    /// <summary>worker 是否已就绪。</summary>
    private bool _videoWorkerReady;

    /// <summary>当前是否正在抽帧。</summary>
    private bool _videoExtracting;

    /// <summary>当前选中的视频路径。</summary>
    private string _videoPath = "";

    /// <summary>视频总帧数（探测后得知）。</summary>
    private int _videoTotalFrames;

    /// <summary>视频帧率（探测后得知）。</summary>
    private double _videoFps;

    /// <summary>视频时长（秒）。</summary>
    private double _videoDuration;

    /// <summary>输出目录是否仍由程序自动推导（用户手动改过就置 false）。</summary>
    private bool _videoOutputAuto = true;

    /// <summary>程序正在给输出目录赋值（此时不把用户编辑当成手动修改）。</summary>
    private bool _videoOutputSetting;

    /// <summary>待发送的 seek 帧号（-1 表示无）。</summary>
    private int _videoSeekPending = -1;

    /// <summary>seek 去抖计时器：拖动滑块时不会每移动一格就发一次请求。</summary>
    private DispatcherTimer? _videoSeekTimer;

    /// <summary>抽帧区间的结束帧号（含）。</summary>
    private int _videoEndFrame;

    // ------------------------------------------------------------------
    // Python worker 脚本
    // ------------------------------------------------------------------

    /// <summary>
    /// 生成抽帧 worker 脚本。
    /// 算法与参考项目（yolo-trainer）一致：按帧率 / 按间隔 / 场景变化 / 运动检测，
    /// 差异在于抽帧放在后台线程（主线程仍能接收 stop）、输出不覆盖已有文件、预览帧降采样后再传。
    /// </summary>
    private static string BuildVideoWorkerScript()
    {
        string script = """
        # -*- coding: utf-8 -*-
        # 由 WWYoloSuite 自动生成：视频抽帧常驻服务
        import sys, json, os, time, base64, threading, traceback

        PREFIX = "__PREFIX__"

        _emit_lock = threading.Lock()

        def emit(event, **data):
            payload = {"event": event}
            payload.update(data)
            try:
                with _emit_lock:
                    stream = sys.__stdout__ or sys.stdout
                    stream.write(PREFIX + json.dumps(payload, ensure_ascii=False) + "\n")
                    stream.flush()
            except Exception:
                pass

        try:
            import cv2
            import numpy as np
            HAVE_CV2 = True
        except Exception:
            HAVE_CV2 = False

        # cap: 预览用的 VideoCapture（与抽帧用的分开，两者互不干扰）
        STATE = {"cap": None, "path": "", "stop": None, "busy": False}


        def open_cap(path):
            if not HAVE_CV2:
                raise RuntimeError("缺少 opencv（cv2），请执行：pip install opencv-python")
            cap = cv2.VideoCapture(path)
            if not cap.isOpened():
                try:
                    cap.release()
                except Exception:
                    pass
                raise RuntimeError("无法打开视频：可能编码不受支持，或文件已损坏")
            return cap


        def get_cap(path):
            if STATE["cap"] is not None and STATE["path"] == path:
                return STATE["cap"]
            if STATE["cap"] is not None:
                try:
                    STATE["cap"].release()
                except Exception:
                    pass
            cap = open_cap(path)
            STATE["cap"] = cap
            STATE["path"] = path
            return cap


        def probe(path):
            cap = open_cap(path)
            try:
                fps = cap.get(cv2.CAP_PROP_FPS) or 0.0
                total = int(cap.get(cv2.CAP_PROP_FRAME_COUNT) or 0)
                w = int(cap.get(cv2.CAP_PROP_FRAME_WIDTH) or 0)
                h = int(cap.get(cv2.CAP_PROP_FRAME_HEIGHT) or 0)
                fourcc = int(cap.get(cv2.CAP_PROP_FOURCC) or 0)
                codec = "".join([chr((fourcc >> (8 * i)) & 0xFF) for i in range(4)]).strip()
            finally:
                cap.release()
            duration = (total / fps) if fps > 0 else 0.0
            emit("video_info", width=w, height=h, fps=round(fps, 3),
                 total_frames=total, duration=round(duration, 3), codec=codec)


        def encode_jpeg(frame, max_width=640, quality=70):
            try:
                h, w = frame.shape[:2]
                if max_width and w > max_width:
                    scale = max_width / float(w)
                    frame = cv2.resize(frame, (int(w * scale), int(h * scale)),
                                       interpolation=cv2.INTER_AREA)
                ok, buf = cv2.imencode(".jpg", frame, [cv2.IMWRITE_JPEG_QUALITY, int(quality)])
                if not ok:
                    return ""
                return base64.b64encode(buf.tobytes()).decode("ascii")
            except Exception:
                return ""


        def seek(index, max_width=960):
            cap = get_cap(STATE["path"])
            index = max(0, int(index))
            cap.set(cv2.CAP_PROP_POS_FRAMES, index)
            ok, frame = cap.read()
            if not ok:
                emit("error", message="无法读取第 %d 帧" % index)
                return
            emit("frame_preview", kind="seek", index=index,
                 data=encode_jpeg(frame, max_width, 80))


        def next_index(out_dir, stem, ext):
            # 已有 <stem>-N.<ext> 的最大 N 加一，保证不覆盖先前抽好的帧
            mx = 0
            prefix = stem + "-"
            try:
                for name in os.listdir(out_dir):
                    if not name.startswith(prefix):
                        continue
                    if not name.lower().endswith("." + ext.lower()):
                        continue
                    mid = name[len(prefix):-(len(ext) + 1)]
                    if mid.isdigit():
                        mx = max(mx, int(mid))
            except Exception:
                pass
            return mx + 1


        def format_time(seconds):
            try:
                seconds = float(seconds)
            except Exception:
                seconds = 0.0
            if seconds < 0:
                seconds = 0.0
            total = int(round(seconds))
            h = total // 3600
            m = (total % 3600) // 60
            s = total % 60
            if h > 0:
                return "%d:%02d:%02d" % (h, m, s)
            return "%02d:%02d" % (m, s)


        def save_frame(frame, filepath, fmt, quality):
            # 返回 True 表示写入成功
            if fmt == "jpg":
                ok, buf = cv2.imencode(".jpg", frame, [cv2.IMWRITE_JPEG_QUALITY, int(quality)])
            else:
                ok, buf = cv2.imencode(".png", frame, [cv2.IMWRITE_PNG_COMPRESSION, 3])
            if not ok:
                return False
            with open(filepath, "wb") as f:
                f.write(buf.tobytes())
            return True


        def extract_single(opts):
            # 只抽取一帧：按当前指针所在的帧号保存一张图
            path = opts.get("path", "")
            out_dir = opts.get("output_dir", "")
            index = max(0, int(opts.get("index", 0)))
            fmt = opts.get("format", "jpg")
            quality = int(opts.get("quality", 95))

            cap = None
            try:
                try:
                    os.makedirs(out_dir, exist_ok=True)
                except Exception as e:
                    emit("error", message="无法创建输出目录：%s" % e)
                    return

                stem = os.path.splitext(os.path.basename(path))[0]
                for ch in '\\/:*?"<>|':
                    stem = stem.replace(ch, '_')

                cap = open_cap(path)
                fps = cap.get(cv2.CAP_PROP_FPS) or 30.0
                cap.set(cv2.CAP_PROP_POS_FRAMES, index)
                ok, frame = cap.read()
                if not ok:
                    emit("error", message="无法读取第 %d 帧" % index)
                    return

                # 单帧文件带上帧号，方便与区间抽帧的结果区分
                filepath = os.path.join(out_dir, "%s-f%d.%s" % (stem, index, fmt))
                if not save_frame(frame, filepath, fmt, quality):
                    emit("error", message="保存单帧失败：编码失败")
                    return

                emit("single_done", path=filepath, index=index,
                     time=format_time(index / fps), output_dir=out_dir)
            except Exception:
                emit("error", message=traceback.format_exc())
            finally:
                if cap is not None:
                    try:
                        cap.release()
                    except Exception:
                        pass
                STATE["busy"] = False


        def extract_worker(opts):
            stop_evt = STATE["stop"]
            path = opts.get("path", "")
            out_dir = opts.get("output_dir", "")
            mode = opts.get("mode", "fps")
            target_fps = float(opts.get("target_fps", 1.0))
            interval_sec = float(opts.get("interval_sec", 2.0))
            scene_threshold = float(opts.get("scene_threshold", 0.4))
            motion_threshold = int(opts.get("motion_threshold", 25))
            fmt = opts.get("format", "jpg")
            quality = int(opts.get("quality", 95))
            # 抽帧区间（闭区间）：start_frame ~ end_frame，end_frame < 0 表示到视频结尾
            start_frame = max(0, int(opts.get("start_frame", 0)))
            end_frame = int(opts.get("end_frame", -1))

            cap = None
            saved = 0
            stopped = False
            start_time = time.time()
            try:
                cap = open_cap(path)
                video_fps = cap.get(cv2.CAP_PROP_FPS) or 30.0
                total_frames = int(cap.get(cv2.CAP_PROP_FRAME_COUNT) or 0)

                if end_frame < 0 or (total_frames > 0 and end_frame >= total_frames):
                    end_frame = total_frames - 1
                if start_frame > end_frame:
                    start_frame, end_frame = end_frame, start_frame
                range_total = max(1, end_frame - start_frame + 1)

                try:
                    os.makedirs(out_dir, exist_ok=True)
                except Exception as e:
                    emit("error", message="无法创建输出目录：%s" % e)
                    return

                stem = os.path.splitext(os.path.basename(path))[0]
                for ch in '\\/:*?"<>|':
                    stem = stem.replace(ch, '_')

                seq = next_index(out_dir, stem, fmt)

                # 定位到区间起点。
                # 场景/运动检测需要「前一帧」作比较基准，所以先回退一帧读出来。
                prev_frame = None
                frame_idx = start_frame - 1
                if start_frame > 0:
                    cap.set(cv2.CAP_PROP_POS_FRAMES, start_frame - 1)
                    ok_prev, prev = cap.read()
                    if ok_prev:
                        prev_frame = prev
                else:
                    cap.set(cv2.CAP_PROP_POS_FRAMES, 0)
                    frame_idx = -1

                emit("extract_log", message="抽帧区间：第 %d 帧 ~ 第 %d 帧（%s ~ %s）"
                     % (start_frame, end_frame,
                        format_time(start_frame / video_fps), format_time(end_frame / video_fps)))

                if mode == "fps":
                    skip = max(1, int(video_fps / max(0.01, target_fps)))
                    emit("extract_log", message="模式：按帧率 %.2f fps（每 %d 帧取 1）"
                         % (target_fps, skip))
                elif mode == "interval":
                    skip = max(1, int(video_fps * max(0.01, interval_sec)))
                    emit("extract_log", message="模式：按间隔 %.2f 秒（每 %d 帧取 1）"
                         % (interval_sec, skip))
                elif mode == "scene":
                    skip = 1
                    emit("extract_log", message="模式：场景变化（阈值 %.2f）" % scene_threshold)
                else:
                    skip = 1
                    emit("extract_log", message="模式：运动检测（阈值 %d）" % motion_threshold)

                last_preview = 0.0
                last_progress = 0.0
                processed = 0

                while not stop_evt.is_set():
                    ret, frame = cap.read()
                    if not ret:
                        break

                    frame_idx += 1
                    if frame_idx > end_frame:
                        break

                    processed += 1
                    rel = frame_idx - start_frame

                    should_save = False
                    if mode == "fps" or mode == "interval":
                        # 相对区间起点计数：从指针处开始，每 skip 帧取一张
                        should_save = (rel % skip == 0)
                    elif mode == "scene":
                        if prev_frame is None:
                            should_save = True
                        else:
                            h1 = cv2.calcHist([prev_frame], [0], None, [256], [0, 256])
                            h2 = cv2.calcHist([frame], [0], None, [256], [0, 256])
                            cv2.normalize(h1, h1)
                            cv2.normalize(h2, h2)
                            diff = cv2.compareHist(h1, h2, cv2.HISTCMP_BHATTACHARYYA)
                            should_save = diff > scene_threshold
                    elif mode == "motion":
                        if prev_frame is None:
                            should_save = True
                        else:
                            g1 = cv2.cvtColor(prev_frame, cv2.COLOR_BGR2GRAY)
                            g2 = cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY)
                            diff = cv2.absdiff(g1, g2)
                            _, thresh = cv2.threshold(diff, motion_threshold, 255, cv2.THRESH_BINARY)
                            ratio = np.count_nonzero(thresh) / float(thresh.size)
                            should_save = ratio > 0.01

                    if should_save:
                        filepath = os.path.join(out_dir, "%s-%d.%s" % (stem, seq, fmt))
                        try:
                            if fmt == "jpg":
                                ok, buf = cv2.imencode(".jpg", frame,
                                                        [cv2.IMWRITE_JPEG_QUALITY, quality])
                            else:
                                ok, buf = cv2.imencode(".png", frame,
                                                        [cv2.IMWRITE_PNG_COMPRESSION, 3])
                            if ok:
                                with open(filepath, "wb") as f:
                                    f.write(buf.tobytes())
                                saved += 1
                                seq += 1
                            else:
                                emit("extract_log", message="编码失败，已跳过该帧")
                        except Exception as e:
                            emit("extract_log", message="写入 %s 失败：%s" % (filepath, e))

                    prev_frame = frame

                    now = time.time()
                    if now - last_progress >= 0.2:
                        last_progress = now
                        emit("progress", current=processed, total=range_total, saved=saved,
                             elapsed=round(now - start_time, 2))
                    if now - last_preview >= 0.25:
                        last_preview = now
                        emit("frame_preview", kind="extract", index=frame_idx,
                             data=encode_jpeg(frame, 480, 70))

                stopped = stop_evt.is_set()
                elapsed = round(time.time() - start_time, 2)
                # 先清 busy 再发 done/stopped：
                # 否则 C# 收到 done 立刻发下一条 extract 时，busy 还没清，
                # 会被判为「已有抽帧任务在进行」而丢掉这条命令。
                STATE["busy"] = False
                if stopped:
                    emit("stopped", saved=saved, output_dir=out_dir, elapsed=elapsed)
                else:
                    emit("done", saved=saved, output_dir=out_dir, elapsed=elapsed)
            except Exception:
                emit("error", message=traceback.format_exc())
            finally:
                if cap is not None:
                    try:
                        cap.release()
                    except Exception:
                        pass
                STATE["busy"] = False


        def main():
            if not HAVE_CV2:
                emit("error", message="当前 Python 环境缺少 opencv（cv2），无法抽帧。"
                                       "请执行：pip install opencv-python")
            emit("ready")
            while True:
                line = sys.stdin.readline()
                if not line:
                    break
                line = line.strip()
                if not line:
                    continue
                try:
                    cmd = json.loads(line)
                except Exception:
                    continue
                try:
                    action = cmd.get("cmd")
                    if action == "quit":
                        break
                    elif action == "open":
                        STATE["path"] = cmd.get("path", "")
                        probe(STATE["path"])
                    elif action == "seek":
                        seek(cmd.get("index", 0))
                    elif action == "extract":
                        if STATE["busy"]:
                            emit("error", message="已有抽帧任务在进行")
                            continue
                        STATE["busy"] = True
                        STATE["stop"] = threading.Event()
                        t = threading.Thread(target=extract_worker, args=(cmd,))
                        t.daemon = True
                        t.start()
                    elif action == "extract_single":
                        if STATE["busy"]:
                            emit("error", message="已有抽帧任务在进行")
                            continue
                        STATE["busy"] = True
                        t = threading.Thread(target=extract_single, args=(cmd,))
                        t.daemon = True
                        t.start()
                    elif action == "stop":
                        if STATE["stop"] is not None:
                            STATE["stop"].set()
                except Exception:
                    emit("error", message=traceback.format_exc())


        if __name__ == "__main__":
            try:
                main()
            finally:
                try:
                    sys.__stdout__.write("WORKER_DONE\n")
                    sys.__stdout__.flush()
                except Exception:
                    pass
        """;

        return script.Replace("__PREFIX__", EventPrefix);
    }

    // ------------------------------------------------------------------
    // worker 生命周期
    // ------------------------------------------------------------------

    /// <summary>确保抽帧 worker 已启动。</summary>
    private bool EnsureVideoWorker(string pythonExe)
    {
        if (_videoWorker != null)
        {
            try
            {
                if (!_videoWorker.HasExited) return true;
            }
            catch
            {
                // 进程对象失效
            }
        }

        StopVideoWorker();

        try
        {
            string dir = Path.Combine(Path.GetTempPath(), "wwyolo_video");
            Directory.CreateDirectory(dir);
            string scriptPath = Path.Combine(dir, "_wwyolo_video_worker.py");
            File.WriteAllText(scriptPath, BuildVideoWorkerScript(), new UTF8Encoding(false));
            _videoWorkerScriptPath = scriptPath;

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

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += VideoWorkerOutput_Handler;
            proc.ErrorDataReceived += VideoWorkerOutput_Handler;
            proc.Exited += VideoWorkerExited_Handler;

            _videoWorker = proc;
            _videoLogBatcher?.Dispose();
            _videoLogBatcher = new UiLogBatcher(line =>
            {
                string text = line.Trim();
                if (text.Length > 0 && text != "WORKER_DONE")
                    AppendVideoExtractLog(text);
            }, Dispatcher);
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            _videoWorkerReady = false;
            return true;
        }
        catch (Exception ex)
        {
            _videoWorker = null;
            AppendVideoExtractLog("抽帧服务启动失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>终止抽帧 worker。</summary>
    private void StopVideoWorker()
    {
        var proc = _videoWorker;
        _videoWorker = null;
        _videoWorkerReady = false;

        if (proc == null) return;

        _videoLogBatcher?.Dispose();
        _videoLogBatcher = null;

        ProcessRunner.StopAndDispose(proc, gracefulWaitMs: 1500, gracefulQuit: p =>
        {
            p.StandardInput.WriteLine("{\"cmd\":\"quit\"}");
            p.StandardInput.Flush();
            p.StandardInput.Close();
        });
    }

    /// <summary>向抽帧 worker 发送一条命令。</summary>
    private bool SendVideoCommand(string json)
    {
        var proc = _videoWorker;
        if (proc == null) return false;

        try
        {
            if (proc.HasExited) return false;
            proc.StandardInput.WriteLine(json);
            proc.StandardInput.Flush();
            return true;
        }
        catch (Exception ex)
        {
            AppendVideoExtractLog("发送命令失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>worker 输出：识别事件，普通输出进日志。</summary>
    private void VideoWorkerOutput_Handler(object sender, DataReceivedEventArgs e)
    {
        if (e.Data == null) return;
        string line = e.Data;

        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;

        // 普通日志高频输出：入队由 UiLogBatcher 批量刷新；JSON 事件仍立即投递以保证状态机时序
        if (!line.StartsWith(EventPrefix, StringComparison.Ordinal))
        {
            _videoLogBatcher?.Enqueue(line);
            return;
        }

        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!line.StartsWith(EventPrefix, StringComparison.Ordinal))
                {
                    string text = line.Trim();
                    if (text.Length > 0 && text != "WORKER_DONE")
                        AppendVideoExtractLog(text);
                    return;
                }

                try
                {
                    using var doc = JsonDocument.Parse(line[EventPrefix.Length..]);
                    var root = doc.RootElement;
                    string ev = root.GetProperty("event").GetString() ?? "";

                    switch (ev)
                    {
                        case "ready":
                            _videoWorkerReady = true;
                            AppendVideoExtractLog("抽帧服务就绪");
                            UpdateVideoExtractUi();
                            break;

                        case "video_info":
                            HandleVideoInfo(root);
                            break;

                        case "frame_preview":
                            HandleVideoPreview(root);
                            break;

                        case "progress":
                            HandleVideoProgress(root);
                            break;

                        case "extract_log":
                            AppendVideoExtractLog(root.TryGetProperty("message", out var m)
                                ? m.GetString() ?? "" : "");
                            break;

                        case "done":
                            HandleVideoDone(root, false);
                            break;

                        case "stopped":
                            HandleVideoDone(root, true);
                            break;

                        case "single_done":
                            HandleVideoSingleDone(root);
                            break;

                        case "error":
                            string err = root.TryGetProperty("message", out var em) ? em.GetString() ?? "" : "";
                            AppendVideoExtractLog("错误：" + err);
                            SetVideoExtractStatus("抽帧失败：" + err, true);
                            _videoExtracting = false;
                            UpdateVideoExtractUi();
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
            // 窗口关闭过程中投递失败属正常情况
        }
    }

    /// <summary>worker 意外退出。</summary>
    private void VideoWorkerExited_Handler(object? sender, EventArgs e)
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _videoLogBatcher?.Flush();
                _videoWorkerReady = false;
                _videoWorker = null;

                if (_videoExtracting)
                {
                    AppendVideoExtractLog("抽帧服务意外退出，本次任务中断");
                    _videoExtracting = false;
                    SetVideoExtractStatus("抽帧中断", true);
                }

                UpdateVideoExtractUi();
                _videoLogBatcher?.Dispose();
                _videoLogBatcher = null;
            }));
        }
        catch (Exception ex)
        {
            App.LogError("VideoExtract.Exited", ex);
        }
    }

    // ------------------------------------------------------------------
    // 事件处理
    // ------------------------------------------------------------------

    /// <summary>处理视频元信息。</summary>
    private void HandleVideoInfo(JsonElement root)
    {
        _videoFps = root.TryGetProperty("fps", out var f) ? f.GetDouble() : 0;
        _videoTotalFrames = root.TryGetProperty("total_frames", out var t) ? t.GetInt32() : 0;
        _videoDuration = root.TryGetProperty("duration", out var d) ? d.GetDouble() : 0;

        int width = root.TryGetProperty("width", out var w) ? w.GetInt32() : 0;
        int height = root.TryGetProperty("height", out var h) ? h.GetInt32() : 0;
        string codec = root.TryGetProperty("codec", out var c) ? c.GetString() ?? "" : "";

        string info = $"{width}×{height}｜{_videoFps:0.0} fps｜{FormatVideoTime(_videoDuration)}｜{_videoTotalFrames} 帧";
        if (codec.Length > 0) info += $"｜{codec}";
        VideoInfoTextBlock.Text = info;

        VideoRangeSlider.Minimum = 0;
        VideoRangeSlider.Maximum = Math.Max(0, _videoTotalFrames - 1);
        VideoRangeSlider.RangeStart = 0;

        // 结束指针默认落在视频末尾，即「当前指针 → 结尾」为默认抽帧区间
        VideoRangeSlider.RangeEnd = Math.Max(0, _videoTotalFrames - 1);
        _videoEndFrame = Math.Max(0, _videoTotalFrames - 1);

        VideoDurationTextBlock.Text = FormatVideoTime(_videoDuration);
        UpdateVideoRangeDisplay();

        AppendVideoExtractLog($"视频信息：{info}");

        // 输出目录默认落在数据集的 images 下
        if (_videoOutputAuto)
            ApplyDefaultVideoOutputDir();

        SetVideoExtractStatus("就绪", false);
        UpdateVideoExtractUi();

        // 自动取第一帧做预览
        _ = SendVideoCommandAsync(JsonSerializer.Serialize(new { cmd = "seek", index = 0 }));
    }

    /// <summary>处理预览帧（base64 JPEG）。</summary>
    private void HandleVideoPreview(JsonElement root)
    {
        string kind = root.TryGetProperty("kind", out var k) ? k.GetString() ?? "" : "";

        // 用户正拖着时间轴时，不接受抽帧过程推来的预览帧（避免画面跳）
        if (kind == "extract" && VideoRangeSlider != null && VideoRangeSlider.IsDragging) return;

        string data = root.TryGetProperty("data", out var d) ? d.GetString() ?? "" : "";
        if (data.Length == 0) return;

        var image = DecodeBase64Image(data);
        if (image != null)
        {
            VideoPreviewImage.Source = image;
            VideoPreviewHintTextBlock.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>处理抽帧进度（current/total 都是区间内的帧数）。</summary>
    private void HandleVideoProgress(JsonElement root)
    {
        int current = root.TryGetProperty("current", out var c) ? c.GetInt32() : 0;
        int total = root.TryGetProperty("total", out var t) ? t.GetInt32() : 0;
        int saved = root.TryGetProperty("saved", out var s) ? s.GetInt32() : 0;
        double elapsed = root.TryGetProperty("elapsed", out var e) ? e.GetDouble() : 0;

        if (total > 0)
        {
            ExtractProgressBar.Maximum = total;
            ExtractProgressBar.Value = Math.Min(current, total);
        }
        else
        {
            ExtractProgressBar.Maximum = Math.Max(1, current);
            ExtractProgressBar.Value = current;
        }

        double percent = total > 0 ? current * 100.0 / total : 0;
        SetVideoExtractStatus(
            $"抽帧中 {current}/{total}（{percent:0.0}%）｜已保存 {saved} 帧｜{elapsed:0.0}s", false);
    }

    /// <summary>处理单帧抽取完成。</summary>
    private void HandleVideoSingleDone(JsonElement root)
    {
        string path = root.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
        int index = root.TryGetProperty("index", out var i) ? i.GetInt32() : 0;
        string time = root.TryGetProperty("time", out var t) ? t.GetString() ?? "" : "";

        AppendVideoExtractLog($"已抽取单帧：第 {index} 帧（{time}）→ {path}");
        SetVideoExtractStatus($"已抽取单帧（第 {index} 帧 / {time}）", false);

        // 抽出来的图立刻出现在标注页的文件树里
        LoadFileTree();
        InvalidateDatasetStatsCache();
        RefreshTrainingSummary();

        UpdateVideoExtractUi();
    }

    /// <summary>处理抽帧完成 / 被停止。</summary>
    private void HandleVideoDone(JsonElement root, bool stopped)
    {
        int saved = root.TryGetProperty("saved", out var s) ? s.GetInt32() : 0;
        string outDir = root.TryGetProperty("output_dir", out var o) ? o.GetString() ?? "" : "";
        double elapsed = root.TryGetProperty("elapsed", out var e) ? e.GetDouble() : 0;

        _videoExtracting = false;

        if (stopped)
        {
            AppendVideoExtractLog($"已停止，保存 {saved} 帧，用时 {elapsed:0.0}s");
            SetVideoExtractStatus($"已停止，保存 {saved} 帧", true);
        }
        else
        {
            AppendVideoExtractLog($"抽帧完成，共 {saved} 帧，用时 {elapsed:0.0}s");
            SetVideoExtractStatus($"抽帧完成，共 {saved} 帧", false);

            // 抽出来的图立刻出现在标注页的文件树里
            LoadFileTree();
            RefreshTrainingSummary();
        }

        if (outDir.Length > 0)
            AppendVideoExtractLog("输出目录：" + outDir);

        UpdateVideoExtractUi();
    }

    // ------------------------------------------------------------------
    // 界面事件
    // ------------------------------------------------------------------

    /// <summary>选择视频文件。</summary>
    private async void BrowseVideo_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择视频文件",
            Filter = "视频文件|*.mp4;*.avi;*.mov;*.mkv;*.flv;*.wmv;*.m4v;*.webm;*.ts;*.mpeg;*.mpg|"
                   + "所有文件|*.*"
        };

        if (dialog.ShowDialog(this) != true) return;

        string path = dialog.FileName;
        if (!File.Exists(path))
        {
            MessageBox.Show("视频文件不存在：" + path, "视频抽帧",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _videoPath = path;
        VideoPathTextBlock.Text = path;
        VideoPathTextBlock.ToolTip = path;
        VideoInfoTextBlock.Text = "正在读取视频信息…";
        VideoPreviewImage.Source = null;
        VideoPreviewHintTextBlock.Visibility = Visibility.Visible;
        SetVideoExtractStatus("正在读取视频信息…", false);

        string pythonExe = await EnsurePythonAsync();
        if (pythonExe.Length == 0)
        {
            ShowNoPythonMessage("视频抽帧");
            SetVideoExtractStatus("未找到可用的 Python", true);
            return;
        }

        if (!EnsureVideoWorker(pythonExe))
        {
            SetVideoExtractStatus("抽帧服务启动失败", true);
            return;
        }

        SendVideoCommand(JsonSerializer.Serialize(new { cmd = "open", path }));
    }

    /// <summary>选择输出目录。</summary>
    private void BrowseVideoOutput_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择抽帧输出目录",
            InitialDirectory = Directory.Exists(VideoOutputTextBox.Text)
                ? VideoOutputTextBox.Text : _lastUsedDirectory
        };

        if (dialog.ShowDialog(this) != true) return;

        _videoOutputAuto = false;
        VideoOutputTextBox.Text = dialog.FolderName;
    }

    /// <summary>用户手动编辑了输出目录：不再被程序自动覆盖。</summary>
    private void VideoOutputTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_videoOutputSetting) return;
        if (!string.Equals(VideoOutputTextBox.Text.Trim(),
                ResolveDefaultVideoOutputDir(), StringComparison.OrdinalIgnoreCase))
            _videoOutputAuto = false;

        UpdateVideoOutputHint();
    }

    /// <summary>刷新输出目录提示文字。</summary>
    private void UpdateVideoOutputHint()
    {
        if (VideoOutputHintTextBlock == null) return;

        string dir = VideoOutputTextBox.Text.Trim();
        if (dir.Length == 0)
        {
            VideoOutputHintTextBlock.Text = "默认输出到数据集的 images 目录";
            return;
        }

        string root = _datasetRoot;
        string images = root.Length > 0 ? LabelmeIO.GetImagesDirectory(root) : "";

        VideoOutputHintTextBlock.Text = images.Length > 0 &&
            string.Equals(dir, images, StringComparison.OrdinalIgnoreCase)
            ? $"当前输出到数据集 images 目录：{dir}"
            : $"当前输出到：{dir}";
    }

    /// <summary>把输出目录重置回数据集的 images 目录。</summary>
    private void VideoOutputReset_Click(object sender, RoutedEventArgs e)
    {
        _videoOutputAuto = true;
        ApplyDefaultVideoOutputDir();
    }

    /// <summary>把默认输出目录写进输入框。</summary>
    private void ApplyDefaultVideoOutputDir()
    {
        string dir = ResolveDefaultVideoOutputDir();
        if (dir.Length == 0) return;

        _videoOutputSetting = true;
        try
        {
            VideoOutputTextBox.Text = dir;
        }
        finally
        {
            _videoOutputSetting = false;
        }

        UpdateVideoOutputHint();
    }

    /// <summary>工作区切换后同步抽帧输出目录（用户手动改过则保持不变）。</summary>
    private void RefreshVideoOutputDirOnDatasetChange()
    {
        if (!_videoOutputAuto) return;
        if (VideoOutputTextBox == null) return;

        ApplyDefaultVideoOutputDir();
    }

    /// <summary>开始抽帧。</summary>
    private async void StartExtract_Click(object sender, RoutedEventArgs e)
    {
        if (_videoExtracting) return;

        if (_videoPath.Length == 0 || !File.Exists(_videoPath))
        {
            MessageBox.Show("请先选择要抽帧的视频。", "视频抽帧",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string outDir = VideoOutputTextBox.Text.Trim();
        if (outDir.Length == 0)
        {
            MessageBox.Show("请选择输出目录。", "视频抽帧",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            Directory.CreateDirectory(outDir);
        }
        catch (Exception ex)
        {
            MessageBox.Show("无法创建输出目录：\n" + ex.Message, "视频抽帧",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string pythonExe = await EnsurePythonAsync();
        if (pythonExe.Length == 0)
        {
            ShowNoPythonMessage("视频抽帧");
            return;
        }

        if (!EnsureVideoWorker(pythonExe))
        {
            MessageBox.Show("抽帧服务启动失败，请查看日志。", "视频抽帧",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        string mode = GetSelectedVideoMode();
        string fmt = GetSelectedVideoFormat();
        int quality = ParseInt(VideoQualityTextBox.Text, 95);
        if (quality < 1) quality = 1;
        if (quality > 100) quality = 100;

        // 抽帧区间：从「当前指针」到「结束指针」
        int startFrame = GetVideoStartFrame();
        int endFrame = GetVideoEndFrame();

        var payload = new
        {
            cmd = "extract",
            path = _videoPath,
            output_dir = outDir,
            mode,
            target_fps = DecText(VideoFpsTextBox.Text, 1.0),
            interval_sec = DecText(VideoIntervalTextBox.Text, 2.0),
            scene_threshold = DecText(VideoSceneTextBox.Text, 0.4),
            motion_threshold = ParseInt(VideoMotionTextBox.Text, 25),
            format = fmt,
            quality,
            start_frame = startFrame,
            end_frame = endFrame,
        };

        _videoExtracting = true;
        ExtractProgressBar.Value = 0;
        ExtractProgressBar.Maximum = Math.Max(1, endFrame - startFrame + 1);
        SetVideoExtractStatus("抽帧中…", false);
        AppendVideoExtractLog($"开始抽帧（第 {startFrame} ~ {endFrame} 帧）→ {outDir}");
        UpdateVideoExtractUi();

        if (!SendVideoCommand(JsonSerializer.Serialize(payload)))
        {
            _videoExtracting = false;
            SetVideoExtractStatus("发送抽帧命令失败", true);
            UpdateVideoExtractUi();
        }
    }

    /// <summary>抽取当前指针所在的那一帧。</summary>
    private async void ExtractSingleFrame_Click(object sender, RoutedEventArgs e)
    {
        if (_videoExtracting) return;

        if (_videoPath.Length == 0 || !File.Exists(_videoPath))
        {
            MessageBox.Show("请先选择要抽帧的视频。", "视频抽帧",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string outDir = VideoOutputTextBox.Text.Trim();
        if (outDir.Length == 0)
        {
            MessageBox.Show("请选择输出目录。", "视频抽帧",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            Directory.CreateDirectory(outDir);
        }
        catch (Exception ex)
        {
            MessageBox.Show("无法创建输出目录：\n" + ex.Message, "视频抽帧",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string pythonExe = await EnsurePythonAsync();
        if (pythonExe.Length == 0)
        {
            ShowNoPythonMessage("视频抽帧");
            return;
        }

        if (!EnsureVideoWorker(pythonExe))
        {
            MessageBox.Show("抽帧服务启动失败，请查看日志。", "视频抽帧",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        int index = GetVideoStartFrame();
        string fmt = GetSelectedVideoFormat();
        int quality = ParseInt(VideoQualityTextBox.Text, 95);
        if (quality < 1) quality = 1;
        if (quality > 100) quality = 100;

        var payload = new
        {
            cmd = "extract_single",
            path = _videoPath,
            output_dir = outDir,
            index,
            format = fmt,
            quality,
        };

        SetVideoExtractStatus("正在抽取单帧…", false);
        AppendVideoExtractLog($"抽取单帧：第 {index} 帧 → {outDir}");

        if (!SendVideoCommand(JsonSerializer.Serialize(payload)))
        {
            SetVideoExtractStatus("发送抽帧命令失败", true);
        }
    }

    /// <summary>停止抽帧。</summary>
    private void StopExtract_Click(object sender, RoutedEventArgs e)
    {
        if (!_videoExtracting) return;

        AppendVideoExtractLog("正在停止…");
        SendVideoCommand("{\"cmd\":\"stop\"}");
    }

    /// <summary>抽帧模式切换：只显示与该模式相关的参数。</summary>
    private void VideoMode_Changed(object sender, RoutedEventArgs e)
    {
        if (VideoFpsPanel == null || VideoIntervalPanel == null ||
            VideoScenePanel == null || VideoMotionPanel == null) return;

        string mode = GetSelectedVideoMode();

        VideoFpsPanel.Visibility = mode == "fps" ? Visibility.Visible : Visibility.Collapsed;
        VideoIntervalPanel.Visibility = mode == "interval" ? Visibility.Visible : Visibility.Collapsed;
        VideoScenePanel.Visibility = mode == "scene" ? Visibility.Visible : Visibility.Collapsed;
        VideoMotionPanel.Visibility = mode == "motion" ? Visibility.Visible : Visibility.Collapsed;

        // 质量只对 JPG 生效
        VideoQualityTextBox.IsEnabled = GetSelectedVideoFormat() == "jpg";
    }

    /// <summary>格式切换：JPG 可调质量，PNG 不行。</summary>
    private void VideoFormat_Changed(object sender, RoutedEventArgs e)
    {
        if (VideoQualityTextBox == null) return;
        VideoQualityTextBox.IsEnabled = GetSelectedVideoFormat() == "jpg";
    }

    /// <summary>蓝色指针（当前 / 抽帧起点）变化：更新时间文字并安排一次 seek。</summary>
    private void VideoRangeSlider_RangeStartChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_videoTotalFrames <= 0 || _videoFps <= 0) return;

        int index = (int)Math.Round(e.NewValue);
        VideoPositionTextBlock.Text = FormatVideoTime(index / _videoFps);

        UpdateVideoRangeDisplay();

        _videoSeekPending = index;
        VideoSeekTimer.Stop();
        VideoSeekTimer.Start();
    }

    /// <summary>灰色指针（终点）变化：更新终点时间文字与区间显示。</summary>
    private void VideoRangeSlider_RangeEndChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_videoTotalFrames <= 0 || _videoFps <= 0) return;

        _videoEndFrame = (int)Math.Round(e.NewValue);
        VideoEndPositionTextBlock.Text = FormatVideoTime(_videoEndFrame / _videoFps);

        UpdateVideoRangeDisplay();
    }

    /// <summary>「从头」：把当前指针移到视频开头。</summary>
    private void VideoRangeStart_Click(object sender, RoutedEventArgs e)
    {
        VideoRangeSlider.RangeStart = VideoRangeSlider.Minimum;
    }

    /// <summary>「全片」：把终点指针移到视频末尾。</summary>
    private void VideoRangeEnd_Click(object sender, RoutedEventArgs e)
    {
        VideoRangeSlider.RangeEnd = VideoRangeSlider.Maximum;
    }

    /// <summary>seek 去抖计时器：到点才真正发请求。</summary>
    private void VideoSeekTimer_Tick(object? sender, EventArgs e)
    {
        VideoSeekTimer.Stop();

        if (_videoSeekPending < 0) return;
        int index = _videoSeekPending;
        _videoSeekPending = -1;

        if (_videoPath.Length == 0) return;
        if (!_videoWorkerReady) return;

        SendVideoCommand(JsonSerializer.Serialize(new { cmd = "seek", index }));
    }

    /// <summary>切换到抽帧页时，若还没选视频则自动填好默认输出目录。</summary>
    private void VideoExtractTab_Selected(object? sender, RoutedEventArgs e)
    {
        if (_videoOutputAuto && VideoOutputTextBox.Text.Trim().Length == 0)
            ApplyDefaultVideoOutputDir();

        UpdateVideoOutputHint();
        UpdateVideoExtractUi();
    }

    // ------------------------------------------------------------------
    // 辅助
    // ------------------------------------------------------------------

    /// <summary>seek 去抖计时器（懒创建）。</summary>
    private DispatcherTimer VideoSeekTimer => _videoSeekTimer ??= CreateVideoSeekTimer();

    private DispatcherTimer CreateVideoSeekTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        timer.Tick += VideoSeekTimer_Tick;
        return timer;
    }

    /// <summary>取当前选中的抽帧模式。</summary>
    private string GetSelectedVideoMode()
    {
        if (VideoSceneRadio.IsChecked == true) return "scene";
        if (VideoMotionRadio.IsChecked == true) return "motion";
        if (VideoIntervalRadio.IsChecked == true) return "interval";
        return "fps";
    }

    /// <summary>取当前选中的输出格式。</summary>
    private string GetSelectedVideoFormat()
    {
        return VideoFormatComboBox.SelectedItem is ComboBoxItem item
               && string.Equals(item.Tag?.ToString(), "png", StringComparison.OrdinalIgnoreCase)
            ? "png"
            : "jpg";
    }

    /// <summary>取抽帧区间的起始帧（当前指针位置）。</summary>
    private int GetVideoStartFrame()
    {
        if (_videoTotalFrames <= 0) return 0;
        int index = (int)Math.Round(VideoRangeSlider.RangeStart);
        return Math.Max(0, Math.Min(index, _videoTotalFrames - 1));
    }

    /// <summary>取抽帧区间的结束帧（终点指针位置）。</summary>
    private int GetVideoEndFrame()
    {
        if (_videoTotalFrames <= 0) return 0;
        int index = (int)Math.Round(VideoRangeSlider.RangeEnd);
        return Math.Max(0, Math.Min(index, _videoTotalFrames - 1));
    }

    /// <summary>刷新「抽帧区间」文字与帧数统计。</summary>
    private void UpdateVideoRangeDisplay()
    {
        if (_videoTotalFrames <= 0 || _videoFps <= 0) return;

        int start = GetVideoStartFrame();
        int end = GetVideoEndFrame();

        // 起始晚于结束时交换，保证区间始终有效
        if (start > end) (start, end) = (end, start);

        VideoRangeTextBlock.Text =
            $"抽帧区间：{FormatVideoTime(start / _videoFps)} → {FormatVideoTime(end / _videoFps)}";
        VideoRangeFramesTextBlock.Text = $"共 {end - start + 1} 帧";
    }

    /// <summary>默认输出目录：数据集的 images 目录；没有工作区时放在视频旁边。</summary>
    private string ResolveDefaultVideoOutputDir()
    {
        string root = _datasetRoot;
        if (root.Length == 0)
        {
            string dir = DirectoryTextBox.Text.Trim();
            if (dir.Length > 0) root = LabelmeIO.ResolveRoot(dir);
        }

        if (root.Length > 0) return LabelmeIO.GetImagesDirectory(root);

        if (_videoPath.Length > 0)
        {
            string? parent = Path.GetDirectoryName(_videoPath);
            if (!string.IsNullOrEmpty(parent)) return parent;
        }

        return "";
    }

    /// <summary>把秒数格式化成 时:分:秒。</summary>
    private static string FormatVideoTime(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds)) seconds = 0;
        int total = (int)Math.Round(seconds);
        int h = total / 3600;
        int m = (total % 3600) / 60;
        int s = total % 60;

        return h > 0
            ? $"{h}:{m:00}:{s:00}"
            : $"{m:00}:{s:00}";
    }

    /// <summary>把 base64 的 JPEG 解码成可绑定到 Image.Source 的位图。</summary>
    private static BitmapImage? DecodeBase64Image(string base64)
    {
        try
        {
            byte[] bytes = Convert.FromBase64String(base64);
            if (bytes.Length == 0) return null;

            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>异步发送命令（避免阻塞界面）。</summary>
    private async Task SendVideoCommandAsync(string json)
    {
        await Task.Yield();
        SendVideoCommand(json);
    }

    /// <summary>往抽帧日志框写一行。</summary>
    private void AppendVideoExtractLog(string line)
    {
        if (string.IsNullOrEmpty(line)) return;
        if (VideoExtractLogTextBlock == null) return;

        if (VideoExtractLogTextBlock.Text.Length > 100000)
            VideoExtractLogTextBlock.Text = VideoExtractLogTextBlock.Text.Substring(50000);

        VideoExtractLogTextBlock.Text += line + "\n";
        VideoExtractLogScrollViewer?.ScrollToEnd();
    }

    /// <summary>设置抽帧状态文字。</summary>
    private void SetVideoExtractStatus(string text, bool isError)
    {
        if (VideoExtractStatusTextBlock == null) return;

        VideoExtractStatusTextBlock.Text = text;
        VideoExtractStatusTextBlock.Foreground = isError
            ? System.Windows.Media.Brushes.Firebrick
            : new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x33, 0x33, 0x33));
    }

    /// <summary>刷新抽帧页上的按钮可用状态。</summary>
    private void UpdateVideoExtractUi()
    {
        bool hasVideo = _videoPath.Length > 0 && File.Exists(_videoPath);
        bool busy = _videoExtracting;

        if (StartExtractButton != null)
        {
            StartExtractButton.IsEnabled = hasVideo && !busy && _videoWorkerReady;
            StartExtractButton.Content = busy ? "抽帧中…" : "开始抽帧";
        }

        if (StopExtractButton != null)
            StopExtractButton.IsEnabled = busy;

        if (ExtractSingleFrameButton != null)
            ExtractSingleFrameButton.IsEnabled = hasVideo && !busy && _videoWorkerReady;

        if (VideoRangeSlider != null)
            VideoRangeSlider.IsEnabled = hasVideo && !busy;
    }
}
