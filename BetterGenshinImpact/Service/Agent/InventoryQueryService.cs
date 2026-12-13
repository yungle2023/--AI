using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.Service.Agent;

/// <summary>
/// 只读读取按 UID 归档的库存：当前有效快照，以及上一份有效 / 最近一次残缺尝试（若有）。
/// 不存在则明确返回 found=false；不编造、不启动游戏。
/// 文本报告无法可靠给出页签 coverage，因此此处不做会把未知覆盖成确认的页签增量合并。
/// </summary>
internal sealed class InventoryQueryService
{
    private readonly InventoryStore _store;

    internal InventoryQueryService(InventoryStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    internal InventoryQueryService(string userRoot) : this(new InventoryStore(userRoot))
    {
    }

    internal InventoryQueryService() : this(new InventoryStore())
    {
    }

    internal InventoryQueryReport Get(string? uid, string[]? names = null, string[]? tabs = null)
    {
        string normalized;
        try
        {
            normalized = PlanService.Uid(uid);
        }
        catch (PlanException ex)
        {
            return new InventoryQueryReport
            {
                Success = false,
                Found = false,
                ErrorCode = ex.Code,
                ErrorMessage = ex.Message
            };
        }

        var (current, previous, attempt, warnings) = _store.LoadSet(normalized);
        var previousInfo = ToRelated(previous, "previous", _store.PreviousSnapshotPath(normalized), names, tabs);
        var attemptInfo = ToRelated(attempt, "attempt", _store.AttemptSnapshotPath(normalized), names, tabs);

        if (current is null)
        {
            return new InventoryQueryReport
            {
                Success = true,
                Found = false,
                StorageWarnings = warnings,
                Uid = normalized,
                Items = names is null ? null : ToItems(null, names, tabs),
                Message = $"UID {normalized} 尚无当前有效库存快照。",
                HasPrevious = previousInfo?.Found == true,
                HasAttempt = attemptInfo?.Found == true,
                Previous = previousInfo,
                Attempt = attemptInfo,
                PreviousPath = FileExists(_store.PreviousSnapshotPath(normalized))
                    ? _store.PreviousSnapshotPath(normalized) : null,
                AttemptPath = FileExists(_store.AttemptSnapshotPath(normalized))
                    ? _store.AttemptSnapshotPath(normalized) : null
            };
        }

        return FromSnapshot(current, normalized, previousInfo, attemptInfo, names, tabs, warnings);
    }

    private InventoryQueryReport FromSnapshot(
        InventorySnapshot snapshot,
        string normalized,
        InventoryRelatedSnapshotInfo? previous,
        InventoryRelatedSnapshotInfo? attempt, string[]? names, string[]? tabs, string[] warnings)
    {
        return new InventoryQueryReport
        {
            Success = true,
            Found = true,
            StorageWarnings = warnings,
            Uid = snapshot.Uid,
            ScannedAt = snapshot.ScannedAt,
            ElapsedSeconds = snapshot.ElapsedSeconds,
            SourceScript = snapshot.SourceScript,
            SourceVersion = snapshot.SourceVersion,
            SourceHash = snapshot.SourceHash,
            Integrity = ToIntegrity(snapshot.Integrity),
            CoverageFromScriptReturn = snapshot.CoverageFromScriptReturn,
            ItemCount = snapshot.Items.Count,
            ConfirmedCount = snapshot.Items.Count(i => i.State == InventoryItemState.Confirmed),
            ConfirmedAbsentCount = snapshot.Items.Count(i => i.State == InventoryItemState.ConfirmedAbsent),
            UnknownCount = snapshot.Items.Count(i => i.State == InventoryItemState.Unknown),
            Problems = snapshot.Problems.ToArray(),
            SnapshotPath = _store.SnapshotPath(normalized),
            Items = ToItems(snapshot, names, tabs),
            HasPrevious = previous?.Found == true,
            HasAttempt = attempt?.Found == true,
            Previous = previous,
            Attempt = attempt,
            PreviousPath = FileExists(_store.PreviousSnapshotPath(normalized))
                ? _store.PreviousSnapshotPath(normalized) : null,
            AttemptPath = FileExists(_store.AttemptSnapshotPath(normalized))
                ? _store.AttemptSnapshotPath(normalized) : null,
            MergePolicyNote =
                "当前不按页签把残缺结果合并进有效快照：文本报告无可靠 coverage，避免把未知覆盖成确认。残缺只保留在 attempt；有效快照保持上一份 usable。"
        };
    }

    private static InventoryRelatedSnapshotInfo? ToRelated(
        InventorySnapshot? snapshot, string kind, string path, string[]? names, string[]? tabs)
    {
        if (snapshot is null) return null;
        return new InventoryRelatedSnapshotInfo
        {
            Found = true,
            Kind = kind,
            Path = path,
            ScannedAt = snapshot.ScannedAt,
            Integrity = ToIntegrity(snapshot.Integrity),
            ItemCount = snapshot.Items.Count,
            ConfirmedCount = snapshot.Items.Count(i => i.State == InventoryItemState.Confirmed),
            ConfirmedAbsentCount = snapshot.Items.Count(i => i.State == InventoryItemState.ConfirmedAbsent),
            UnknownCount = snapshot.Items.Count(i => i.State == InventoryItemState.Unknown),
            Problems = snapshot.Problems.ToArray(),
            Items = ToItems(snapshot, names, tabs)
        };
    }

    private static InventoryQueryItem[] ToItems(InventorySnapshot? snapshot, string[]? names, string[]? tabs)
    {
        IEnumerable<InventoryItemEntry> items = snapshot?.Items ?? [];
        if (tabs is { Length: > 0 })
            items = items.Where(i => i.Tab is not null && tabs.Contains(i.Tab, StringComparer.Ordinal));
        if (names is { Length: > 0 })
        {
            var lookup = items.ToLookup(i => i.Name, StringComparer.Ordinal);
            items = names.Distinct(StringComparer.Ordinal).Select(name =>
                lookup[name].FirstOrDefault() ?? new InventoryItemEntry(name, InventoryItemState.Unknown, null, null));
        }
        return items.Select(i => new InventoryQueryItem
        {
            Name = i.Name,
            State = i.State switch
            {
                InventoryItemState.Confirmed => "confirmed",
                InventoryItemState.ConfirmedAbsent => "confirmed_absent",
                _ => "unknown"
            },
            Count = i.Count,
            Tab = i.Tab
        }).ToArray();
    }

    private static string ToIntegrity(InventoryReportIntegrity value) => value switch
    {
        InventoryReportIntegrity.Usable => "usable",
        InventoryReportIntegrity.Incomplete => "incomplete",
        _ => "coverage_unknown"
    };

    private static bool FileExists(string path) => System.IO.File.Exists(path);
}

internal sealed class InventoryQueryReport
{
    public string[] StorageWarnings { get; init; } = [];
    public bool Success { get; init; }
    public bool Found { get; init; }
    public string? Uid { get; init; }
    public string? Message { get; init; }
    public string? ScannedAt { get; init; }
    public double? ElapsedSeconds { get; init; }
    public string? SourceScript { get; init; }
    public string? SourceVersion { get; init; }
    public string? SourceHash { get; init; }
    public string? Integrity { get; init; }
    public bool? CoverageFromScriptReturn { get; init; }
    public int? ItemCount { get; init; }
    public int? ConfirmedCount { get; init; }
    public int? ConfirmedAbsentCount { get; init; }
    public int? UnknownCount { get; init; }
    public string[]? Problems { get; init; }
    public string? SnapshotPath { get; init; }
    public InventoryQueryItem[]? Items { get; init; }
    public bool HasPrevious { get; init; }
    public bool HasAttempt { get; init; }
    public string? PreviousPath { get; init; }
    public string? AttemptPath { get; init; }
    public InventoryRelatedSnapshotInfo? Previous { get; init; }
    public InventoryRelatedSnapshotInfo? Attempt { get; init; }
    public string? MergePolicyNote { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>上一份有效快照或最近一次残缺尝试的只读摘要（含物品列表）。</summary>
internal sealed class InventoryRelatedSnapshotInfo
{
    public bool Found { get; init; }
    public string? Kind { get; init; }
    public string? Path { get; init; }
    public string? ScannedAt { get; init; }
    public string? Integrity { get; init; }
    public int? ItemCount { get; init; }
    public int? ConfirmedCount { get; init; }
    public int? ConfirmedAbsentCount { get; init; }
    public int? UnknownCount { get; init; }
    public string[]? Problems { get; init; }
    public InventoryQueryItem[]? Items { get; init; }
}

internal sealed class InventoryQueryItem
{
    public string Name { get; init; } = "";
    public string State { get; init; } = "unknown";
    public int? Count { get; init; }
    public string? Tab { get; init; }
}
