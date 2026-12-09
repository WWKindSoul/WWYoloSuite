using System.IO;
using System.Text.Json;

namespace WWYoloSuite;

/// <summary>用户设置（保存在本地应用数据目录）。</summary>
internal sealed class AppSettings
{
    public string Directory { get; set; } = "";
    public int IntervalSeconds { get; set; } = 5;

    /// <summary>截图快捷键，序列化为 Ctrl+Alt+E 形式；为空表示使用默认 Alt+E。</summary>
    public string Hotkey { get; set; } = "";

    /// <summary>标注画布是否以半透明填充显示所有形状（M6.1，默认开启）。</summary>
    public bool AnnotationShowMasks { get; set; } = true;

    /// <summary>标注画布是否在形状内部显示模型置信度（M6.1，默认开启）。</summary>
    public bool AnnotationShowScores { get; set; } = true;

    // ---- M9 画布调整浮层（参考 X-AnyLabeling canvas_adjustment）----
    /// <summary>标注填充相对默认浓度的比例（0..1，默认 1，即不额外缩放）。</summary>
    public double CanvasFillOpacity { get; set; } = 1.0;

    /// <summary>底层图片亮度（50=中性，范围 0..150，factor=v/50）。</summary>
    public int CanvasBrightness { get; set; } = 50;

    /// <summary>底层图片对比度（50=中性，范围 0..150）。</summary>
    public int CanvasContrast { get; set; } = 50;

    /// <summary>图像网格不透明度（0=关闭，范围 0..100）。</summary>
    public int GridOpacity { get; set; }

    /// <summary>图像网格间距（图像像素，20..200）。</summary>
    public int GridSpacing { get; set; } = 50;

    /// <summary>图像网格颜色（十六进制，如 #FFFFFF）。</summary>
    public string GridColor { get; set; } = "#FFFFFF";

    /// <summary>图像网格是否显示坐标标签。</summary>
    public bool GridShowLabels { get; set; }

    /// <summary>画布调整浮层是否折叠为左下角小胶囊。</summary>
    public bool AdjustmentPanelCollapsed { get; set; }

    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WWYoloSuite",
        "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath));
                if (settings != null) return settings;
            }
        }
        catch (Exception ex)
        {
            // 设置损坏时使用默认值
            App.LogError("AppSettings.Load", ex);
        }

        return new AppSettings
        {
            Directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "WWYoloSuite")
        };
    }

    public void Save()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this));
        }
        catch (Exception ex)
        {
            // 保存失败不影响截图功能
            App.LogError("AppSettings.Save", ex);
        }
    }
}
