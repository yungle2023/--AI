using System;
using System.Linq;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.Service.I18n;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterGenshinImpact.ViewModel.Windows;

public sealed record InventoryTile(string Name, string Category, int? Count, int? Previous)
{
    public long? Change => (long?)Count - Previous;
    public string Amount => Count?.ToString("N0") ?? I18nService.Instance.Translate("未核验");
    public string Delta => Change?.ToString("+#,0;-#,0;0") ?? "—";
    public string Prior => Previous?.ToString("N0") ?? "—";
}

public sealed partial class InventoryBrowser : ObservableObject
{
    private const int PageSize = 12;
    private static string T(string text) => I18nService.Instance.Translate(text);
    private static readonly string[] Groups = ["武器", "圣遗物", "养成道具", "食物", "材料", "货币与祈愿", "其他"];
    public string[] Categories { get; } = Groups.Select(T).ToArray();
    private InventoryTile[] _all = [];
    private string? _uid;
    private int _page;
    private bool _loading;
    private bool _hasCurrent;
    [ObservableProperty] private int _categoryIndex = 2;
    [ObservableProperty] private string _query = "";
    [ObservableProperty] private bool _includeEmpty;
    [ObservableProperty] private bool _changesOnly;
    [ObservableProperty] private string _period = "";
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private string _emptyMessage = "";
    [ObservableProperty] private string _pageLabel = "";
    [ObservableProperty] private InventoryTile[] _tiles = [];
    [ObservableProperty] private bool _hasPreviousPage;
    [ObservableProperty] private bool _hasNextPage;

    internal void Bind(AccountOverview? data)
    {
        _loading = true;
        if (_uid != data?.Uid)
        {
            _uid = data?.Uid;
            CategoryIndex = 2;
            Query = "";
            IncludeEmpty = ChangesOnly = false;
        }
        var current = data?.Inventory;
        var prior = data?.Previous;
        _hasCurrent = current != null;
        _all = Build(current, prior);
        Period = current == null ? T("暂无有效库存")
            : prior == null ? $"{current.ScannedAt}  ·  {T("暂无上次快照")}"
            : $"{prior.ScannedAt}  →  {current.ScannedAt}";
        var attempt = data?.Attempt;
        Notice = attempt != null && string.CompareOrdinal(attempt.ScannedAt, current?.ScannedAt) >= 0
            ? $"{attempt.ScannedAt}  ·  {T("该次扫描不完整，未替换有效库存。")}"
            : string.Join(" ", data?.InventoryWarnings ?? []);
        _loading = false;
        Show(0);
    }

    internal static InventoryTile[] Build(InventorySnapshot? current, InventorySnapshot? previous)
    {
        if (current == null) return [];
        var last = current.Uid == previous?.Uid && string.CompareOrdinal(previous.ScannedAt, current.ScannedAt) <= 0
            ? previous.Items.ToLookup(i => (i.Tab, i.Name)) : null;
        static int? Count(InventoryItemEntry? i) => i?.State is InventoryItemState.Confirmed or
            InventoryItemState.ConfirmedAbsent ? i.Count : null;
        return current.Items.Select(item =>
        {
            var group = item.Tab switch
            {
                "武器" or "圣遗物" or "养成道具" or "食物" or "材料" => item.Tab,
                "锻造矿" or "狗粮经验" => "养成道具",
                "抽卡资源&摩拉" => "货币与祈愿",
                _ => "其他"
            };
            var prior = last?[(item.Tab, item.Name)];
            return new InventoryTile(item.Name, group, Count(item),
                prior?.Count() == 1 ? Count(prior.First()) : null);
        }).ToArray();
    }

    partial void OnCategoryIndexChanged(int value) => Show(0);
    partial void OnQueryChanged(string value) => Show(0);
    partial void OnIncludeEmptyChanged(bool value) => Show(0);
    partial void OnChangesOnlyChanged(bool value) => Show(0);
    [RelayCommand] private void PreviousPage() => Show(_page - 1);
    [RelayCommand] private void NextPage() => Show(_page + 1);

    private void Show(int page)
    {
        if (_loading || CategoryIndex < 0 || CategoryIndex >= Groups.Length) return;
        var category = Groups[CategoryIndex];
        var group = _all.Where(i => i.Category == category).ToArray();
        var query = Query.Trim();
        var hits = group.Where(i => (ChangesOnly ? i.Change is not null and not 0 : IncludeEmpty || i.Count > 0)
            && i.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        var pages = (hits.Length + PageSize - 1) / PageSize;
        _page = Math.Clamp(page, 0, Math.Max(0, pages - 1));
        Tiles = hits.Skip(_page * PageSize).Take(PageSize).ToArray();
        HasPreviousPage = _page > 0;
        HasNextPage = _page + 1 < pages;
        PageLabel = $"{hits.Length:N0} {T("项")}   ·   {(_page < pages ? _page + 1 : 0)} / {pages}";
        EmptyMessage = hits.Length > 0 ? "" : !_hasCurrent ? T("当前账号暂无有效库存。")
            : group.Length == 0 ? T("最近的有效扫描未覆盖此分类，无法判断是否持有。")
            : ChangesOnly ? T("没有可确认的数量变化。") : T("暂无匹配物品，可清空搜索或包含零库存和未知项。");
    }
}
