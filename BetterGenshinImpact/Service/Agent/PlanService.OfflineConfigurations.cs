using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace BetterGenshinImpact.Service.Agent;

public sealed record OfflineBoardConfiguration(string Id, string Name, AgentPlanStep[] Steps);

public sealed partial class PlanService
{
    private string OfflineConfigurationsPath(string uid) =>
        Path.Combine(_user, "Configurations", Uid(uid) + ".json");

    internal string? GetConfigurationName(string uid, string? id)
    {
        if (id is null) return null;
        lock (_sync) return ReadOptional<OfflineBoardConfiguration[]>(OfflineConfigurationsPath(uid))?.
            FirstOrDefault(configuration => configuration.Id == id)?.Name;
    }

    internal OfflineBoardConfiguration[] GetOfflineConfigurations(string uid, AgentPlanStep[] initialSteps)
    {
        lock (_sync)
        {
            var path = OfflineConfigurationsPath(uid);
            if (ReadOptional<OfflineBoardConfiguration[]>(path) is { } existing) return existing;
            OfflineBoardConfiguration[] configured = [new(Guid.NewGuid().ToString("N"), "默认配置", initialSteps)];
            AgentRunService.WriteJsonAtomically(path, configured);
            return configured;
        }
    }

    internal OfflineBoardConfiguration SaveOfflineConfiguration(string uid, string? id, string name, AgentPlanStep[]? steps)
    {
        lock (_sync)
        {
            var path = OfflineConfigurationsPath(uid);
            var configurations = ReadOptional<List<OfflineBoardConfiguration>>(path) ?? [];
            name = name.Trim();
            if (name.Length is 0 or > 40)
                throw new PlanException("invalid_configuration_name", "配置名称需要填写 1 至 40 个字符。");
            if (configurations.Any(item => item.Id != id && string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new PlanException("duplicate_configuration_name", $"已经有名为「{name}」的配置。");

            OfflineBoardConfiguration configuration;
            if (id is null)
            {
                configuration = new(Guid.NewGuid().ToString("N"), name, steps ?? []);
                configurations.Add(configuration);
            }
            else
            {
                var index = configurations.FindIndex(item => item.Id == id);
                if (index < 0) throw new PlanException("configuration_not_found", "配置已删除，请重新选择。");
                configuration = configurations[index] with { Name = name, Steps = steps ?? configurations[index].Steps };
                configurations[index] = configuration;
            }

            AgentRunService.WriteJsonAtomically(path, configurations);
            return configuration;
        }
    }

    internal void DeleteOfflineConfiguration(string uid, string id)
    {
        lock (_sync)
        {
            var path = OfflineConfigurationsPath(uid);
            var configurations = ReadOptional<List<OfflineBoardConfiguration>>(path) ?? [];
            if (configurations.RemoveAll(item => item.Id == id) > 0)
                AgentRunService.WriteJsonAtomically(path, configurations);
        }
    }

    internal static string? ValidOfflineStart(IEnumerable<AgentPlanStep> steps, string? startId) =>
        startId is not null && steps.Any(step => step.StepId == startId && step.Enabled) ? startId : null;

    internal static AgentPlanStep[] OfflineExecutionPreview(AgentPlanStep[] steps, string? startId)
    {
        return steps.Skip(ExecutionStartIndex(steps, startId)).Where(step => step.Enabled).ToArray();
    }

    private static int ExecutionStartIndex(AgentPlanStep[] steps, string? startId) =>
        ValidOfflineStart(steps, startId) is { } start ? Array.FindIndex(steps, step => step.StepId == start) : 0;
}
