using System.Runtime;

namespace WeCapture.Core;

/// <summary>
/// 会话结束后主动把内存还给系统。
///
/// 一次截图会在 LOH 上留下好几块整屏大小的缓冲：3840x2160 的 BGRA 取色缓冲是
/// 31.6MB 一块，冻结位图在 WPF 侧还有一块，再加上导出的 RenderTargetBitmap
/// 和 OCR 的张量。ExitAll 之后这些全是垃圾，但托盘程序 99% 的时间在发呆、
/// 几乎不分配，二代 GC 于是可能几小时都不触发一次，垃圾就一直挂在提交内存里
/// （实测截几张图后常驻 390MB，其中 127MB 就是已经结束的会话留下的整屏缓冲）。
///
/// 所以会话一结束就安排一次压缩式回收：此刻程序本来就无事可做，
/// 几十毫秒的停顿没有人能感知，换回来的是任务管理器里一个正常的数字。
/// </summary>
internal static class MemoryTrim
{
    /// <summary>结束到回收之间的等待：贴图窗/查看窗/剪贴板的收尾还在引用刚渲染的位图。</summary>
    private const int DelayMs = 1500;

    private static int _pending;

    /// <summary>
    /// 安排一次回收。重复调用会合并成一次——连拍多张时只在最后一张之后收。
    /// </summary>
    /// <param name="isBusy">回收前的复查：正在截图就往后推，别在覆盖层交互时卡顿。</param>
    public static void Schedule(Func<bool> isBusy)
    {
        if (Interlocked.Exchange(ref _pending, 1) == 1) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(DelayMs).ConfigureAwait(false);

                // 又开了一次截图：这次先不收，等那次结束时它自己会再安排
                if (isBusy())
                {
                    Volatile.Write(ref _pending, 0);
                    return;
                }
                Volatile.Write(ref _pending, 0);

                var sw = System.Diagnostics.Stopwatch.StartNew();
                long before = GC.GetTotalMemory(false);

                // 整屏缓冲都在 LOH 上，不压缩 LOH 的话空间还是提交着的
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                // 位图的原生内存挂在终结器上，跑完终结器还要再收一次才真的还回去
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

                TraceLog.Log($"MemoryTrim {before / 1048576}MB -> {GC.GetTotalMemory(false) / 1048576}MB " +
                             $"in {sw.ElapsedMilliseconds}ms");
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _pending, 0);
                TraceLog.Log($"MemoryTrim failed: {ex.Message}");
            }
        });
    }
}
