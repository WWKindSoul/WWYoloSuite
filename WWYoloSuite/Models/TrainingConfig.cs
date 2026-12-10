namespace WWYoloSuite;

using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// 兼容旧版配置的 multi_scale 字段转换：
/// 旧版本该字段是 bool（true/false），新版本改为比例值（double）。
/// 读取时 bool true → 0.5（对应 Ultralytics 8.4 的 ±50% 多尺度），false → 0.0。
/// </summary>
public class LegacyBoolToDoubleConverter : JsonConverter<double?>
{
    public override double? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.True:
                return 0.5;
            case JsonTokenType.False:
                return 0.0;
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.Number:
                return reader.GetDouble();
            case JsonTokenType.String:
                string s = reader.GetString() ?? "";
                return double.TryParse(s, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : null;
            default:
                reader.Skip();
                return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, double? value, JsonSerializerOptions options)
    {
        if (value.HasValue) writer.WriteNumberValue(value.Value);
        else writer.WriteNullValue();
    }
}

/// <summary>
/// 训练配置（JSON）数据模型。按界面分组：基础设置 / 训练设置 / 高级设置。
/// 所有字段均为可空类型：导入时只覆盖 JSON 中实际存在的字段，
/// 这样旧版本配置文件缺少某项时不会把用户当前值清零。
/// </summary>
public class TrainingConfig
{
    public BasicConfig? Basic { get; set; }
    public TrainConfig? Train { get; set; }
    public AdvancedConfig? Advanced { get; set; }
}

/// <summary>基础设置。</summary>
public class BasicConfig
{
    public string? Project { get; set; }
    public string? Name { get; set; }
    public string? Env { get; set; }
    public string? Model { get; set; }
    public string? Data { get; set; }
    public string? Device { get; set; }

    /// <summary>使用的显卡序号，如 "0" 或 "0,1"（为空表示未指定）。</summary>
    public string? DeviceGpus { get; set; }

    public double? DatasetRatio { get; set; }

    /// <summary>训练完成后生成的自动标注推理配置默认置信度阈值（0.01–1）。</summary>
    public double? InferConf { get; set; }

    /// <summary>训练完成后生成的自动标注推理配置默认 NMS IoU 阈值（0–1）。</summary>
    public double? InferIou { get; set; }
}

/// <summary>训练设置。</summary>
public class TrainConfig
{
    public int? Epochs { get; set; }
    public int? Batch { get; set; }
    public int? ImageSize { get; set; }
    public int? Workers { get; set; }
    public string? Classes { get; set; }
    public bool? SingleClass { get; set; }

    /// <summary>训练任务类型：detect（默认）/ segment / obb。旧配置缺省按 detect 处理。</summary>
    public string? TaskType { get; set; }

    /// <summary>仅训练审核合格（LabelMe 顶层 checked=true）的图片；缺省 true，未验收/不合格不参与训练。</summary>
    public bool? OnlyApproved { get; set; }

    /// <summary>跳过无有效标注的空图片；缺省 true（空标注不参与训练），关闭后空标注作为背景负样本。</summary>
    public bool? SkipEmptyFiles { get; set; }
}

/// <summary>高级设置（训练策略 / 学习率 / 预热 / 数据增强 / 正则化 / 损失权重）。</summary>
public class AdvancedConfig
{
    // 训练策略
    public string? Time { get; set; }
    public int? Patience { get; set; }
    public int? CloseMosaic { get; set; }
    public string? Optimizer { get; set; }
    public bool? CosLr { get; set; }
    public bool? Amp { get; set; }

    /// <summary>多尺度比例（0=关闭，0.5=imgsz±50%）。Ultralytics 8.4 起该参数为比例值。</summary>
    [JsonConverter(typeof(LegacyBoolToDoubleConverter))]
    public double? MultiScale { get; set; }

    // 学习率
    public double? Lr0 { get; set; }
    public double? Lrf { get; set; }
    public double? Momentum { get; set; }
    public double? WeightDecay { get; set; }

    // 预热参数
    public double? WarmupEpochs { get; set; }
    public double? WarmupMomentum { get; set; }
    public double? WarmupBiasLr { get; set; }

    // 数据增强设置
    public double? HsvH { get; set; }
    public double? HsvS { get; set; }
    public double? HsvV { get; set; }
    public double? Degrees { get; set; }
    public double? Translate { get; set; }
    public double? Scale { get; set; }
    public double? Shear { get; set; }
    public double? Perspective { get; set; }

    // 正则化
    public double? Dropout { get; set; }
    public double? Fraction { get; set; }
    public bool? Rect { get; set; }

    // 损失权重
    public double? Box { get; set; }
    public double? Cls { get; set; }
    public double? Dfl { get; set; }
    public double? Pose { get; set; }
    public double? Kobj { get; set; }
}
