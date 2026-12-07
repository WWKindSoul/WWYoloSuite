using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WWYoloSuite;

/// <summary>
/// 右侧「标签 / 对象」面板：
///   标签 —— 列出全部类别，勾选框控制该类别的标注框是否在画布上显示；
///   对象 —— 列出当前图片的全部标注框，勾选框控制该框是否显示，点击行可选中该框。
/// 交互与 X-AnyLabeling 的标签列表 / 对象列表一致。
/// </summary>
public partial class MainWindow
{
    /// <summary>「标签」面板的数据源。</summary>
    private readonly ObservableCollection<LabelPanelItem> _labelPanelItems = new();

    /// <summary>「对象」面板的数据源。</summary>
    private readonly ObservableCollection<ObjectPanelItem> _objectPanelItems = new();

    /// <summary>面板事件抑制标志：批量刷新时避免触发递归的渲染。</summary>
    private bool _suppressPanelEvents;

    /// <summary>画布选中态与「对象」面板之间的同步抑制标志。</summary>
    private bool _syncingObjectSelection;

    // ---------------- 标签面板 ----------------

    /// <summary>重建「标签」面板：列出全部类别（标签管理器中的所有标签）。</summary>
    private void RefreshLabelPanel()
    {
        _suppressPanelEvents = true;
        try
        {
            _labelPanelItems.Clear();

            foreach (string label in _labelManager.Labels)
            {
                var item = new LabelPanelItem(label, _labelManager.GetColor(label));
                _labelPanelItems.Add(item);
            }

            LabelPanelListBox.ItemsSource = _labelPanelItems;
        }
        finally
        {
            _suppressPanelEvents = false;
        }

        // 按当前图片上的实际可见状态刷新勾选
        UpdateLabelPanelStates();
    }

    /// <summary>
    /// 依据当前图片中各类别框的可见情况，刷新「标签」面板的勾选状态：
    /// 全部可见→勾选，部分可见→半选，全部隐藏→不勾选。
    /// </summary>
    private void UpdateLabelPanelStates()
    {
        _suppressPanelEvents = true;
        try
        {
            foreach (var item in _labelPanelItems)
            {
                var shapes = _shapes
                    .Where(s => string.Equals(s.Label, item.Name, StringComparison.Ordinal))
                    .ToList();

                if (shapes.Count == 0)
                {
                    item.IsChecked = true;
                    continue;
                }

                int visible = shapes.Count(s => s.Visible);
                item.IsChecked = visible == shapes.Count ? true
                               : visible == 0 ? false
                               : (bool?)null;

                // 「标签」面板右侧显示该类别在当前图片上的框数量
                item.Count = shapes.Count;
            }
        }
        finally
        {
            _suppressPanelEvents = false;
        }

        ApplyObjectDimming();
    }

    /// <summary>
    /// 「标签」面板的复选框被点击：直接按「当前状态」决定新的显隐，
    /// 不依赖三态复选框的循环值（勾选→半选→不勾选），行为才确定。
    /// </summary>
    private void LabelPanelCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressPanelEvents) return;
        if (sender is not FrameworkElement { DataContext: LabelPanelItem item }) return;

        // 该类别当前是否有可见的框：有则全部隐藏，没有则全部显示
        bool anyVisible = _shapes.Any(s =>
            string.Equals(s.Label, item.Name, StringComparison.Ordinal) && s.Visible);

        bool target = !anyVisible;

        foreach (var s in _shapes)
            if (string.Equals(s.Label, item.Name, StringComparison.Ordinal))
                s.Visible = target;

        RefreshObjectPanel();
        RenderAnnotations();
        UpdateLabelPanelStates();

        StatusTextBlock.Text = target
            ? $"已显示「{item.Name}」的全部标注框"
            : $"已隐藏「{item.Name}」的全部标注框";
    }

    /// <summary>点击「标签」面板中的某一行：把该类别设为当前绘制类别。</summary>
    private void LabelPanelListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPanelEvents) return;
        if (LabelPanelListBox.SelectedItem is not LabelPanelItem item) return;

        if (!_labelManager.Contains(item.Name))
        {
            _labelManager.Add(item.Name);
            RefreshLabelCombo();
        }

        CurrentLabelComboBox.SelectedItem = item.Name;
        StatusTextBlock.Text = $"当前绘制类别：{item.Name}";
    }

    // ---------------- 标签面板右键菜单 / 新增 ----------------

    /// <summary>右键按下时先命中测试选中行，保证 ContextMenu 操作的是正确的标签。</summary>
    private void LabelPanelListBox_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep)
        {
            // 向上找 ListBoxItem
            var cur = dep;
            while (cur != null)
            {
                if (cur is ListBoxItem lbi && lbi.Content is LabelPanelItem item)
                {
                    LabelPanelListBox.SelectedItem = item;
                    break;
                }
                cur = VisualTreeHelper.GetParent(cur);
            }
        }
    }

    /// <summary>右键菜单：重命名。</summary>
    private void RenameLabelMenu_Click(object sender, RoutedEventArgs e)
    {
        if (LabelPanelListBox.SelectedItem is not LabelPanelItem item) return;
        if (item.Count > 0)
        {
            MessageBox.Show(this,
                $"标签「{item.Name}」在当前目录共有 {item.Count} 个标注框，\n" +
                "重命名会同步修改所有标注框的类别名。\n\n请在弹窗中输入新名称。",
                "重命名标签", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        var input = new TextBox { Text = item.Name };
        var okBtn = new Button { Content = "确定", Width = 72, IsDefault = true };
        var cancelBtn = new Button { Content = "取消", Width = 72, Margin = new Thickness(0, 0, 6, 0), IsCancel = true };
        var dialog = new Window
        {
            Title = "重命名标签", Width = 340, Height = 160,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
            Content = new StackPanel
            {
                Margin = new Thickness(14),
                Children =
                {
                    new TextBlock { Text = $"当前名称：{item.Name}", Foreground = System.Windows.Media.Brushes.Gray, FontSize = 12 },
                    new Border { Child = input, Margin = new Thickness(0, 8, 0, 0) },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(0, 10, 0, 0),
                        Children = { cancelBtn, okBtn }
                    }
                }
            }
        };

        void Accept()
        {
            string newName = input.Text.Trim();
            if (string.IsNullOrEmpty(newName))
            {
                MessageBox.Show("名称不能为空。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (_labelManager.Contains(newName))
            {
                MessageBox.Show("标签已存在，请换一个名称。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            dialog.DialogResult = true;
            dialog.Close();
        }
        okBtn.Click += (_, _) => Accept();
        cancelBtn.Click += (_, _) => { dialog.DialogResult = false; dialog.Close(); };
        dialog.Loaded += (_, _) => input.Focus();

        if (dialog.ShowDialog() == true)
        {
            string newName = input.Text.Trim();
            _labelManager.Rename(item.Name, newName);

            // 同步修改当前图片内存
            foreach (var shape in _shapes.Where(s => s.Label == item.Name))
                shape.Label = newName;

            // 批量修改磁盘上所有图片的 JSON + YOLO txt
            string datasetRoot = DirectoryTextBox.Text?.Trim() ?? "";
            if (!string.IsNullOrEmpty(datasetRoot) && Directory.Exists(datasetRoot))
            {
                try
                {
                    int affected = LabelmeIO.RenameLabelInAllAnnotations(
                        item.Name, newName, datasetRoot, _labelManager.Snapshot());
                    if (affected > 0)
                        AppendLog($"标签重命名：「{item.Name}」→「{newName}」，已更新 {affected} 张图片的标注文件");
                }
                catch (Exception ex)
                {
                    AppendLog($"标签重命名（磁盘）失败：{ex.Message}");
                }
            }

            RefreshLabelPanel();
            RefreshLabelCombo();
            RefreshObjectPanel();
            ScheduleAutoSave();
        }
    }

    /// <summary>右键菜单：删除（二次确认）。</summary>
    private void DeleteLabelMenu_Click(object sender, RoutedEventArgs e)
    {
        if (LabelPanelListBox.SelectedItem is not LabelPanelItem item) return;

        string msg = item.Count > 0
            ? $"标签「{item.Name}」在当前目录共有 {item.Count} 个标注框。\n" +
              "确定要删除该标签吗？\n这会从所有已标注文件中移除该标签的框。"
            : $"确定要删除标签「{item.Name}」吗？";

        var result = MessageBox.Show(this, msg, "删除标签",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (result != MessageBoxResult.Yes) return;

        // 1. 先从标签管理器里删除 — 拿到剩余标签列表（不含被删标签），YOLO 重写要用
        _labelManager.Remove(item.Name);
        var remaining = _labelManager.Snapshot();

        // 2. 从磁盘所有标注文件中批量删除该标签框
        int affected = 0;
        if (!string.IsNullOrEmpty(_datasetRoot) && Directory.Exists(_datasetRoot))
        {
            affected = LabelmeIO.RemoveLabelFromAllAnnotations(item.Name, _datasetRoot, remaining);
        }

        // 3. 从当前图片的内存标注中也删掉
        _shapes.RemoveAll(s => s.Label == item.Name);

        // 4. 刷新当前图片显示（从磁盘 reload，确保和 JSON 完全一致）
        if (!string.IsNullOrEmpty(_currentImagePath) && File.Exists(LabelmeIO.GetLabelmePath(_currentImagePath, _datasetRoot)))
        {
            LoadAnnotationFromDisk(_currentImagePath);
        }
        RenderAnnotations();

        RefreshLabelPanel();
        RefreshLabelCombo();
        RefreshObjectPanel();
        ScheduleAutoSave();

        StatusTextBlock.Text = affected > 0
            ? $"已删除标签「{item.Name}」— 已从 {affected} 张图片的标注中移除"
            : $"已删除标签「{item.Name}」";
    }

    /// <summary>新增标签（底部按钮 + 标题栏 + 右键菜单共用）。</summary>
    private void AddLabelButton_Click(object sender, RoutedEventArgs e)
    {
        var input = new TextBox();
        var okBtn = new Button { Content = "确定", Width = 72, IsDefault = true };
        var cancelBtn = new Button { Content = "取消", Width = 72, Margin = new Thickness(0, 0, 6, 0), IsCancel = true };
        var dialog = new Window
        {
            Title = "新增标签", Width = 320, Height = 140,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
            Content = new StackPanel
            {
                Margin = new Thickness(14),
                Children =
                {
                    new TextBlock { Text = "输入标签名称：", Foreground = System.Windows.Media.Brushes.Gray, FontSize = 12 },
                    new Border { Child = input, Margin = new Thickness(0, 8, 0, 0) },
                    new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0),
                        Children = { cancelBtn, okBtn } }
                }
            }
        };
        void Accept()
        {
            string name = input.Text.Trim();
            if (string.IsNullOrEmpty(name))
            { MessageBox.Show("名称不能为空。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (_labelManager.Contains(name))
            { MessageBox.Show("标签已存在。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            dialog.DialogResult = true; dialog.Close();
        }
        okBtn.Click += (_, _) => Accept();
        cancelBtn.Click += (_, _) => { dialog.DialogResult = false; dialog.Close(); };
        dialog.Loaded += (_, _) => input.Focus();

        if (dialog.ShowDialog() == true)
        {
            string name = input.Text.Trim();
            _labelManager.Add(name);
            RefreshLabelPanel();
            RefreshLabelCombo();
            CurrentLabelComboBox.SelectedItem = name;
            StatusTextBlock.Text = $"已新增标签：{name}";
        }
    }

    /// <summary>导入数据集：从 YOLO data.yaml / dataset.yaml 加载 names。</summary>
    private void ImportDatasetButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 YOLO 数据集配置文件（data.yaml / dataset.yaml）",
            Filter = "YOLO 配置 (*.yaml;*.yml)|*.yaml;*.yml|所有文件 (*.*)|*.*",
            Multiselect = false
        };
        if (dlg.ShowDialog(this) != true) return;
        string yamlPath = dlg.FileName;

        var labels = new List<string>();
        if (TryParseYoloYaml(yamlPath, out var names))
            labels.AddRange(names);

        if (labels.Count == 0)
        {
            MessageBox.Show(this,
                "未能从该 YAML 中解析到类别名。\n\n请确认文件包含 names: 字段，例如：\nnames:\n  0: 苹果\n  1: 香蕉",
                "导入失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        int added = _labelManager.Import(labels);
        RefreshLabelPanel();
        RefreshLabelCombo();
        StatusTextBlock.Text = added > 0
            ? $"已导入 {added} 个新标签（候选 {labels.Count} 个）"
            : $"全部 {labels.Count} 个标签已存在";

        MessageBox.Show(this,
            $"候选类别 {labels.Count} 个，新增 {added} 个。\n已自动保存到 tag.yaml。",
            "导入完成", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static bool TryParseYoloYaml(string path, out List<string> names)
    {
        names = new List<string>();
        try
        {
            foreach (var line in File.ReadAllLines(path))
            {
                int idx = line.IndexOf("names:", StringComparison.Ordinal);
                if (idx < 0) continue;
                string rest = line[(idx + 6)..].Trim();
                // 可能是 "names: 123" 或 "names: [a, b, c]" 或下一行缩进的列表
                if (rest.StartsWith('['))
                {
                    int close = rest.IndexOf(']');
                    if (close > 0)
                    {
                        foreach (var raw in rest[1..close].Split(','))
                        {
                            string n = raw.Trim().Trim('"', '\'');
                            if (!string.IsNullOrEmpty(n)) names.Add(n);
                        }
                    }
                }
                // 继续读后面的缩进行：0: class1  1: class2 ...
                var more = File.ReadAllLines(path);
                bool afterNames = false;
                foreach (var l in more)
                {
                    if (l == line) { afterNames = true; continue; }
                    if (!afterNames) continue;
                    string trimmed = l.Trim();
                    if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
                    if (!char.IsDigit(trimmed[0])) break;
                    int colon = trimmed.IndexOf(':');
                    if (colon > 0)
                    {
                        string n = trimmed[(colon + 1)..].Trim().Trim('"', '\'');
                        if (!string.IsNullOrEmpty(n)) names.Add(n);
                    }
                }
                break;
            }
        }
        catch { return false; }
        return names.Count > 0;
    }

    private static bool TryParseCocoJson(string path, out List<string> names)
    {
        names = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("categories", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var cat in arr.EnumerateArray())
                {
                    if (cat.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                        names.Add(n.GetString()!);
                }
            }
        }
        catch { return false; }
        return names.Count > 0;
    }

    // ---------------- 对象面板 ----------------

    /// <summary>重建「对象」面板：列出当前图片上的全部标注框。</summary>
    private void RefreshObjectPanel()
    {
        _suppressPanelEvents = true;
        try
        {
            _objectPanelItems.Clear();

            foreach (var shape in _shapes)
            {
                var item = new ObjectPanelItem(shape, _labelManager.GetColor(shape.Label))
                {
                    IsChecked = shape.Visible
                };
                _objectPanelItems.Add(item);
            }

            ObjectPanelListBox.ItemsSource = _objectPanelItems;
        }
        finally
        {
            _suppressPanelEvents = false;
        }

        ApplyObjectDimming();
        SyncObjectPanelSelection();
    }

    /// <summary>
    /// 「对象」面板的复选框被点击：显隐单个标注框。
    /// 与标签面板一致，显隐由 Click 决定，而不是依赖绑定回写的值。
    /// </summary>
    private void ObjectPanelCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressPanelEvents) return;
        if (sender is not FrameworkElement { DataContext: ObjectPanelItem item }) return;

        bool target = !item.Shape.Visible;
        item.Shape.Visible = target;
        item.IsChecked = target;

        // 勾选显示时顺带选中该框并高亮；隐藏当前选中框时取消选中
        if (target)
        {
            _selectedShape = item.Shape;
            SyncObjectPanelSelection();
        }
        else if (ReferenceEquals(_selectedShape, item.Shape))
        {
            _selectedShape = null;
            SyncObjectPanelSelection();
        }

        RenderAnnotations();
        UpdateLabelPanelStates();

        StatusTextBlock.Text = target
            ? $"已显示并选中标注框：{item.Detail}"
            : $"已隐藏标注框：{item.Detail}";
    }

    /// <summary>点击「对象」面板中的某一行：选中画布上对应的框。</summary>
    private void ObjectPanelListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPanelEvents || _syncingObjectSelection) return;
        if (ObjectPanelListBox.SelectedItem is not ObjectPanelItem item) return;

        _selectedShape = item.Shape;
        RenderAnnotations();
        UpdateShapeInfo(item.Shape);
        StatusTextBlock.Text = $"已选中标注框：{item.Detail}";
    }

    /// <summary>右键按下时先选中该行，保证菜单作用在鼠标指向的对象上。</summary>
    private void ObjectPanelListBox_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;

        var container = ItemsControl.ContainerFromElement(ObjectPanelListBox, source) as ListBoxItem;
        if (container?.DataContext is not ObjectPanelItem item) return;

        ObjectPanelListBox.SelectedItem = item;
    }

    /// <summary>右键菜单：修改标签 / 删除对象。</summary>
    private void ObjectPanelListBox_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var menu = ObjectPanelListBox.ContextMenu;
        if (menu == null)
        {
            e.Handled = true;
            return;
        }

        menu.Items.Clear();

        if (ObjectPanelListBox.SelectedItem is not ObjectPanelItem item)
        {
            e.Handled = true;
            return;
        }

        AnnotationShape shape = item.Shape;

        // 修改标签：列出全部已有类别，当前类别打勾
        var change = new MenuItem { Header = "修改标签" };
        var labels = _labelManager.Labels.ToList();
        if (!labels.Contains(shape.Label)) labels.Insert(0, shape.Label);

        foreach (string label in labels)
        {
            string captured = label;
            var labelItem = new MenuItem
            {
                Header = captured,
                IsChecked = string.Equals(captured, shape.Label, StringComparison.Ordinal)
            };
            labelItem.Click += (_, _) => ChangeObjectLabel(shape, captured);
            change.Items.Add(labelItem);
        }
        menu.Items.Add(change);

        menu.Items.Add(new Separator());

        var delete = new MenuItem { Header = "删除对象" };
        delete.Click += (_, _) => DeleteObject(shape);
        menu.Items.Add(delete);
    }

    /// <summary>把某个标注框改到另一个类别。</summary>
    private void ChangeObjectLabel(AnnotationShape shape, string newLabel)
    {
        if (string.IsNullOrWhiteSpace(newLabel)) return;

        string oldLabel = shape.Label;
        shape.Label = newLabel;
        _selectedShape = shape;

        if (!_labelManager.Contains(newLabel))
        {
            _labelManager.Add(newLabel);
            RefreshLabelCombo();
            RefreshLabelPanel();
        }

        RefreshObjectPanel();
        RenderAnnotations();
        UpdateLabelPanelStates();
        UpdateShapeInfo(shape);

        StatusTextBlock.Text = string.Equals(oldLabel, newLabel, StringComparison.Ordinal)
            ? $"标注框类别：{newLabel}"
            : $"已将标注框从「{oldLabel}」改为「{newLabel}」";

        ScheduleAutoSave();
    }

    /// <summary>删除指定的标注框（与工具栏「删除选中框」共用同一套落盘逻辑）。</summary>
    private void DeleteObject(AnnotationShape shape)
    {
        if (!_shapes.Remove(shape)) return;

        if (ReferenceEquals(_selectedShape, shape)) _selectedShape = null;

        RefreshObjectPanel();
        RenderAnnotations();
        UpdateLabelPanelStates();
        StatusTextBlock.Text = "已删除标注框";
        ScheduleAutoSave();
    }

    /// <summary>把画布上的当前选中框同步到「对象」面板（高亮对应行）。</summary>
    private void SyncObjectPanelSelection()
    {
        _syncingObjectSelection = true;
        try
        {
            var target = _objectPanelItems.FirstOrDefault(i => ReferenceEquals(i.Shape, _selectedShape));
            ObjectPanelListBox.SelectedItem = target;
            if (target != null) ObjectPanelListBox.ScrollIntoView(target);
        }
        finally
        {
            _syncingObjectSelection = false;
        }
    }

    /// <summary>类别被整体隐藏时，把该类别下的对象行置灰。</summary>
    private void ApplyObjectDimming()
    {
        foreach (var objItem in _objectPanelItems)
        {
            var labelItem = _labelPanelItems.FirstOrDefault(
                l => string.Equals(l.Name, objItem.Shape.Label, StringComparison.Ordinal));

            // 类别整体取消勾选（IsChecked == false）时置灰
            bool dim = labelItem != null && labelItem.IsChecked == false;
            objItem.IsDimmed = dim;
        }
    }
}
