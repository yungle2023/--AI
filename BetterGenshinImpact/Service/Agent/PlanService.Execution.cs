using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.Core.Script.Project;
using Newtonsoft.Json;

namespace BetterGenshinImpact.Service.Agent;

internal sealed record FrozenPlan(AgentAccountPlan Plan, OneDragonFlowConfig? Template,
    Dictionary<string, string> GroupJson, AgentInputAsset[] Assets,
    IReadOnlyDictionary<string, OfflineBoardSettings> StepSettings, int StartIndex,
    IReadOnlyDictionary<string, PlanScriptSource> Scripts)
{
    internal Func<string, string, string, bool>? SaveBossProgress { get; init; }
    internal Action? ClearStartOnSuccess { get; init; }
}

internal sealed record PlanScriptSource(string ProjectPath, string ManifestJson, string MainCode);

public sealed partial class PlanService
{
    internal AgentSubmitRunOutcome Submit(AgentRunService runs, string uid, string? day, long expected,
        string? requestId, AllConfig config, long revision)
    {
        lock (_sync)
        {
            var date = Day(day);
            return runs.SubmitPlan($"{Uid(uid)}/{date}", requestId, revision, config, () =>
            {
                var plan = Get(uid, date);
                CheckRevision(plan, expected);
                var frozen = Freeze(plan);
                return frozen with
                {
                    SaveBossProgress = (stepId, previous, updated) =>
                        TrySaveBossProgress(frozen.Plan, stepId, previous, updated),
                    ClearStartOnSuccess = frozen.StartIndex > 0 && frozen.Plan.OfflineNextStepId is { } startId
                        ? () => TryClearOfflineStart(frozen.Plan, startId)
                        : null
                };
            });
        }
    }

    internal bool TryClearOfflineStart(AgentAccountPlan plan, string consumedStartId)
    {
        AgentAccountPlan saved;
        lock (_sync)
        {
            var current = Get(plan.Uid, plan.Day);
            if (current is null || !string.Equals(current.OfflineNextStepId, consumedStartId, StringComparison.Ordinal))
                return false;

            saved = current with
            {
                OfflineNextStepId = null,
                PlanRevision = checked(current.PlanRevision + 1),
                UpdatedAt = DateTimeOffset.UtcNow,
                UpdatedBy = "run"
            };
            AgentRunService.WriteJsonAtomically(PlanPath(plan.Uid, plan.Day), saved);
        }

        Saved?.Invoke(saved);
        return true;
    }

    internal bool TrySaveBossProgress(AgentAccountPlan plan, string stepId, string previous, string updated)
    {
        AgentAccountPlan saved;
        lock (_sync)
        {
            var current = Get(plan.Uid, plan.Day);
            if (current is null) return false;
            var index = Array.FindIndex(current.Steps, step => step.StepId == stepId &&
                step.DriverType == Builtin && step.EntryRef == "auto_boss" && step.OfflineSettingsJson == previous);
            if (index < 0) return false;

            var steps = current.Steps.ToArray();
            steps[index] = steps[index] with { OfflineSettingsJson = updated };
            saved = current with
            {
                Steps = steps,
                PlanRevision = checked(current.PlanRevision + 1),
                UpdatedAt = DateTimeOffset.UtcNow,
                UpdatedBy = "run"
            };
            AgentRunService.WriteJsonAtomically(PlanPath(plan.Uid, plan.Day), saved);
        }
        Saved?.Invoke(saved);
        return true;
    }

    internal FrozenPlan Preflight(string uid, string? day)
    {
        lock (_sync) return Freeze(Get(uid, day));
    }

    private bool IsPlanScriptGroup(string name)
    {
        try
        {
            var group = JsonConvert.DeserializeObject<ScriptGroup>(Decode(ReadBytes(AssetPath("ScriptGroup", name))));
            return group?.Projects is { } projects &&
                projects.All(project => project is not null && (project.Status != "Enabled" || project.Type != "Shell"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or PlanException)
        {
            return false;
        }
    }

    private FrozenPlan Freeze(AgentAccountPlan? plan)
    {
        if (plan is null) throw new PlanException("plan_not_found", "该账号在所选日期没有已保存的计划。");
        var startIndex = ExecutionStartIndex(plan.Steps, plan.OfflineNextStepId);
        var stepsToRun = plan.Steps.Skip(startIndex).Where(step => step.Enabled).ToArray();
        if (stepsToRun.Length == 0) throw new PlanException("no_enabled_steps", "至少启用一个步骤。");
        var assets = new Dictionary<string, AgentInputAsset>(StringComparer.Ordinal);
        var groups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var scripts = new Dictionary<string, PlanScriptSource>(StringComparer.OrdinalIgnoreCase);
        OneDragonFlowConfig? template = null;
        var settings = new Dictionary<string, OfflineBoardSettings>(StringComparer.Ordinal);

        string Capture(string path, string kind)
        {
            var bytes = ReadBytes(path);
            var assetRef = Path.GetRelativePath(_user, path).Replace('\\', '/');
            assets[assetRef] = new(kind, assetRef, Convert.ToHexString(SHA256.HashData(bytes)));
            return Decode(bytes);
        }

        var needsTemplate = stepsToRun.Any(s => s.OfflineSettingsJson is null && s.DriverType == Builtin &&
            Builtins.Single(b => b.EntryRef == s.EntryRef).RequiresTemplate);
        if (needsTemplate)
        {
            if (plan.TemplateName is null)
                throw new PlanException("template_required", "此步骤需要任务配置。");
            try
            {
                template = JsonConvert.DeserializeObject<OneDragonFlowConfig>(
                    Capture(AssetPath("OneDragon", plan.TemplateName), "template")) ?? throw new InvalidDataException("空模板");
            }
            catch (PlanException) { throw; }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                throw new PlanException("template_not_found", $"找不到模板「{plan.TemplateName}」。");
            }
            catch (Exception ex) { throw new PlanException("invalid_plan_template", $"模板「{plan.TemplateName}」：{ex.Message}"); }
        }

        foreach (var step in stepsToRun)
        {
            try
            {
                if (step.DriverType == Builtin)
                {
                    var entry = Builtins.Single(b => b.EntryRef == step.EntryRef);
                    if (entry.RequiresTemplate && step.OfflineSettingsJson is { } json)
                    {
                        settings.Add(step.StepId, OfflineBoardSettings.Parse(json));
                        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                        var assetRef = $"plan/steps/{step.StepId}/settings";
                        assets.Add(assetRef, new("step_settings", assetRef, Convert.ToHexString(SHA256.HashData(bytes))));
                    }
                    continue;
                }
                if (step.DriverType != Group) throw new PlanException("unknown_entry", step.DriverType);
                if (groups.ContainsKey(step.EntryRef)) continue;
                var groupJson = Capture(AssetPath("ScriptGroup", step.EntryRef), "script_group");
                var group = ScriptGroup.FromJson(groupJson);
                var enabled = group.Projects.Where(p => p.Status == "Enabled").ToArray();
                if (enabled.Length == 0) throw new PlanException("empty_script_group", "配置组没有启用的项目。");
                foreach (var p in enabled)
                {
                    if (p.Type == "Shell") throw new PlanException("unsupported_shell_project", "配置组包含启用的 Shell 项目。");
                    if (p.RunNum < 1) throw new PlanException("invalid_repeat_count", $"项目「{p.Name}」执行次数为零。");
                    switch (p.Type)
                    {
                        case "Javascript":
                            if (scripts.ContainsKey(p.FolderName)) break;
                            var folder = Path.Combine(_user, "JsScript", AssetName(p.FolderName));
                            var manifestJson = Capture(Path.Combine(folder, "manifest.json"), "js_manifest");
                            var manifest = Manifest.FromJson(manifestJson);
                            var main = ChildPath(folder, manifest.Main);
                            manifest.Validate(folder);
                            var code = Capture(main, "js_main");
                            if (string.IsNullOrWhiteSpace(code))
                                throw new InvalidDataException("JS 主入口为空。");
                            scripts.Add(p.FolderName, new(folder, manifestJson, code));
                            break;
                        case "KeyMouse":
                            RequireFile(ChildPath(Path.Combine(_user, "KeyMouseScript"), p.Name));
                            break;
                        case "Pathing":
                            RequireFile(ChildPath(Path.Combine(_user, "AutoPathing"), Path.Combine(p.FolderName, p.Name)));
                            break;
                        default: throw new PlanException("unsupported_project", $"未知项目类型「{p.Type}」。");
                    }
                }
                groups.Add(step.EntryRef, groupJson);
            }
            catch (Exception ex)
            {
                throw new PlanException((ex as PlanException)?.Code ?? "invalid_plan_asset",
                    $"步骤「{step.DisplayName}」：{ex.Message}", new { step.StepId });
            }
        }

        return new(plan, template, groups, assets.Values.ToArray(), settings, startIndex, scripts);
    }

    private static string ChildPath(string folder, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) ||
            relative.Split('/', '\\').Any(part => part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new PlanException("invalid_asset_ref", $"无效的相对路径「{relative}」。");
        var fullPath = Path.GetFullPath(relative, folder);
        var prefix = Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new PlanException("invalid_asset_ref", $"资产路径超出目录「{relative}」。");
        return fullPath;
    }
    private static void RequireFile(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("文件不存在", path);
    }
}
