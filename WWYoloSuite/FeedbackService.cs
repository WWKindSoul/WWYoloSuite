using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Wpf.Ui.Controls;

namespace WWYoloSuite;

/// <summary>
/// 统一操作反馈：右下角 Snackbar 轻提示 + WPF-UI ContentDialog 模态确认。
/// 宿主控件（<see cref="SnackbarPresenter"/> / <see cref="ContentDialogHost"/>）
/// 由 MainWindow.xaml 提供，本服务只负责构造与显示，不持有业务状态。
/// </summary>
public sealed class FeedbackService
{
    private readonly MainWindow _window;
    private readonly SnackbarPresenter _snackbarPresenter;
    private readonly ContentDialogHost _dialogHost;

    public FeedbackService(MainWindow window, SnackbarPresenter snackbarPresenter, ContentDialogHost dialogHost)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _snackbarPresenter = snackbarPresenter ?? throw new ArgumentNullException(nameof(snackbarPresenter));
        _dialogHost = dialogHost ?? throw new ArgumentNullException(nameof(dialogHost));
    }

    /// <summary>显示一条右下角轻提示（自动消失）。可在后台线程调用，内部切回 UI 线程。</summary>
    public void ShowSnackbar(string title, string message, ControlAppearance appearance = ControlAppearance.Info, int timeoutSeconds = 4)
    {
        if (string.IsNullOrWhiteSpace(title)) title = "提示";

        if (_window.Dispatcher.CheckAccess())
        {
            DisplaySnackbar(title, message, appearance, timeoutSeconds);
        }
        else
        {
            _window.Dispatcher.BeginInvoke(new Action(() => DisplaySnackbar(title, message, appearance, timeoutSeconds)));
        }
    }

    private void DisplaySnackbar(string title, string message, ControlAppearance appearance, int timeoutSeconds)
    {
        try
        {
            var snackbar = new Snackbar(_snackbarPresenter)
            {
                Title = title,
                Content = message,
                Appearance = appearance,
                Timeout = TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)),
                IsCloseButtonEnabled = true,
            };
            snackbar.Show();
        }
        catch (Exception ex)
        {
            App.LogError("Feedback.ShowSnackbar", ex);
        }
    }

    /// <summary>
    /// 显示模态确认对话框；用户点击主按钮返回 true，取消 / 关闭返回 false。
    /// danger=true 时主按钮使用红色危险样式。需在 UI 线程调用（事件处理器）。
    /// </summary>
    public async Task<bool> ConfirmAsync(string title, string message,
        string primaryText = "确定", string secondaryText = "取消", bool danger = false)
    {
        try
        {
            var dialog = new ContentDialog(_dialogHost)
            {
                Title = title,
                Content = message,
                PrimaryButtonText = primaryText,
                SecondaryButtonText = secondaryText,
                PrimaryButtonAppearance = danger ? ControlAppearance.Danger : ControlAppearance.Primary,
                IsSecondaryButtonEnabled = true,
            };

            ContentDialogResult result = await dialog.ShowAsync(CancellationToken.None);
            return result == ContentDialogResult.Primary;
        }
        catch (Exception ex)
        {
            App.LogError("Feedback.ConfirmAsync", ex);
            return false;
        }
    }
}
