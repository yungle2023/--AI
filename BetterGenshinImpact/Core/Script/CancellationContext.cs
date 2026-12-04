using System;
using BetterGenshinImpact.Model;
using System.Threading;

namespace BetterGenshinImpact.Core.Script;

public class CancellationContext : Singleton<CancellationContext>
{
    private readonly object _sync = new();
    public CancellationTokenSource Cts { get; private set; } = new();
    public bool IsManualStop { get; private set; }

    public bool IsCancellationRequested
    {
        get
        {
            lock (_sync) 
            {
                return !disposed && Cts.IsCancellationRequested; 
            }
        }
    }

    private bool disposed;

    public void Set()
    {
        Reset();
    }

    /// <summary>
    /// 建立新的取消上下文，并返回该上下文的取消源。
    /// 调用方可以持有返回的实例，从而把后续的取消操作精确绑定到这一次上下文，
    /// 而不是在稍后取消时重新读取可能已被后继任务替换的全局上下文。
    /// </summary>
    public CancellationTokenSource Reset()
    {
        var cts = new CancellationTokenSource();
        lock (_sync)
        {
            Cts = cts;
            IsManualStop = false;
            disposed = false;
        }

        return cts;
    }

    public void ManualCancel()
    {
        CancellationTokenSource cts;
        lock (_sync)
        {
            if (disposed)
            {
                return;
            }

            IsManualStop = true;
            cts = Cts;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 并发 Clear 可能已释放 CTS，这里视为已取消/已清理。
        }
    }

    public void Cancel()
    {
        CancellationTokenSource cts;
        lock (_sync)
        {
            if (disposed)
            {
                return;
            }

            cts = Cts;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 并发 Clear 可能已释放 CTS，这里视为已取消/已清理。
        }
    }

    public void Clear()
    {
        CancellationTokenSource cts;
        lock (_sync)
        {
            if (disposed)
            {
                return;
            }

            cts = Cts;
            disposed = true;
        }

        cts.Dispose();
    }

    /// <summary>
    /// 仅当全局上下文仍是 <paramref name="expected"/> 时清理。
    /// 已收尾的旧任务用它可以避免把后继任务刚建立的取消上下文一并清掉。
    /// </summary>
    /// <returns>是否执行了清理。</returns>
    public bool ClearIfCurrent(CancellationTokenSource expected)
    {
        CancellationTokenSource cts;
        lock (_sync)
        {
            if (disposed || !ReferenceEquals(Cts, expected))
            {
                return false;
            }

            cts = Cts;
            disposed = true;
        }

        cts.Dispose();
        return true;
    }
}
