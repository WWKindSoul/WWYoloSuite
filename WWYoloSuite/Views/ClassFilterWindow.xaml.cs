using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace WWYoloSuite;

/// <summary>
/// 「标签过滤」对话框：从自动标注模型的类别列表中多选需要保留的类别。
/// 勾选的类别会作为推理时的过滤条件，未勾选的类别结果将被丢弃。
/// </summary>
public partial class ClassFilterWindow : Window
{
    /// <summary>列表项：类别名 + 是否保留。</summary>
    private sealed class FilterItem : System.ComponentModel.INotifyPropertyChanged
    {
        private bool _isChecked;

        public string Name { get; set; } = "";

        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked == value) return;
                _isChecked = value;
                PropertyChanged?.Invoke(this,
                    new System.ComponentModel.PropertyChangedEventArgs(nameof(IsChecked)));
            }
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly ObservableCollection<FilterItem> _items = new();

    /// <summary>用户勾选保留的类别集合（关闭时通过 <see cref="SelectedClasses"/> 传出）。</summary>
    public HashSet<string> SelectedClasses { get; } = new(StringComparer.Ordinal);

    /// <summary>对话框标题下方的说明文字。</summary>
    public string HintText { get; set; } = "勾选需要保留的类别，未勾选的类别结果将被丢弃。";

    public ClassFilterWindow(IEnumerable<string> classes, IEnumerable<string>? preselected = null)
    {
        InitializeComponent();

        var keep = preselected != null
            ? new HashSet<string>(preselected, StringComparer.Ordinal)
            : null;

        foreach (string name in classes)
        {
            string trimmed = name.Trim();
            if (trimmed.Length == 0) continue;
            _items.Add(new FilterItem
            {
                Name = trimmed,
                // 未指定预选时默认全选（与 X-AnyLabeling 一致：不过滤）
                IsChecked = keep == null || keep.Contains(trimmed)
            });
        }

        ClassListBox.ItemsSource = _items;
        HintTextBlock.Text = HintText;
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _items) item.IsChecked = true;
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _items) item.IsChecked = false;
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        SelectedClasses.Clear();
        foreach (var item in _items)
        {
            if (item.IsChecked) SelectedClasses.Add(item.Name);
        }

        DialogResult = true;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
