using System.Diagnostics;

namespace WWYoloSuite;

/// <summary>
/// 子进程终止与释放的统一封装，收敛训练 / 验证 / 抽帧 / 自动标注各 worker 中重复的
/// “优雅退出 → 超时 Kill 进程树 → 等待 → Dispose”模板。
/// 清理路径上的异常一律吞掉：进程可能已退出、标准输入已关闭或对象已释放，
/// 不应让关闭流程被打断。
/// </summary>
internal static class ProcessRunner
{
    /// <summary>
    /// 停止并释放进程。
    /// </summary>
    /// <param name="proc">目标进程；为 null 时直接返回。</param>
    /// <param name="gracefulWaitMs">发送优雅退出命令后等待退出的毫秒数。</param>
    /// <param name="killWaitMs">Kill 进程树后等待退出的毫秒数。</param>
    /// <param name="gracefulQuit">可选的优雅退出动作（通常向 StandardInput 写 quit）；为 null 时直接强杀。</param>
    public static void StopAndDispose(Process? proc, int gracefulWaitMs = 1500, int killWaitMs = 3000, Action<Process>? gracefulQuit = null)
    {
        if (proc is null) return;

        try
        {
            if (!proc.HasExited)
            {
                if (gracefulQuit is not null)
                {
                    try
                    {
                        gracefulQuit(proc);
                    }
                    catch { }

                    try
                    {
                        // 已优雅退出则直接进入 finally 释放；超时则继续强杀。
                        if (proc.WaitForExit(gracefulWaitMs))
                            return;
                    }
                    catch { }
                }

                try { proc.Kill(true); } catch { }
                try { proc.WaitForExit(killWaitMs); } catch { }
            }
        }
        catch { }
        finally
        {
            try { proc.Dispose(); } catch { }
        }
    }
}
