using System;
using System.IO;
using System.Linq;
using System.Windows;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.View.Pages;
using BetterGenshinImpact.ViewModel.Pages;
using Wpf.Ui.Controls;

namespace BetterGenshinImpact.View.Windows;

internal static class OfflineBoardPreview
{
    public static void Show()
    {
        var directory = Path.Combine(Global.StartUpPath, "User", "BoardPreview");
        var plans = new PlanService(new ServerTimeProvider(TimeProvider.System), directory);
        SeedExampleAccounts(plans);
        var viewModel = new TargetBoardViewModel(plans, runs: null, config: null);
        var window = new FluentWindow
        {
            Title = "BetterGI · 每日编排离线预览",
            ExtendsContentIntoTitleBar = true,
            Width = 1190,
            Height = 820,
            MinWidth = 920,
            MinHeight = 620,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new TargetBoardPage(viewModel)
        };
        window.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "ApplicationBackgroundBrush");
        Application.Current.MainWindow = window;
        Application.Current.ShutdownMode = ShutdownMode.OnMainWindowClose;
        viewModel.OpenOfflinePreview();
        window.Show();
    }

    private static void SeedExampleAccounts(PlanService plans)
    {
        if (plans.AccountRoster().Length > 0) return;
        const string first = "100000001";
        const string second = "100000002";
        var day = plans.Day(null);
        string[] entries = ["craft_resin", "auto_domain", "auto_boss", "auto_ley_line_outcrop",
            "claim_daily_rewards", "claim_mail", "claim_serenitea_pot_rewards"];
        var catalog = plans.Catalog();
        var steps = entries.Select(id =>
        {
            var entry = catalog.Entries.Single(item => item.DriverType == PlanService.Builtin && item.EntryRef == id);
            var config = new OfflineBoardSettings();
            if (id == "craft_resin") config.OneDragon.MinResinToKeep = 20;
            return new AgentPlanStep($"step_{id}", entry.DriverType, entry.EntryRef, entry.DisplayName, true,
                OfflineSettingsJson: OfflineBoardSettings.HasEditor(id) ? config.Serialize() : null);
        }).ToArray();
        plans.Save(first, day, 0, steps, "user");
        plans.Register(first, "示例账号 A");
        plans.Save(second, day, 0, [steps.Single(step => step.EntryRef == "claim_mail")], "user");
        plans.Register(second, "示例账号 B");
    }
}
