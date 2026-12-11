using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Runtime;
using Vanara.PInvoke;

namespace BetterGenshinImpact.Service.Agent;

internal interface IGameUidVerifier
{
    Task VerifyAsync(string uid, CancellationToken ct);
}

internal sealed class MainUiGameUidVerifier(Func<int> sample) : IGameUidVerifier
{
    public MainUiGameUidVerifier() : this(SampleMainUi) { }

    internal static void CheckCapture()
    {
        var runtime = App.GetService<GameRuntimeService>();
        var context = TaskContext.Instance();
        if (runtime?.Kind == GameRuntimeKind.Win32Window && context.GameHandle != IntPtr.Zero &&
            !User32.IsWindow(context.GameHandle))
            throw new AgentTaskFailureException("game_exited", "原神窗口已关闭。");
        if (!context.IsInitialized || runtime?.IsRunning != true)
            throw new AgentTaskFailureException("capture_not_initialized", "截图器未就绪。");
    }

    private static int SampleMainUi()
    {
        CheckCapture();
        using var frame = TaskControl.CaptureToRectArea();
        return Bv.IsInMainUi(frame) ? Bv.Uid(frame) : 0;
    }

    public async Task VerifyAsync(string uid, CancellationToken ct)
    {
        var value = await ReadAsync(ct).ConfigureAwait(false);
        if (value.ToString(CultureInfo.InvariantCulture) != uid)
            throw new AgentTaskFailureException("uid_mismatch", $"当前游戏 UID {value} 与计划 {uid} 不一致。");
    }

    internal async Task<int> ReadAsync(CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        int previous = 0;
        while (timer.Elapsed < TimeSpan.FromSeconds(2))
        {
            ct.ThrowIfCancellationRequested();
            var value = sample();
            if (value > 0 && value == previous && timer.Elapsed <= TimeSpan.FromSeconds(2))
            {
                return value;
            }
            previous = value;
            if (timer.Elapsed + TimeSpan.FromMilliseconds(300) >= TimeSpan.FromSeconds(2)) break;
            await Task.Delay(300, ct);
        }
        throw new AgentTaskFailureException("uid_unverified", "请检查游戏主界面与 UID 显示。");
    }
}
