using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BetterGenshinImpact.Core.Config;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.Agent;

internal sealed record AgentSettingsOutcome(bool Success, string? ErrorCode, string? ErrorMessage, JObject Data)
{
    internal static AgentSettingsOutcome Ok(JObject data) => new(true, null, null, data);

    internal static AgentSettingsOutcome Fail(string code, string message, JObject? data = null) =>
        new(false, code, message, data ?? []);
}

/// <summary>
/// AI 设置接管服务。所有方法都须在 UI 线程调用（处理器通过 Dispatcher 调度）。
/// </summary>
internal sealed class AgentSettingsService(ConfigService config, AgentSettingsChangeLog log)
{
    internal const string NotCoveredHint = "本批只覆盖主配置 User/config.json。";

    internal static readonly string[] NotCovered =
    [
        "一条龙多套配置（User/OneDragon）", "配置组（User/ScriptGroup）及组内项目设置", "JS 脚本自带设置", "战斗策略文件"
    ];

    private const string MaskedValue = "***";

    // 仅传送点允许撤销时恢复整个空对象。日志不能提供任意要删除的父路径。
    private static bool IsStatue(SettingLeaf leaf) =>
        leaf.Key.StartsWith("tpConfig.reviveStatueOfTheSeven.", StringComparison.Ordinal);

    private static string? StatueHash(JsonObject document) =>
        document["tpConfig"]?["reviveStatueOfTheSeven"] is JsonObject statue
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(statue.ToJsonString())))
            : null;

    internal AgentSettingsChangeLog Log => log;

    internal AgentSettingsOutcome List(string? query, string? page, string? section, int offset, int limit)
    {
        var (document, revision) = config.ReadAgentDocument();
        var words = (query ?? "").Split([' ', '\t', '　'], StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word.ToLowerInvariant()).ToArray();
        IEnumerable<SettingLeaf> leaves = AgentSettingsCatalog.Instance.Leaves;
        if (!string.IsNullOrWhiteSpace(page))
        {
            leaves = leaves.Where(leaf => leaf.Page.Contains(page.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(section))
        {
            leaves = leaves.Where(leaf => leaf.Key.StartsWith(section.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (words.Length > 0)
        {
            leaves = leaves.Where(leaf =>
            {
                var haystack = $"{leaf.Key} {leaf.Label} {leaf.Description} {leaf.Page}".ToLowerInvariant();
                return words.All(haystack.Contains);
            });
        }

        var matched = leaves.ToArray();
        offset = Math.Max(0, offset);
        limit = Math.Clamp(limit, 1, 200);
        var items = new JArray(matched.Skip(offset).Take(limit).Select(leaf => ToItem(leaf, document)));
        return AgentSettingsOutcome.Ok(new JObject
        {
            ["revision"] = revision,
            ["total"] = matched.Length,
            ["offset"] = offset,
            ["items"] = items,
            ["notCovered"] = new JArray(NotCovered)
        });
    }

    internal AgentSettingsOutcome Get(IEnumerable<string> keys)
    {
        var (document, revision) = config.ReadAgentDocument();
        var values = new JObject();
        var unknown = new JArray();
        foreach (var key in keys.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var leaf = AgentSettingsCatalog.Instance.Find(key);
            if (leaf is null)
            {
                unknown.Add(key);
                continue;
            }

            values[leaf.Key] = ReadValue(leaf, document);
        }

        return AgentSettingsOutcome.Ok(new JObject { ["revision"] = revision, ["values"] = values, ["unknown"] = unknown });
    }

    internal AgentSettingsOutcome Set(JObject? changes, long expectedRevision, bool dryRun) =>
        SetCore(changes, expectedRevision, dryRun, null, false);

    private AgentSettingsOutcome SetCore(JObject? changes, long expectedRevision, bool dryRun,
        string? undoOf, bool clearStatue)
    {
        if (changes is null || !changes.HasValues)
        {
            return AgentSettingsOutcome.Fail("invalid_value", "changes 必须是包含至少一个设置键的对象。");
        }

        var unknown = new JArray();
        var forbidden = new JArray();
        var invalid = new JArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prepared = new List<(SettingLeaf Leaf, JsonNode? Node, object? Clr)>();
        foreach (var property in changes.Properties())
        {
            var leaf = AgentSettingsCatalog.Instance.Find(property.Name);
            if (leaf is null)
            {
                unknown.Add(property.Name);
                continue;
            }

            if (!leaf.CanWrite)
            {
                forbidden.Add(leaf.Key);
                continue;
            }

            if (!seen.Add(leaf.Key))
            {
                invalid.Add(new JObject { ["key"] = leaf.Key, ["reason"] = "同一设置键重复出现。" });
                continue;
            }

            if (TryConvert(leaf, property.Value, out var node, out var clr, out var reason))
            {
                prepared.Add((leaf, node, clr));
            }
            else
            {
                invalid.Add(new JObject { ["key"] = leaf.Key, ["reason"] = reason });
            }
        }

        if (unknown.Count > 0)
        {
            return AgentSettingsOutcome.Fail("unknown_setting", "存在不在设置目录中的键，整批未写入。请先用 list_settings 搜索。",
                new JObject { ["keys"] = unknown });
        }

        if (forbidden.Count > 0)
        {
            return AgentSettingsOutcome.Fail("setting_forbidden", "这些设置不允许 AI 修改（只读或属于 AI 自身权限），整批未写入。请让玩家在软件界面操作。",
                new JObject { ["keys"] = forbidden });
        }

        if (invalid.Count > 0)
        {
            return AgentSettingsOutcome.Fail("invalid_value", "存在无法接受的值，整批未写入。", new JObject { ["errors"] = invalid });
        }

        var creatingStatue = !dryRun && undoOf == null && prepared.Any(item => IsStatue(item.Leaf))
            && StatueHash(config.ReadAgentDocument().Document) == null;
        var batch = prepared
            .Select(item => new AgentSettingChange(item.Leaf, item.Node, cfg =>
            {
                if (clearStatue && IsStatue(item.Leaf))
                    cfg.TpConfig.ReviveStatueOfTheSeven = null;
                else
                    Apply(item.Leaf, cfg, item.Clr);
            }))
            .ToList();
        var result = config.SaveAgentSettings(batch, expectedRevision, dryRun, isUndo: undoOf != null);
        var errorData = new JObject { ["currentRevision"] = result.Revision };
        switch (result.ErrorCode)
        {
            case "revision_conflict":
                return AgentSettingsOutcome.Fail("revision_conflict", "配置已改变，请重新读取。", errorData);
            case "invalid_value":
                errorData["errors"] = new JArray(new JObject { ["key"] = "*", ["reason"] = result.Detail ?? "配置校验失败。" });
                return AgentSettingsOutcome.Fail("invalid_value", result.Detail ?? "设置校验失败，整批未写入。", errorData);
            case "save_failed":
                return AgentSettingsOutcome.Fail("save_failed", "配置写入失败，已保留当前设置值。", errorData);
        }

        var report = new JArray();
        var recordItems = new List<SettingChangeItem>();
        foreach (var (leaf, before, after, indirect) in result.Changes)
        {
            var changed = !JsonNode.DeepEquals(before, after);
            report.Add(new JObject
            {
                ["key"] = leaf.Key,
                ["indirect"] = indirect,
                ["before"] = Present(leaf, before),
                ["after"] = Present(leaf, after),
                ["changed"] = changed
            });
            if (changed)
            {
                recordItems.Add(new SettingChangeItem
                {
                    Key = leaf.Key,
                    Label = string.IsNullOrEmpty(leaf.Label) ? leaf.Key : leaf.Label,
                    Indirect = indirect,
                    Before = leaf.IsSecret ? MaskedValue : ToToken(before),
                    After = leaf.IsSecret ? MaskedValue : ToToken(after),
                    Secret = leaf.IsSecret,
                    HighRisk = leaf.HighRisk
                });
            }
        }

        var data = new JObject
        {
            ["saved"] = !dryRun && result.ErrorCode is null,
            ["dryRun"] = dryRun,
            ["revision"] = result.Revision,
            ["changes"] = report
        };
        if (!dryRun && recordItems.Count > 0)
        {
            var id = AgentSettingsChangeLog.NewId();
            try
            {
                log.Append(new SettingChangeRecord
                {
                    Id = id,
                    Time = DateTimeOffset.Now,
                    Source = undoOf == null ? "agent" : "player_undo",
                    CreatedReviveStatueHash = creatingStatue ? StatueHash(config.ReadAgentDocument().Document) : null,
                    RevisionBefore = expectedRevision,
                    RevisionAfter = result.Revision,
                    UndoOf = undoOf,
                    Changes = recordItems
                });
                data["changeId"] = id;
            }
            catch (Exception e)
            {
                data["logWarning"] = $"设置已保存，但修改记录写入失败：{e.Message}";
            }
        }

        var highRisk = recordItems.Where(item => item.HighRisk).Select(item => item.Key).ToArray();
        if (highRisk.Length > 0)
        {
            data["highRiskKeys"] = new JArray(highRisk);
        }

        if (result.Changes.Any(item => item.Leaf.RestartRequired))
        {
            data["restartRequired"] = true;
        }

        return result.ErrorCode is null
            ? AgentSettingsOutcome.Ok(data)
            : AgentSettingsOutcome.Fail(result.ErrorCode, result.Detail ?? "设置应用异常，请检查实际值。", data);
    }

    internal AgentSettingsOutcome ListChanges(int limit)
    {
        var all = log.ReadAll(out var badLines);
        var undoById = all.Where(r => r.UndoOf != null).ToLookup(r => r.UndoOf!);
        var items = new JArray(all.AsEnumerable().Reverse().Take(Math.Clamp(limit, 1, 200)).Select(record => new JObject
        {
            ["id"] = record.Id,
            ["time"] = record.Time,
            ["source"] = record.Source,
            ["revisionBefore"] = record.RevisionBefore,
            ["revisionAfter"] = record.RevisionAfter,
            ["undoOf"] = record.UndoOf,
            ["undone"] = undoById.Contains(record.Id),
            ["partialUndo"] = undoById[record.Id].LastOrDefault() is { } undo
                && AgentSettingsChangeLog.IsPartialUndo(record, undo),
            ["changes"] = new JArray(record.Changes.Select(change => new JObject
            {
                ["key"] = change.Key,
                ["indirect"] = change.Indirect,
                ["label"] = change.Label,
                ["before"] = change.Before,
                ["after"] = change.After,
                ["secret"] = change.Secret,
                ["highRisk"] = change.HighRisk
            }))
        }));
        return AgentSettingsOutcome.Ok(new JObject { ["items"] = items, ["skippedBadLines"] = badLines });
    }

    /// <summary>
    /// 撤销一次修改。只恢复当前值仍等于记录里「改后」值的键，其余视为已被覆盖并跳过。
    /// </summary>
    internal AgentSettingsOutcome Undo(string changeId)
    {
        var all = log.ReadAll(out _);
        var record = all.FirstOrDefault(item => item.Id == changeId);
        if (record is null)
        {
            return AgentSettingsOutcome.Fail("change_not_found", "找不到这条修改记录。");
        }

        if (AgentSettingsChangeLog.IsUndone(all, changeId))
        {
            return AgentSettingsOutcome.Fail("already_undone", "这条修改已经撤销过。");
        }

        var (document, revision) = config.ReadAgentDocument();
        var restore = new JObject();
        var skipped = new JArray();
        var clearStatue = record.CreatedReviveStatueHash != null && record.CreatedReviveStatueHash == StatueHash(document);
        foreach (var item in record.Changes)
        {
            var leaf = AgentSettingsCatalog.Instance.Find(item.Key);
            if (item.Secret || leaf?.IsSecret == true)
            {
                skipped.Add(new JObject { ["key"] = item.Key, ["reason"] = "密钥类设置不记录原值，无法撤销。" });
            }
            else if (leaf is null || !leaf.CanWrite)
            {
                skipped.Add(new JObject { ["key"] = item.Key, ["reason"] = "该设置当前不可写。" });
            }
            else if (IsStatue(leaf) && record.CreatedReviveStatueHash != null && !clearStatue)
            {
                skipped.Add(new JObject { ["key"] = item.Key, ["reason"] = "新建的传送点已被修改，已整体跳过。" });
            }
            else if (!JToken.DeepEquals(ToToken(ReadNode(document, leaf)), item.After))
            {
                skipped.Add(new JObject { ["key"] = item.Key, ["reason"] = "当前值已被其它修改覆盖，已跳过。" });
            }
            else
            {
                restore[leaf.Key] = item.Before?.DeepClone();
            }
        }

        if (!restore.HasValues)
        {
            return AgentSettingsOutcome.Fail("nothing_to_undo", "没有可以撤销的设置。",
                new JObject { ["skipped"] = skipped });
        }

        var outcome = SetCore(restore, revision, false, changeId, clearStatue);
        if (outcome.Success)
        {
            outcome.Data["skipped"] = skipped;
        }

        return outcome;
    }

    private static void Apply(SettingLeaf leaf, AllConfig config, object? value)
    {
        // 缺失父对象时清空一个可空字段属于无变化，不能因此生成默认传送坐标。
        var parent = leaf.ResolveParent(config, createMissing: value != null);
        if (parent is null)
        {
            if (value is null) return;
            throw new InvalidOperationException("无法创建设置所属对象。");
        }
        leaf.Steps[^1].Set!(parent, value);
    }

    private static JsonNode? ReadNode(JsonObject document, SettingLeaf leaf)
    {
        JsonNode? node = document;
        foreach (var segment in leaf.JsonPath)
        {
            node = (node as JsonObject)?[segment];
            if (node is null)
            {
                return null;
            }
        }

        return node;
    }

    private static JToken ToToken(JsonNode? node) => node is null ? JValue.CreateNull() : JToken.Parse(node.ToJsonString());

    private static JToken ReadValue(SettingLeaf leaf, JsonObject document) => Present(leaf, ReadNode(document, leaf));

    private static JToken Present(SettingLeaf leaf, JsonNode? node)
    {
        if (!leaf.IsSecret)
        {
            return ToToken(node);
        }

        var isSet = node switch
        {
            null => false,
            JsonValue value when value.TryGetValue<string>(out var text) => !string.IsNullOrEmpty(text),
            JsonArray array => array.Count > 0,
            JsonObject obj => obj.Count > 0,
            _ => true
        };
        return new JObject { ["isSet"] = isSet };
    }

    private static JObject ToItem(SettingLeaf leaf, JsonObject document)
    {
        var item = new JObject
        {
            ["key"] = leaf.Key,
            ["label"] = leaf.Label,
            ["page"] = leaf.Page,
            ["description"] = leaf.Description,
            ["type"] = leaf.Type,
            ["policy"] = leaf.Policy,
            ["highRisk"] = leaf.HighRisk,
            ["restartRequired"] = leaf.RestartRequired,
            ["value"] = ReadValue(leaf, document)
        };
        if (leaf.EnumValues is not null)
        {
            item["enumValues"] = new JArray(leaf.EnumValues.Select(entry =>
                new JObject { ["value"] = entry.Value, ["name"] = entry.Name }));
        }

        if (!leaf.IsSecret)
        {
            item["default"] = ToToken(leaf.Default);
        }

        return item;
    }

    private static bool TryConvert(SettingLeaf leaf, JToken token, out JsonNode? node, out object? clr, out string reason)
    {
        node = null;
        clr = null;
        reason = "";
        var type = leaf.ValueType;
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        try
        {
            if (token.Type == JTokenType.Null && type.IsValueType && Nullable.GetUnderlyingType(type) is null)
            {
                reason = "该设置不接受 null。";
                return false;
            }

            if (underlying.IsEnum && token.Type != JTokenType.Null)
            {
                var flags = underlying.IsDefined(typeof(FlagsAttribute), false);
                object? parsed = null;
                if (token.Type == JTokenType.String)
                {
                    var text = ((string?)token) ?? "";
                    if (long.TryParse(text, out var number))
                    {
                        parsed = Enum.ToObject(underlying, number);
                    }
                    else if (Enum.TryParse(underlying, text, true, out var byName))
                    {
                        parsed = byName;
                    }
                }
                else if (token.Type == JTokenType.Integer)
                {
                    parsed = Enum.ToObject(underlying, (long)token);
                }

                if (parsed is null || (!flags && !Enum.IsDefined(underlying, parsed)))
                {
                    reason = $"可选值：{string.Join('、', leaf.EnumValues!.Select(entry => $"{entry.Name}({entry.Value})"))}。";
                    return false;
                }

                clr = parsed;
            }
            else
            {
                var raw = JsonNode.Parse(token.ToString(Formatting.None));
                clr = raw is null ? null : raw.Deserialize(type, ConfigService.JsonOptions);
                if (clr is null && type.IsValueType && Nullable.GetUnderlyingType(type) is null)
                {
                    reason = "该设置不接受 null。";
                    return false;
                }
            }

            node = clr is null ? null
                : leaf.UsesStringEnum ? JsonValue.Create(clr.ToString())
                : System.Text.Json.JsonSerializer.SerializeToNode(clr, type, ConfigService.JsonOptions);
            return true;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or Newtonsoft.Json.JsonException
                                      or InvalidOperationException or FormatException or NotSupportedException
                                      or OverflowException or ArgumentException)
        {
            reason = leaf.IsSecret ? "密钥格式无法识别。" : $"值与类型 {leaf.Type} 不匹配：{e.Message}";
            return false;
        }
    }
}
