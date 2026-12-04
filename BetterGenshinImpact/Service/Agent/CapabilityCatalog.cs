using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask;

namespace BetterGenshinImpact.Service.Agent;

/// <summary>
/// 从 BetterGenshinImpact 程序集与配置模型动态生成能力目录（避免手写硬编码列表）。
/// </summary>
public static class CapabilityCatalog
{
    private static readonly Lazy<CachedCatalog> Cached = new(BuildFromAssembly);

    public static AgentCapabilitiesResponse Build(long configRevision, string installRoot)
    {
        var catalog = Cached.Value;
        var skillsCandidate = Path.Combine(installRoot, BetterGiChannel.SkillsRelativeDir);

        return new AgentCapabilitiesResponse
        {
            Channel = BetterGiChannel.ChannelId,
            ApiVersion = BetterGiChannel.AgentApiVersion,
            ConfigRevision = configRevision,
            Operations = AgentOperations.Supported,
            RunnableTasks = AgentRunService.SupportedTaskIds,
            SoloTasks = catalog.SoloTasks,
            RealtimeTriggers = catalog.RealtimeTriggers,
            ConfigSections = catalog.ConfigSections,
            SkillsDirectory = Directory.Exists(skillsCandidate) ? skillsCandidate : null
        };
    }

    private static CachedCatalog BuildFromAssembly()
    {
        var assembly = typeof(AllConfig).Assembly;
        var configSections = typeof(AllConfig)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead
                        && p.PropertyType.IsClass
                        && p.PropertyType != typeof(string)
                        && p.Name.EndsWith("Config", StringComparison.Ordinal))
            .Select(p => p.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        var configSectionSet = new HashSet<string>(configSections, StringComparer.OrdinalIgnoreCase);

        Type[] allTypes;
        try
        {
            allTypes = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            allTypes = ex.Types.Where(t => t is not null).Cast<Type>().ToArray();
        }

        var soloTasks = allTypes
            .Where(t => t is { IsClass: true, IsAbstract: false, IsPublic: true }
                        && typeof(ISoloTask).IsAssignableFrom(t))
            .Select(t =>
            {
                var baseStem = StripSuffix(t.Name, "Task");
                var candidateSection = $"{baseStem}Config";
                var taskId = ToSnakeCase(baseStem);
                return new AgentSoloTaskDescriptor
                {
                    Id = taskId,
                    Name = TryReadSoloTaskName(t, baseStem),
                    TypeName = t.FullName ?? t.Name,
                    ConfigSection = configSectionSet.TryGetValue(candidateSection, out var matched) ? matched : null,
                    HasParameterlessConstructor = t.GetConstructor(Type.EmptyTypes) is not null,
                    Runnable = AgentRunService.IsSupportedTask(taskId)
                };
            })
            .OrderBy(d => d.Id, StringComparer.Ordinal)
            .ToArray();

        var triggers = allTypes
            .Where(t => t is { IsClass: true, IsAbstract: false }
                        && typeof(ITaskTrigger).IsAssignableFrom(t)
                        && !string.Equals(t.Name, "TestTrigger", StringComparison.Ordinal))
            .Select(t =>
            {
                var baseStem = StripSuffix(t.Name, "Trigger");
                var candidateSection = $"{baseStem}Config";
                return new AgentTriggerDescriptor
                {
                    Id = ToSnakeCase(baseStem),
                    Name = TryReadTriggerName(t, baseStem),
                    TypeName = t.FullName ?? t.Name,
                    ConfigSection = configSectionSet.TryGetValue(candidateSection, out var matched) ? matched : null
                };
            })
            .OrderBy(d => d.Id, StringComparer.Ordinal)
            .ToArray();

        return new CachedCatalog(soloTasks, triggers, configSections);
    }

    private static string TryReadSoloTaskName(Type taskType, string fallback)
    {
        try
        {
            var uninitialized = (ISoloTask)RuntimeHelpers.GetUninitializedObject(taskType);
            var name = uninitialized.Name;
            return !string.IsNullOrWhiteSpace(name) ? name : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private static string TryReadTriggerName(Type triggerType, string fallback)
    {
        try
        {
            var uninitialized = (ITaskTrigger)RuntimeHelpers.GetUninitializedObject(triggerType);
            var name = uninitialized.Name;
            return !string.IsNullOrWhiteSpace(name) ? name : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private static string StripSuffix(string name, string suffix)
    {
        return name.EndsWith(suffix, StringComparison.Ordinal) && name.Length > suffix.Length
            ? name[..^suffix.Length]
            : name;
    }

    internal static string ToSnakeCase(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(identifier.Length + 8);
        for (var i = 0; i < identifier.Length; i++)
        {
            var ch = identifier[i];
            if (char.IsUpper(ch))
            {
                if (i > 0 && (char.IsLower(identifier[i - 1])
                              || char.IsDigit(identifier[i - 1])
                              || (i + 1 < identifier.Length && char.IsLower(identifier[i + 1]))))
                {
                    sb.Append('_');
                }

                sb.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    private sealed record CachedCatalog(
        AgentSoloTaskDescriptor[] SoloTasks,
        AgentTriggerDescriptor[] RealtimeTriggers,
        string[] ConfigSections);
}
