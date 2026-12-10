using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.Common;
using Microsoft.Extensions.Logging;
using Vanara.PInvoke;

namespace BetterGenshinImpact.Service.Agent;

internal static class AgentStartupForeground
{
    private const int SwMinimize = 6;
    private const int SampleIntervalMs = 250;
    private const int RequiredStableSamples = 4;

    private static readonly HashSet<string> YieldableClientProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ChatGPT",
        "Codex",
        "Claude",
        "Cursor",
        "Antigravity",
        "Code",
        "Windsurf",
        "dsh",
        "WindowsTerminal",
        "powershell",
        "pwsh",
        "cmd",
        "conhost"
    };

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr window, int command);

    internal static bool MinimizeWindow(IntPtr window) => window != IntPtr.Zero && ShowWindowAsync(window, SwMinimize);

    internal static bool IsYieldableClientProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)
            || string.Equals(processName, "Unknown", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return YieldableClientProcesses.Contains(processName)
               || processName.StartsWith("DeepSeek", StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task<bool> WaitAsync(
        Func<bool> isReady,
        Func<Task> requestForeground,
        Func<int, CancellationToken, Task> delay,
        CancellationToken token,
        int maxSamples = 120)
    {
        var stableSamples = 0;
        for (var sample = 0; sample < maxSamples; sample++)
        {
            token.ThrowIfCancellationRequested();
            if (sample == 0 || (sample % 8 == 0 && !isReady()))
            {
                await requestForeground().ConfigureAwait(false);
            }

            stableSamples = isReady() ? stableSamples + 1 : 0;
            if (stableSamples == RequiredStableSamples)
            {
                return true;
            }

            await delay(SampleIntervalMs, token).ConfigureAwait(false);
        }

        return false;
    }

    internal static async Task EnsureGameForegroundAsync(
        nint initialForegroundWindow,
        string? foregroundProcessAtStart,
        CancellationToken cancellationToken)
    {
        var chatWindow = initialForegroundWindow != IntPtr.Zero && IsYieldableClientProcess(foregroundProcessAtStart)
            ? initialForegroundWindow
            : IntPtr.Zero;

        var sw = Stopwatch.StartNew();
        var attempts = 0;
        var chatYielded = false;

        void TryActivateGameAndYield()
        {
            cancellationToken.ThrowIfCancellationRequested();
            var gameWindow = TaskContext.Instance().GameHandle;
            if (gameWindow == IntPtr.Zero || !User32.IsWindow(gameWindow))
            {
                return;
            }

            if (!chatYielded
                && chatWindow != IntPtr.Zero
                && chatWindow != gameWindow
                && SystemControl.GetForegroundWindowHandle() == chatWindow
                && string.Equals(SystemControl.GetActiveByProcess(), foregroundProcessAtStart, StringComparison.OrdinalIgnoreCase))
            {
                chatYielded = MinimizeWindow(chatWindow);
            }

            if (!SystemControl.IsGenshinImpactActive() || SystemControl.IsGenshinImpactMinimized())
            {
                SystemControl.RestoreWindow(gameWindow);
                SystemControl.ActivateWindow(gameWindow);
            }

            if (Application.Current?.MainWindow is { IsVisible: true } main
                && main.WindowState != WindowState.Minimized)
            {
                main.WindowState = WindowState.Minimized;
            }
        }

        var ready = await WaitAsync(
            isReady: () => SystemControl.IsGenshinImpactActive()
                           && SystemControl.IsGenshinImpactActiveByProcess()
                           && !SystemControl.IsGenshinImpactMinimized(),
            requestForeground: async () =>
            {
                attempts++;
                if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.HasShutdownStarted)
                {
                    await dispatcher.InvokeAsync(TryActivateGameAndYield);
                }
                else
                {
                    TryActivateGameAndYield();
                }
            },
            delay: Task.Delay,
            token: cancellationToken).ConfigureAwait(false);

        TaskControl.Logger.LogInformation(
            "[AgentForeground] 前台交接: ready={Ready}, from={From}, current={Current}, chatYielded={ChatYielded}, attempts={Attempts}, elapsedMs={ElapsedMs}",
            ready,
            foregroundProcessAtStart,
            SystemControl.GetActiveByProcess(),
            chatYielded,
            attempts,
            sw.ElapsedMilliseconds);

        if (!ready)
        {
            throw new AgentTaskFailureException("foreground_handoff_timeout", "启动前台交接超时，未能确认原神窗口稳定处于前台。");
        }
    }
}
