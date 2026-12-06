using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Script.Group;

namespace BetterGenshinImpact.Service.Agent;

/// <summary>
/// Shared plan-scope script-group loop: Shell guard, skip policy, cancel, and per-project execution.
/// Production wires ScriptService hooks; tests inject a project executor without starting the game.
/// </summary>
internal sealed record PlanScriptGroupResult(int Executed, int Skipped);

internal sealed class PlanScriptGroupRunner(
    Func<ScriptGroupProject, CancellationToken, Task> executeProject,
    Func<ScriptGroupProject, bool>? shouldSkip = null,
    Func<CancellationToken, Task>? beforeEach = null,
    bool delayBetweenProjects = true)
{
    internal static ScriptGroupProject[] RequireEnabledProjects(IEnumerable<ScriptGroupProject> projects, string groupName)
    {
        var enabled = projects.Where(p => p.Status == "Enabled").ToArray();
        if (enabled.Length == 0) throw new AgentTaskFailureException("empty_script_group", groupName);
        if (enabled.Any(p => p.Type == "Shell"))
            throw new AgentTaskFailureException("unsupported_shell_project", groupName);
        return enabled;
    }

    internal async Task<PlanScriptGroupResult> RunAsync(IEnumerable<ScriptGroupProject> projects, string groupName, CancellationToken ct)
    {
        var enabled = RequireEnabledProjects(projects, groupName);
        var executed = 0;
        var skipped = 0;
        foreach (var project in enabled)
        {
            for (var i = 0; i < Math.Max(project.RunNum, 0); i++)
            {
                ct.ThrowIfCancellationRequested();
                if (shouldSkip?.Invoke(project) == true)
                {
                    skipped += project.RunNum - i;
                    break;
                }
                if (i == 0 && beforeEach != null) await beforeEach(ct);
                await executeProject(project, ct);
                executed++;
                if (delayBetweenProjects) await Task.Delay(1000, ct);
            }
        }
        return new(executed, skipped);
    }
}