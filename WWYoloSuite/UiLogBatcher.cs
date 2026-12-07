using System.Collections.Concurrent;
using System.Windows.Threading;

namespace WWYoloSuite;

/// <summary>
/// 后台进程 stdout/stderr 行的 UI 批量刷新器：
/// 输出线程只把行放入并发队列，UI 线程用 Background 优先级定时器每 ~150ms 批量排空，
/// 避免 ffmpeg / 训练日志高频输出时逐行 Dispatcher.BeginInvoke 把 UI 消息队列打满。
/// 进程退出时调用 <see cref="Flush"/> 同步排空最后一批，保证退出收尾前日志/事件已处理。
/// 所有 <see cref="Flush"/> / <see cref="Dispose"/> 必须在 UI 线程调用（定时器回调与 Exited 收尾均在 UI 线程）。
/// </summary>
internal sealed class UiLogBatcher : IDisposable
{
    private readonly Action<string> _append;
    private readonly Dispatcher _dispatcher;
    private readonly ConcurrentQueue<string> _queue = new();
    private readonly DispatcherTimer _timer;
    private int _timerRunning;
    private bool _disposed;

    public UiLogBatcher(Action<string> append, Dispatcher dispatcher, int intervalMs = 150)
    {
        _append = append ?? throw new ArgumentNullException(nameof(append));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(intervalMs)
        };
        _timer.Tick += (_, _) => Flush();
    }

    /// <summary>后台输出线程调用：入队一行；定时器未运行时投递一次启动。</summary>
    public void Enqueue(string? line)
    {
        if (string.IsNullOrEmpty(line)) return;
        _queue.Enqueue(line);

        if (Interlocked.CompareExchange(ref _timerRunning, 1, 0) == 0)
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                _timer.Start();
            });
        }
    }

    /// <summary>在 UI 线程同步排空队列；队列空时停止定时器。</summary>
    public void Flush()
    {
        if (_disposed) return;

        Drain();

        if (_queue.IsEmpty)
        {
            _timer.Stop();
            Interlocked.Exchange(ref _timerRunning, 0);

            // 关闭定时器与置标志之间可能有后台线程入队，若队列非空则重新启动
            if (!_queue.IsEmpty && Interlocked.CompareExchange(ref _timerRunning, 1, 0) == 0)
                _timer.Start();
        }
    }

    private void Drain()
    {
        while (_queue.TryDequeue(out string? line))
        {
            try
            {
                _append(line);
            }
            catch
            {
                // 单行处理失败不影响后续行
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        Drain();
    }
}
