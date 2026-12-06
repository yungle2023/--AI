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
    [Description("保存账号计划的完整有序步骤，或传 registerAccount=true 并省略 steps 以登记 UID。")]
    public Task<string> SavePlanAsync(string uid,
        [Description("每项包含 driverType、entryRef、displayName、enabled 和已有步骤的 stepId。4A 不支持 parameters。")]
        JsonElement? steps = null, long? expectedPlanRevision = null, string? day = null,
        bool registerAccount = false, string? accountNote = null,
        [Description("省略则保留原模板；传空字符串清除；非空则绑定一条龙模板名。")]
        string? templateName = null, CancellationToken ct = default)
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
        return SendPlanAsync(AgentOperations.SavePlan, payload, ct);
    }

    [McpServerTool(Name = "preflight_plan", ReadOnly = true)]
    [Description("离线核对已保存计划的启用步骤、引用资产及外部 AI 权限。")]
    public Task<string> PreflightPlanAsync(string uid, string? day = null, CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.PreflightPlan, new { uid, day }, ct);

    [McpServerTool(Name = "submit_plan")]
    [Description("提交指定版本的已保存账号计划，返回运行号。后续通过 get_run 和 stop_run 查询或停止。")]
    public Task<string> SubmitPlanAsync(string uid, long expectedPlanRevision, string? day = null,
        string? clientRequestId = null, CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.SubmitPlan, new { uid, day, expectedPlanRevision, clientRequestId }, ct);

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
