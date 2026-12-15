using System.ComponentModel;
using System.IO;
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
    [Description("列出目标看板已登记 UID、一条龙模板、内置计划入口和脚本配置组。支持结构化参数的入口包含 parameterSchema。")]
    public Task<string> ListPlanTemplatesAsync(CancellationToken ct) =>
        SendPlanAsync(AgentOperations.ListPlanTemplates, new { }, ct);

    [McpServerTool(Name = "inspect_task", ReadOnly = true)]
    [Description("只读检查本体忙闲、权限、窗口、前台、截图器和全局拾取。可传 groupName 检查已保存配置组的启用项目、路线、拾取及生存位来源。不会启动任务、验号或修改配置。")]
    public Task<string> InspectTaskAsync(string? groupName = null, CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.InspectTask, new { groupName }, ct);

    [McpServerTool(Name = "list_local_assets", ReadOnly = true)]
    [Description("分页查询本机 BetterGI 已安装的路线（route）、JS 脚本（js）或战斗策略（strategy），返回可用于组装配置组的 assetRef。")]
    public Task<string> ListLocalAssetsAsync(string kind, string? query = null, int offset = 0, int limit = 50,
        CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.ListLocalAssets, new { kind, query, offset, limit }, ct);

    [McpServerTool(Name = "create_script_group")]
    [Description("用本机路线和 JS 脚本按顺序创建新的原生配置组并做静态预检。返回可由 save_plan 引用的入口。")]
    public Task<string> CreateScriptGroupAsync(string name,
        [Description("有序数组，每项包含 kind（route 或 js）、assetRef 及可选 repeatCount（默认 1）。")]
        JsonElement projects,
        [Description("可选。目录发现返回的本机战斗策略引用，应用到该配置组的地图追踪战斗设置。")]
        string? strategyRef = null,
        [Description("新建纯路线组可选生存位，按已核实的队伍传 {slot:1到4,intervalSeconds:正整数,hold:布尔值,onStuck:布尔值}。不会修改现有组。")]
        JsonElement? guardian = null, CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.CreateScriptGroup,
            new { name, projects = ReadJsonToken(projects), strategyRef,
                guardian = guardian.HasValue ? ReadJsonToken(guardian.Value) : null }, ct);

    [McpServerTool(Name = "get_plan", ReadOnly = true)]
    [Description("读取 UID 和日期对应的计划、planRevision 及支持的步骤参数。省略 UID 时列出全部已登记账号。")]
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
        [Description("每项包含 driverType、entryRef、displayName、enabled 和已有步骤的 stepId。支持的内置入口可附加 parameters 对象，只填要更新的字段，可用 list_plan_templates 查字段。")]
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
            ["steps"] = null
        };
        if (steps.HasValue) payload["steps"] = ReadJsonToken(steps.Value);
        if (templateName is not null) payload["templateName"] = templateName;
        if (savedAccountText is not null) payload["savedAccountText"] = savedAccountText;
        if (ocrAliases is not null) payload["ocrAliases"] = JArray.FromObject(ocrAliases);
        return SendPlanAsync(AgentOperations.SavePlan, payload, ct);
    }

    [McpServerTool(Name = "verify_account")]
    [Description("等待已运行的原神进入主界面后读取稳定 UID。可传期望 UID，通过 get_run 查看 observedUid。")]
    public Task<string> VerifyAccountAsync(string? uid = null, string? clientRequestId = null, CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.VerifyAccount, new { uid, clientRequestId }, ct);

    [McpServerTool(Name = "switch_account")]
    [Description("等待已运行的原神进入主界面后切换至已登记的保存账号并核验 UID。通过 get_run 查询、stop_run 停止。")]
    public Task<string> SwitchAccountAsync(string uid, string? clientRequestId = null, CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.SwitchAccount, new { uid, clientRequestId }, ct);

    [McpServerTool(Name = "preflight_plan", ReadOnly = true)]
    [Description("检查已保存计划的任务、策略和资产。schedulePassed 表示所查日期的静态检查结果，canSubmitToday 表示当前游戏日是否具备静态提交条件及执行权限。")]
    public Task<string> PreflightPlanAsync(string uid, string? day = null, bool switchAccount = false,
        [Description("为 true 时按所选计划日期（day）校验星期排期；默认按当前服务器游戏日校验能否立即提交。")]
        bool usePlanDay = false, CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.PreflightPlan, new { uid, day, switchAccount, usePlanDay }, ct);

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
            new JObject { ["plans"] = ReadJsonToken(plans), ["continueOnError"] = continueOnError,
                ["clientRequestId"] = clientRequestId }, ct);
    [McpServerTool(Name = "list_runs", ReadOnly = true)]
    [Description("按完整 planId（UID/日期）查询计划运行历史。limit 默认为 10，范围为 1 至 50。")]
    public Task<string> ListRunsAsync(string planId, int? limit = null, CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.ListRuns, new { planId, limit }, ct);

    [McpServerTool(Name = "scan_inventory")]
    [Description("启动受管背包扫描。游戏须打开并登录目标 UID。扫描前后核验账号并自动归档，使用 get_run 查询及 stop_run 停止。")]
    public Task<string> ScanInventoryAsync(string uid,
        [Description("可选，重试同一请求时复用此键。")] string? clientRequestId = null,
        CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.ScanInventory, new { uid, clientRequestId }, ct);

    [McpServerTool(Name = "get_inventory_snapshot", ReadOnly = true)]
    [Description("按 UID 只读读取当前有效库存快照，并附带 previous（上一份有效）与 attempt（最近一次残缺尝试）只读信息（若有）。不存在当前有效快照时 found=false，但仍可能返回 attempt；不编造、不启动游戏、不做页签增量合并（文本报告无可靠 coverage）。")]
    public Task<string> GetInventorySnapshotAsync(
        [Description("已核验或已登记的 9～10 位 UID。")] string uid,
        [Description("可选，按材料名查询，未命中返回 unknown。")] string[]? names = null,
        [Description("可选，按报告页签名称过滤。")] string[]? tabs = null,
        CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.GetInventorySnapshot, new { uid, names, tabs }, ct);

    [McpServerTool(Name = "get_character_catalog", ReadOnly = true)]
    [Description("搜索公共角色模板，支持名称、ID、元素或地区。每页 25 条。公共图鉴不代表某个账号拥有角色，实际资料请查 get_character_archive。")]
    public Task<string> GetCharacterCatalogAsync(string? query = null, int offset = 0, CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.GetCharacterCatalog, new { query, offset }, ct);

    [McpServerTool(Name = "get_character_archive", ReadOnly = true)]
    [Description("读取独立管理中心已确认角色、来源和 revision。training.priority 按优先级保存角色 ID，可能包含尚未收录角色。省略 uid 列出可用 UID。每次最多 25 人，offset 从 0 开始。pendingCount 是待玩家核对的行数。")]
    public Task<string> GetCharacterArchiveAsync(string? uid = null, int offset = 0, CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.GetCharacterArchive, new { uid, offset }, ct);

    [McpServerTool(Name = "stage_character_import")]
    [Description("将截图识别结果送至管理中心角色档案待核对，不能直接覆盖。先用 get_character_archive 取得版本。截图缺 UID 时 sourceUid 留空，禁止猜测。先读 read_guide(characters)。")]
    public Task<string> StageCharacterImportAsync(string uid, long expectedRevision,
        [Description("对象 {source, sourceUid?, reportedCount?, characters:[{name,characterId?,level?,element?,constellation?,normal?,skill?,burst?,weapon?,weaponLevel?,refinement?,artifacts?,rating?,stats?}]}。仅填截图可见字段。")] JsonElement draft,
        CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.StageCharacterImport, new { uid, expectedRevision, draftJson = draft.GetRawText() }, ct);

    [McpServerTool(Name = "get_goals", ReadOnly = true)]
    [Description("读取账号储备、角色和武器养成卡、goalRevision，以及当前库存的三态对账。")]
    public Task<string> GetGoalsAsync(string uid, CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.GetGoals, new { uid }, ct);

    [McpServerTool(Name = "save_goals")]
    [Description("按 goalRevision 保存账号储备、角色和武器养成目标。required 是当前练度到目标还需消耗的总量，未扣库存。target 是长期储备水位。")]
    public Task<string> SaveGoalsAsync(string uid, long expectedGoalRevision,
        [Description("储备项数组，每项为 {name,target}。")] JsonElement reserves,
        [Description("角色卡数组。保留 trainingTarget（level、normalAttack、elementalSkill、elementalBurst）中的玩家目标。材料分组 groups 为 [{name,materials:[{name,required,note?,noteScannedAt?,actionKind?,linkedEntryRef?,linkedStepId?}]}]。核算并更新 groups 后将 needsMaterialReview 设为 false。")] JsonElement characters,
        [Description("可选的完整武器卡数组 {id,name,targetLevel,archived,groups,needsMaterialReview?}。新卡必填目标等级，现有卡保留玩家 targetLevel。groups 和复核语义与角色相同。省略保留原武器卡，传空数组清空。")] JsonElement? weapons = null,
        CancellationToken ct = default)
    {
        var payload = new JObject
        {
            ["uid"] = uid, ["expectedGoalRevision"] = expectedGoalRevision,
            ["reserves"] = ReadJsonToken(reserves), ["characters"] = ReadJsonToken(characters)
        };
        if (weapons.HasValue) payload["weapons"] = ReadJsonToken(weapons.Value);
        return SendPlanAsync(AgentOperations.SaveGoals, payload, ct);
    }
    [McpServerTool(Name = "ingest_inventory_snapshot")]
    [Description("把本机已落盘的 BackpackScanner「扫描结果.txt」按 Agent 最近一次成功验号/切号的 observedUid 写入库存快照。runId 必须是最近一次成功的 verify_account 或 switch_account；后续验号、切号、独立扫描、切号或已验号的计划、批次都会使旧核验失效。accountName 仅为脚本账户名称（定位 record），绝不是 UID。无法检测游戏内手动切号。无结果文件则拒绝，不启动游戏、不编造。残缺不覆盖有效快照。")]
    public Task<string> IngestInventorySnapshotAsync(
        [Description("最近一次成功的 verify_account 或 switch_account 的 runId。")] string runId,
        [Description("BackpackScanner 设置中的账户名称，默认「默认账户」，只用于 record/<账户名>/ 路径。")] string? accountName = null,
        [Description("可选。显式指定扫描结果.txt 路径，且必须位于 User\\JsScript\\BackpackScanner\\record\\ 下。")] string? reportPath = null,
        CancellationToken ct = default) =>
        SendPlanAsync(AgentOperations.IngestInventorySnapshot, new { runId, accountName, reportPath }, ct);

    private static JToken ReadJsonToken(JsonElement value)
    {
        using var text = new StringReader(value.GetRawText());
        using var reader = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None };
        return JToken.Load(reader);
    }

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
