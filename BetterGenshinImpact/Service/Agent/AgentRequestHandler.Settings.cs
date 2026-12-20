using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Service.Instance;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.Agent;

internal sealed partial class AgentRequestHandler
{
    private AgentSettingsService CreateSettingsService()
    {
        var userRoot = _plans?.UserRoot ?? Path.Combine(NormalizeRoot(_getInstallRoot()), "User");
        return new AgentSettingsService(_configService!, new AgentSettingsChangeLog(AgentSettingsChangeLog.DefaultPath(userRoot)));
    }

    private async Task<InstanceIpcEnvelope> DispatchSettingAsync(
        InstanceIpcEnvelope request, CancellationToken cancellationToken)
    {
        if (_configService is null || !_isApplicationReady())
        {
            return InstanceIpcEnvelope.Failure(request, "not_ready", "BetterGI 设置服务尚未就绪。");
        }

        if (!TryValidateInstallRoot(request, out var rootMismatch))
        {
            return rootMismatch!;
        }

        var keyToken = request.Data?["key"];
        var key = keyToken?.Type == JTokenType.String ? keyToken.Value<string>() : null;
        var leaf = key is null ? null : AgentSettingsCatalog.Instance.Find(key);
        if (leaf is null)
        {
            return InstanceIpcEnvelope.Failure(request, "unknown_setting", "设置键不在设置目录中，请先用 list_settings 搜索。");
        }

        JToken? valueToken = null;
        long expectedRevision = 0;
        if (request.Operation == AgentOperations.SetSetting)
        {
            if (request.Data is not JObject reqObj || !reqObj.TryGetValue("value", out valueToken))
            {
                return InstanceIpcEnvelope.Failure(request, "invalid_value", "缺少设置值 value。");
            }

            if (!TryParsePositiveRevision(request.Data?["expectedRevision"], out expectedRevision))
            {
                return InstanceIpcEnvelope.Failure(request, "invalid_revision", "expectedRevision 必须为正的 64 位整数。");
            }
        }

        InstanceIpcEnvelope AccessSetting()
        {
            if (!_isAgentEnabled())
            {
                return InstanceIpcEnvelope.Failure(request, "agent_disabled_by_user", "玩家已暂停外部 AI 控制接入。");
            }

            var settings = CreateSettingsService();
            if (request.Operation == AgentOperations.GetSetting)
            {
                var current = settings.Get([leaf.Key]);
                var val = current.Data["values"]?[leaf.Key]?.DeepClone();
                var rev = current.Data.Value<long>("revision");
                return InstanceIpcEnvelope.Response(request, new JObject
                {
                    ["key"] = leaf.Key,
                    ["value"] = val,
                    ["currentRevision"] = rev
                });
            }

            if (!AllowWrite)
            {
                return InstanceIpcEnvelope.Failure(request, "agent_write_denied", "玩家已关闭外部 AI 写入权限。");
            }

            if (!leaf.CanWrite)
            {
                return InstanceIpcEnvelope.Failure(request, "setting_forbidden", "该设置不允许 AI 修改，请让玩家在软件界面操作。");
            }

            var outcome = settings.Set(new JObject { [leaf.Key] = valueToken!.DeepClone() }, expectedRevision, dryRun: false);
            if (outcome.Success || outcome.ErrorCode == "apply_failed")
            {
                // 兼容原单键响应，同时保留联动明细、重启提示和修改记录写入警告。
                var data = outcome.Data;
                var requested = data["changes"]?.FirstOrDefault(item => (string?)item["key"] == leaf.Key);
                data["key"] = leaf.Key;
                data["value"] = requested?["after"]?.DeepClone();
                data["currentRevision"] = data.Value<long>("revision");
                return outcome.Success
                    ? InstanceIpcEnvelope.Response(request, data)
                    : InstanceIpcEnvelope.Failure(request, outcome.ErrorCode!, outcome.ErrorMessage!, data);
            }

            if (outcome.ErrorCode is "revision_conflict" or "save_failed")
            {
                var current = settings.Get([leaf.Key]);
                var currentVal = current.Data["values"]?[leaf.Key]?.DeepClone();
                var currentRev = outcome.Data.Value<long?>("currentRevision") ?? current.Data.Value<long>("revision");
                var data = new JObject
                {
                    ["key"] = leaf.Key,
                    ["value"] = currentVal,
                    ["currentRevision"] = currentRev,
                    ["saved"] = false
                };
                return InstanceIpcEnvelope.Failure(request, outcome.ErrorCode, outcome.ErrorMessage!, data);
            }

            return InstanceIpcEnvelope.Failure(request, outcome.ErrorCode!, outcome.ErrorMessage!,
                outcome.Data.HasValues ? outcome.Data : null);
        }

        return await RunOnUiDispatcherAsync(request, AccessSetting, "BetterGI 界面未及时处理设置请求。", cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<InstanceIpcEnvelope> DispatchSettingsV2Async(
        InstanceIpcEnvelope request, CancellationToken cancellationToken)
    {
        if (_configService is null || !_isApplicationReady())
        {
            return InstanceIpcEnvelope.Failure(request, "not_ready", "BetterGI 设置服务尚未就绪。");
        }

        if (!TryValidateInstallRoot(request, out var rootMismatch))
        {
            return rootMismatch!;
        }

        var data = request.Data as JObject ?? new JObject();
        string? query = null, page = null, section = null;
        int offset = 0, limit = request.Operation == AgentOperations.ListSettingChanges ? 20 : 50;
        string[]? keys = null;
        JObject? changes = null;
        long expectedRevision = 0;
        var dryRun = false;

        switch (request.Operation)
        {
            case AgentOperations.ListSettings:
                if (!TryReadOptionalString(data, "query", out query, out var err1)) return InstanceIpcEnvelope.Failure(request, "invalid_argument", err1!);
                if (!TryReadOptionalString(data, "page", out page, out var err2)) return InstanceIpcEnvelope.Failure(request, "invalid_argument", err2!);
                if (!TryReadOptionalString(data, "section", out section, out var err3)) return InstanceIpcEnvelope.Failure(request, "invalid_argument", err3!);
                if (!TryReadOptionalInt(data, "offset", 0, out offset, out var err4)) return InstanceIpcEnvelope.Failure(request, "invalid_argument", err4!);
                if (!TryReadOptionalInt(data, "limit", 50, out limit, out var err5)) return InstanceIpcEnvelope.Failure(request, "invalid_argument", err5!);
                break;

            case AgentOperations.GetSettings:
                if (data["keys"] is not JArray arr || arr.Count == 0
                    || arr.Any(item => item.Type != JTokenType.String || string.IsNullOrWhiteSpace(item.Value<string>())))
                {
                    return InstanceIpcEnvelope.Failure(request, "invalid_argument", "keys 必须为非空字符串数组。");
                }

                keys = arr.Values<string>().Select(k => k!.Trim()).ToArray();
                break;

            case AgentOperations.SetSettings:
                if (data["changes"] is not JObject changeObj || !changeObj.HasValues)
                {
                    return InstanceIpcEnvelope.Failure(request, "invalid_value", "changes 必须为包含至少一个设置键的 JSON 对象。");
                }

                changes = changeObj;
                if (!TryParsePositiveRevision(data["expectedRevision"], out expectedRevision))
                {
                    return InstanceIpcEnvelope.Failure(request, "invalid_revision", "expectedRevision 必须为正的 64 位整数。");
                }

                if (data["dryRun"] is { Type: not JTokenType.Null } dryToken)
                {
                    if (dryToken.Type != JTokenType.Boolean)
                    {
                        return InstanceIpcEnvelope.Failure(request, "invalid_argument", "dryRun 必须为布尔值。");
                    }

                    dryRun = dryToken.Value<bool>();
                }

                break;

            case AgentOperations.ListSettingChanges:
                if (!TryReadOptionalInt(data, "limit", 20, out limit, out var err6)) return InstanceIpcEnvelope.Failure(request, "invalid_argument", err6!);
                break;
        }

        InstanceIpcEnvelope Execute()
        {
            if (!_isAgentEnabled())
            {
                return InstanceIpcEnvelope.Failure(request, "agent_disabled_by_user", "玩家已暂停外部 AI 控制接入。");
            }

            if (request.Operation == AgentOperations.SetSettings && !AllowWrite)
            {
                return InstanceIpcEnvelope.Failure(request, "agent_write_denied", "玩家已关闭外部 AI 写入权限。");
            }

            var settings = CreateSettingsService();
            var outcome = request.Operation switch
            {
                AgentOperations.ListSettings => settings.List(query, page, section, offset, limit),
                AgentOperations.GetSettings => settings.Get(keys!),
                AgentOperations.SetSettings => settings.Set(changes, expectedRevision, dryRun),
                AgentOperations.ListSettingChanges => settings.ListChanges(limit),
                _ => AgentSettingsOutcome.Fail("unsupported_agent_operation", $"不支持的设置操作：{request.Operation}")
            };

            return outcome.Success
                ? InstanceIpcEnvelope.Response(request, outcome.Data)
                : InstanceIpcEnvelope.Failure(request, outcome.ErrorCode!, outcome.ErrorMessage!,
                    outcome.Data.HasValues ? outcome.Data : null);
        }

        return await RunOnUiDispatcherAsync(request, Execute, "BetterGI 界面未及时处理设置请求。", cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool TryParsePositiveRevision(JToken? token, out long revision)
    {
        revision = 0;
        return token?.Type == JTokenType.Integer
               && long.TryParse(token.ToString(Formatting.None), NumberStyles.None,
                   CultureInfo.InvariantCulture, out revision)
               && revision >= 1;
    }

    private static bool TryReadOptionalString(JObject data, string key, out string? value, out string? error)
    {
        value = null;
        error = null;
        var token = data[key];
        if (token is null || token.Type == JTokenType.Null) return true;
        if (token.Type == JTokenType.String)
        {
            value = token.Value<string>();
            return true;
        }

        error = $"{key} 必须为字符串。";
        return false;
    }

    private static bool TryReadOptionalInt(JObject data, string key, int defaultValue, out int value, out string? error)
    {
        value = defaultValue;
        error = null;
        var token = data[key];
        if (token is null || token.Type == JTokenType.Null) return true;
        if (token.Type == JTokenType.Integer && int.TryParse(token.ToString(Formatting.None),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        error = $"{key} 必须为整数。";
        return false;
    }
}
