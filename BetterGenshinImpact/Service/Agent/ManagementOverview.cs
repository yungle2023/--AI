using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace BetterGenshinImpact.Service.Agent;

internal sealed record ManagementOverview(string Day, AccountOverview[] Accounts, CenterRoster Roster);

internal sealed record AccountOverview(string Uid, string? Note, AgentAccountPlan? Plan,
    AccountGoals? Goals, InventorySnapshot? Inventory, AgentRunSnapshot? LatestPlanRun,
    bool PlanError, bool GoalError, bool InventoryError, bool HistoryError,
    InventorySnapshot? Previous, InventorySnapshot? Attempt, string[] InventoryWarnings);

/// <summary>只读取本安装目录内的快照。打开窗口不创建资料、不清理旧字段、不触发运行恢复。</summary>
internal sealed class ManagementOverviewReader(PlanService plans)
{
    internal ManagementOverview Read()
    {
        var day = plans.Day(null);
        var registry = new ManagementRoster(plans).Read();
        var roster = registry.Entries.Where(x => !x.Removed).ToArray();
        var goals = new GoalService(plans.UserRoot);
        var inventory = new InventoryStore(plans.UserRoot);
        var history = TryRead(() => TodayRuns(day, roster.Select(a => a.Uid)), out var historyError);

        var accounts = roster.Select(account =>
        {
            var uid = PlanService.Uid(account.Uid);
            var plan = TryRead(() => plans.Get(uid, day), out var planError);
            if (plan?.Steps.Any(step => step == null) == true)
            {
                planError = true;
                plan = null;
            }
            var saved = TryRead(() => goals.GetSaved(uid), out var goalError);
            var (current, previous, attempt, warnings) = inventory.LoadSet(uid);
            var inventoryError = current is null && File.Exists(inventory.SnapshotPath(uid));
            return new AccountOverview(uid, account.Note, plan, saved, current,
                history?.GetValueOrDefault(uid), planError, goalError, inventoryError, historyError,
                previous, attempt, warnings);
        }).ToArray();
        return new(day, accounts, registry);
    }

    private Dictionary<string, AgentRunSnapshot> TodayRuns(string day, IEnumerable<string> uids)
    {
        var directory = Path.Combine(plans.UserRoot, "AgentRuns");
        var result = new Dictionary<string, AgentRunSnapshot>();
        if (!Directory.Exists(directory)) return result;

        var allowed = uids.ToHashSet(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(directory, "run_*.json"))
        {
            var run = AgentRunService.TryReadRunFile(path);
            if (run is null || !AgentRunService.IsValidRunId(run.RunId) ||
                Path.GetFileNameWithoutExtension(path) != run.RunId || run.Accounts?.Any(x => x == null) == true)
                continue;

            IEnumerable<string> candidates = run.RunKind == "account_plan" && run.Uid is { } single
                ? [single] : run.Accounts?.Select(x => x.Uid) ?? [];
            foreach (var uid in candidates)
            {
                if (uid == null || !allowed.Contains(uid)) continue;
                var entry = AgentRunService.ProjectPlanHistory(run, $"{uid}/{day}");
                if (entry?.Uid != uid || entry.Day != day) continue;
                if (!result.TryGetValue(uid, out var prior) || entry.CreatedAt > prior.CreatedAt ||
                    entry.CreatedAt == prior.CreatedAt && string.CompareOrdinal(entry.RunId, prior.RunId) > 0)
                    result[uid] = entry;
            }
        }
        return result;
    }

    private static T? TryRead<T>(Func<T?> read, out bool failed) where T : class
    {
        failed = false;
        try { return read(); }
        catch (Exception ex) when (ex is PlanException or IOException or UnauthorizedAccessException or JsonException)
        {
            failed = true;
            return null;
        }
    }
}
