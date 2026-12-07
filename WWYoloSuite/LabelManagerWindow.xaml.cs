using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WWYoloSuite;

/// <summary>标签列表项（视图模型）。</summary>
internal sealed class LabelItem
{
    public string Name { get; init; } = "";
    public Brush Brush { get; init; } = Brushes.Transparent;
}

/// <summary>
/// 标签管理窗口：列出全部标签，支持新增、重命名、删除。
/// 双击某个标签即把它设为「当前标签」（用于随后绘制的新标注框）。
/// </summary>
public partial class LabelManagerWindow : Window
{
    private readonly LabelManager _manager;
    private readonly ObservableCollection<LabelItem> _items = new();

    /// <summary>用户选定的当前标签（关闭时通过 <see cref="SelectedLabel"/> 传出）。</summary>
    public string SelectedLabel { get; private set; } = "";

    /// <summary>本次删除操作中被删掉的标签列表（供调用方清理磁盘标注）。</summary>
    public List<string> DeletedLabels { get; } = new();

    public LabelManagerWindow(LabelManager manager, string currentLabel)
    {
        _manager = manager;
        SelectedLabel = currentLabel;

        InitializeComponent();
        LabelListBox.ItemsSource = _items;
        RefreshList();
    }

    private void RefreshList()
    {
        string filter = SearchTextBox.Text.Trim();
        string selected = (LabelListBox.SelectedItem as LabelItem)?.Name ?? SelectedLabel;

        _items.Clear();
        foreach (string label in _manager.Labels)
        {
            if (filter.Length > 0 && !label.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;

            _items.Add(new LabelItem
            {
                Name = label,
                Brush = _manager.GetBrush(label)
            });
        }

        // 尽量保持原先选中项
        if (selected.Length > 0)
        {
            var target = _items.FirstOrDefault(i => string.Equals(i.Name, selected, StringComparison.Ordinal));
            if (target != null)
            {
                LabelListBox.SelectedItem = target;
                LabelListBox.ScrollIntoView(target);
            }
        }
    }

    private void SearchTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        RefreshList();
    }

    private void NewLabelTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        AddButton_Click(sender, e);
    }

    private void AddButton_Click(object sender, RoutedEventArgs e)
    {
        string label = NewLabelTextBox.Text.Trim();
        if (label.Length == 0) return;

        int index = _manager.Add(label);
        NewLabelTextBox.Clear();

        SelectedLabel = label;
        RefreshList();

        var target = _items.FirstOrDefault(i => string.Equals(i.Name, label, StringComparison.Ordinal));
        if (target != null)
        {
            LabelListBox.SelectedItem = target;
            LabelListBox.ScrollIntoView(target);
        }

        StatusTextBlock.Text = index >= 0 ? $"已添加标签「{label}」" : "标签已存在";
    }

    private void LabelListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LabelListBox.SelectedItem is not LabelItem item) return;

        SelectedLabel = item.Name;
        StatusTextBlock.Text = $"当前标签：{item.Name}（在图片上拖拽即可绘制）";
    }

    private void RenameButton_Click(object sender, RoutedEventArgs e)
    {
        if (LabelListBox.SelectedItem is not LabelItem item) return;

        string input = $"重命名「{item.Name}」为：";
        string? newName = ShowInputDialog("重命名标签", input, item.Name);
        if (string.IsNullOrWhiteSpace(newName)) return;

        if (!_manager.Rename(item.Name, newName.Trim()))
        {
            MessageBox.Show("重命名失败：名称为空或已存在同名标签。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (string.Equals(SelectedLabel, item.Name, StringComparison.Ordinal))
            SelectedLabel = newName.Trim();

        RefreshList();
        StatusTextBlock.Text = $"已重命名为「{newName.Trim()}」";
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (LabelListBox.SelectedItem is not LabelItem item) return;

        if (MessageBox.Show($"确定删除标签「{item.Name}」？\n这会同时从所有已标注文件中移除该标签的框。", "确认",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        _manager.Remove(item.Name);
        DeletedLabels.Add(item.Name);
        if (string.Equals(SelectedLabel, item.Name, StringComparison.Ordinal))
            SelectedLabel = "";

        RefreshList();
        StatusTextBlock.Text = $"已删除标签「{item.Name}」（保存后将同步清理磁盘标注）";
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    /// <summary>简单的文本输入对话框。</summary>
    private string? ShowInputDialog(string title, string prompt, string initial)
    {
        var win = new Window
        {
            Title = title,
            Width = 340,
            Height = 150,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Background = System.Windows.Media.Brushes.White
        };

        var input = new System.Windows.Controls.TextBox
        {
            Text = initial,
            Margin = new Thickness(12, 6, 12, 12),
            Padding = new Thickness(4, 0, 4, 0),
            VerticalContentAlignment = VerticalAlignment.Center
        };

        var ok = new System.Windows.Controls.Button { Content = "确定", Width = 70, Height = 26, IsDefault = true };
        var cancel = new System.Windows.Controls.Button { Content = "取消", Width = 70, Height = 26, IsCancel = true };

        ok.Click += (s, e) => { win.DialogResult = true; };
        cancel.Click += (s, e) => { win.DialogResult = false; };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(12, 0, 12, 12) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var grid = new System.Windows.Controls.Grid { Margin = new Thickness(12, 12, 12, 0) };
        grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = GridLength.Auto });

        var text = new System.Windows.Controls.TextBlock { Text = prompt, Margin = new Thickness(12, 12, 12, 6) };
        System.Windows.Controls.Grid.SetRow(text, 0);
        System.Windows.Controls.Grid.SetRow(input, 1);
        System.Windows.Controls.Grid.SetRow(buttons, 2);
        grid.Children.Add(text);
        grid.Children.Add(input);
        grid.Children.Add(buttons);

        win.Content = grid;
        win.Loaded += (s, e) => { input.SelectAll(); input.Focus(); };

        return win.ShowDialog() == true ? input.Text : null;
    }
}
