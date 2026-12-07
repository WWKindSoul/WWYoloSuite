using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace WWYoloSuite;

/// <summary>
/// 「请选择类」对话框：画完标注框后弹出，让用户指定该框属于哪个类别。
/// 顶部输入框既可过滤已有类别；若输入的名称不在列表中，确定时会自动新建该类别。
/// </summary>
public partial class ClassSelectWindow : Window
{
    private readonly LabelManager _manager;
    private readonly ObservableCollection<LabelItem> _items = new();

    /// <summary>用户选定的类别名（关闭时通过 <see cref="SelectedLabel"/> 传出）。</summary>
    public string SelectedLabel { get; private set; } = "";

    /// <summary>用户是否显式点选了列表中的某一项（点选后优先于输入框内容）。</summary>
    private bool _pickedFromList;

    /// <summary>刷新列表期间抑制「用户点选」标记（程序化选中不算用户操作）。</summary>
    private bool _refreshing;

    public ClassSelectWindow(LabelManager manager, string preselect)
    {
        _manager = manager;
        SelectedLabel = preselect;

        InitializeComponent();
        ClassListBox.ItemsSource = _items;
        RefreshList();

        // 搜索框保持为空以显示全部类别，当前类别在列表中高亮
        Loaded += (s, e) => FilterTextBox.Focus();
    }

    private void RefreshList()
    {
        string filter = FilterTextBox.Text.Trim();
        string selected = (ClassListBox.SelectedItem as LabelItem)?.Name ?? SelectedLabel;

        _refreshing = true;
        try
        {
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
                    ClassListBox.SelectedItem = target;
                    ClassListBox.ScrollIntoView(target);
                }
            }
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>列表项被点选：记住用户显式选中了某一项。</summary>
    private void ClassListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing) return;
        if (ClassListBox.SelectedItem is LabelItem) _pickedFromList = true;
    }

    private void FilterTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // 用户开始输入 → 视为「在搜索/输入新名称」，取消列表点选优先
        _pickedFromList = false;
        RefreshList();
    }

    private void FilterTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Confirm();
    }

    private void ClassListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ClassListBox.SelectedItem is not LabelItem) return;
        Confirm();
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        Confirm();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    /// <summary>确定：优先使用与输入框完全一致的列表项；否则把输入框内容当作新类别创建。</summary>
    private void Confirm()
    {
        string typed = FilterTextBox.Text.Trim();
        var current = ClassListBox.SelectedItem as LabelItem;

        // 情况1：用户显式点选了列表项 → 用列表项
        if (_pickedFromList && current != null && current.Name.Length > 0)
        {
            SelectedLabel = current.Name;
            DialogResult = true;
            Close();
            return;
        }

        // 情况2：输入框内容与高亮项完全一致 → 用它（此时多半是想直接确定已有类别）
        if (current != null && typed.Length > 0 &&
            string.Equals(current.Name, typed, StringComparison.Ordinal))
        {
            SelectedLabel = current.Name;
            DialogResult = true;
            Close();
            return;
        }

        // 情况3：只有输入内容
        if (typed.Length > 0)
        {
            // 已存在同名类别 → 直接用
            if (_manager.Contains(typed))
            {
                SelectedLabel = typed;
                DialogResult = true;
                Close();
                return;
            }

            // 不存在 → 自动登记为新类别
            int index = _manager.Add(typed);
            if (index < 0)
            {
                MessageBox.Show("无法添加类别「" + typed + "」。", "提示",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            SelectedLabel = typed;
            DialogResult = true;
            Close();
            return;
        }

        // 情况4：什么都没选也没输入
        if (current != null && current.Name.Length > 0)
        {
            SelectedLabel = current.Name;
            DialogResult = true;
            Close();
            return;
        }

        MessageBox.Show("请选择一个类别，或在输入框中输入新的类别名称。", "提示",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
