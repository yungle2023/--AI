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
            if ((operation is AgentOperations.SavePlan or AgentOperations.ImportPlan) && !AllowWrite)
                return InstanceIpcEnvelope.Failure(request, "agent_write_denied", "玩家已关闭外部 AI 写入权限。");
            if ((operation is AgentOperations.SubmitPlan or AgentOperations.SubmitPlanBatch or
                AgentOperations.VerifyAccount or AgentOperations.SwitchAccount) && !AllowExecute)
                return InstanceIpcEnvelope.Failure(request, "agent_execute_denied", "玩家已关闭外部 AI 启动权限。");

            var data = request.Data as JObject ?? new JObject();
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
                    case AgentOperations.ListPlanTemplates:
                        return InstanceIpcEnvelope.Response(request, _plans.Catalog());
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
                        try { return new { uid = account, plan = SanitizePlanForWire(_plans.Get(account, day)), errorCode = (string?)null, errorMessage = (string?)null }; }
                        catch (PlanException ex) { return new { uid = account, plan = (AgentAccountPlan?)null, errorCode = (string?)ex.Code, errorMessage = (string?)ex.Message }; }
                    }).ToArray();
                    return InstanceIpcEnvelope.Response(request, new { day, plans });
                }

                uid = PlanService.Uid(uid);
                if (operation == AgentOperations.GetPlan)
                {
                    var plan = _plans.Get(uid, day);
                    return InstanceIpcEnvelope.Response(request, new { uid, day, plan = SanitizePlanForWire(plan), planRevision = plan?.PlanRevision ?? 0 });
                }
                if (operation == AgentOperations.PreflightPlan)
                {
                    var input = _plans.Preflight(uid, day, ReadFlag("switchAccount"));
                    return InstanceIpcEnvelope.Response(request, new
                    {
                        input.Plan.PlanId,
                        input.Plan.PlanRevision,
                        input.Assets,
                        SwitchAccount = input.SwitchTarget is not null,
                        StartStepId = input.StartIndex > 0 ? input.Plan.Steps[input.StartIndex].StepId : null,
                        SkippedBeforeStartCount = input.Plan.Steps.Take(input.StartIndex).Count(s => s.Enabled),
                        AllowWrite,
                        AllowExecute
                    });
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
                        _configService?.CaptureFrozenConfig().Config);
                    return InstanceIpcEnvelope.Response(request, new { Plan = SanitizePlanForWire(result.Plan), result.Plan.PlanRevision, result.Warnings });
                }
                if (operation == AgentOperations.SavePlan)
                {
                    // templateName omitted (null) keeps previous; "" clears; non-empty binds.
                    string? templateName = null;
                    if (data.Property("templateName", StringComparison.OrdinalIgnoreCase) != null)
                        templateName = ReadString("templateName") ?? "";
                    var defaults = _configService?.CaptureFrozenConfig().Config;
                    var plan = _plans.Save(uid, day, revision, ReadPlanSteps(data["steps"]), "agent", templateName,
                        accountNote: ReadString("accountNote"), preserveBoardSettings: true, defaults: defaults);
                    return InstanceIpcEnvelope.Response(request, new { plan = SanitizePlanForWire(plan), plan.PlanRevision });
                }

                if (_configService is null) throw new PlanException("not_ready", "BetterGI 配置服务尚未就绪。");
                var (config, configRevision) = _configService.CaptureFrozenConfig();
                return RunReport(_plans.Submit(_runService, uid, day, revision, ReadRequestId(), config, configRevision,
                    ReadFlag("switchAccount")), configRevision);
            }
            catch (PlanException ex) { return InstanceIpcEnvelope.Failure(request, ex.Code, ex.Message, ex.Details); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                return InstanceIpcEnvelope.Failure(request, "plan_storage_error", ex.Message);
            }
        }
        return await RunOnUiDispatcherAsync(request, Access, "BetterGI 界面未及时处理计划请求。", ct).ConfigureAwait(false);
    }

    private static AgentAccountPlan? SanitizePlanForWire(AgentAccountPlan? plan) =>
        plan is null
            ? null
            : plan with { Steps = plan.Steps.Select(s => s with { OfflineSettingsJson = null }).ToArray() };

    private static AgentPlanStep[] ReadPlanSteps(JToken? token)
    {
        if (token is not JArray array) throw new PlanException("invalid_steps", "steps 必须为有序数组。");
        return array.Select(item =>
        {
            if (item is not JObject step) throw new PlanException("invalid_step", "每个步骤必须为对象。");
            if (step.Property("parameters", StringComparison.OrdinalIgnoreCase) != null)
                throw new PlanException("parameters_not_supported", "4A 尚未接通步骤参数覆盖。");
            string Field(string key) => step[key]?.Type == JTokenType.String ? (string)step[key]!
                : throw new PlanException("invalid_step", $"步骤 {key} 必须为字符串。");
            if (step["enabled"]?.Type != JTokenType.Boolean) throw new PlanException("invalid_step", "步骤 enabled 必须为布尔值。");
            string stepId = step["stepId"] is null ? $"step_{Guid.NewGuid():N}" : Field("stepId");
            return new AgentPlanStep(stepId, Field("driverType"), Field("entryRef"), Field("displayName"), (bool)step["enabled"]!);
        }).ToArray();
    }
}
