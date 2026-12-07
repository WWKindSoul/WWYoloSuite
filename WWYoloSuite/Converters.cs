using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace WWYoloSuite;

/// <summary>
/// 布尔值转不透明度：true（置灰）→ 0.4，false（正常）→ 1.0。
/// 用于「对象」面板中所属类别被隐藏时的行置灰效果。
/// </summary>
public sealed class BoolToOpacityConverter : IValueConverter
{
    /// <summary>置灰时的不透明度。</summary>
    public double DimOpacity { get; set; } = 0.4;

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        // value 为 true 表示「已置灰」
        bool dimmed = value is bool b && b;
        return dimmed ? DimOpacity : 1.0;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}
