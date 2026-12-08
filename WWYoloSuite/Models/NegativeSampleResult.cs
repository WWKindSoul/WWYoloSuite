using System.Text.Json.Serialization;
using System.Windows.Media;

namespace WWYoloSuite;

/// <summary>
/// M2.5 无目标样本误报测试结果：best.pt 在一个「确认无目标」的图片目录上推理，
/// 所有预测框都视为误报（FP），用于收集负样本。由 _wwyolo_negative_worker.py 写出 negative_result.json。
/// </summary>
public sealed class NegativeTestResult
{
    /// <summary>测试是否成功完成。</summary>
    public bool Ok { get; set; }

    /// <summary>失败时的错误信息（含 Python traceback 尾部）。</summary>
    public string? Error { get; set; }

    /// <summary>实际使用的模型路径（best.pt 优先，回退 best.onnx）。</summary>
    public string? ModelPath { get; set; }

    /// <summary>被测试的无目标图片目录。</summary>
    public string? SourceDir { get; set; }

    /// <summary>推理使用的置信度阈值。</summary>
    public double Conf { get; set; }

    /// <summary>参与测试的图片总数。</summary>
    public int TotalImages { get; set; }

    /// <summary>误报框总数（无 GT，所有预测均计为误报）。</summary>
    public int TotalFalsePositives { get; set; }

    /// <summary>逐图误报明细。</summary>
    public List<NegativeImageCase> Images { get; set; } = new();
}

/// <summary>单张无目标图片的误报明细（评估窗 DataGrid 绑定）。</summary>
public sealed class NegativeImageCase
{
    /// <summary>图片绝对路径。</summary>
    public string ImagePath { get; set; } = "";

    /// <summary>图片文件名。</summary>
    public string ImageName { get; set; } = "";

    /// <summary>该图误报框数量。</summary>
    public int FalsePositiveCount { get; set; }

    /// <summary>该图最高误报置信度。</summary>
    public double? MaxConfidence { get; set; }

    /// <summary>误报类别摘要，如「豌豆子弹×3；僵尸×1」。</summary>
    public string ClassSummary { get; set; } = "";

    /// <summary>误报框明细（类别/置信度/坐标）。</summary>
    public List<NegativeBox> Boxes { get; set; } = new();

    /// <summary>列表缩略图（仅 UI，不序列化）。</summary>
    [JsonIgnore]
    public ImageSource? Thumbnail { get; set; }
}

/// <summary>单个误报框。</summary>
public sealed class NegativeBox
{
    public string ClassName { get; set; } = "";
    public double Confidence { get; set; }
    public double X1 { get; set; }
    public double Y1 { get; set; }
    public double X2 { get; set; }
    public double Y2 { get; set; }
}

/// <summary>负样本导入清单中的一条记录（工作区 negative_imported.json）。</summary>
public sealed class NegativeImportRecord
{
    /// <summary>源图片绝对路径（误报测试目录中的原图）。</summary>
    public string SourcePath { get; set; } = "";

    /// <summary>复制到工作区 images/ 后的图片路径。</summary>
    public string ImportedImagePath { get; set; } = "";

    /// <summary>写入的空 Labelme JSON 路径。</summary>
    public string ImportedJsonPath { get; set; } = "";

    /// <summary>写入的空 YOLO txt 路径。</summary>
    public string ImportedLabelPath { get; set; } = "";

    /// <summary>导入时间。</summary>
    public string ImportedAt { get; set; } = "";

    /// <summary>来源训练 run 目录（可追溯）。</summary>
    public string? SourceRunDir { get; set; }

    /// <summary>导入时该图的误报框数。</summary>
    public int FalsePositiveCount { get; set; }

    /// <summary>导入时该图的最高误报置信度。</summary>
    public double? MaxConfidence { get; set; }

    /// <summary>导入时的误报类别摘要。</summary>
    public string ClassSummary { get; set; } = "";
}

/// <summary>负样本导入清单（每个标注工作区一份 negative_imported.json）。</summary>
public sealed class NegativeImportManifest
{
    public string WorkspaceRoot { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public List<NegativeImportRecord> Records { get; set; } = new();
}

/// <summary>导入 / 撤销操作的对外结果（主窗桥接返回给评估窗）。</summary>
public sealed class NegativeImportOutcome
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public string? WorkspaceRoot { get; set; }
    public int ImportedCount { get; set; }
    public int SkippedCount { get; set; }
    public int UndoneCount { get; set; }
    public string Message { get; set; } = "";
}
