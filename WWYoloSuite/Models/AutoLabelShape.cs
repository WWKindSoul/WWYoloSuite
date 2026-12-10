using System.Text.Json;

namespace WWYoloSuite;

/// <summary>
/// 自动标注推理返回的单个形状（坐标均为图片原始像素）。
/// Kind=rect 时使用 X/Y/Width/Height；polygon/rotation 时使用 Points（像素顶点），
/// 同时附带 X/Y/Width/Height 外接框，作为兜底与结果摘要。
/// </summary>
internal sealed class AutoLabelShape
{
    /// <summary>类别名（模型 names 映射后的标签）。</summary>
    public string Label { get; set; } = "";

    /// <summary>置信度（0~1）。</summary>
    public double Score { get; set; }

    /// <summary>外接框左上角 X（像素）。</summary>
    public double X { get; set; }

    /// <summary>外接框左上角 Y（像素）。</summary>
    public double Y { get; set; }

    /// <summary>外接框宽度（像素）。</summary>
    public double Width { get; set; }

    /// <summary>外接框高度（像素）。</summary>
    public double Height { get; set; }

    /// <summary>几何类型：rect（轴对齐矩形）/ polygon（分割轮廓）/ rotation（旋转框）。</summary>
    public string Kind { get; set; } = "rect";

    /// <summary>多边形/旋转框顶点（每个元素为 [x, y]）；rect 为 null。</summary>
    public List<List<double>>? Points { get; set; }

    /// <summary>
    /// 从 Python 事件的单个 shape JSON 解析。缺字段或类型不符时按默认值处理；
    /// points 仅保留至少含 2 个数值坐标的顶点，整体非法时为 null。
    /// </summary>
    public static AutoLabelShape FromJson(JsonElement s)
    {
        static double Num(JsonElement parent, string name) =>
            parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
                ? v.GetDouble()
                : 0;

        var shape = new AutoLabelShape
        {
            Label = s.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String
                ? l.GetString() ?? ""
                : "",
            Score = Num(s, "score"),
            X = Num(s, "x"),
            Y = Num(s, "y"),
            Width = Num(s, "w"),
            Height = Num(s, "h"),
            Kind = s.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String
                ? k.GetString() ?? "rect"
                : "rect",
        };

        if (s.TryGetProperty("points", out var pts) && pts.ValueKind == JsonValueKind.Array)
        {
            var points = new List<List<double>>();
            foreach (var p in pts.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Array) continue;
                var xy = new List<double>();
                foreach (var v in p.EnumerateArray())
                {
                    if (v.ValueKind == JsonValueKind.Number)
                        xy.Add(v.GetDouble());
                }
                if (xy.Count >= 2)
                    points.Add(xy);
            }
            if (points.Count > 0)
                shape.Points = points;
        }

        return shape;
    }
}
