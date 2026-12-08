using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace WWYoloSuite;

/// <summary>
/// 右侧「标签」面板中的一行：对应一个类别。
/// 勾选框控制该类别的标注框是否在画布上显示，行文字颜色与画布上的框颜色一致。
/// </summary>
internal sealed class LabelPanelItem : INotifyPropertyChanged
{
    private bool? _isChecked = true;
    private int _count;

    public LabelPanelItem(string name, Color color)
    {
        Name = name;
        Color = color;

        Swatch = FrozenBrush(color);
        TextBrush = FrozenBrush(Darken(color));
        RowBackground = FrozenBrush(Color.FromArgb(38, color.R, color.G, color.B));
    }

    /// <summary>类别名。</summary>
    public string Name { get; }

    /// <summary>类别颜色。</summary>
    public Color Color { get; }

    /// <summary>
    /// 当前图片上该类别的框数量（右侧「标签」面板右侧显示的数字）。
    /// </summary>
    public int Count
    {
        get => _count;
        set
        {
            if (_count == value) return;
            _count = value;
            OnPropertyChanged();
        }
    }

    /// <summary>实心色块。</summary>
    public Brush Swatch { get; }

    /// <summary>行文字颜色（比类别色更深，保证可读）。</summary>
    public Brush TextBrush { get; }

    /// <summary>行背景色（类别色的淡色版本）。</summary>
    public Brush RowBackground { get; }

    /// <summary>
    /// 勾选状态：true=全部显示，false=全部隐藏，null=部分显示（三态）。
    /// 这里只负责显示状态，真正的显隐由 CheckBox 的 Click 事件统一决定，
    /// 否则三态复选框点击时循环到半选会导致行为不确定。
    /// </summary>
    public bool? IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            OnPropertyChanged(nameof(IsChecked));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static Brush FrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    /// <summary>把颜色稍微压暗，用作文字颜色。</summary>
    private static Color Darken(Color c)
        => Color.FromRgb((byte)(c.R * 0.85), (byte)(c.G * 0.85), (byte)(c.B * 0.85));
}

/// <summary>
/// 右侧「对象」面板中的一行：对应当前图片上的一个标注框。
/// 勾选框控制该框是否显示，文字为框的类别名。
/// </summary>
internal sealed class ObjectPanelItem : INotifyPropertyChanged
{
    private bool _isChecked = true;
    private bool _isDimmed;

    public ObjectPanelItem(AnnotationShape shape, Color color)
    {
        Shape = shape;
        Color = color;

        Swatch = FrozenBrush(color);
        TextBrush = FrozenBrush(Darken(color));
        RowBackground = FrozenBrush(Color.FromArgb(38, color.R, color.G, color.B));
    }

    /// <summary>对应的标注框。</summary>
    public AnnotationShape Shape { get; }

    /// <summary>类别颜色。</summary>
    public Color Color { get; }

    /// <summary>实心色块。</summary>
    public Brush Swatch { get; }

    /// <summary>文字颜色。</summary>
    public Brush TextBrush { get; }

    /// <summary>行背景色。</summary>
    public Brush RowBackground { get; }

    /// <summary>显示名：类别名。</summary>
    public string Name => Shape.Label;

    /// <summary>
    /// 坐标文本：形如 (100, 200, 120, 300)，对应参考图右侧「对象」面板里显示的四个数字。
    /// </summary>
    public string CoordinateText =>
        $"({Shape.X:F0}, {Shape.Y:F0}, {Shape.Width:F0}, {Shape.Height:F0})";

    /// <summary>提示信息：类别与位置尺寸。</summary>
    public string Detail =>
        $"{Shape.Label}    {Shape.Width:F0}×{Shape.Height:F0}    位于 ({Shape.X:F0}, {Shape.Y:F0})";

    /// <summary>
    /// 是否显示该标注框。
    /// 只负责显示状态，真正的显隐由 CheckBox 的 Click 事件决定。
    /// </summary>
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            OnPropertyChanged(nameof(IsChecked));
        }
    }

    /// <summary>所属类别被隐藏时置灰。</summary>
    public bool IsDimmed
    {
        get => _isDimmed;
        set
        {
            if (_isDimmed == value) return;
            _isDimmed = value;
            OnPropertyChanged(nameof(IsDimmed));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static Brush FrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Color Darken(Color c)
        => Color.FromRgb((byte)(c.R * 0.72), (byte)(c.G * 0.72), (byte)(c.B * 0.72));
}
