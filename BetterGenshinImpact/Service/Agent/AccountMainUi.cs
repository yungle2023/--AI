using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Model.Area;
using Vanara.PInvoke;

namespace BetterGenshinImpact.Service.Agent;

internal static class AccountMainUi
{
    internal enum Screen { Waiting, ClosableMenu, MainUi }

    internal static Task WaitAsync(CancellationToken ct) =>
        WaitAsync(ReadScreen, CloseMenu, Task.Delay, ct);

    private static Screen ReadScreen()
    {
        MainUiGameUidVerifier.CheckCapture();
        using var capture = TaskControl.CaptureToRectArea();
        if (Bv.IsInPromptDialog(capture)) return Screen.Waiting;
        if (Bv.IsInMainUi(capture)) return Screen.MainUi;
        return Bv.IsInAnyClosableUi(capture) || IsInBackpack(capture) ? Screen.ClosableMenu : Screen.Waiting;
    }

    private static bool IsInBackpack(ImageRegion capture)
    {
        bool HasTab(string name)
        {
            using var tab = capture.Find(ElementRecognition.Get(name, capture));
            return tab.IsExist();
        }

        return (HasTab("BagWeaponUnchecked") || HasTab("BagWeaponChecked")) &&
            (HasTab("BagMaterialUnchecked") || HasTab("BagMaterialChecked"));
    }

    private static void CloseMenu()
    {
        if (SystemControl.GetForegroundWindowHandle() != TaskContext.Instance().GameHandle)
            throw new AgentTaskFailureException("account_game_focus_lost", "原神窗口已离开前台，账号操作已停止。");
        InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
    }

    internal static async Task WaitAsync(Func<Screen> readScreen, Action closeMenu,
        Func<TimeSpan, CancellationToken, Task> delay, CancellationToken ct, int maxSamples = 180)
    {
        var nextCloseSample = 0;
        var closeAttempts = 0;
        for (var sample = 0; sample < maxSamples; sample++)
        {
            ct.ThrowIfCancellationRequested();
            var screen = readScreen();
            if (screen == Screen.MainUi) return;
            if (screen == Screen.ClosableMenu && sample >= nextCloseSample && closeAttempts < 8)
            {
                ct.ThrowIfCancellationRequested();
                closeMenu();
                closeAttempts++;
                nextCloseSample = sample + 2;
            }
            await delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
        }
        throw new AgentTaskFailureException("main_ui_timeout", "等待原神进入可核验 UID 的主界面超时。");
    }
}
