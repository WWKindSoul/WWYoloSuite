namespace WWYoloSuite;

/// <summary>
/// 「已有训练模型」的检测结果：描述 detect/&lt;Name&gt; 目录下已存在的训练产物。
/// 用于进入「配置」页时提示用户：此处已有模型，可选择用已有模型继续训练，或重新训练。
/// </summary>
public sealed class ExistingModelInfo
{
    /// <summary>训练输出目录，即 detect/&lt;Name&gt;。</summary>
    public string RunDir { get; init; } = "";

    /// <summary>训练得到的最优权重 weights/best.pt，可作为继续训练的基座。</summary>
    public string BestPt { get; init; } = "";

    /// <summary>最后一轮权重 weights/last.pt。</summary>
    public string LastPt { get; init; } = "";

    /// <summary>导出的 ONNX 权重 weights/best.onnx。</summary>
    public string BestOnnx { get; init; } = "";

    /// <summary>X-AnyLabeling 推理配置 &lt;Name&gt;.yaml。</summary>
    public string InferYaml { get; init; } = "";

    /// <summary>训练曲线数据 results.csv。</summary>
    public string ResultsCsv { get; init; } = "";

    /// <summary>已完成的 epoch 数（由 results.csv 行数推算）。</summary>
    public int TrainedEpochs { get; init; }

    /// <summary>上次训练配置的总 epoch 数（由 args.yaml 读取，0 表示未知）。</summary>
    public int ConfiguredEpochs { get; init; }

    /// <summary>上次训练时的类别列表（由 &lt;Name&gt;.yaml 读取），用于提示类别是否变化。</summary>
    public IReadOnlyList<string> Classes { get; init; } = Array.Empty<string>();

    /// <summary>是否存在可用于继续训练的权重（best.pt）。</summary>
    public bool HasTrainedModel => BestPt.Length > 0;

    /// <summary>是否存在任何训练产物。</summary>
    public bool HasAnyArtifact =>
        HasTrainedModel || LastPt.Length > 0 || BestOnnx.Length > 0 || InferYaml.Length > 0;

    /// <summary>已有产物（标签, 路径），按展示顺序排列。</summary>
    public IEnumerable<(string Label, string Path)> Artifacts
    {
        get
        {
            if (HasTrainedModel) yield return ("训练权重 best.pt", BestPt);
            if (LastPt.Length > 0) yield return ("最后权重 last.pt", LastPt);
            if (BestOnnx.Length > 0) yield return ("导出模型 best.onnx", BestOnnx);
            if (InferYaml.Length > 0) yield return ("推理配置 " + System.IO.Path.GetFileName(InferYaml), InferYaml);
        }
    }
}
