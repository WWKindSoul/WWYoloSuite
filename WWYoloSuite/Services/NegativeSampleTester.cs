using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace WWYoloSuite;

/// <summary>
/// M2.5 无目标样本误报测试服务：用 best.pt（回退 last.pt / best.onnx）在一个「确认无目标」的
/// 图片目录上跑 model.predict，不依赖 data.yaml / GT，所有预测框都计为误报，
/// 动态生成 _wwyolo_negative_worker.py，写出 negative_result.json。
/// 与 TrainingEvaluator 同一套约定：UTF-8、PYTHONIOENCODING、YOLO_AUTOINSTALL=false、ProcessRunner 收尾。
/// </summary>
public static class NegativeSampleTester
{
    public const string WorkerScriptName = "_wwyolo_negative_worker.py";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>在指定训练 run 目录上，对 sourceDir（无目标图片目录）执行误报测试。</summary>
    public static async Task<NegativeTestResult> RunAsync(
        string runDir,
        string? pythonExe,
        string sourceDir,
        double conf,
        IProgress<string>? log = null,
        CancellationToken ct = default)
    {
        var result = new NegativeTestResult { Conf = conf };

        if (string.IsNullOrWhiteSpace(runDir) || !Directory.Exists(runDir))
        {
            result.Error = "训练输出目录不存在，请先选择有效的 results.csv。";
            return result;
        }
        if (string.IsNullOrWhiteSpace(sourceDir) || !Directory.Exists(sourceDir))
        {
            result.Error = "请先选择有效的「无目标图片目录」。";
            return result;
        }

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

        string? modelPath = TrainingEvaluator.ResolveModel(runDir);
        if (modelPath == null)
        {
            result.Error = "未找到 weights\\best.pt 或 best.onnx，无法执行误报测试。";
            return result;
        }
        result.ModelPath = modelPath;
        result.SourceDir = sourceDir;

        string outDir = Path.Combine(runDir, "negative_test");
        Directory.CreateDirectory(outDir);
        string resultJson = Path.Combine(outDir, "negative_result.json");
        string scriptPath = EnsureWorkerScript();

        var psi = new ProcessStartInfo
        {
            FileName = pythonExe,
            Arguments = $"-u \"{scriptPath}\" --run-dir \"{runDir}\" --model \"{modelPath}\" " +
                        $"--source-dir \"{sourceDir}\" --out-dir \"{outDir}\" " +
                        $"--conf {conf.ToString(CultureInfo.InvariantCulture)}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
        psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";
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
            result.Error = "启动误报测试进程失败：" + ex.Message;
            return result;
        }

        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ProcessRunner.StopAndDispose(proc, gracefulWaitMs: 1000, killWaitMs: 3000);
            result.Error = "已取消误报测试。";
            return result;
        }

        if (File.Exists(resultJson))
        {
            try
            {
                string json = await File.ReadAllTextAsync(resultJson, ct).ConfigureAwait(false);
                var parsed = JsonSerializer.Deserialize<NegativeTestResult>(json, JsonOpts);
                if (parsed != null)
                {
                    parsed.ModelPath ??= modelPath;
                    parsed.SourceDir ??= sourceDir;
                    return parsed;
                }
            }
            catch (Exception ex)
            {
                result.Error = "解析误报测试结果失败：" + ex.Message;
            }
        }

        if (string.IsNullOrEmpty(result.Error))
        {
            string tail;
            lock (stderrTail) tail = stderrTail.ToString().Trim();
            result.Error = proc.ExitCode != 0
                ? $"误报测试进程异常退出（代码 {proc.ExitCode}）。{Truncate(tail, 800)}"
                : "误报测试未生成结果文件（negative_result.json）。";
        }
        return result;
    }

    /// <summary>读取上次误报测试结果（窗口打开时自动回填）；不存在或损坏返回 null。</summary>
    public static NegativeTestResult? LoadExistingResult(string runDir)
    {
        try
        {
            string jsonPath = Path.Combine(runDir, "negative_test", "negative_result.json");
            if (!File.Exists(jsonPath)) return null;
            string json = File.ReadAllText(jsonPath);
            return JsonSerializer.Deserialize<NegativeTestResult>(json, JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    private static void HandleOutputLine(string line, IProgress<string>? log)
    {
        const string marker = "__WWYOLO_NEG__=";
        if (line.StartsWith(marker, StringComparison.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(line[marker.Length..]);
                var root = doc.RootElement;
                string? ev = root.TryGetProperty("event", out var e) ? e.GetString() : null;
                switch (ev)
                {
                    case "neg_started":
                        log?.Report("正在加载模型并在无目标目录上推理（首次加载可能较慢）…");
                        break;
                    case "neg_completed":
                        if (root.TryGetProperty("totalFalsePositives", out var fp) && fp.ValueKind == JsonValueKind.Number)
                            log?.Report($"误报测试完成：共 {fp.GetInt32()} 个误报框。");
                        else
                            log?.Report("误报测试完成。");
                        break;
                    case "neg_error":
                        log?.Report("误报测试失败：" + (root.TryGetProperty("error", out var ee) ? ee.GetString() : null));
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

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[^max..];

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
# 由 WWYoloSuite 自动生成：在无目标图片目录上跑 best.pt，所有预测框计为误报，写出 negative_result.json。
import sys, os, json, traceback, argparse

PREFIX = "__WWYOLO_NEG__="

def emit(event, **data):
    payload = {"event": event}
    payload.update(data)
    try:
        sys.__stdout__.write(PREFIX + json.dumps(payload, ensure_ascii=False) + "\n")
        sys.__stdout__.flush()
    except Exception:
        pass

def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--run-dir", required=True)
    parser.add_argument("--model", required=True)
    parser.add_argument("--source-dir", required=True)
    parser.add_argument("--out-dir", required=True)
    parser.add_argument("--conf", type=float, default=0.25)
    args = parser.parse_args()

    result = {
        "ok": False,
        "modelPath": args.model,
        "sourceDir": args.source_dir,
        "conf": args.conf,
        "totalImages": 0,
        "totalFalsePositives": 0,
        "images": [],
    }

    try:
        from ultralytics import YOLO

        model = YOLO(args.model)
        names = model.names or {}

        img_exts = {".jpg", ".jpeg", ".png", ".bmp", ".webp"}
        images = []
        for root, _, files in os.walk(args.source_dir):
            for fn in files:
                if os.path.splitext(fn)[1].lower() in img_exts:
                    images.append(os.path.join(root, fn))
        images.sort()
        result["totalImages"] = len(images)

        def cname(cid):
            try:
                if isinstance(names, dict):
                    return str(names.get(cid, str(cid)))
                return str(names[cid]) if 0 <= cid < len(names) else str(cid)
            except Exception:
                return str(cid)

        by_path = {}
        pred = model.predict(
            source=args.source_dir, stream=True, conf=args.conf, iou=0.6,
            device=None, verbose=False, save=False,
        )
        for r in pred:
            boxes = []
            try:
                xyxy = r.boxes.xyxy.cpu().numpy()
                confs = r.boxes.conf.cpu().numpy()
                clses = r.boxes.cls.cpu().numpy()
                for i in range(len(xyxy)):
                    boxes.append({
                        "className": cname(int(clses[i])),
                        "confidence": float(confs[i]),
                        "x1": float(xyxy[i][0]),
                        "y1": float(xyxy[i][1]),
                        "x2": float(xyxy[i][2]),
                        "y2": float(xyxy[i][3]),
                    })
            except Exception:
                boxes = []
            by_path[os.path.abspath(r.path)] = boxes

        total_fp = 0
        for img in images:
            boxes = by_path.get(os.path.abspath(img), [])
            if not boxes:
                continue
            total_fp += len(boxes)
            counts = {}
            for b in boxes:
                counts[b["className"]] = counts.get(b["className"], 0) + 1
            summary = "；".join(
                "{}×{}".format(k, v) for k, v in sorted(counts.items(), key=lambda kv: -kv[1])
            )
            max_conf = max(b["confidence"] for b in boxes)
            result["images"].append({
                "imagePath": os.path.normpath(img),
                "imageName": os.path.basename(img),
                "falsePositiveCount": len(boxes),
                "maxConfidence": max_conf,
                "classSummary": summary,
                "boxes": boxes,
            })

        result["totalFalsePositives"] = total_fp
        result["ok"] = True
        emit("neg_completed", totalImages=len(images), totalFalsePositives=total_fp)
    except Exception:
        result["error"] = traceback.format_exc()
        emit("neg_error", error=str(result["error"]))
    finally:
        try:
            os.makedirs(args.out_dir, exist_ok=True)
            with open(os.path.join(args.out_dir, "negative_result.json"), "w", encoding="utf-8") as f:
                json.dump(result, f, ensure_ascii=False, indent=2)
        except Exception:
            pass

if __name__ == "__main__":
    main()
""";
}
