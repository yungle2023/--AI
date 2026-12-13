using System;
using System.Collections.Generic;
using System.Linq;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.GameTask;

namespace BetterGenshinImpact.Service.Agent;

public sealed partial class PlanService
{
    // Read the same saved group and validate the same assets as plan submission.
    // Do not return JS settings, script contents or unrelated foreground applications.
    internal object InspectTask(string? groupName, AllConfig config, long configRevision, bool busy)
    {
        var issues = new List<PlanPreflightIssue>();
        object? group = null;
        if (groupName is not null)
        {
            var name = AssetName(groupName);
            var step = new AgentPlanStep("group", Group, name, name, true);
            var draft = new AgentAccountPlan(string.Empty, Day(null), 0, null, DateTimeOffset.UtcNow, "agent", [step]);
            var input = Freeze(draft);
            ValidateGroup(input, step, issues, config);
            var saved = ScriptGroup.FromJson(input.GroupJson[name]);
            var projects = saved.Projects.Where(p => p.Status == "Enabled").ToArray();
            var pathing = saved.Config?.PathingConfig;
            var routes = projects.Count(p => p.Type == "Pathing");
            var local = pathing is { Enabled: true };
            if (routes > 0 && local && string.IsNullOrWhiteSpace(pathing!.GuardianAvatarIndex))
                issues.Add(new("warning", "group_guardian_unset", "组内行走设置已启用但生存位为空，不会自动套用全局角色条件。"));
            else if (routes > 0 && local && pathing!.GuardianAvatarIndex is not ("1" or "2" or "3" or "4"))
                issues.Add(new("warning", "group_guardian_slot", "组内生存位应为实际队伍中的 1 至 4 号位。"));
            else if (routes > 0 && local && (!double.TryParse(pathing!.GuardianElementalSkillSecondInterval, out var seconds)
                    || !double.IsFinite(seconds) || seconds < 1))
                issues.Add(new("warning", "group_guardian_interval", "已指定生存位，请检查战技间隔，至少为 1 秒。"));

            group = new
            {
                name, routeCount = routes, enabledCount = projects.Length,
                projects = projects.Select(p => new { p.Type, p.Name, p.FolderName, repeatCount = p.RunNum }).ToArray(),
                pathing = routes == 0 ? null : new
                {
                    source = local ? "group" : "runtime_conditions",
                    // ScriptGroupProject adds the trigger unless explicitly disabled for the group.
                    addsAutoPick = pathing is not { Enabled: true, AutoPickEnabled: false },
                    partyName = local ? pathing!.PartyName : null,
                    mainSlot = local ? pathing!.MainAvatarIndex : null,
                    guardianSlot = local ? pathing!.GuardianAvatarIndex : null,
                    guardianInterval = local ? pathing!.GuardianElementalSkillSecondInterval : null,
                    guardianHold = local ? pathing!.GuardianElementalSkillLongPress : (bool?)null,
                    guardianOnStuck = local && pathing!.GuardianOnStuck
                }
            };
        }

        var window = ReadPlanWindow();
        if (CheckPlanWindow(window, false) is { } warning) issues.Add(warning);
        var runtime = TaskContext.Instance().Runtime;
        var attached = runtime?.Window.IsAlive == true;
        bool? foreground = attached ? runtime!.Window.IsForeground : null;
        if (attached && runtime!.Window.RequiresForeground && foreground == false)
            issues.Add(new("warning", "game_not_foreground", "已绑定的游戏窗口不在前台。"));
        return new
        {
            configRevision, busy, config.AgentAccessConfig.AllowWrite, config.AgentAccessConfig.AllowExecute,
            window, attached, foreground, requiresForeground = attached ? runtime!.Window.RequiresForeground : (bool?)null,
            capturing = attached && runtime!.Capture.IsCapturing,
            globalAutoPick = config.AutoPickConfig.Enabled, group, issues = issues.ToArray()
        };
    }
}
