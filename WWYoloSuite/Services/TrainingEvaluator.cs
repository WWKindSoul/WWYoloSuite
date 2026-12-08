using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace WWYoloSuite;

/// <summary>
/// 离线验证服务（M2.2）：用 best.pt（回退 best.onnx）在验证集上跑 ultralytics model.val，
/// 动态生成 _wwyolo_eval_worker.py，采集 stdout/stderr，读取 eval_result.json 得到整体/逐类指标与混淆矩阵。
/// 与训练/验证/导出 worker 同一套约定：UTF-8、PYTHONIOENCODING、YOLO_AUTOINSTALL=false、ProcessRunner 收尾。
/// </summary>
public static class TrainingEvaluator
{
    public const string WorkerScriptName = "_wwyolo_eval_worker.py";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// 在指定训练 run 目录上执行离线验证。
    /// </summary>
    /// <param name="runDir">训练输出目录（含 weights/ 与 dataset/data.yaml）。</param>
    /// <param name="pythonExe">python.exe 路径；为空时自动探测。</param>
    /// <param name="dataYamlPath">显式 data.yaml；为空时自动定位。</param>
    /// <param name="log">逐行日志回调（UI 线程由 Progress 封送）。</param>
    /// <param name="ct">取消令牌。</param>
    public static async Task<TrainingEvalResult> RunAsync(
        string runDir,
        string? pythonExe,
        string? dataYamlPath,
        IProgress<string>? log = null,
        CancellationToken ct = default)
    {
        var result = new TrainingEvalResult();

        if (string.IsNullOrWhiteSpace(runDir) || !Directory.Exists(runDir))
        {
            result.Error = "训练输出目录不存在，请先选择有效的 results.csv。";
            return result;
        }

        // ① 解释器：未显式指定则自动探测（优先装齐 ultralytics + torch 的环境）
        if (string.IsNullOrWhiteSpace(pythonExe))
        {
            var env = await PythonEnvironment.ResolveAsync(ct).ConfigureAwait(false);
            pythonExe = env.Path;
            if (string.IsNullOrWhiteSpace(pythonExe))
            {
                result.Error = "未找到可用的 Python 解释器，请在「训练 → 配置」页指定 python.exe。";
                return result;
            }
        }
        if (!File.Exists(pythonExe))
        {
            result.Error = $"Python 解释器不存在：{pythonExe}";
            return result;
        }

        // ② 模型：best.pt 优先，其次 last.pt，再回退 best.onnx
        string? modelPath = ResolveModel(runDir);
        if (modelPath == null)
        {
            result.Error = "未找到 weights\\best.pt 或 best.onnx，无法离线验证。";
            return result;
        }
        result.ModelPath = modelPath;

        // ③ 数据集：显式指定 → runDir\dataset\data.yaml → 解析 args.yaml 的 data 字段
        string? dataPath = ResolveDataYaml(runDir, dataYamlPath);
        if (dataPath == null)
        {
            result.Error = "未找到验证数据集 data.yaml，可点「选择 data.yaml」手动指定。";
            return result;
        }
        result.DataYamlPath = dataPath;

        string outDir = Path.Combine(runDir, "eval");
        Directory.CreateDirectory(outDir);
        string resultJson = Path.Combine(outDir, "eval_result.json");
        string scriptPath = EnsureWorkerScript();

        var psi = new ProcessStartInfo
        {
            FileName = pythonExe,
            Arguments = $"-u \"{scriptPath}\" --run-dir \"{runDir}\" --model \"{modelPath}\" --data \"{dataPath}\" --out-dir \"{outDir}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
        psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";
        // 禁止 ultralytics 运行时自动 pip 安装（避免继承 stdin 通道导致卡死）
        psi.EnvironmentVariables["YOLO_AUTOINSTALL"] = "false";

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var stderrTail = new StringBuilder();

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null) HandleOutputLine(e.Data, log);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (stderrTail)
            {
                if (stderrTail.Length > 4000) stderrTail.Clear();
                stderrTail.AppendLine(e.Data);
            }
            log?.Report(e.Data);
        };

        try
        {
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            result.Error = "启动验证进程失败：" + ex.Message;
            return result;
        }

        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ProcessRunner.StopAndDispose(proc, gracefulWaitMs: 1000, killWaitMs: 3000);
            result.Error = "已取消验证。";
            return result;
        }

        // ④ 读取 worker 写出的结构化结果
        if (File.Exists(resultJson))
        {
            try
            {
                string json = await File.ReadAllTextAsync(resultJson, ct).ConfigureAwait(false);
                var parsed = JsonSerializer.Deserialize<TrainingEvalResult>(json, JsonOpts);
                if (parsed != null)
                {
                    parsed.ModelPath ??= modelPath;
                    parsed.DataYamlPath ??= dataPath;
                    parsed.SaveDir ??= outDir;
                    return parsed;
                }
            }
            catch (Exception ex)
            {
                result.Error = "解析验证结果失败：" + ex.Message;
            }
        }

        if (string.IsNullOrEmpty(result.Error))
        {
            string tail;
            lock (stderrTail) tail = stderrTail.ToString().Trim();
            result.Error = proc.ExitCode != 0
                ? $"验证进程异常退出（代码 {proc.ExitCode}）。{Truncate(tail, 800)}"
                : "验证未生成结果文件（eval_result.json）。";
        }
        return result;
    }

    /// <summary>读取上次验证结果（窗口打开时自动回填）；不存在或损坏返回 null。</summary>
    public static TrainingEvalResult? LoadExistingResult(string runDir)
    {
        try
        {
            string jsonPath = Path.Combine(runDir, "eval", "eval_result.json");
            if (!File.Exists(jsonPath)) return null;
            string json = File.ReadAllText(jsonPath);
            return JsonSerializer.Deserialize<TrainingEvalResult>(json, JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveModel(string runDir)
    {
        string weightsDir = Path.Combine(runDir, "weights");
        foreach (string name in new[] { "best.pt", "last.pt", "best.onnx" })
        {
            string p = Path.Combine(weightsDir, name);
            if (File.Exists(p)) return p;
        }
        foreach (string name in new[] { "best.pt", "best.onnx" })
        {
            string p = Path.Combine(runDir, name);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    private static string? ResolveDataYaml(string runDir, string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return explicitPath;

        string datasetYaml = Path.Combine(runDir, "dataset", "data.yaml");
        if (File.Exists(datasetYaml)) return datasetYaml;

        // 回退：从训练 args.yaml 解析 data: 字段（相对路径相对 runDir）
        string argsPath = Path.Combine(runDir, "args.yaml");
        if (File.Exists(argsPath))
        {
            foreach (string raw in File.ReadAllLines(argsPath))
            {
                string line = raw.Trim();
                if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
                string val = line.Substring(5).Trim().Trim('"', '\'');
                if (val.Length == 0) continue;
                if (!Path.IsPathRooted(val))
                    val = Path.GetFullPath(Path.Combine(runDir, val));
                if (File.Exists(val)) return val;
            }
        }
        return null;
    }

    private static void HandleOutputLine(string line, IProgress<string>? log)
    {
        const string marker = "__WWYOLO_EVAL__=";
        if (line.StartsWith(marker, StringComparison.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(line[marker.Length..]);
                var root = doc.RootElement;
                string? ev = root.TryGetProperty("event", out var e) ? e.GetString() : null;
                switch (ev)
                {
                    case "eval_started":
                        log?.Report("正在加载模型并在验证集上推理（首次加载可能较慢）…");
                        break;
                    case "eval_completed":
                        if (root.TryGetProperty("map50", out var m50) && m50.ValueKind == JsonValueKind.Number)
                            log?.Report($"验证完成：mAP50={m50.GetDouble() * 100:F1}%");
                        else
                            log?.Report("验证完成。");
                        break;
                    case "eval_error":
                        log?.Report("验证失败：" + (root.TryGetProperty("error", out var ee) ? ee.GetString() : null));
                        break;
                }
            }
            catch
            {
                log?.Report(line);
            }
            return;
        }

        string text = line.Trim();
        if (text.Length > 0) log?.Report(text);
    }

    private static string Truncate(string text, int max)
        => text.Length <= max ? text : text[^max..];

    private static string EnsureWorkerScript()
    {
        string dir = Path.Combine(Path.GetTempPath(), "wwyolo_eval");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, WorkerScriptName);
        File.WriteAllText(path, WorkerScript, new UTF8Encoding(false));
        return path;
    }

    // 注意：Python 脚本顶层语句保持顶格（C# 原始字符串结束分隔符位于列 0，不剥离前缀）。
    private const string WorkerScript = """
# -*- coding: utf-8 -*-
# 由 WWYoloSuite 自动生成：best.pt 离线验证，写出 eval_result.json 与混淆矩阵。
import sys, os, json, traceback, argparse

PREFIX = "__WWYOLO_EVAL__="

def emit(event, **data):
    payload = {"event": event}
    payload.update(data)
    try:
        sys.__stdout__.write(PREFIX + json.dumps(payload, ensure_ascii=False) + "\n")
        sys.__stdout__.flush()
    except Exception:
        pass

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--run-dir", required=True)
    ap.add_argument("--model", required=True)
    ap.add_argument("--data", required=True)
    ap.add_argument("--out-dir", required=True)
    ap.add_argument("--device", default="auto")
    ap.add_argument("--conf", type=float, default=0.001)
    ap.add_argument("--iou", type=float, default=0.6)
    args = ap.parse_args()

    os.makedirs(args.out_dir, exist_ok=True)
    result = {
        "ok": False,
        "modelPath": args.model,
        "dataYamlPath": args.data,
        "saveDir": args.out_dir,
        "confusionMatrixPath": None,
        "precision": None,
        "recall": None,
        "map50": None,
        "map5095": None,
        "classes": [],
        "error": None,
    }

    try:
        import matplotlib
        matplotlib.use("Agg")
        from ultralytics import YOLO

        emit("eval_started", model=args.model, data=args.data)
        model = YOLO(args.model)
        device = None if args.device == "auto" else args.device
        metrics = model.val(
            data=args.data,
            split="val",
            conf=args.conf,
            iou=args.iou,
            device=device,
            plots=True,
            project=args.out_dir,
            name="val",
            exist_ok=True,
            verbose=False,
        )

        box = metrics.box
        result["precision"] = float(box.mp)
        result["recall"] = float(box.mr)
        result["map50"] = float(box.map50)
        result["map5095"] = float(box.map)

        names = model.names or {}
        ap_index = list(box.ap_class_index)
        p = list(box.p)
        r = list(box.r)
        maps = list(box.maps)
        ap = getattr(box, "ap", None)
        ap50 = getattr(box, "ap50", None)
        ap_is_2d = ap is not None and getattr(ap, "ndim", 1) == 2

        for i, cid in enumerate(ap_index):
            map50 = None
            map5095 = None

            # 旧版 ultralytics：box.ap 为 [nc, 10]，第 0 列即 IoU=0.5 的逐类 AP
            if ap_is_2d and i < ap.shape[0]:
                try:
                    map50 = float(ap[i, 0])
                    map5095 = float(ap[i].mean())
                except Exception:
                    map50 = None

            # 新版：尝试 box.ap50（1D，按 ap_class_index 顺序）
            if map50 is None and ap50 is not None:
                try:
                    ap50_list = list(ap50)
                    if i < len(ap50_list):
                        map50 = float(ap50_list[i])
                except Exception:
                    map50 = None

            # mAP50-95：优先 box.maps（1D），否则由二维 ap 行均值得到
            if map5095 is None and i < len(maps):
                try:
                    map5095 = float(maps[i])
                except Exception:
                    map5095 = None

            row = {
                "index": int(cid),
                "name": str(names.get(int(cid), str(cid))),
                "precision": float(p[i]) if i < len(p) else None,
                "recall": float(r[i]) if i < len(r) else None,
                "map50": map50,
                "map5095": map5095,
            }
            result["classes"].append(row)

        cm = os.path.join(args.out_dir, "val", "confusion_matrix.png")
        if os.path.exists(cm):
            result["confusionMatrixPath"] = cm
        result["ok"] = True
        emit("eval_completed", map50=result["map50"], map5095=result["map5095"])
    except Exception as ex:
        result["error"] = traceback.format_exc()
        emit("eval_error", error=str(ex))
    finally:
        try:
            with open(os.path.join(args.out_dir, "eval_result.json"), "w", encoding="utf-8") as f:
                json.dump(result, f, ensure_ascii=False, indent=2)
        except Exception:
            pass
        try:
            sys.__stdout__.write("EVAL_WORKER_DONE\n")
            sys.__stdout__.flush()
        except Exception:
            pass

if __name__ == "__main__":
    main()
""";
}
