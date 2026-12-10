using System.Text.Json.Serialization;
using System.Windows.Media;

namespace WWYoloSuite;

/// <summary>
/// 验证错例（M2.4）：worker 对验证集做 IoU 匹配后产出的漏检 / 误检 / 分类错误 / 定位偏差条目。
/// 缩略图不参与 JSON 反序列化，由评估窗加载图片后回填。
/// </summary>
public sealed class TrainingErrorCase
{
    /// <summary>错例图片绝对路径（验证集）。</summary>
    public string? ImagePath { get; set; }

    /// <summary>图片文件名。</summary>
    public string? ImageName { get; set; }

    /// <summary>错误类型：漏检 / 误检 / 分类错误 / 定位偏差。</summary>
    public string? ErrorType { get; set; }

    /// <summary>涉及类别名（预测或 GT 的主类别）。</summary>
    public string? ClassName { get; set; }

    /// <summary>预测类别名（误检 / 分类错误时有值）。</summary>
    public string? PredClassName { get; set; }

    /// <summary>真实类别名（漏检 / 分类错误时有值）。</summary>
    public string? GtClassName { get; set; }

    /// <summary>预测置信度（0–1）；漏检为 null。</summary>
    public double? Confidence { get; set; }

    /// <summary>匹配 IoU（分类错误 / 定位偏差时有值）。</summary>
    public double? IoU { get; set; }

    /// <summary>IoU 口径：box（水平框）/ mask（seg 多边形栅格）/ obb（旋转框）；缺省按 box。</summary>
    public string? IoUType { get; set; }

    /// <summary>表格「真实类别」显示文本：误检无 GT 时明确提示为多报，其余缺失显示 —。</summary>
    [JsonIgnore]
    public string GtDisplay =>
        !string.IsNullOrWhiteSpace(GtClassName) ? GtClassName!
        : ErrorType == "误检" ? "无匹配标注（多报）" : "—";

    /// <summary>表格「预测类别」显示文本：漏检无预测时显示 —。</summary>
    [JsonIgnore]
    public string PredDisplay =>
        !string.IsNullOrWhiteSpace(PredClassName) ? PredClassName! : "—";

    /// <summary>表格「IoU」列显示文本：数值后附匹配口径（Mask/OBB/框）；无 IoU 显示 —。</summary>
    [JsonIgnore]
    public string IoUDisplay
    {
        get
        {
            if (!IoU.HasValue) return "—";
            string tag = IoUType switch
            {
                "mask" => "Mask",
                "obb" => "OBB",
                _ => "框"
            };
            return $"{IoU.Value:0.000} ({tag})";
        }
    }

    /// <summary>GT 框 xyxy 像素坐标。</summary>
    public double[]? GtBox { get; set; }

    /// <summary>预测框 xyxy 像素坐标。</summary>
    public double[]? PredBox { get; set; }

    /// <summary>几何类型：rect（水平框）/ polygon（seg 多边形或 obb 四点）；缺省按 rect 处理。</summary>
    public string? GeometryType { get; set; }

    /// <summary>预测多边形/旋转框顶点（像素坐标，每点 [x,y]）；为空时回退 <see cref="PredBox"/> 矩形。</summary>
    public double[][]? PredPolygon { get; set; }

    /// <summary>GT 多边形/旋转框顶点（像素坐标，每点 [x,y]）；为空时回退 <see cref="GtBox"/> 矩形。</summary>
    public double[][]? GtPolygon { get; set; }

    public int ImageWidth { get; set; }

    public int ImageHeight { get; set; }

    /// <summary>列表缩略图（UI 加载，不序列化）。</summary>
    [JsonIgnore]
    public ImageSource? Thumbnail { get; set; }
}
