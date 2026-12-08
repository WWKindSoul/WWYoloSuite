using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace WWYoloSuite;

internal sealed record ProcessWindowInfo(string Title, string ProcessName, int Pid, IntPtr Handle);

public partial class ProcessPickerWindow : Window
{
    private readonly ObservableCollection<ProcessWindowInfo> _windows = new();
    private readonly ICollectionView _view;

    public IntPtr SelectedHandle { get; private set; }
    public string SelectedTitle { get; private set; } = "";

    public ProcessPickerWindow()
    {
        InitializeComponent();

        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.MainWindowHandle != IntPtr.Zero &&
                    !string.IsNullOrWhiteSpace(process.MainWindowTitle))
                {
                    _windows.Add(new ProcessWindowInfo(
                        process.MainWindowTitle, process.ProcessName, process.Id, process.MainWindowHandle));
                }
            }
            catch
            {
                // 部分系统进程无法读取窗口信息，忽略即可
            }
        }

        _view = CollectionViewSource.GetDefaultView(_windows);
        _view.SortDescriptions.Add(new SortDescription(nameof(ProcessWindowInfo.Title), ListSortDirection.Ascending));
        ProcessListView.ItemsSource = _view;
    }

    private void FilterTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        string keyword = FilterTextBox.Text.Trim();
        _view.Filter = item =>
        {
            if (item is not ProcessWindowInfo info || keyword.Length == 0) return true;
            return info.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                   info.ProcessName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                   info.Pid.ToString().Contains(keyword);
        };
        _view.Refresh();
    }

    private void ProcessListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ProcessListView.SelectedItem is ProcessWindowInfo info)
            SelectAndClose(info);
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (ProcessListView.SelectedItem is ProcessWindowInfo info)
            SelectAndClose(info);
        else
            MessageBox.Show("请先选择一个窗口", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void SelectAndClose(ProcessWindowInfo info)
    {
        SelectedHandle = info.Handle;
        SelectedTitle = info.Title;
        DialogResult = true;
        Close();
    }
}
