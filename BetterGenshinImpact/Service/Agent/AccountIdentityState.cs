using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace BetterGenshinImpact.Service.Agent;

/// <summary>按提交顺序判断身份。账号计划提交后即使首次验号失败或取消，也不能回退到旧账号。</summary>
internal static class AccountIdentityState
{
    internal static readonly DateTimeOffset HostStartedAt = GetHostStartTime();

    private static DateTimeOffset GetHostStartTime()
    {
        using var process = Process.GetCurrentProcess();
        return process.StartTime;
    }

    // Windows 可能复用进程号。旧运行记录仍可查询，但不能证明本次启动时的在线账号。
    internal static bool IsCurrentHost(AgentRunSnapshot run, DateTimeOffset? hostStartedAt = null) =>
        run.HostProcessId == Environment.ProcessId && run.CreatedAt >= (hostStartedAt ?? HostStartedAt);

    internal static AgentRunSnapshot? Latest(IEnumerable<AgentRunSnapshot> runs) =>
        runs.Where(run => run.TaskId is "verify_account" or "switch_account" or "scan_inventory"
                or "account_plan" or "account_plan_batch" ||
                run.RunKind is "account_plan" or "account_plan_batch" or "inventory_scan" or "account_identity" ||
                run.SwitchAccount == true || run.Accounts is { Length: > 0 })
            .OrderByDescending(run => run.CreatedAt)
            .ThenByDescending(run => run.EndedAt ?? DateTimeOffset.MaxValue)
            .ThenByDescending(run => run.RunId, StringComparer.Ordinal)
            .FirstOrDefault();

    internal static string? VerifiedUid(AgentRunSnapshot? latest)
    {
        if (latest is not { State: AgentRunStates.Succeeded }) return null;
        if (latest.Accounts is { Length: > 0 } accounts)
        {
            var last = accounts.MaxBy(account => account.ExecutionOrder);
            return last is { State: "succeeded", ExecutionOrder: > 0 } ? last.ObservedUid : null;
        }
        return latest.ObservedUid;
    }
}
