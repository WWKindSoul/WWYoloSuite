using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Wpf.Ui.Appearance;

namespace WWYoloSuite;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    /// <summary>未处理异常日志的存放位置。</summary>
    private static readonly string CrashLogPath = Path.Combine(
        AppContext.BaseDirectory, "startup-error.log");

    private static readonly object LogLock = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        NativeMethods.EnableDpiAwareness();
        base.OnStartup(e);

        // 应用 WPF-UI 的 Fluent 主题（与 App.xaml 的 ThemesDictionary Theme="Light" 保持一致）
        ApplicationThemeManager.Apply(ApplicationTheme.Light);

        // 启动阶段的异常（尤其是 XAML 解析失败）写入日志，便于定位
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    /// <summary>把未处理异常追加写入 startup-error.log（多线程安全）。</summary>
    public static void LogError(string source, Exception ex)
    {
        try
        {
            lock (LogLock)
            {
                File.AppendAllText(CrashLogPath,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex}\r\n\r\n");
            }
        }
        catch
        {
            // 日志写入失败不影响主流程
        }
    }

    /// <summary>记录 UI 线程未处理异常并标记已处理，保持进程存活，便于查看日志。</summary>
    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogError("Dispatcher", e.Exception);

        // 必须标记 Handled：否则异常会继续传播导致进程退出，与「保持进程存活」的设计意图一致
        e.Handled = true;
    }

    /// <summary>非 UI 线程的致命未处理异常（无法阻止进程退出，仅记录现场）。</summary>
    private void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            LogError("AppDomain", ex);
        else
            LogError("AppDomain", new InvalidOperationException(e.ExceptionObject?.ToString() ?? "unknown exception"));
    }

    /// <summary>后台 Task 未观察到的异常：记录并标记已观察，避免进程被终止。</summary>
    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogError("TaskScheduler", e.Exception);
        e.SetObserved();
    }
}
