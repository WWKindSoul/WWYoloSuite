namespace WWYoloSuite;

/// <summary>
/// 离线验证结果（M2.2）：best.pt 在验证集上的整体指标、逐类指标与混淆矩阵路径。
/// 由 _wwyolo_eval_worker.py 写出 eval_result.json，C# 反序列化得到。
/// </summary>
public sealed class TrainingEvalResult
{
    /// <summary>验证是否成功完成。</summary>
    public bool Ok { get; set; }

    /// <summary>失败时的错误信息（含 Python traceback 尾部）。</summary>
    public string? Error { get; set; }

    /// <summary>实际使用的模型路径（best.pt 优先，回退 best.onnx）。</summary>
    public string? ModelPath { get; set; }

    /// <summary>实际使用的 data.yaml 路径。</summary>
    public string? DataYamlPath { get; set; }

    /// <summary>验证输出目录（runDir\eval）。</summary>
    public string? SaveDir { get; set; }

    /// <summary>混淆矩阵图片绝对路径（ultralytics plots=True 生成）。</summary>
    public string? ConfusionMatrixPath { get; set; }

    /// <summary>整体 Precision（0–1；seg 时为检测框口径）。</summary>
    public double? Precision { get; set; }

    /// <summary>整体 Recall（0–1；seg 时为检测框口径）。</summary>
    public double? Recall { get; set; }

    /// <summary>整体 mAP50（0–1；detect/obb 为框指标，seg 为框指标）。</summary>
    public double? Map50 { get; set; }

    /// <summary>整体 mAP50-95（0–1；detect/obb 为框指标，seg 为框指标）。</summary>
    public double? Map5095 { get; set; }

    /// <summary>任务类型：detect / segment / obb（由 args.yaml 或 results.csv 推断）。</summary>
    public string? Task { get; set; }

    /// <summary>分割 Mask 整体 Precision（仅 segment，0–1）。</summary>
    public double? SegPrecision { get; set; }

    /// <summary>分割 Mask 整体 Recall（仅 segment，0–1）。</summary>
    public double? SegRecall { get; set; }

    /// <summary>分割 Mask 整体 mAP50（仅 segment，0–1）。</summary>
    public double? SegMap50 { get; set; }

    /// <summary>分割 Mask 整体 mAP50-95（仅 segment，0–1）。</summary>
    public double? SegMap5095 { get; set; }

    /// <summary>逐类指标（按 ultralytics ap_class_index 顺序）。</summary>
    public List<ClassMetricRow> Classes { get; set; } = new();

    /// <summary>Top-N 错例（M2.4：漏检 / 误检 / 分类错误 / 定位偏差），由 worker 采集。</summary>
    public List<TrainingErrorCase> Errors { get; set; } = new();

    /// <summary>错例采集计数（worker 配额前全量 total/selected 与各类型数量），用于界面展示配额与截断；旧结果可能为 null。</summary>
    public Dictionary<string, int>? ErrorCounts { get; set; }
}

/// <summary>单个类别的验证指标行（M2.2 逐类 DataGrid 绑定）。</summary>
public sealed class ClassMetricRow
{
    /// <summary>类别 id（data.yaml names 中的键）。</summary>
    public int Index { get; set; }

    /// <summary>类别名称（中文，来自模型 names）。</summary>
    public string Name { get; set; } = "";

    /// <summary>该类 Precision（0–1）。</summary>
    public double? Precision { get; set; }

    /// <summary>该类 Recall（0–1）。</summary>
    public double? Recall { get; set; }

    /// <summary>该类 mAP50（0–1）。</summary>
    public double? Map50 { get; set; }

    /// <summary>该类 mAP50-95（0–1）。</summary>
    public double? Map5095 { get; set; }

    /// <summary>该类分割 Mask mAP50（仅 segment，0–1）。</summary>
    public double? SegMap50 { get; set; }

    /// <summary>该类分割 Mask mAP50-95（仅 segment，0–1）。</summary>
    public double? SegMap5095 { get; set; }
}
