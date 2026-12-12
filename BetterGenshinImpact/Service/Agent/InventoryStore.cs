using System;
using System.IO;
using System.Threading;
using BetterGenshinImpact.Core.Config;
using Newtonsoft.Json;

namespace BetterGenshinImpact.Service.Agent;

/// <summary>
/// 按已核验 UID 保存 / 读取库存快照。路径：<c>User\Inventory\&lt;uid&gt;\snapshot.json</c>。
/// <para>
/// 仅 <see cref="InventorySnapshot.IsAcceptableAsCurrent"/> 的结果会写入/替换当前有效快照；
/// 残缺、取消、失败结果写入 <c>snapshot.attempt.json</c>，不覆盖当前有效数据。
/// 覆盖有效快照前会复制为 <c>snapshot.previous.json</c>。
/// </para>
/// </summary>
internal sealed class InventoryStore
{
    private static readonly object Gate = new();

    private readonly string _userRoot;

    internal InventoryStore() : this(Global.Absolute("User"))
    {
    }

    internal InventoryStore(string userRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userRoot);
        _userRoot = userRoot;
    }

    internal string DirectoryFor(string uid) => Path.Combine(_userRoot, "Inventory", PlanService.Uid(uid));

    internal string SnapshotPath(string uid) => Path.Combine(DirectoryFor(uid), "snapshot.json");

    internal string PreviousSnapshotPath(string uid) => Path.Combine(DirectoryFor(uid), "snapshot.previous.json");

    internal string AttemptSnapshotPath(string uid) => Path.Combine(DirectoryFor(uid), "snapshot.attempt.json");

    /// <summary>
    /// 保存扫描结果。残缺/取消/失败不会替换当前有效快照；<see cref="Load"/> 仍返回上一份有效数据。
    /// </summary>
    internal InventorySaveResult Save(InventorySnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var uid = PlanService.Uid(snapshot.Uid);
        var document = InventorySnapshotDocument.FromSnapshot(snapshot);
        lock (Gate)
        {
            ct.ThrowIfCancellationRequested();
            var path = SnapshotPath(uid);
            if (!snapshot.IsAcceptableAsCurrent)
            {
                var attempt = AttemptSnapshotPath(uid);
                AgentRunService.WriteJsonAtomically(attempt, document, ct);
                return new InventorySaveResult(false, attempt, File.Exists(path) ? path : null);
            }

            var current = File.Exists(path) ? ReadFile(path, uid) : null;
            if (current is not null && string.CompareOrdinal(snapshot.ScannedAt, current.ScannedAt) < 0)
                throw new PlanException("stale_inventory_report", "此报告早于当前库存快照。");
            if (current?.SourceHash is { } hash && hash == snapshot.SourceHash)
                return new InventorySaveResult(false, null, path);
            AgentRunService.WriteJsonAtomically(path, document, ct,
                current is null ? null : PreviousSnapshotPath(uid));
            return new InventorySaveResult(true, null, path);
        }
    }

    /// <summary>读取当前有效快照；残缺 attempt 不会出现在这里。</summary>
    internal InventorySnapshot? Load(string uid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uid);
        var path = SnapshotPath(uid);
        if (!File.Exists(path)) return null;
        return ReadFile(path, uid);
    }

    internal InventorySnapshot? LoadPrevious(string uid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uid);
        var path = PreviousSnapshotPath(uid);
        if (!File.Exists(path)) return null;
        return ReadFile(path, uid);
    }

    internal InventorySnapshot? LoadAttempt(string uid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uid);
        var path = AttemptSnapshotPath(uid);
        if (!File.Exists(path)) return null;
        return ReadFile(path, uid);
    }

    internal (InventorySnapshot? Current, InventorySnapshot? Previous, InventorySnapshot? Attempt) LoadSet(string uid)
    {
        lock (Gate) return (Load(uid), LoadPrevious(uid), LoadAttempt(uid));
    }

    private static InventorySnapshot ReadFile(string path, string uid)
    {
        var json = File.ReadAllText(path);
        var document = JsonConvert.DeserializeObject<InventorySnapshotDocument>(json)
            ?? throw new InvalidDataException($"无法解析库存快照：{path}");
        if (!string.Equals(document.Uid, uid, StringComparison.Ordinal))
            throw new InvalidDataException("库存快照 UID 与所属目录不一致。");
        return document.ToSnapshot();
    }
}

internal sealed record InventorySaveResult(
    bool CurrentReplaced,
    string? AttemptPath,
    string? CurrentPath);
