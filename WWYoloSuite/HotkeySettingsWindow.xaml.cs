using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace WWYoloSuite;

/// <summary>快捷键设置对话框：点击输入框后直接按下组合键完成录入。</summary>
public partial class HotkeySettingsWindow : Window
{
    private HotkeyInfo _hotkey;

    /// <summary>用户确认后的快捷键。</summary>
    public HotkeyInfo? SelectedHotkey { get; private set; }

    public HotkeySettingsWindow(HotkeyInfo current)
    {
        InitializeComponent();
        _hotkey = current.Clone();
        UpdateDisplay();

        // 打开即聚焦输入框，用户可直接按下组合键
        Loaded += (_, _) => CaptureBox.Focus();
    }

    private void CaptureBox_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 点击输入框后捕获键盘焦点，便于直接按下组合键
        CaptureBox.Focus();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Esc 交给取消按钮处理
        if (e.Key == Key.Escape) return;

        // Delete / 退格：清除快捷键
        if (e.Key == Key.Delete || e.Key == Key.Back)
        {
            e.Handled = true;
            _hotkey = new HotkeyInfo();
            UpdateDisplay();
            return;
        }

        // Tab / 回车 / 空格保留给焦点切换和默认按钮
        if (e.Key is Key.Tab or Key.Enter or Key.Return or Key.Space) return;

        // 纯修饰键按下时先不记录主键
        if (HotkeyInfo.IsModifierKey(e.Key)) return;

        var modifiers = Keyboard.Modifiers;
        bool hasModifier =
            modifiers.HasFlag(ModifierKeys.Control) ||
            modifiers.HasFlag(ModifierKeys.Alt) ||
            modifiers.HasFlag(ModifierKeys.Shift) ||
            modifiers.HasFlag(ModifierKeys.Windows);

        // 只有在输入框内，或按住修饰键时才录制，避免抢走按钮的常规操作
        if (!CaptureBox.IsKeyboardFocusWithin && !hasModifier) return;

        e.Handled = true;

        _hotkey = new HotkeyInfo
        {
            Ctrl = modifiers.HasFlag(ModifierKeys.Control),
            Alt = modifiers.HasFlag(ModifierKeys.Alt),
            Shift = modifiers.HasFlag(ModifierKeys.Shift),
            Win = modifiers.HasFlag(ModifierKeys.Windows),
            Key = e.Key
        };

        UpdateDisplay();
    }

    private void UpdateDisplay()
    {
        CurrentHotkeyText.Text = _hotkey.Display;
        HotkeyTextBlock.Text = _hotkey.Key == Key.None
            ? "点击此处后按下组合键"
            : _hotkey.Display;
        HotkeyTextBlock.Foreground = _hotkey.IsValid ? Brushes.Black : Brushes.Firebrick;
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        _hotkey = HotkeyInfo.Default;
        UpdateDisplay();
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (_hotkey.Key != Key.None && !_hotkey.IsValid)
        {
            MessageBox.Show("快捷键需要包含 Ctrl / Alt / Shift / Win 中的至少一个修饰键。",
                "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SelectedHotkey = _hotkey;
        DialogResult = true;
    }
}
