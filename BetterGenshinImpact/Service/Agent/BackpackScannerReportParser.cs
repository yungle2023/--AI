using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace BetterGenshinImpact.Service.Agent;

/// <summary>
/// 解析 BackpackScanner 1.2.0 写出的 <c>扫描结果.txt</c>。
/// <para>
/// 页签标题「a/b 种」只表示「本次识别到的种类数 / 目录总数」，
/// <b>不是</b>扫描完成度。真实 coverage（complete / partial / failed / cancelled / early_stopped）
/// 只存在于 <c>createBackpackScanner().scan()</c> 的返回值 <c>tabStatus</c> / <c>pages[].coverage</c>，文本报告不含该字段。
/// </para>
/// <para>
/// 三态：×N（N>0）已确认；×? 未知；×0 仅在报告未见不完整信号时视为确认未持有
/// （上游仅在页签 complete / early_stopped 时写 ×0；取消/失败/未完结写 ×?）。
/// </para>
/// </summary>
internal static class BackpackScannerReportParser
{
    private enum Section { Header, Problems, Items }

    internal const string TimestampFormat = "yyyy-MM-dd HH:mm:ss";
    private static readonly Regex TimeLine = new(
        @"^时间：(?<time>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\s+耗时：(?<elapsed>[\d.]+)s\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SectionHeader = new(
        @"^【(?<tab>[^】]+)】(?<have>\d+)/(?<total>\d+)\s*种\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SummaryLine = new(
        @"^\s+(?<tab>.+?)\s+(?<count>\d+)\s*种$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ItemLine = new(
        @"^\s+(?<name>.+?)\s+×(?<count>\d+|\?)\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // 校验文本结构，不能用 observed/catalog 的比例推断扫描覆盖率。
    internal static bool MatchesLayout(string tab, TabKindCount counts,
        IEnumerable<(string Name, int? Count)> items, string sourceVersion)
    {
        var rows = 0;
        var positive = 0;
        var balances = 0;
        var zeroBalances = 0;
        foreach (var (name, count) in items)
        {
            rows++;
            if (count > 0) positive++;
            if (tab != "抽卡资源&摩拉" || name is not ("原石" or "摩拉")) continue;
            balances++;
            if (count == 0) zeroBalances++;
        }
        if (counts.ObservedKinds < 0 || counts.ObservedKinds > counts.CatalogKinds ||
            rows > counts.CatalogKinds) return false;
        if (tab is "养成道具" or "食物" or "材料" && rows != counts.CatalogKinds) return false;
        // 1.2.0 将两个余额的成功读数计入 observed，包括零。无版本的手动报告还可能使用旧的正数统计。
        if (tab == "抽卡资源&摩拉" && sourceVersion == "1.2.0")
            return balances == 2 && positive + zeroBalances == counts.ObservedKinds;
        return positive == counts.ObservedKinds ||
            sourceVersion == "unknown" && balances == 2 && positive + zeroBalances == counts.ObservedKinds;
    }

    internal static InventorySnapshot Parse(
        string reportText,
        string uid,
        string sourceVersion = "unknown",
        string? sourceHash = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uid);
        reportText ??= "";

        string scannedAt = "";
        double? elapsed = null;
        string? currentTab = null;
        var currentSection = Section.Header;
        var rawItems = new List<(string Name, int? Count, string? Tab)>();
        var problems = new List<string>();
        var tabKindCounts = new Dictionary<string, TabKindCount>(StringComparer.Ordinal);
        var tabOrder = new List<string>();
        Dictionary<string, int>? summary = null;
        var names = new HashSet<string>(StringComparer.Ordinal);

        foreach (var raw in reportText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) continue;

            var section = SectionHeader.Match(line);
            if (section.Success)
            {
                currentSection = Section.Items;
                currentTab = section.Groups["tab"].Value;
                if (!int.TryParse(section.Groups["have"].Value, out var have) ||
                    !int.TryParse(section.Groups["total"].Value, out var total) ||
                    !tabKindCounts.TryAdd(currentTab, new TabKindCount(have, total)))
                    problems.Add($"页签标题无效或重复：{line}");
                else
                    tabOrder.Add(currentTab);
                continue;
            }

            if (line.StartsWith("【问题】", StringComparison.Ordinal))
            {
                currentSection = Section.Problems;
                problems.Add(line);
                continue;
            }

            if (currentSection == Section.Problems)
            {
                problems.Add(line.TrimStart(' ', '·', '-', '*').Trim());
                continue;
            }

            if (currentSection == Section.Header)
            {
                if (line == "统计：")
                {
                    if (summary is not null) problems.Add("统计区重复");
                    summary = new(StringComparer.Ordinal);
                    continue;
                }
                if (summary is not null)
                {
                    var row = SummaryLine.Match(line);
                    if (!row.Success || !int.TryParse(row.Groups["count"].Value, out var count) ||
                        !summary.TryAdd(row.Groups["tab"].Value, count))
                        problems.Add($"统计行无效或重复：{line}");
                    continue;
                }
                var time = TimeLine.Match(line);
                if (time.Success)
                {
                    scannedAt = time.Groups["time"].Value;
                    if (double.TryParse(time.Groups["elapsed"].Value, NumberStyles.Float,
                            CultureInfo.InvariantCulture, out var seconds))
                        elapsed = seconds;
                }
                if (line.TrimStart() == "「未识别」" ||
                    line.StartsWith("【异常重复】", StringComparison.Ordinal))
                    problems.Add(line.TrimStart());
                continue;
            }

            var item = ItemLine.Match(line);
            if (item.Success)
            {
                var name = item.Groups["name"].Value.Trim();
                if (name.Length == 0 || !names.Add(name)) problems.Add($"物品名为空或重复：{name}");
                rawItems.Add((name, int.TryParse(item.Groups["count"].Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var count) ? count : null, currentTab));
            }
            else problems.Add($"无法解析物品明细：{line}");
        }

        if (summary is not null && (summary.Count != tabKindCounts.Count ||
            summary.Any(pair => !tabKindCounts.TryGetValue(pair.Key, out var counts) || counts.ObservedKinds != pair.Value)))
            problems.Add("统计与实际页签或种类数不一致");
        var byTab = rawItems.ToLookup(item => item.Tab);
        foreach (var (tab, counts) in tabKindCounts)
        {
            if (!MatchesLayout(tab, counts, byTab[tab].Select(row => (row.Name, row.Count)), sourceVersion))
                problems.Add($"页签「{tab}」的物品明细与统计不符");
        }

        if (!DateTime.TryParseExact(scannedAt, TimestampFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _))
            problems.Add("缺少有效的扫描时间");
        if (tabOrder.Count == 0)
            problems.Add("报告未包含任何扫描页签");
        var untrustedCounts = rawItems.Any(i => i.Count is null);
        var incomplete = problems.Count > 0 || untrustedCounts;
        var integrity = incomplete
            ? InventoryReportIntegrity.Incomplete
            : InventoryReportIntegrity.Usable;

        var items = new List<InventoryItemEntry>(rawItems.Count);
        foreach (var (name, count, tab) in rawItems)
        {
            if (count is null)
            {
                items.Add(new InventoryItemEntry(name, InventoryItemState.Unknown, null, tab));
                continue;
            }

            if (count > 0)
            {
                items.Add(new InventoryItemEntry(name, InventoryItemState.Confirmed, count, tab));
                continue;
            }

            // ×0：真实脚本只在页签 complete/early_stopped 时写出。
            // 文本没有 coverage；若整份报告已有不完整信号，保守标为未知。
            items.Add(incomplete
                ? new InventoryItemEntry(name, InventoryItemState.Unknown, null, tab)
                : new InventoryItemEntry(name, InventoryItemState.ConfirmedAbsent, 0, tab));
        }

        var tabStatus = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tab in tabOrder)
        {
            // 文本无法给出真实 coverage；不把 a/b 当成 complete/partial。
            tabStatus[tab] = incomplete ? "incomplete" : "unknown";
        }

        return new InventorySnapshot
        {
            Uid = uid,
            ScannedAt = scannedAt,
            ElapsedSeconds = elapsed,
            SourceScript = "BackpackScanner",
            SourceVersion = sourceVersion,
            SourceHash = sourceHash,
            Integrity = integrity,
            CoverageFromScriptReturn = false,
            Problems = problems,
            TabStatus = tabStatus,
            TabKindCounts = tabKindCounts,
            Items = items
        };
    }

}
