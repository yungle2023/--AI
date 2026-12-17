using System;
using System.Linq;
using System.Threading.Tasks;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.Service.I18n;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterGenshinImpact.ViewModel.Windows;

public sealed partial class ManagementCenterViewModel(PlanService plans) : ObservableObject
{
    private readonly ManagementOverviewReader _reader = new(plans);
    private readonly ManagementRoster _registry = new(plans);
    [ObservableProperty] private OverviewCard[] _accounts = [];
    [ObservableProperty] private OverviewCard? _selected;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _day = "";

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private Task RefreshAsync() => LoadAsync();

    private async Task LoadAsync(string? preferUid = null)
    {
        Loading = true;
        Status = T("正在读取本地资料…");
        try
        {
            var overview = await Task.Run(_reader.Read);
            var cards = overview.Accounts.Select(ToCard).ToArray();
            _snapshot = overview;
            Removed = overview.Roster.Entries.Where(e => e.Removed)
                .Select(e => new RemovedAccount(e.Uid, e.Note)).ToArray();
            // 读取结束后再取选中项，避免用启动刷新时的账号覆盖期间的选择。
            var uid = preferUid ?? Selected?.Uid;
            Accounts = cards;
            Selected = cards.FirstOrDefault(a => a.Uid == uid) ?? cards.FirstOrDefault();
            BindSelected();
            SettingsLog.Reload();
            Day = T("游戏日") + "  " + overview.Day;
            if (cards.Length == 0) Page = "accounts";
            Status = cards.Length == 0 ? T("请添加或恢复账号")
                : T("读取于") + $"  {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "无法读取管理中心资料");
            _snapshot = null;
            Removed = [];
            Accounts = [];
            Selected = null;
            Day = "";
            Status = T("读取失败，请检查账号名册并刷新。");
        }
        finally { Loading = false; }
    }

    private static string T(string key) => I18nService.Instance.Translate(key);

    internal static OverviewCard ToCard(AccountOverview data)
    {
        var goals = data.Goals;
        var characters = (goals?.Characters ?? []).Where(c => !c.Archived).Select(c =>
        {
            var t = c.TrainingTarget;
            var fields = new[] { (T("等级"), t?.Level), (T("普攻"), t?.NormalAttack),
                (T("战技"), t?.ElementalSkill), (T("爆发"), t?.ElementalBurst) };
            var detail = string.Join("   ", fields.Where(f => f.Item2.HasValue).Select(f => $"{f.Item1} {f.Item2}"));
            return new OverviewLine(T("角色"), c.Name, detail, Review(c.NeedsMaterialReview, c.Groups));
        });
        var weapons = (goals?.Weapons ?? []).Where(w => !w.Archived).Select(w =>
            new OverviewLine(T("武器"), w.Name, w.TargetLevel is int level ? $"{T("等级")} {level}" : "",
                Review(w.NeedsMaterialReview, w.Groups)));
        var training = characters.Concat(weapons).ToArray();
        var stock = (goals?.Reserves ?? []).Select(r =>
        {
            var item = data.Inventory?.Find(r.Name);
            var held = item?.State == InventoryItemState.Unknown ? null : item?.Count;
            return new StockRow(r.Name, $"{(held?.ToString("N0") ?? "—")} / {r.Target:N0}",
                held is null ? T("未核验") : held >= r.Target ? T("已达标") : $"{T("缺")} {r.Target - held:N0}",
                held is null ? 0 : r.Target == 0 ? 100 : Math.Min(100, held.Value * 100d / r.Target), held.HasValue);
        }).ToArray();
        var plan = data.Plan;
        var steps = (plan?.Steps ?? []).Select((s, i) => new OverviewLine($"{i + 1:00}", s.DisplayName,
            s.StepId == plan?.OfflineNextStepId ? T("执行起点") : "", s.Enabled ? "" : T("已停用"))).ToArray();
        var run = data.LatestPlanRun;
        var runState = run is null ? (data.HistoryError ? T("历史读取失败") : T("今日暂无计划记录"))
            : !AgentRunStates.IsTerminal(run.State) && !AccountIdentityState.IsCurrentHost(run)
                && run.State is "running" or "pending" or "starting" or "stopping"
                ? T("上次运行未正常结束") : RunLabel(run.State);
        if (run != null && plan != null && run.PlanRevision != plan.PlanRevision)
            runState += "  ·  " + T("与当前计划版本不同");
        var inventory = data.Inventory;
        var inventoryText = inventory is null
            ? data.InventoryError ? T("库存文件异常") : T("暂无有效库存")
            : $"{T("有效库存")}  {inventory.Items.Count:N0}  ·  {inventory.ScannedAt}";
        return new OverviewCard(data.Uid, string.IsNullOrWhiteSpace(data.Note) ? T("账号") + " " + data.Uid[^4..] : data.Note,
            inventoryText, training, stock, steps, data.GoalError ? T("目标文件异常") : T("尚未设置养成目标"),
            data.GoalError ? T("目标文件异常") : T("尚未设置储备目标"),
            data.PlanError ? T("计划文件异常") : T("今日暂无计划"),
            plan is null ? "" : $"v{plan.PlanRevision}", runState, run?.RunId ?? "",
            run is null ? "" : $"{run.CreatedAt.ToLocalTime():MM-dd HH:mm}  ·  v{run.PlanRevision}");

        static string Review(bool? pending, MaterialGoalGroup[] groups) =>
            pending == true || groups.Length == 0 ? T("材料待复核") : "";
    }
}

public sealed record OverviewCard(string Uid, string Name, string Inventory, OverviewLine[] Training,
    StockRow[] Stock, OverviewLine[] Steps, string EmptyTraining, string EmptyStock, string EmptyPlan,
    string Version, string RunState, string RunId, string RunTime)
{
    public string MaskedUid => $"UID  ····  {Uid[^4..]}";
    public bool NoTraining => Training.Length == 0;
    public bool NoStock => Stock.Length == 0;
    public bool NoSteps => Steps.Length == 0;
}

public sealed record OverviewLine(string Kind, string Title, string Detail, string Hint)
{
    public bool HasDetail => Detail.Length != 0;
}
public sealed record StockRow(string Name, string Ratio, string Gap, double Progress, bool Known);
