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
        string? task = null,
        double? errorConf = null,
        int? errorTopN = null,
        CancellationToken ct = default)
    {
        var result = new TrainingEvalResult();

        if (string.IsNullOrWhiteSpace(runDir) || !Directory.Exists(runDir))
        {
            result.Error = "训练输出目录不存在，请先选择有效的 results.csv。";
            return result;
        }

        // 任务类型：显式传入优先，否则由 args.yaml / results.csv 推断（detect/segment/obb）
        task = string.IsNullOrWhiteSpace(task) ? TrainingTaskDetector.Resolve(runDir) : task;
        result.Task = task;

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

        string arguments = $"-u \"{scriptPath}\" --run-dir \"{runDir}\" --model \"{modelPath}\" --data \"{dataPath}\" --out-dir \"{outDir}\" --task \"{task}\"";
        if (errorConf.HasValue)
            arguments += $" --error-conf {errorConf.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}";
        if (errorTopN.HasValue)
            arguments += $" --error-top-n {errorTopN.Value}";

        var psi = new ProcessStartInfo
        {
            FileName = pythonExe,
            Arguments = arguments,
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

    internal static string? ResolveModel(string runDir)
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
                        {
                            string msg = $"验证完成：mAP50={m50.GetDouble() * 100:F1}%";
                            if (root.TryGetProperty("segMap50", out var sm50) && sm50.ValueKind == JsonValueKind.Number)
                                msg += $"，Mask mAP50={sm50.GetDouble() * 100:F1}%";
                            log?.Report(msg);
                        }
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

def collect_errors(model, args, result, names):
    # M2.4：在验证集上额外推理一次，按 IoU 匹配 GT，采集漏检/误检/分类错/定位偏差 Top-N。
    result["errors"] = []
    try:
        import yaml
        from PIL import Image
    except Exception:
        return

    data = {}
    try:
        with open(args.data, "r", encoding="utf-8") as f:
            data = yaml.safe_load(f) or {}
    except Exception:
        data = {}

    data_dir = os.path.dirname(os.path.abspath(args.data))
    val_spec = data.get("val") or data.get("validation")
    if isinstance(val_spec, list):
        val_spec = val_spec[0] if val_spec else None
    val_dir = val_spec
    if val_dir and not os.path.isabs(val_dir):
        val_dir = os.path.join(data_dir, val_dir)
    if not val_dir or not os.path.isdir(val_dir):
        cand = os.path.join(data_dir, "images", "val")
        if os.path.isdir(cand):
            val_dir = cand
    if not val_dir or not os.path.isdir(val_dir):
        return
    # 统一为绝对规范路径：Windows 下 data.yaml 的相对 val 经 join 可能拼出 images/val 混合斜杠，
    # 会导致 GT 标签路径字面替换失配、imagePath 输出不规范
    val_dir = os.path.normpath(os.path.abspath(val_dir))

    gt_names = data.get("names")
    if isinstance(gt_names, dict):
        try:
            name_list = [str(gt_names[k]) for k in sorted(gt_names.keys(), key=lambda x: int(x))]
        except Exception:
            name_list = [str(v) for _, v in sorted(gt_names.items())]
    elif isinstance(gt_names, list):
        name_list = [str(n) for n in gt_names]
    elif names:
        name_list = [str(names.get(i, str(i))) for i in range(len(names))]
    else:
        name_list = []

    def cname(cid):
        try:
            return name_list[int(cid)] if 0 <= int(cid) < len(name_list) else str(cid)
        except Exception:
            return str(cid)

    img_exts = {".jpg", ".jpeg", ".png", ".bmp", ".webp"}
    images = []
    for root, _, files in os.walk(val_dir):
        for fn in files:
            if os.path.splitext(fn)[1].lower() in img_exts:
                images.append(os.path.join(root, fn))
    images.sort()

    preds_by_img = {}
    try:
        pred_results = model.predict(
            source=val_dir, stream=True, conf=args.conf, iou=args.iou,
            device=(None if args.device == "auto" else args.device),
            verbose=False, save=False,
        )
        for r in pred_results:
            boxes = []
            try:
                xyxy = r.boxes.xyxy.cpu().numpy()
                conf = r.boxes.conf.cpu().numpy()
                cls = r.boxes.cls.cpu().numpy()
                # seg/obb 原始几何（多边形顶点 / 旋转四点）仅用于错例详情与跳转高亮的精确绘制；
                # 匹配仍统一使用 xyxy 水平外接框，几何提取失败不影响框采集。
                mask_xy = None
                try:
                    if getattr(r, "masks", None) is not None and getattr(r.masks, "xy", None) is not None:
                        mask_xy = r.masks.xy
                except Exception:
                    mask_xy = None
                obb_xy = None
                try:
                    if getattr(r, "obb", None) is not None and getattr(r.obb, "xyxyxyxy", None) is not None:
                        obb_xy = r.obb.xyxyxyxy.cpu().numpy()
                except Exception:
                    obb_xy = None
                for i in range(len(xyxy)):
                    item = {
                        "xyxy": [float(v) for v in xyxy[i]],
                        "conf": float(conf[i]),
                        "cls": int(cls[i]),
                    }
                    geom = None
                    try:
                        if mask_xy is not None and i < len(mask_xy):
                            pts = mask_xy[i]
                            geom = {"kind": "polygon",
                                    "points": [[float(p[0]), float(p[1])] for p in pts]}
                        elif obb_xy is not None and i < len(obb_xy):
                            pts = obb_xy[i]
                            geom = {"kind": "obb",
                                    "points": [[float(p[0]), float(p[1])] for p in pts]}
                    except Exception:
                        geom = None
                    if geom is not None:
                        item["geometry"] = geom
                    boxes.append(item)
            except Exception:
                boxes = []
            preds_by_img[os.path.abspath(r.path)] = boxes
    except Exception:
        return

    def box_iou(a, b):
        ax1, ay1, ax2, ay2 = a
        bx1, by1, bx2, by2 = b
        ix1, iy1 = max(ax1, bx1), max(ay1, by1)
        ix2, iy2 = min(ax2, bx2), min(ay2, by2)
        iw, ih = max(0.0, ix2 - ix1), max(0.0, iy2 - iy1)
        inter = iw * ih
        aa = max(0.0, ax2 - ax1) * max(0.0, ay2 - ay1)
        ba = max(0.0, bx2 - bx1) * max(0.0, by2 - by1)
        union = aa + ba - inter
        return inter / union if union > 0 else 0.0

    try:
        import numpy as np
        import cv2
    except Exception:
        np = None
        cv2 = None

    def rasterize_poly(points, w, h):
        # 像素点集（seg 多边形 / obb 四点）栅格化为 uint8 二值 mask；失败返回 None
        if np is None or cv2 is None or points is None or len(points) < 3:
            return None
        try:
            m = np.zeros((h, w), dtype=np.uint8)
            arr = np.asarray(points, dtype=np.int32).reshape(-1, 1, 2)
            cv2.fillPoly(m, [arr], 1)
            return m
        except Exception:
            return None

    def mask_iou(ma, mb):
        if np is None or ma is None or mb is None:
            return None
        inter = int(np.logical_and(ma, mb).sum())
        union = int(np.logical_or(ma, mb).sum())
        return float(inter) / float(union) if union > 0 else 0.0

    def obb_poly_iou(pa, pb):
        # 两个凸四边形（4x2 像素点）的旋转 IoU；cv2 交集面积，失败返回 None 由调用方回退水平框
        if cv2 is None or np is None or pa is None or pb is None or len(pa) < 3 or len(pb) < 3:
            return None
        try:
            a = np.asarray(pa, dtype=np.float32).reshape(-1, 1, 2)
            b = np.asarray(pb, dtype=np.float32).reshape(-1, 1, 2)
            ok, inter_pts = cv2.intersectConvexConvex(a, b)
            area_a = abs(float(cv2.contourArea(a)))
            area_b = abs(float(cv2.contourArea(b)))
            area_i = abs(float(cv2.contourArea(inter_pts))) if ok and inter_pts is not None else 0.0
            union = area_a + area_b - area_i
            return area_i / union if union > 0 else 0.0
        except Exception:
            return None

    def gt_label_path(img_path):
        # 按路径段把 images 替换为 labels（保留 val/train 子目录），避免混合斜杠/大小写导致字面替换失配
        p = os.path.normpath(img_path)
        parts = p.split(os.sep)
        idx = next((i for i, seg in enumerate(parts) if seg.lower() == "images"), -1)
        if idx >= 0:
            parts[idx] = "labels"
            p = os.sep.join(parts)
        else:
            d = os.path.dirname(p)
            p = os.path.join(os.path.dirname(d), "labels", os.path.basename(p))
        return os.path.splitext(p)[0] + ".txt"

    def read_gt(img_path, w, h):
        lp = gt_label_path(img_path)
        gts = []
        if not os.path.exists(lp):
            return gts
        try:
            with open(lp, "r", encoding="utf-8") as f:
                for line in f:
                    parts = line.strip().split()
                    if len(parts) < 5:
                        continue
                    cid = int(float(parts[0]))
                    coords = [float(x) for x in parts[1:]]
                    if len(coords) == 4:
                        # detect：class + cx cy w h（归一化中心宽高）
                        cx, cy, bw, bh = coords
                        gts.append({
                            "cls": cid,
                            "xyxy": [(cx - bw / 2) * w, (cy - bh / 2) * h,
                                     (cx + bw / 2) * w, (cy + bh / 2) * h],
                        })
                    else:
                        # seg 多边形（成对顶点）/ obb 四点（8 坐标）：匹配仍用水平外接框，
                        # 同时保留像素点集 polygon，供错例详情/跳转高亮按真实形状绘制。
                        pts = [(coords[i], coords[i + 1]) for i in range(0, len(coords) - 1, 2)]
                        if not pts:
                            continue
                        pts_px = [[p[0] * w, p[1] * h] for p in pts]
                        xs = [p[0] for p in pts_px]
                        ys = [p[1] for p in pts_px]
                        gts.append({
                            "cls": cid,
                            "xyxy": [min(xs), min(ys), max(xs), max(ys)],
                            "polygon": pts_px,
                        })
        except Exception:
            pass
        return gts

    errors = []
    for img in images:
        img = os.path.normpath(os.path.abspath(img))
        try:
            with Image.open(img) as im:
                w, h = im.size
        except Exception:
            continue
        gts = read_gt(img, w, h)
        preds = preds_by_img.get(os.path.abspath(img), [])
        gt_used = [False] * len(gts)
        # seg 任务预栅格化每个 GT 多边形；obb/detect 不需要（obb 直接用点集算旋转 IoU）
        gt_masks = []
        if args.task == "segment":
            for g in gts:
                gt_masks.append(rasterize_poly(g.get("polygon"), w, h))
        else:
            gt_masks = [None] * len(gts)
        order = sorted(range(len(preds)), key=lambda i: -preds[i]["conf"])

        for pi in order:
            pr = preds[pi]
            _pg = pr.get("geometry") if isinstance(pr.get("geometry"), dict) else None
            pred_poly = _pg.get("points") if _pg else None
            pred_geom_type = _pg.get("kind") if _pg else None
            pred_mask = None
            if args.task == "segment":
                pred_mask = rasterize_poly(pred_poly, w, h)
            pred_iou_kind = "mask" if (args.task == "segment" and pred_mask is not None) else \
                            "obb" if (args.task == "obb" and pred_poly is not None and len(pred_poly) >= 3) else "box"
            best_g, best_iou, best_kind = -1, 0.0, "box"
            for gi, g in enumerate(gts):
                if gt_used[gi]:
                    continue
                # 水平框快速预筛：外接框不重叠时 mask/旋转 IoU 必为 0，跳过昂贵几何运算
                box_v = box_iou(pr["xyxy"], g["xyxy"])
                if box_v <= 0.0:
                    continue
                v, kind = None, "box"
                if args.task == "segment":
                    if pred_mask is not None and gt_masks[gi] is not None:
                        v = mask_iou(pred_mask, gt_masks[gi])
                        kind = "mask"
                elif args.task == "obb":
                    if pred_poly is not None and g.get("polygon") is not None:
                        v = obb_poly_iou(pred_poly, g["polygon"])
                        kind = "obb"
                if v is None:
                    v, kind = box_v, "box"
                if v > best_iou:
                    best_iou, best_g, best_kind = v, gi, kind

            if best_g >= 0 and best_iou >= 0.5:
                gt = gts[best_g]
                gt_used[best_g] = True
                if pr["conf"] >= args.error_conf and pr["cls"] != gt["cls"]:
                    errors.append({
                        "imagePath": img, "imageName": os.path.basename(img),
                        "errorType": "分类错误",
                        "className": cname(pr["cls"]),
                        "predClassName": cname(pr["cls"]),
                        "gtClassName": cname(gt["cls"]),
                        "confidence": pr["conf"], "iou": best_iou,
                        "iouType": best_kind,
                        "predBox": pr["xyxy"], "gtBox": gt["xyxy"],
                        "geometryType": pred_geom_type or ("polygon" if gt.get("polygon") else None),
                        "predPolygon": pred_poly,
                        "gtPolygon": gt.get("polygon"),
                        "imageWidth": w, "imageHeight": h,
                    })
            elif best_g >= 0 and best_iou >= 0.3 and pr["cls"] == gts[best_g]["cls"]:
                gt = gts[best_g]
                gt_used[best_g] = True
                if pr["conf"] >= args.error_conf:
                    errors.append({
                        "imagePath": img, "imageName": os.path.basename(img),
                        "errorType": "定位偏差",
                        "className": cname(pr["cls"]),
                        "predClassName": cname(pr["cls"]),
                        "gtClassName": cname(gt["cls"]),
                        "confidence": pr["conf"], "iou": best_iou,
                        "iouType": best_kind,
                        "predBox": pr["xyxy"], "gtBox": gt["xyxy"],
                        "geometryType": pred_geom_type or ("polygon" if gt.get("polygon") else None),
                        "predPolygon": pred_poly,
                        "gtPolygon": gt.get("polygon"),
                        "imageWidth": w, "imageHeight": h,
                    })
            else:
                # 未匹配 pred：仅保留置信度 >= error_conf 的误检，过滤低置信度候选噪声
                if pr["conf"] >= args.error_conf:
                    errors.append({
                        "imagePath": img, "imageName": os.path.basename(img),
                        "errorType": "误检",
                        "className": cname(pr["cls"]),
                        "predClassName": cname(pr["cls"]),
                        "gtClassName": None,
                        "confidence": pr["conf"], "iou": None,
                        "iouType": pred_iou_kind,
                        "predBox": pr["xyxy"], "gtBox": None,
                        "geometryType": pred_geom_type,
                        "predPolygon": pred_poly,
                        "gtPolygon": None,
                        "imageWidth": w, "imageHeight": h,
                    })

        for gi, g in enumerate(gts):
            if not gt_used[gi]:
                fn_kind = "mask" if (args.task == "segment" and g.get("polygon")) else \
                          "obb" if (args.task == "obb" and g.get("polygon")) else "box"
                errors.append({
                    "imagePath": img, "imageName": os.path.basename(img),
                    "errorType": "漏检",
                    "className": cname(g["cls"]),
                    "predClassName": None,
                    "gtClassName": cname(g["cls"]),
                    "confidence": None, "iou": None,
                    "iouType": fn_kind,
                    "predBox": None, "gtBox": g["xyxy"],
                    "geometryType": "polygon" if g.get("polygon") else None,
                    "predPolygon": None,
                    "gtPolygon": g.get("polygon"),
                    "imageWidth": w, "imageHeight": h,
                })

    # 错例展示配额：漏检/分类错误/定位偏差等“模型漏判/错判”信息密度高，优先保留；
    # 误检数量大且多为重复高置信多报，用剩余名额按置信度补足，避免列表被误检占满而淹没分类错误。
    def _group_errors(etype):
        return [e for e in errors if e.get("errorType") == etype]

    fn_errs = _group_errors("漏检")
    cls_errs = _group_errors("分类错误")
    loc_errs = _group_errors("定位偏差")
    fp_errs = _group_errors("误检")

    # 组内严重度排序：漏检按图/类；分类按 IoU 降序（高重叠却分错最能反映类别混淆）；
    # 定位按 IoU 升序（重叠越低定位越差）；误检按置信度降序（高置信多报最严重）。
    fn_errs.sort(key=lambda e: (e.get("imageName") or "", e.get("className") or ""))
    cls_errs.sort(key=lambda e: -(e.get("iou") if e.get("iou") is not None else 0.0))
    loc_errs.sort(key=lambda e: (e.get("iou") if e.get("iou") is not None else 0.0))
    fp_errs.sort(key=lambda e: -(e.get("confidence") if e.get("confidence") is not None else 0.0))

    top_n = max(1, int(getattr(args, "error_top_n", 50) or 50))
    selected = []
    budget = top_n
    for grp in (fn_errs, cls_errs, loc_errs, fp_errs):
        take = grp[:max(0, budget)]
        selected.extend(take)
        budget -= len(take)
        if budget <= 0:
            break

    result["errors"] = selected
    result["errorCounts"] = {
        "total": len(errors),
        "selected": len(selected),
        "漏检": len(fn_errs),
        "分类错误": len(cls_errs),
        "定位偏差": len(loc_errs),
        "误检": len(fp_errs),
    }

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--run-dir", required=True)
    ap.add_argument("--model", required=True)
    ap.add_argument("--data", required=True)
    ap.add_argument("--out-dir", required=True)
    ap.add_argument("--device", default="auto")
    ap.add_argument("--conf", type=float, default=0.001)
    ap.add_argument("--iou", type=float, default=0.6)
    ap.add_argument("--task", default="detect")
    ap.add_argument("--error-conf", type=float, default=0.25,
                    help="错例采集记录的预测置信度下限（分类/定位/误检）；漏检由 GT 侧产生，不受此限")
    ap.add_argument("--error-top-n", type=int, default=50,
                    help="错例列表最多展示条数，按 漏检/分类错误/定位偏差/误检 顺序配额选取")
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
        "task": args.task,
        "segPrecision": None,
        "segRecall": None,
        "segMap50": None,
        "segMap5095": None,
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

        # seg 任务：mask 口径指标在 metrics.seg（SegmentMetrics）；obb 的 metrics.box 即旋转框指标
        seg = getattr(metrics, "seg", None)
        if args.task == "segment" and seg is not None:
            try:
                result["segPrecision"] = float(seg.mp)
                result["segRecall"] = float(seg.mr)
                result["segMap50"] = float(seg.map50)
                result["segMap5095"] = float(seg.map)
            except Exception:
                pass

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

            # seg 逐类 mask 指标：按全局类别 id 对齐 seg.ap_class_index（seg 可能缺类/顺序不同）。
            # 8.4.x 中 Metric.ap 是 1D（每类 mAP50-95），二维明细在 all_ap；
            # 注意 ndarray 不能用 `or []` 求真值（会抛 ambiguous truth value），必须显式判空后 list()。
            seg_map50 = None
            seg_map5095 = None
            if seg is not None:
                try:
                    import bisect
                    seg_idx_raw = getattr(seg, "ap_class_index", None)
                    seg_idx = list(seg_idx_raw) if seg_idx_raw is not None else []
                    seg_all_ap = getattr(seg, "all_ap", None)
                    seg_ap = getattr(seg, "ap", None)
                    seg_ap50_raw = getattr(seg, "ap50", None)
                    seg_ap50 = list(seg_ap50_raw) if seg_ap50_raw is not None else []
                    seg_maps_raw = getattr(seg, "maps", None)
                    seg_maps = list(seg_maps_raw) if seg_maps_raw is not None else []

                    j = None
                    if seg_idx:
                        pos = bisect.bisect_left(seg_idx, cid)
                        if pos < len(seg_idx) and seg_idx[pos] == cid:
                            j = pos
                    elif i < len(seg_ap50):
                        # 旧版无 ap_class_index：按枚举位置对齐
                        j = i

                    if j is not None:
                        # Mask mAP50：优先 all_ap[j,0]（8.4.x），回退 ap50[j]、二维 ap[j,0]
                        try:
                            if seg_all_ap is not None and getattr(seg_all_ap, "ndim", 1) == 2 and j < seg_all_ap.shape[0]:
                                seg_map50 = float(seg_all_ap[j, 0])
                            elif j < len(seg_ap50):
                                seg_map50 = float(seg_ap50[j])
                            elif seg_ap is not None and getattr(seg_ap, "ndim", 1) == 2 and j < seg_ap.shape[0]:
                                seg_map50 = float(seg_ap[j, 0])
                        except Exception:
                            seg_map50 = None
                        # Mask mAP50-95：优先 all_ap[j].mean()，回退 1D ap[j]、二维 ap[j].mean()、maps[j]
                        try:
                            if seg_all_ap is not None and getattr(seg_all_ap, "ndim", 1) == 2 and j < seg_all_ap.shape[0]:
                                seg_map5095 = float(seg_all_ap[j].mean())
                            elif seg_ap is not None and getattr(seg_ap, "ndim", 1) == 1 and j < len(seg_ap):
                                seg_map5095 = float(seg_ap[j])
                            elif seg_ap is not None and getattr(seg_ap, "ndim", 1) == 2 and j < seg_ap.shape[0]:
                                seg_map5095 = float(seg_ap[j].mean())
                            elif j < len(seg_maps):
                                seg_map5095 = float(seg_maps[j])
                        except Exception:
                            seg_map5095 = None
                except Exception:
                    seg_map50 = None
                    seg_map5095 = None

            row = {
                "index": int(cid),
                "name": str(names.get(int(cid), str(cid))),
                "precision": float(p[i]) if i < len(p) else None,
                "recall": float(r[i]) if i < len(r) else None,
                "map50": map50,
                "map5095": map5095,
                "segMap50": seg_map50,
                "segMap5095": seg_map5095,
            }
            result["classes"].append(row)

        cm = os.path.join(args.out_dir, "val", "confusion_matrix.png")
        if os.path.exists(cm):
            result["confusionMatrixPath"] = cm

        # M2.4：采集 Top-N 错例（失败不影响整体指标与混淆矩阵）
        try:
            collect_errors(model, args, result, names)
        except Exception as ce:
            result["errors"] = []
            result["errorCollectWarning"] = str(ce)

        result["ok"] = True
        emit("eval_completed", map50=result["map50"], map5095=result["map5095"],
             segMap50=result.get("segMap50"), segMap5095=result.get("segMap5095"))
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
