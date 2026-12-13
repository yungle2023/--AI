using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.Core.Script.Project;
using BetterGenshinImpact.GameTask.AutoFight;

namespace BetterGenshinImpact.Service.Agent;

internal sealed record LocalPlanAsset(string AssetRef, string DisplayName, string? Format = null, string? Version = null);
internal sealed record LocalAssetPage(string Kind, LocalPlanAsset[] Items, int? NextOffset);
internal sealed record LocalGroupProject(string? Kind, string? AssetRef, int RepeatCount);
internal sealed record GroupGuardian(long Slot, long IntervalSeconds, bool Hold, bool OnStuck);
internal sealed record CreatedScriptGroup(AgentPlanEntry Entry, int ProjectCount, string? StrategyRef);

public sealed partial class PlanService
{
    internal event Action<ScriptGroup>? ScriptGroupCreated;
    private const string RouteAsset = "route";
    private const string JsAsset = "js";
    private const string StrategyAsset = "strategy";

    internal LocalAssetPage ListLocalAssets(string? kind, string? query, int offset, int limit)
    {
        var root = LocalAssetRoot(kind);
        var items = EnumerateLocalAssets(kind!, root)
            .Where(item => string.IsNullOrWhiteSpace(query) ||
                item.AssetRef.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.AssetRef, StringComparer.OrdinalIgnoreCase)
            .Skip(offset).Take(limit + 1).ToArray();
        return new(kind!, items.Take(limit).ToArray(), items.Length > limit ? offset + limit : null);
    }

    private string LocalAssetRoot(string? kind) => Path.Combine(_user, kind switch
    {
        RouteAsset => "AutoPathing",
        JsAsset => "JsScript",
        StrategyAsset => "AutoFight",
        _ => throw new PlanException("invalid_asset_kind", "kind 必须为 route、js 或 strategy。")
    });

    private static IEnumerable<LocalPlanAsset> EnumerateLocalAssets(string kind, string root)
    {
        if (!Directory.Exists(root)) yield break;
        if (kind == JsAsset)
        {
            foreach (var folder in Directory.EnumerateDirectories(root))
            {
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) continue;
                Manifest manifest;
                try { manifest = ReadLocalManifest(folder); }
                catch (PlanException) { continue; }
                yield return new(Path.GetFileName(folder), manifest.Name, "js", manifest.Version);
            }
            yield break;
        }

        var paths = kind == RouteAsset
            ? Directory.EnumerateFiles(root, "*.json", RecursiveAssets)
            : Directory.EnumerateFiles(root, "*", RecursiveAssets).Where(path =>
                Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase) ||
                Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase));
        foreach (var path in paths)
        {
            var relative = AssetRef(root, path);
            if (kind == RouteAsset)
            {
                yield return new(relative, Path.GetFileNameWithoutExtension(path), "json");
                continue;
            }
            var strategy = Path.ChangeExtension(relative, null);
            if (strategy is "根据队伍自动选择" or AutoFightParam.ComboStrategyName) continue;
            var (resolved, format) = AutoFightParam.ResolveStrategyPath(strategy, root);
            if (Path.GetFullPath(resolved).Equals(path, StringComparison.OrdinalIgnoreCase))
                yield return new(strategy, Path.GetFileNameWithoutExtension(path), format);
        }
    }

    internal CreatedScriptGroup CreateScriptGroup(string? name, LocalGroupProject[] projects, string? strategyRef,
        GroupGuardian? guardian = null)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.Any(char.IsControl))
            throw new PlanException("invalid_group_name", "配置组名称须为 1 至 80 个字符。");
        var target = AssetPath("ScriptGroup", name);
        ScriptGroup group;
        lock (_sync)
        {
            if (File.Exists(target)) throw GroupExists(name);

            group = new ScriptGroup { Name = name };
            if (guardian is not null)
            {
                if (guardian.Slot is < 1 or > 4 || guardian.IntervalSeconds is < 1 or > int.MaxValue ||
                    projects.Any(p => p.Kind != RouteAsset))
                    throw new PlanException("invalid_guardian", "生存位只适用于纯路线组，请使用 1 至 4 号位和正整数战技间隔。");
                var pathing = group.Config.PathingConfig;
                pathing.Enabled = true;
                pathing.GuardianAvatarIndex = guardian.Slot.ToString(System.Globalization.CultureInfo.InvariantCulture);
                pathing.GuardianElementalSkillSecondInterval = guardian.IntervalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                pathing.GuardianElementalSkillLongPress = guardian.Hold;
                pathing.GuardianOnStuck = guardian.OnStuck;
            }
            foreach (var item in projects)
            {
                var project = BuildLocalProject(item);
                project.Index = group.Projects.Count + 1;
                project.RunNum = item.RepeatCount;
                group.AddProject(project);
            }

            if (strategyRef is not null)
            {
                if (strategyRef is "根据队伍自动选择" or AutoFightParam.ComboStrategyName)
                    throw new PlanException("invalid_asset_ref", "请选择本地战斗策略文件。");
                var root = LocalAssetRoot(StrategyAsset);
                var strategy = LocalReference(root, strategyRef);
                var (file, _) = AutoFightParam.ResolveStrategyPath(strategy, root);
                RequireLocalFile(root, file, strategyRef);
                strategyRef = strategy;
                group.Config.PathingConfig.AutoFightConfig.StrategyName = Path.ChangeExtension(Path.GetRelativePath(root, file), null);
            }

            // Validate the native serialization before publishing the file to either UI or MCP.
            var step = new AgentPlanStep("group", Group, name, name, true);
            var draft = new AgentAccountPlan(string.Empty, Day(null), 0, null, DateTimeOffset.UtcNow, "agent", [step]);
            var input = Freeze(draft, group);
            var issues = new List<PlanPreflightIssue>();
            ValidateGroup(input, step, issues);
            RequireNoPreflightErrors(issues);

            try { group.WriteToFileAtomically(target, overwrite: false); }
            catch (IOException) when (File.Exists(target)) { throw GroupExists(name); }
        }
        ScriptGroupCreated?.Invoke(group);
        return new(new(Group, name, name, false), projects.Length, strategyRef);
    }

    private ScriptGroupProject BuildLocalProject(LocalGroupProject item)
    {
        if (item.Kind == RouteAsset)
        {
            var root = LocalAssetRoot(RouteAsset);
            var relative = LocalReference(root, item.AssetRef);
            if (!Path.GetExtension(relative).Equals(".json", StringComparison.OrdinalIgnoreCase))
                throw new PlanException("invalid_asset_ref", "路线引用须指向本地 JSON 文件。");
            RequireLocalFile(root, ChildPath(root, relative), relative);
            return ScriptGroupProject.BuildPathingProject(Path.GetFileName(relative), Path.GetDirectoryName(relative) ?? "");
        }
        if (item.Kind == JsAsset)
        {
            var id = AssetName(item.AssetRef ?? "");
            var root = LocalAssetRoot(JsAsset);
            var folder = ChildPath(root, id);
            RequireLocalFile(root, Path.Combine(folder, "manifest.json"), id);
            var manifest = ReadLocalManifest(folder);
            RequireLocalFile(root, ChildPath(folder, manifest.Main), id);
            return new ScriptGroupProject(manifest.Name, id, "Javascript");
        }
        throw new PlanException("invalid_group_project", "配置组项目的 kind 必须为 route 或 js。");
    }

    private static Manifest ReadLocalManifest(string folder)
    {
        try
        {
            var manifestPath = Path.Combine(folder, "manifest.json");
            RequireLocalFile(folder, manifestPath, "manifest.json");
            var manifest = Manifest.FromJson(Decode(ReadBytes(manifestPath)));
            var entry = ChildPath(folder, manifest.Main);
            manifest.ValidateFiles(folder);
            RequireLocalFile(folder, entry, manifest.Main);
            return manifest;
        }
        catch (Exception ex)
        {
            throw new PlanException("invalid_script_manifest", $"无法读取脚本「{Path.GetFileName(folder)}」的清单。{ex.Message}");
        }
    }

    private static string LocalReference(string root, string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
            throw new PlanException("invalid_asset_ref", "请提供资产目录返回的相对引用。");
        foreach (var part in reference.Split('/', '\\')) AssetName(part);
        return AssetRef(root, ChildPath(root, reference));
    }

    private static void RequireLocalFile(string root, string path, string reference)
    {
        path = Path.GetFullPath(path);
        if (!File.Exists(path))
            throw new PlanException("local_asset_not_found", $"本地资产「{reference}」不存在。");
        for (var part = path; !part.Equals(root, StringComparison.OrdinalIgnoreCase); part = Path.GetDirectoryName(part)!)
        {
            if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                throw new PlanException("invalid_asset_ref", $"资产「{reference}」包含重解析点。");
        }
    }

    private static string AssetRef(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static PlanException GroupExists(string name) =>
        new("script_group_exists", $"配置组「{name}」已存在，请使用其他名称。");
}
