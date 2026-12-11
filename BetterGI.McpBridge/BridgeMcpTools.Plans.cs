using System.ComponentModel;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Service.Agent;
using ModelContextProtocol.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGI.McpBridge;

public sealed partial class BridgeMcpTools
{
    [McpServerTool(Name = "list_plan_templates", ReadOnly = true)]
    [Description("列出目标看板已登记 UID、一条龙模板、内置计划入口和脚本配置组。")]
    public Task<string> ListPlanTemplatesAsync(CancellationToken ct) =>
        SendPlanAsync(AgentOperations.ListPlanTemplates, new { }, ct);

    [McpServerTool(Name = "get_plan", ReadOnly = true)]
    [Description("读取 UID 和日期对应的计划及 planRevision。省略 UID 时列出全部已登记账号。")]
    public Task<string> GetPlanAsync(string? uid = null, string? day = null, CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.GetPlan, new { uid, day }, ct);

    [McpServerTool(Name = "import_plan")]
    [Description("单向导入一条龙模板并保存。新计划的 expectedPlanRevision 为 0，现有计划使用读取的版本。")]
    public Task<string> ImportPlanAsync(string uid, string templateName, long expectedPlanRevision, string? day = null,
        CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.ImportPlan, new { uid, day, templateName, expectedPlanRevision }, ct);

    [McpServerTool(Name = "save_plan")]
    [Description("保存账号计划的完整有序步骤，或传 registerAccount=true 并省略 steps 以登记 UID 或更新登录列表显示文字。")]
    public Task<string> SavePlanAsync(string uid,
        [Description("每项包含 driverType、entryRef、displayName、enabled 和已有步骤的 stepId。4A 不支持 parameters。")]
        JsonElement? steps = null, long? expectedPlanRevision = null, string? day = null,
        bool registerAccount = false, string? accountNote = null,
        [Description("省略则保留原模板；传空字符串清除；非空则绑定一条龙模板名。")]
        string? templateName = null,
        [Description("登记账号时填写游戏保存列表已显示的账号文字。空字符串清除，省略则保留。")]
        string? savedAccountText = null,
        [Description("登记账号时使用已确认的 OCR 别名。空数组清除，省略则保留。")]
        string[]? ocrAliases = null, CancellationToken ct = default)
    {
        // Only send templateName when the caller set it; a serialized null would be treated as clear ("").
        var payload = new JObject
        {
            ["uid"] = uid,
            ["day"] = day,
            ["expectedPlanRevision"] = expectedPlanRevision,
            ["registerAccount"] = registerAccount,
            ["accountNote"] = accountNote,
            ["steps"] = steps.HasValue ? JToken.Parse(steps.Value.GetRawText()) : null
        };
        if (templateName is not null) payload["templateName"] = templateName;
        if (savedAccountText is not null) payload["savedAccountText"] = savedAccountText;
        if (ocrAliases is not null) payload["ocrAliases"] = JArray.FromObject(ocrAliases);
        return SendPlanAsync(AgentOperations.SavePlan, payload, ct);
    }

    [McpServerTool(Name = "verify_account")]
    [Description("从已运行的原神主界面读取稳定 UID，可传期望 UID；返回运行号，通过 get_run 查看 observedUid。")]
    public Task<string> VerifyAccountAsync(string? uid = null, string? clientRequestId = null, CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.VerifyAccount, new { uid, clientRequestId }, ct);

    [McpServerTool(Name = "switch_account")]
    [Description("从当前游戏主界面切换至已登记的保存账号并核验 UID；返回运行号，通过 get_run 查询、stop_run 停止。")]
    public Task<string> SwitchAccountAsync(string uid, string? clientRequestId = null, CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.SwitchAccount, new { uid, clientRequestId }, ct);

    [McpServerTool(Name = "preflight_plan", ReadOnly = true)]
    [Description("离线核对已保存计划的启用步骤、引用资产及外部 AI 权限。")]
    public Task<string> PreflightPlanAsync(string uid, string? day = null, bool switchAccount = false, CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.PreflightPlan, new { uid, day, switchAccount }, ct);

    [McpServerTool(Name = "submit_plan")]
    [Description("提交指定版本的已保存账号计划，返回运行号。后续通过 get_run 和 stop_run 查询或停止。")]
    public Task<string> SubmitPlanAsync(string uid, long expectedPlanRevision, string? day = null,
        string? clientRequestId = null,
        [Description("为 true 时允许计划前切换至已登记的保存账号，默认只核验当前账号。")]
        bool switchAccount = false, CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.SubmitPlan, new { uid, day, expectedPlanRevision, clientRequestId, switchAccount }, ct);

    [McpServerTool(Name = "submit_plan_batch")]
    [Description("按账号串行运行 2 至 10 个已保存的计划，优先执行当前账号。返回批次运行号，使用 get_run 查看分账号结果、stop_run 停止批次。")]
    public Task<string> SubmitPlanBatchAsync(
        [Description("数组，每项包含 uid、expectedPlanRevision，以及可选的 day。")]
        JsonElement plans,
        [Description("发生可恢复失败后继续后续账号，默认停止。")]
        bool continueOnError = false, string? clientRequestId = null, CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.SubmitPlanBatch,
            new JObject { ["plans"] = JToken.Parse(plans.GetRawText()), ["continueOnError"] = continueOnError,
                ["clientRequestId"] = clientRequestId }, ct);

    [McpServerTool(Name = "list_runs", ReadOnly = true)]
    [Description("按完整 planId（UID/日期）查询计划运行历史。limit 默认为 10，范围为 1 至 50。")]
    public Task<string> ListRunsAsync(string planId, int? limit = null, CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.ListRuns, new { planId, limit }, ct);

    private async Task<string> SendPlanAsync(string operation, object arguments, CancellationToken ct)
    {
        // 保留 steps 内原样传入的 JSON 字段，包含显式 null。
        var request = JObject.FromObject(arguments);
        request["installRoot"] = _pipeClient.InstallRoot;
        var result = await _pipeClient.TrySendAsync<JObject>(operation, request, ct).ConfigureAwait(false);
        var response = result.Payload ?? new JObject();
        response["success"] = result.Success;
        if (result.ErrorCode != null) response["errorCode"] = result.ErrorCode;
        if (result.ErrorMessage != null) response["errorMessage"] = result.ErrorMessage;
        return response.ToString(Formatting.Indented);
    }
}
