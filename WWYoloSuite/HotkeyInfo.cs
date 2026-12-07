using System.Windows.Input;

namespace WWYoloSuite;

/// <summary>
/// 全局快捷键：修饰键（Ctrl/Alt/Shift/Win）+ 主键。
/// 负责与 Win32 互操作参数、显示文本和持久化字符串之间的转换。
/// </summary>
public sealed class HotkeyInfo
{
    public bool Ctrl { get; set; }
    public bool Alt { get; set; }
    public bool Shift { get; set; }
    public bool Win { get; set; }

    /// <summary>主键，<see cref="Key.None"/> 表示未设置快捷键。</summary>
    public Key Key { get; set; } = Key.None;

    /// <summary>默认快捷键：Alt+E。</summary>
    public static HotkeyInfo Default => new() { Alt = true, Key = Key.E };

    /// <summary>是否带有修饰键（纯主键会抢占普通按键，通常不允许）。</summary>
    public bool HasModifier => Ctrl || Alt || Shift || Win;

    /// <summary>Win32 热键修饰键标志。</summary>
    public uint ModifierFlags
    {
        get
        {
            uint flags = 0;
            if (Alt) flags |= 0x0001;   // MOD_ALT
            if (Ctrl) flags |= 0x0002;  // MOD_CONTROL
            if (Shift) flags |= 0x0004; // MOD_SHIFT
            if (Win) flags |= 0x0008;   // MOD_WIN
            return flags;
        }
    }

    /// <summary>Win32 虚拟键码。</summary>
    public uint VirtualKey => Key == Key.None ? 0u : (uint)KeyInterop.VirtualKeyFromKey(Key);

    /// <summary>是否是可以直接使用的快捷键组合。</summary>
    public bool IsValid =>
        Key != Key.None && (HasModifier || (Key >= Key.F1 && Key <= Key.F24));

    /// <summary>展示文本，例如 Alt+E。</summary>
    public string Display
    {
        get
        {
            if (Key == Key.None) return "未设置";
            return string.Join("+", ModifierParts().Append(KeyText(Key)));
        }
    }

    /// <summary>展示文本（大写修饰键），例如 ALT+E。</summary>
    public string DisplayUpper
    {
        get
        {
            if (Key == Key.None) return "未设置";
            var parts = new List<string>();
            if (Ctrl) parts.Add("CTRL");
            if (Alt) parts.Add("ALT");
            if (Shift) parts.Add("SHIFT");
            if (Win) parts.Add("WIN");
            parts.Add(KeyText(Key).ToUpperInvariant());
            return string.Join("+", parts);
        }
    }

    /// <summary>序列化为可保存的字符串，例如 Ctrl+Alt+E；未设置时为 None。</summary>
    public string Serialize()
    {
        if (Key == Key.None) return "None";
        return string.Join("+", ModifierParts().Append(KeyName(Key)));
    }

    public HotkeyInfo Clone() => new()
    {
        Ctrl = Ctrl,
        Alt = Alt,
        Shift = Shift,
        Win = Win,
        Key = Key
    };

    /// <summary>解析持久化字符串；解析失败时返回 null。</summary>
    public static HotkeyInfo? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        // "None" 表示用户明确清除了快捷键
        if (text.Trim().Equals("None", StringComparison.OrdinalIgnoreCase))
            return new HotkeyInfo();

        var result = new HotkeyInfo();
        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string part in parts)
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    result.Ctrl = true;
                    continue;
                case "alt":
                    result.Alt = true;
                    continue;
                case "shift":
                    result.Shift = true;
                    continue;
                case "win":
                case "windows":
                    result.Win = true;
                    continue;
            }

            Key key = ParseKey(part);
            if (key == Key.None) return null;
            result.Key = key;
        }

        return result.Key == Key.None ? null : result;
    }

    /// <summary>是否为纯修饰键（按下时还没有确定主键）。</summary>
    public static bool IsModifierKey(Key key) => key
        is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
        or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin
        or Key.System or Key.None;

    private IEnumerable<string> ModifierParts()
    {
        if (Ctrl) yield return "Ctrl";
        if (Alt) yield return "Alt";
        if (Shift) yield return "Shift";
        if (Win) yield return "Win";
    }

    /// <summary>主键的可读写法（数字键显示为数字）。</summary>
    public static string KeyText(Key key)
    {
        if (key >= Key.D0 && key <= Key.D9)
            return ((char)('0' + (key - Key.D0))).ToString();

        return key.ToString();
    }

    private static string KeyName(Key key) => KeyText(key);

    private static Key ParseKey(string text)
    {
        if (text.Length == 1)
        {
            char c = char.ToUpperInvariant(text[0]);
            if (c >= '0' && c <= '9') return Key.D0 + (c - '0');
            if (c >= 'A' && c <= 'Z') return Key.A + (c - 'A');
        }

        return Enum.TryParse<Key>(text, true, out Key key) ? key : Key.None;
    }
}
