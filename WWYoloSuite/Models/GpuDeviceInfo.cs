namespace WWYoloSuite;

/// <summary>
/// 一张被探测到的显卡信息。
/// </summary>
public class GpuDeviceInfo
{
    /// <summary>CUDA 设备序号（0 起）。</summary>
    public int Index { get; set; }

    /// <summary>显卡型号，如「NVIDIA GeForce RTX 3050 Laptop GPU」。</summary>
    public string Name { get; set; } = "";

    /// <summary>是否可用（PyTorch 能在该卡上完成张量运算）。</summary>
    public bool Available { get; set; }

    /// <summary>不可用时的原因（异常信息）。</summary>
    public string? Error { get; set; }

    /// <summary>显存大小（MB），未知为 0。</summary>
    public int MemoryMB { get; set; }

    /// <summary>NVIDIA 驱动版本，来自 nvidia-smi。</summary>
    public string DriverVersion { get; set; } = "";

    /// <summary>显存的人类可读文本，如「4.0 GB」。</summary>
    public string MemoryText =>
        MemoryMB > 0 ? $"{MemoryMB / 1024.0:F1} GB" : "";

    /// <summary>复选框上显示的文本，如「GPU 0: NVIDIA GeForce RTX 3050 Laptop GPU (4.0 GB)」。</summary>
    public string DisplayName
    {
        get
        {
            string text = $"GPU {Index}: {Name}";
            if (MemoryText.Length > 0) text += $" ({MemoryText})";
            return text;
        }
    }
}
