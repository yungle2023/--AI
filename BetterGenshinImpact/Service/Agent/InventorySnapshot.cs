using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace BetterGenshinImpact.Service.Agent;

/// <summary>背包物品在库存快照中的三态。</summary>
[JsonConverter(typeof(StringEnumConverter))]
internal enum InventoryItemState
{
    /// <summary>已确认持有数量（报告中的 ×N，N>0）。</summary>
    Confirmed,

    /// <summary>完整扫描后确认未持有（×0）。仅当页签 coverage 允许 absent 时可信。</summary>
    ConfirmedAbsent,

    /// <summary>未核实或识别失败（×? / 未扫到的页签 / 残缺报告中的未核实项）。</summary>
    Unknown
}

/// <summary>
/// 文本报告相对 JS 返回值的整体可用性。
/// 文本不含页签 coverage；只能根据【问题】/取消/×? 判断是否不完整。
/// </summary>
[JsonConverter(typeof(StringEnumConverter))]
internal enum InventoryReportIntegrity
{
    /// <summary>未见不完整信号；×0 可按脚本约定视为确认未持有（脚本仅在 complete/early_stopped 时写 ×0）。</summary>
    Usable,

    /// <summary>存在【问题】、取消语义或 ×?；页签完成度未知，未核实项不得当成确认未持有。</summary>
    Incomplete,

    /// <summary>来源未声明完成度（预留；文本解析不会主动标 Complete）。</summary>
    CoverageUnknown
}

internal sealed record InventoryItemEntry(
    string Name,
    InventoryItemState State,
    int? Count,
    string? Tab);

/// <summary>页签标题 a/b 只表示「扫到/持有种类数 / 目录总数」，不是扫描完成度。</summary>
internal sealed record TabKindCount(int ObservedKinds, int CatalogKinds);

internal sealed class InventorySnapshot
{
    public string Uid { get; init; } = "";
    public string ScannedAt { get; init; } = "";
    public double? ElapsedSeconds { get; init; }
    public string SourceScript { get; init; } = "BackpackScanner";
    public string SourceVersion { get; init; } = "";
    public string? SourceHash { get; init; }
    public InventoryReportIntegrity Integrity { get; init; } = InventoryReportIntegrity.CoverageUnknown;
    /// <summary>coverage 是否来自 JS 返回的 tabStatus；文本报告恒为 false。</summary>
    public bool CoverageFromScriptReturn { get; init; }
    public IReadOnlyList<string> Problems { get; init; } = Array.Empty<string>();
    /// <summary>页签 coverage。文本解析时为 unknown / incomplete，绝不由 a/b 推断 complete/partial。</summary>
    public IReadOnlyDictionary<string, string> TabStatus { get; init; } =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>());
    /// <summary>页签标题中的种类计数（ObservedKinds/CatalogKinds）。</summary>
    public IReadOnlyDictionary<string, TabKindCount> TabKindCounts { get; init; } =
        new ReadOnlyDictionary<string, TabKindCount>(new Dictionary<string, TabKindCount>());
    public IReadOnlyList<InventoryItemEntry> Items { get; init; } = Array.Empty<InventoryItemEntry>();

    internal InventoryItemEntry? Find(string name) =>
        Items.FirstOrDefault(i => string.Equals(i.Name, name, StringComparison.Ordinal));

    /// <summary>是否可作为「当前有效快照」覆盖 snapshot.json。</summary>
    internal bool IsAcceptableAsCurrent
    {
        get
        {
            if (Integrity != InventoryReportIntegrity.Usable || Problems.Count != 0 || Items.Count == 0 ||
                !DateTime.TryParseExact(ScannedAt, BackpackScannerReportParser.TimestampFormat,
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return false;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in Items)
            {
                if (string.IsNullOrWhiteSpace(item.Name) || !names.Add(item.Name) ||
                    item is not ({ State: InventoryItemState.Confirmed, Count: > 0 } or
                        { State: InventoryItemState.ConfirmedAbsent, Count: 0 })) return false;
            }
            if (TabKindCounts.Count == 0 || TabStatus.Count != TabKindCounts.Count ||
                TabKindCounts.Keys.Any(tab => string.IsNullOrWhiteSpace(tab) ||
                    !TabStatus.TryGetValue(tab, out var status) ||
                    (CoverageFromScriptReturn ? status is not ("complete" or "early_stopped") : status != "unknown")))
                return false;
            var byTab = Items.ToLookup(i => i.Tab);
            return byTab.All(group => group.Key is not null && TabKindCounts.ContainsKey(group.Key)) &&
                TabKindCounts.All(pair => BackpackScannerReportParser.MatchesLayout(pair.Key, pair.Value,
                    byTab[pair.Key].Select(i => (i.Name, i.Count)), SourceVersion));
        }
    }
}

internal sealed class InventorySnapshotDocument
{
    public int SchemaVersion { get; init; } = 1;
    public string Uid { get; init; } = "";
    public string ScannedAt { get; init; } = "";
    public double? ElapsedSeconds { get; init; }
    public string SourceScript { get; init; } = "BackpackScanner";
    public string SourceVersion { get; init; } = "";
    public string? SourceHash { get; init; }
    public string Integrity { get; init; } = "coverage_unknown";
    public bool CoverageFromScriptReturn { get; init; }
    public List<string> Problems { get; init; } = [];
    public Dictionary<string, string> TabStatus { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, TabKindCountDocument> TabKindCounts { get; init; } = new(StringComparer.Ordinal);
    public List<InventoryItemDocument> Items { get; init; } = [];

    internal InventorySnapshot ToSnapshot() => new()
    {
        Uid = Uid,
        ScannedAt = ScannedAt,
        ElapsedSeconds = ElapsedSeconds,
        SourceScript = SourceScript,
        SourceVersion = SourceVersion,
        SourceHash = SourceHash,
        Integrity = ParseIntegrity(Integrity),
        CoverageFromScriptReturn = CoverageFromScriptReturn,
        Problems = Problems.ToArray(),
        TabStatus = new ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(TabStatus, StringComparer.Ordinal)),
        TabKindCounts = new ReadOnlyDictionary<string, TabKindCount>(
            TabKindCounts.ToDictionary(
                kv => kv.Key,
                kv => new TabKindCount(kv.Value.ObservedKinds, kv.Value.CatalogKinds),
                StringComparer.Ordinal)),
        Items = Items.Select(i => new InventoryItemEntry(
            i.Name,
            ParseState(i.State),
            i.Count,
            i.Tab)).ToArray()
    };

    internal static InventorySnapshotDocument FromSnapshot(InventorySnapshot snapshot) => new()
    {
        Uid = snapshot.Uid,
        ScannedAt = snapshot.ScannedAt,
        ElapsedSeconds = snapshot.ElapsedSeconds,
        SourceScript = snapshot.SourceScript,
        SourceVersion = snapshot.SourceVersion,
        SourceHash = snapshot.SourceHash,
        Integrity = ToIntegrityString(snapshot.Integrity),
        CoverageFromScriptReturn = snapshot.CoverageFromScriptReturn,
        Problems = snapshot.Problems.ToList(),
        TabStatus = new Dictionary<string, string>(snapshot.TabStatus, StringComparer.Ordinal),
        TabKindCounts = snapshot.TabKindCounts.ToDictionary(
            kv => kv.Key,
            kv => new TabKindCountDocument
            {
                ObservedKinds = kv.Value.ObservedKinds,
                CatalogKinds = kv.Value.CatalogKinds
            },
            StringComparer.Ordinal),
        Items = snapshot.Items.Select(i => new InventoryItemDocument
        {
            Name = i.Name,
            State = ToStateString(i.State),
            Count = i.Count,
            Tab = i.Tab
        }).ToList()
    };

    private static InventoryItemState ParseState(string? state) => state switch
    {
        "confirmed" => InventoryItemState.Confirmed,
        "confirmed_absent" => InventoryItemState.ConfirmedAbsent,
        "unknown" => InventoryItemState.Unknown,
        _ => InventoryItemState.Unknown
    };

    private static string ToStateString(InventoryItemState state) => state switch
    {
        InventoryItemState.Confirmed => "confirmed",
        InventoryItemState.ConfirmedAbsent => "confirmed_absent",
        _ => "unknown"
    };

    private static InventoryReportIntegrity ParseIntegrity(string? value) => value switch
    {
        "usable" => InventoryReportIntegrity.Usable,
        "incomplete" => InventoryReportIntegrity.Incomplete,
        "coverage_unknown" => InventoryReportIntegrity.CoverageUnknown,
        _ => InventoryReportIntegrity.CoverageUnknown
    };

    private static string ToIntegrityString(InventoryReportIntegrity value) => value switch
    {
        InventoryReportIntegrity.Usable => "usable",
        InventoryReportIntegrity.Incomplete => "incomplete",
        _ => "coverage_unknown"
    };
}

internal sealed class TabKindCountDocument
{
    public int ObservedKinds { get; init; }
    public int CatalogKinds { get; init; }
}

internal sealed class InventoryItemDocument
{
    public string Name { get; init; } = "";
    public string State { get; init; } = "unknown";
    public int? Count { get; init; }
    public string? Tab { get; init; }
}
