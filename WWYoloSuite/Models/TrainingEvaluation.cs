namespace WWYoloSuite.Models;

/// <summary>
/// results.csv 中一个 epoch 的训练/验证指标。
/// 按表头名解析，缺失列保持 null（兼容不同 Ultralytics 版本与不完整 CSV）。
/// </summary>
public sealed class EpochMetric
{
    public int Epoch { get; init; }
    public double? TimeSeconds { get; init; }

    public double? TrainBoxLoss { get; init; }
    public double? TrainClsLoss { get; init; }
    public double? TrainDflLoss { get; init; }

    public double? Precision { get; init; }
    public double? Recall { get; init; }
    public double? Map50 { get; init; }
    public double? Map5095 { get; init; }

    /// <summary>分割 Mask 口径指标（仅 seg 训练的 results.csv 含 (M) 列）。</summary>
    public double? SegPrecision { get; init; }
    public double? SegRecall { get; init; }
    public double? SegMap50 { get; init; }
    public double? SegMap5095 { get; init; }

    public double? ValBoxLoss { get; init; }
    public double? ValClsLoss { get; init; }
    public double? ValDflLoss { get; init; }
}

/// <summary>
/// 一次训练 run 的曲线汇总（M2.1 仅来自 results.csv）。
/// 逐类指标、混淆矩阵与错例评估在 M2.2/M2.4 由离线评估 worker 补充。
/// </summary>
public sealed class TrainingRunSummary
{
    public string CsvPath { get; init; } = "";
    public string? RunDir { get; init; }

    public int EpochCount { get; init; }

    public int? BestEpochMap50 { get; init; }
    public int? BestEpochMap5095 { get; init; }
    public double? BestMap50 { get; init; }
    public double? BestMap5095 { get; init; }

    public double? LastMap50 { get; init; }
    public double? LastMap5095 { get; init; }
    public double? LastTrainBoxLoss { get; init; }

    /// <summary>分割 Mask 口径最佳/末轮 mAP（仅 seg 训练有值）。</summary>
    public int? BestEpochSegMap50 { get; init; }
    public int? BestEpochSegMap5095 { get; init; }
    public double? BestSegMap50 { get; init; }
    public double? BestSegMap5095 { get; init; }
    public double? LastSegMap50 { get; init; }
    public double? LastSegMap5095 { get; init; }

    public List<EpochMetric> Epochs { get; init; } = new();
}
