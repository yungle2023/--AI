using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.Service.Agent;

/// <summary>按实际提交顺序判断身份。切号开始就使旧凭据失效，失败或取消时不回退到旧账号。</summary>
internal static class AccountIdentityState
{
    internal static AgentRunSnapshot? Latest(IEnumerable<AgentRunSnapshot> runs) =>
        runs.Where(run => run.TaskId is "verify_account" or "switch_account" or "scan_inventory"
                or "account_plan_batch" || run.RunKind is "account_plan_batch" or "inventory_scan" or "account_identity" ||
                run.SwitchAccount == true || run.Accounts is { Length: > 0 } ||
                run.RunKind == "account_plan" && run.ObservedUid is not null)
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
