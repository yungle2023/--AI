using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.Service.Agent;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>通过官服客户端的保存账号列表切换。派蒙菜单和登录界面使用 1920×1080 参考坐标。</summary>
internal sealed class SavedAccountSwitchTask(string runId, string targetUid)
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(750);
    private static readonly Rect Center = new(450, 250, 900, 550);
    private static readonly Rect DoorArea = new(600, 930, 700, 150);
    private static readonly Rect SelectedAccount = new(700, 440, 460, 90);
    private static readonly Rect AccountOptions = new(700, 535, 460, 185);

    internal async Task<int> SwitchAsync(SavedAccountTarget target, CancellationToken ct)
    {
        Guard(ct);
        var current = await new MainUiGameUidVerifier().ReadAsync(ct).ConfigureAwait(false);
        var currentUid = current.ToString(CultureInfo.InvariantCulture);
        if (currentUid == target.Uid) return current;
        if (!target.RegisteredUids.Contains(currentUid))
            throw new AgentTaskFailureException("source_account_unknown", "当前 UID 尚未登记，未退出当前账号。");

        Guard(ct);
        InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
        var menuWait = Stopwatch.StartNew();
        var retriedMenu = false;
        await WaitForScreenAsync("paimon-menu", screen =>
        {
            var isMenu = screen.Rows.Any(row => row.Text == "冒险等阶");
            if (!isMenu && !retriedMenu && menuWait.Elapsed >= TimeSpan.FromSeconds(4) && Bv.IsInMainUi(screen.Page))
            {
                Guard(ct);
                retriedMenu = true;
                InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
            }
            if (!isMenu ||
                !screen.Rows.Any(row => row.Text == currentUid || row.Text == "UID" + currentUid || row.Text == "UID:" + currentUid
                    || row.Text == "UID：" + currentUid)) return false;
            ClickAt(screen, 48, 1030, ct);
            return true;
        }, ct).ConfigureAwait(false);

        await WaitForScreenAsync("exit-to-login", screen => ClickText(screen, Center, "退出至登录界面", ct), ct)
            .ConfigureAwait(false);
        await WaitForScreenAsync("start-screen", screen =>
        {
            if (screen.Find(DoorArea, "点击进入") is null) return false;
            ClickAt(screen, 1824, 984, ct);
            return true;
        }, ct, timeoutSeconds: 35).ConfigureAwait(false);

        await WaitForScreenAsync("keep-login-record", screen =>
        {
            if (screen.Find(Center, "退出登录") is null || screen.Find(Center, "退出并清除登录记录") is null)
                return false;
            return ClickText(screen, Center, "退出并保留登录记录", ct);
        }, ct).ConfigureAwait(false);

        await WaitForScreenAsync("confirm-logout", screen =>
        {
            var keep = screen.Find(Center, "退出并保留登录记录");
            var clear = screen.Find(Center, "退出并清除登录记录");
            var confirm = screen.Find(Center, "退出");
            if (keep is null || clear is null || confirm is null ||
                !screen.IsRadioSelected(keep) || screen.IsRadioSelected(clear))
                return false;
            Click(screen, confirm, ct);
            return true;
        }, ct).ConfigureAwait(false);

        var openedList = false;
        var choseAccount = false;
        await WaitForScreenAsync("select-saved-account", screen =>
        {
            var enter = screen.Find(Center, "进入游戏");
            var selected = screen.FindAccount(SelectedAccount, target.KnownLabels);
            if (enter is not null && selected is not null && target.Labels.Contains(PlanService.SavedAccountKey(selected.Text)))
            {
                Click(screen, enter, ct);
                return true;
            }

            var option = screen.FindAccount(AccountOptions, target.Labels);
            if (option is not null && !choseAccount && selected is not null)
            {
                Click(screen, option, ct);
                choseAccount = true;
            }
            else if (enter is not null && selected is not null && !openedList && !choseAccount)
            {
                ClickAt(screen, 1200, 495, ct);
                openedList = true;
            }
            return false;
        }, ct, timeoutSeconds: 25).ConfigureAwait(false);

        return await WaitForEnteredUidAsync(ct).ConfigureAwait(false);
    }

    private async Task<int> WaitForEnteredUidAsync(CancellationToken ct)
    {
        int previousUid = 0, observedUid = 0;
        bool openedDoor = false, claimedWelkin = false, dismissedReceipt = false;
        await WaitForScreenAsync("entered-game", screen =>
        {
            var uid = Bv.IsInMainUi(screen.Page) ? Bv.Uid(screen.Page) : 0;
            if (uid > 0 && uid == previousUid)
            {
                observedUid = uid;
                return true;
            }
            previousUid = uid;
            if (uid > 0) return false;

            if (!openedDoor && ClickText(screen, DoorArea, "点击进入", ct))
                openedDoor = true;
            else if (!claimedWelkin && Bv.IsInBlessingOfTheWelkinMoon(screen.Page) &&
                     screen.Rows.Any(row => row.Text.Contains("点击领取今日空月祝福奖励", StringComparison.Ordinal)))
            {
                ClickAt(screen, 100, 100, ct);
                claimedWelkin = true;
            }
            else if (claimedWelkin && !dismissedReceipt &&
                     screen.Find(new Rect(650, 150, 600, 280), "获得", "获得奖励", "获得物品") is not null &&
                     ClickText(screen, new Rect(550, 650, 850, 410), "点击空白区域继续", ct))
                dismissedReceipt = true;

            return false;
        }, ct, timeoutSeconds: 100).ConfigureAwait(false);
        return observedUid;
    }

    private async Task WaitForScreenAsync(string step, Func<Screen, bool> act, CancellationToken ct, int timeoutSeconds = 15)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
            Guard(ct);
            using var page = TaskControl.CaptureToRectArea();
            if (page.Width < 1280 || page.Height <= 0 || Math.Abs(page.Width * 9d / page.Height - 16d) > 0.035)
                throw new AgentTaskFailureException("account_capture_size", "保存账号切换需要至少 1280×720 的 16:9 游戏画面。");
            var screen = new Screen(page);
            Guard(ct);

            if (screen.Rows.Any(row => row.Text.Contains("验证码", StringComparison.Ordinal) ||
                row.Text.Contains("安全验证", StringComparison.Ordinal) || row.Text.Contains("输入密码", StringComparison.Ordinal) ||
                row.Text.Contains("滑动验证", StringComparison.Ordinal) || row.Text.Contains("人机验证", StringComparison.Ordinal)))
                throw new AgentTaskFailureException("account_verification_required", "游戏需要登录凭据或人工验证，请在客户端处理。");
            if (screen.Rows.Any(row => Center.Contains(row.Bounds.TopLeft) &&
                (row.Text.Contains("请选择", StringComparison.Ordinal) || row.Text.Contains("选择奖励", StringComparison.Ordinal) ||
                 row.Text.Contains("确认购买", StringComparison.Ordinal))))
                throw WithEvidence("account_popup_blocking", "出现待处理的选择或购买弹窗。", step, page);

            if (act(screen))
            {
                Serilog.Log.Debug("账号切换已确认界面 {RunId} {Uid} {Step}", runId, targetUid, step);
                return;
            }
            if (elapsed.Elapsed >= TimeSpan.FromSeconds(timeoutSeconds))
                throw WithEvidence("account_screen_unconfirmed", $"未能确认切号界面（{step}）。", step, page);
        }
    }

    private AgentTaskFailureException WithEvidence(string code, string message, string step, ImageRegion page)
    {
        try
        {
            var folder = Global.Absolute(Path.Combine("log", "AccountSwitch", runId, targetUid));
            Directory.CreateDirectory(folder);
            Cv2.ImWrite(Path.Combine(folder, step + ".png"), page.SrcMat);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "写入账号切换截图失败 {RunId} {Step}", runId, step);
        }
        return new AgentTaskFailureException(code, message);
    }

    private static void Guard(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        MainUiGameUidVerifier.CheckCapture();
        if (SystemControl.GetForegroundWindowHandle() != TaskContext.Instance().GameHandle)
            throw new AgentTaskFailureException("account_game_focus_lost", "原神窗口已离开前台，切号已停止。");
    }

    private static bool ClickText(Screen screen, Rect area, string text, CancellationToken ct)
    {
        if (screen.Find(area, text) is not { } row) return false;
        Click(screen, row, ct);
        return true;
    }

    private static void Click(Screen screen, Row row, CancellationToken ct)
    {
        Guard(ct);
        using var target = screen.Page.DeriveCrop(row.PixelBounds);
        target.Click();
    }

    private static void ClickAt(Screen screen, int x, int y, CancellationToken ct)
    {
        Guard(ct);
        var targetBounds = screen.Scale(new Rect(x, y, 1, 1));
        using var target = screen.Page.DeriveCrop(targetBounds);
        target.Click();
    }

    private sealed record Row(string Text, Rect Bounds, Rect PixelBounds);

    private sealed class Screen
    {
        internal ImageRegion Page { get; }
        internal Row[] Rows { get; }
        private readonly double _scale;

        internal Screen(ImageRegion page)
        {
            Page = page;
            _scale = page.Width / 1920d;
            var rows = page.FindMulti(RecognitionObject.OcrThis);
            try
            {
                Rows = rows.Where(row => row.Width > 0 && row.Height > 0)
                    .Select(row => new Row(string.Concat(row.Text.Where(c => !char.IsWhiteSpace(c))).Trim('，', '。', '·'),
                        new Rect(Reference(row.X), Reference(row.Y), Reference(row.Width), Reference(row.Height)),
                        new Rect(row.X, row.Y, row.Width, row.Height)))
                    .ToArray();
            }
            finally
            {
                foreach (var row in rows) row.Dispose();
            }
        }

        internal Row? Find(Rect area, params string[] text) =>
            Unique(Rows.Where(row => area.Contains(row.Bounds.TopLeft) && text.Contains(row.Text)).Take(2).ToArray());

        internal Row? FindAccount(Rect area, IReadOnlySet<string> labels) =>
            Unique(Rows.Where(row => area.Contains(row.Bounds.TopLeft) &&
                labels.Contains(PlanService.SavedAccountKey(row.Text))).Take(2).ToArray());

        internal Rect Scale(Rect reference) => new(
            Pixel(reference.X), Pixel(reference.Y), Math.Max(1, Pixel(reference.Width)), Math.Max(1, Pixel(reference.Height)));

        internal bool IsRadioSelected(Row label)
        {
            var text = label.Bounds;
            // OCR 有时把单选点包在文字框里，同时检查文字框左侧及起始区域。
            var bounds = Scale(new Rect(text.X - 36, text.Y + (text.Height - 34) / 2, 65, 34));
            if (bounds.X < 0 || bounds.Y < 0 || bounds.Right > Page.Width || bounds.Bottom > Page.Height) return false;
            using var crop = new Mat(Page.SrcMat, bounds);
            using var hsv = new Mat();
            using var gold = new Mat();
            Cv2.CvtColor(crop, hsv, ColorConversionCodes.BGR2HSV);
            Cv2.InRange(hsv, new Scalar(15, 90, 140), new Scalar(40, 255, 255), gold);
            return Cv2.CountNonZero(gold) >= 40 * _scale * _scale;
        }

        private int Reference(int value) => (int)Math.Round(value / _scale);
        private int Pixel(int value) => (int)Math.Round(value * _scale);
        private static Row? Unique(Row[] rows) => rows.Length == 1 ? rows[0] : null;
    }
}
