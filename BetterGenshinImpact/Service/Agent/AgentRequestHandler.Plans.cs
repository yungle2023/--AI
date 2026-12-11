using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Service.Instance;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.Agent;

internal sealed partial class AgentRequestHandler
{
    private async Task<InstanceIpcEnvelope> DispatchPlanAsync(InstanceIpcEnvelope request, CancellationToken ct)
    {
        if (_plans is null || _runService is null || !_isApplicationReady())
            return InstanceIpcEnvelope.Failure(request, "not_ready", "BetterGI 计划服务尚未就绪。");
        if (!TryValidateInstallRoot(request, out var rootMismatch)) return rootMismatch!;

        InstanceIpcEnvelope Access()
        {
            if (!_isAgentEnabled())
                return InstanceIpcEnvelope.Failure(request, "agent_disabled_by_user", "玩家已暂停外部 AI 接入。");

            var operation = request.Operation;
            if ((operation is AgentOperations.SavePlan or AgentOperations.ImportPlan or AgentOperations.CreateScriptGroup) && !AllowWrite)
                return InstanceIpcEnvelope.Failure(request, "agent_write_denied", "玩家已关闭外部 AI 写入权限。");
            if ((operation is AgentOperations.SubmitPlan or AgentOperations.SubmitPlanBatch or
                AgentOperations.VerifyAccount or AgentOperations.SwitchAccount) && !AllowExecute)
                return InstanceIpcEnvelope.Failure(request, "agent_execute_denied", "玩家已关闭外部 AI 启动权限。");

            var data = request.Data as JObject ?? new JObject();
            var defaults = new Lazy<AllConfig?>(() => _configService?.CaptureFrozenConfig().Config);
            object? WirePlan(AgentAccountPlan? plan) => PlanForWire(plan, _plans, defaults);
            object? WireErrorDetails(object? details) => details switch
            {
                PlanRevisionConflict conflict => new { CurrentPlan = WirePlan(conflict.CurrentPlan), conflict.CurrentPlanRevision },
                BatchPlanError batch => new { batch.Uid, Details = WireErrorDetails(batch.Details) },
                _ => details
            };

            string? ReadString(string key, string errorCode = "invalid_argument", JObject? source = null)
            {
                var token = (source ?? data)[key];
                if (token is null || token.Type == JTokenType.Null) return null;
                return token.Type == JTokenType.String ? (string?)token : throw new PlanException(errorCode, $"{key} 必须为字符串。");
            }
            long ReadNumber(string key, string code, long? defaultValue = null, JObject? source = null)
            {
                var token = (source ?? data)[key];
                if ((token is null || token.Type == JTokenType.Null) && defaultValue is long missing) return missing;
                if (token?.Type == JTokenType.Integer && long.TryParse(token.ToString(Formatting.None),
                        NumberStyles.None, CultureInfo.InvariantCulture, out var value)) return value;
                throw new PlanException(code, $"{key} 必须为非负整数。");
            }

            bool ReadFlag(string key) => data[key] switch
            {
                null or { Type: JTokenType.Null } => false,
                { Type: JTokenType.Boolean } token => (bool)token,
                _ => throw new PlanException("invalid_argument", $"{key} 必须为布尔值。")
            };

            string? ReadRequestId() =>
                AgentRunService.TryNormalizeClientRequestId(ReadString("clientRequestId", "invalid_client_request_id"), out var id)
                    ? id : throw new PlanException("invalid_client_request_id", "clientRequestId 必须为不超过 128 个字符的单行字符串。");

            InstanceIpcEnvelope RunReport(AgentSubmitRunOutcome outcome, long currentRevision)
            {
                var report = new AgentRunOperationReport { Success = outcome.Success, Run = outcome.Snapshot,
                    CurrentRevision = currentRevision, ErrorCode = outcome.ErrorCode, ErrorMessage = outcome.ErrorMessage };
                return outcome.Success ? InstanceIpcEnvelope.Response(request, report) :
                    InstanceIpcEnvelope.Failure(request, outcome.ErrorCode!, outcome.ErrorMessage!, report);
            }

            try
            {
                if (operation is AgentOperations.VerifyAccount or AgentOperations.SwitchAccount)
                {
                    var expectedUid = ReadString("uid", "invalid_uid");
                    if (expectedUid is not null || operation == AgentOperations.SwitchAccount)
                        expectedUid = PlanService.Uid(expectedUid);
                    if (_configService is null) throw new PlanException("not_ready", "BetterGI 配置服务尚未就绪。");
                    var (accountConfig, accountRevision) = _configService.CaptureFrozenConfig();
                    Func<SavedAccountTarget>? target = operation == AgentOperations.SwitchAccount
                        ? () => _plans.GetSwitchTarget(expectedUid!)
                        : null;
                    return RunReport(_runService.SubmitAccountIdentity(expectedUid, ReadRequestId(), accountRevision, accountConfig, target),
                        accountRevision);
                }

                if (operation == AgentOperations.SubmitPlanBatch)
                {
                    if (data["plans"] is not JArray { Count: >= 2 and <= 10 } batchItems)
                        throw new PlanException("invalid_plan_batch", "plans 必须包含 2 至 10 个账号计划。");
                    var entries = batchItems.Select(item =>
                    {
                        if (item is not JObject body)
                            throw new PlanException("invalid_plan_batch", "批次内每个计划必须为对象。");
                        return new AgentPlanBatchEntry(PlanService.Uid(ReadString("uid", "invalid_uid", body)),
                            ReadString("day", "invalid_day", body),
                            ReadNumber("expectedPlanRevision", "invalid_plan_revision", source: body));
                    }).ToArray();
                    if (_configService is null) throw new PlanException("not_ready", "BetterGI 配置服务尚未就绪。");
                    var (batchConfig, batchRevision) = _configService.CaptureFrozenConfig();
                    return RunReport(_plans.SubmitBatch(_runService, entries, ReadFlag("continueOnError"), ReadRequestId(),
                        batchConfig, batchRevision), batchRevision);
                }

                switch (operation)
                {
                    case AgentOperations.ListLocalAssets:
                        var assetKind = ReadString("kind");
                        var offset = ReadNumber("offset", "invalid_asset_page", 0);
                        var pageSize = ReadNumber("limit", "invalid_asset_page", 50);
                        if (offset > int.MaxValue || pageSize is < 1 or > 100)
                            throw new PlanException("invalid_asset_page", "offset 超出范围或 limit 不在 1 至 100 之间。");
                        return InstanceIpcEnvelope.Response(request,
                            _plans.ListLocalAssets(assetKind, ReadString("query"), (int)offset, (int)pageSize));
                    case AgentOperations.CreateScriptGroup:
                        if (data["projects"] is not JArray { Count: >= 1 and <= 100 } items)
                            throw new PlanException("invalid_group_projects", "projects 必须包含 1 至 100 个路线或 JS 项目。");
                        var projects = items.Select(item =>
                        {
                            if (item is not JObject project)
                                throw new PlanException("invalid_group_project", "配置组项目必须为对象。");
                            var repeat = ReadNumber("repeatCount", "invalid_repeat_count", 1, project);
                            if (repeat is < 1 or > int.MaxValue)
                                throw new PlanException("invalid_repeat_count", "repeatCount 必须为正整数。");
                            return new LocalGroupProject(ReadString("kind", source: project),
                                ReadString("assetRef", source: project), (int)repeat);
                        }).ToArray();
                        return InstanceIpcEnvelope.Response(request,
                            _plans.CreateScriptGroup(ReadString("name"), projects, ReadString("strategyRef")));
                    case AgentOperations.ListPlanTemplates:
                        var catalog = _plans.Catalog();
                        return InstanceIpcEnvelope.Response(request, new
                        {
                            catalog.Accounts, catalog.Templates,
                            Entries = catalog.Entries.Select(entry => new
                            {
                                entry.DriverType, entry.EntryRef, entry.DisplayName, entry.RequiresTemplate,
                                ParameterSchema = entry.DriverType == PlanService.Builtin ? PlanStepParameters.Schema(entry.EntryRef) : null
                            }).ToArray()
                        });
                    case AgentOperations.ListRuns:
                        var planId = ReadString("planId", "invalid_plan_id");
                        var parts = planId?.Split('/');
                        if (parts?.Length != 2) throw new PlanException("invalid_plan_id", "planId 应为 UID/日期。");
                        PlanService.Uid(parts[0]);
                        _plans.Day(parts[1]);
                        var limit = ReadNumber("limit", "invalid_limit", 10);
                        if (limit is < 1 or > 50) throw new PlanException("invalid_limit", "limit 应为 1 至 50。");
                        var runs = _runService.ListRuns(planId!, (int)limit).Select(r =>
                            new { r.RunId, r.RunKind, r.PlanId, r.PlanRevision, r.CreatedAt, r.State }).ToArray();
                        return InstanceIpcEnvelope.Response(request, new { runs });
                }

                var uid = ReadString("uid", "invalid_uid");
                var day = _plans.Day(ReadString("day", "invalid_day"));
                if (operation == AgentOperations.GetPlan && uid is null)
                {
                    var plans = _plans.Catalog().Accounts.Select(account =>
                    {
                        try { return new { uid = account, plan = WirePlan(_plans.Get(account, day)), errorCode = (string?)null, errorMessage = (string?)null }; }
                        catch (PlanException ex) { return new { uid = account, plan = (object?)null, errorCode = (string?)ex.Code, errorMessage = (string?)ex.Message }; }
                    }).ToArray();
                    return InstanceIpcEnvelope.Response(request, new { day, plans });
                }

                uid = PlanService.Uid(uid);
                if (operation == AgentOperations.GetPlan)
                {
                    var plan = _plans.Get(uid, day);
                    return InstanceIpcEnvelope.Response(request, new { uid, day, plan = WirePlan(plan), planRevision = plan?.PlanRevision ?? 0 });
                }
                if (operation == AgentOperations.PreflightPlan)
                {
                    var usePlanDay = ReadFlag("usePlanDay");
                    var check = _plans.Inspect(uid, day, defaults.Value ?? new AllConfig(), ReadFlag("switchAccount"), usePlanDay);
                    var input = check.Input;
                    var report = new
                    {
                        input.Plan.PlanId,
                        input.Plan.PlanRevision,
                        input.Assets,
                        SwitchAccount = input.SwitchTarget is not null,
                        StartStepId = input.StartIndex > 0 ? input.Plan.Steps[input.StartIndex].StepId : null,
                        SkippedBeforeStartCount = input.Plan.Steps.Take(input.StartIndex).Count(s => s.Enabled),
                        AllowWrite,
                        AllowExecute,
                        CanSubmit = check.CanSubmit && AllowExecute,
                        SchedulePassed = !check.HasErrors,
                        CanSubmitToday = check.CanSubmitToday && AllowExecute,
                        check.GameDay,
                        check.ScheduleDay,
                        check.Window,
                        check.Issues
                    };
                    return !check.HasErrors ? InstanceIpcEnvelope.Response(request, report) :
                        InstanceIpcEnvelope.Failure(request, "plan_preflight_failed",
                            check.Issues.First(issue => issue.Severity == "error").Describe(), report);
                }
                if (operation == AgentOperations.SavePlan && data["registerAccount"]?.Type == JTokenType.Boolean &&
                    (bool)data["registerAccount"]! && data["steps"] is null or { Type: JTokenType.Null })
                {
                    var rawAliases = data["ocrAliases"];
                    string[]? aliases = null;
                    if (rawAliases is not null && rawAliases.Type != JTokenType.Null)
                    {
                        if (rawAliases is not JArray values || values.Any(value => value.Type != JTokenType.String))
                            throw new PlanException("invalid_account_aliases", "ocrAliases 必须是字符串数组。");
                        aliases = values.Values<string>().OfType<string>().ToArray();
                    }
                    _plans.Register(uid, ReadString("accountNote"), ReadString("savedAccountText"), aliases);
                    return InstanceIpcEnvelope.Response(request, new { uid, registered = true });
                }
                var revision = ReadNumber("expectedPlanRevision", "invalid_plan_revision");
                if (operation == AgentOperations.ImportPlan)
                {
                    var result = _plans.Import(uid, day, ReadString("templateName") ??
                        throw new PlanException("invalid_asset_ref", "请选择一条龙模板。"), revision,
                        defaults.Value);
                    return InstanceIpcEnvelope.Response(request, new { Plan = WirePlan(result.Plan), result.Plan.PlanRevision, result.Warnings });
                }
                if (operation == AgentOperations.SavePlan)
                {
                    // templateName omitted (null) keeps previous; "" clears; non-empty binds.
                    string? templateName = null;
                    if (data.Property("templateName", StringComparison.OrdinalIgnoreCase) != null)
                        templateName = ReadString("templateName") ?? "";
                    var (steps, patches) = ReadPlanSteps(data["steps"]);
                    var plan = _plans.Save(uid, day, revision, steps, "agent", templateName,
                        accountNote: ReadString("accountNote"), preserveBoardSettings: true, defaults: defaults.Value, parameterPatches: patches);
                    return InstanceIpcEnvelope.Response(request, new { plan = WirePlan(plan), plan.PlanRevision });
                }

                if (_configService is null) throw new PlanException("not_ready", "BetterGI 配置服务尚未就绪。");
                var (config, configRevision) = _configService.CaptureFrozenConfig();
                return RunReport(_plans.Submit(_runService, uid, day, revision, ReadRequestId(), config, configRevision,
                    ReadFlag("switchAccount")), configRevision);
            }
            catch (PlanException ex) { return InstanceIpcEnvelope.Failure(request, ex.Code, ex.Message, WireErrorDetails(ex.Details)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                return InstanceIpcEnvelope.Failure(request, "plan_storage_error", ex.Message);
            }
        }
        return await RunOnUiDispatcherAsync(request, Access, "BetterGI 界面未及时处理计划请求。", ct).ConfigureAwait(false);
    }

    private static object? PlanForWire(AgentAccountPlan? plan, PlanService plans, Lazy<AllConfig?> defaults)
    {
        if (plan is null) return null;
        var legacySettings = new Lazy<OfflineBoardSettings?>(() =>
            plans.ReadTemplateForEditor(plan.TemplateName) is { } template
                ? OfflineBoardSettings.FromDefaults(template, defaults.Value) : null);

        JObject? ReadParameters(AgentPlanStep step)
        {
            if (step.DriverType != PlanService.Builtin || !PlanStepParameters.Supports(step.EntryRef)) return null;
            try
            {
                var settings = step.OfflineSettingsJson is { } json ? OfflineBoardSettings.Parse(json) : legacySettings.Value;
                return settings is null ? null : PlanStepParameters.Read(step.EntryRef, settings);
            }
            catch (Exception ex) when (ex is PlanException or JsonException or IOException or UnauthorizedAccessException)
            {
                // Keep the plan readable when preflight would reject a missing or broken input.
                return null;
            }
        }

        return new
        {
            plan.SchemaVersion, plan.PlanId, plan.Uid, plan.Day, plan.PlanRevision, plan.TemplateName,
            plan.UpdatedAt, plan.UpdatedBy, plan.OfflineConfigurationId, plan.OfflineNextStepId,
            Steps = plan.Steps.Select(step => new
            {
                step.StepId, step.DriverType, step.EntryRef, step.DisplayName, step.Enabled, step.ParameterSource,
                Parameters = ReadParameters(step)
            }).ToArray()
        };
    }

    private static (AgentPlanStep[] Steps, Dictionary<string, JObject> Patches) ReadPlanSteps(JToken? token)
    {
        if (token is not JArray array) throw new PlanException("invalid_steps", "steps 必须为有序数组。");
        var patches = new Dictionary<string, JObject>(StringComparer.Ordinal);
        var steps = array.Select(item =>
        {
            if (item is not JObject step) throw new PlanException("invalid_step", "每个步骤必须为对象。");
            string Field(string key) => step[key]?.Type == JTokenType.String ? (string)step[key]!
                : throw new PlanException("invalid_step", $"步骤 {key} 必须为字符串。");
            if (step["enabled"]?.Type != JTokenType.Boolean) throw new PlanException("invalid_step", "步骤 enabled 必须为布尔值。");
            string stepId = step["stepId"] is null ? $"step_{Guid.NewGuid():N}" : Field("stepId");
            var parsed = new AgentPlanStep(stepId, Field("driverType"), Field("entryRef"), Field("displayName"), (bool)step["enabled"]!);
            if (step.Property("parameters", StringComparison.OrdinalIgnoreCase) is { } property)
                patches[stepId] = PlanStepParameters.ValidateShape(parsed, property.Value);
            return parsed;
        }).ToArray();
        return (steps, patches);
    }
}
