using System;
using BetterGenshinImpact.Service.Instance;

namespace BetterGenshinImpact.Service.Agent;

/// <summary>
/// BetterGI 本体向随包 MCP 桥接暴露的实例 IPC 操作命名空间。
/// </summary>
public static class AgentOperations
{
    public const string Hello = "agent.hello";
    public const string Capabilities = "agent.capabilities";
    public const string GetSetting = "agent.getSetting";
    public const string SetSetting = "agent.setSetting";
    public const string ListSettings = "agent.listSettings";
    public const string GetSettings = "agent.getSettings";
    public const string SetSettings = "agent.setSettings";
    public const string ListSettingChanges = "agent.listSettingChanges";
    public const string SubmitRun = "agent.submitRun";
    public const string GetRun = "agent.getRun";
    public const string StopRun = "agent.stopRun";

    public const string ListPlanTemplates = "agent.listPlanTemplates";
    public const string ListLocalAssets = "agent.listLocalAssets";
    public const string InspectTask = "agent.inspectTask";
    public const string CreateScriptGroup = "agent.createScriptGroup";
    public const string GetPlan = "agent.getPlan";
    public const string ImportPlan = "agent.importPlan";
    public const string SavePlan = "agent.savePlan";
    public const string PreflightPlan = "agent.preflightPlan";
    public const string SubmitPlan = "agent.submitPlan";
    public const string SubmitPlanBatch = "agent.submitPlanBatch";
    public const string ListRuns = "agent.listRuns";
    public const string VerifyAccount = "agent.verifyAccount";
    public const string SwitchAccount = "agent.switchAccount";
    public const string IngestInventorySnapshot = "agent.ingestInventorySnapshot";
    public const string GetInventorySnapshot = "agent.getInventorySnapshot";
    public const string ScanInventory = "agent.scanInventory";
    public const string GetCharacterCatalog = "agent.getCharacterCatalog";
    public const string GetCharacterArchive = "agent.getCharacterArchive";
    public const string StageCharacterImport = "agent.stageCharacterImport";
    public const string GetGoals = "agent.getGoals";
    public const string SaveGoals = "agent.saveGoals";

    public static readonly string[] Supported =
    [
        Hello,
        Capabilities,
        GetSetting,
        SetSetting,
        ListSettings,
        GetSettings,
        SetSettings,
        ListSettingChanges,
        SubmitRun,
        GetRun,
        StopRun,
        ListPlanTemplates,
        ListLocalAssets,
        InspectTask,
        CreateScriptGroup,
        GetPlan,
        ImportPlan,
        SavePlan,
        PreflightPlan,
        SubmitPlan,
        SubmitPlanBatch,
        ListRuns,
        VerifyAccount,
        SwitchAccount,
        IngestInventorySnapshot,
        GetInventorySnapshot,
        ScanInventory,
        GetCharacterCatalog,
        GetCharacterArchive,
        StageCharacterImport,
        GetGoals,
        SaveGoals,
    ];
}

public sealed record AgentSettingValue(string Key, bool Value, long CurrentRevision, bool? Saved = null);

internal static class AgentTaskIds
{
    internal const string StartGame = "start_game";
}

/// <summary>
/// AI 提交的独立运行记录生命周期状态。
/// </summary>
public static class AgentRunStates
{
    public const string Starting = "starting";
    public const string Running = "running";
    public const string Stopping = "stopping";
    public const string Succeeded = "succeeded";
    public const string Cancelled = "cancelled";
    public const string Failed = "failed";

    public static bool IsTerminal(string? state) =>
        state is Succeeded or Cancelled or Failed;
}

/// <summary>
/// 单次任务运行的实时或持久化快照（<c>submit_run</c> / <c>get_run</c> / <c>stop_run</c> 共用）。
/// </summary>
public sealed record AgentRunSnapshot
{
    public string RunKind { get; init; } = "solo_task";
    public string? Uid { get; init; }
    public string? ObservedUid { get; init; }
    public bool? SwitchAccount { get; init; }
    public bool? ContinueOnError { get; init; }
    public AgentAccountRunSnapshot[]? Accounts { get; init; }
    public string? Day { get; init; }
    public string? PlanId { get; init; }
    public long? PlanRevision { get; init; }
    public string? TemplateName { get; init; }
    public AgentInputAsset[]? Assets { get; init; }
    public AgentRunStepSnapshot[]? Steps { get; init; }

    public string RunId { get; init; } = string.Empty;

    public string? ClientRequestId { get; init; }

    public string TaskId { get; init; } = string.Empty;

    public string TaskName { get; init; } = string.Empty;

    public string State { get; init; } = AgentRunStates.Starting;

    public long ConfigRevision { get; init; }

    public int HostProcessId { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    public bool? Deduplicated { get; init; }

    public string? ErrorCode { get; init; }

    public string? Message { get; init; }
}

/// <summary>
/// 随包 MCP 桥接向外部 AI 客户端统一返回的运行控制报告。
/// </summary>
public sealed class AgentRunOperationReport
{
    public bool Success { get; init; }

    public AgentRunSnapshot? Run { get; init; }

    public long? CurrentRevision { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }
}

/// <summary>
/// 随包桥接观测到的本机软件状态。
/// </summary>
public static class AgentConnectionStates
{
    public const string NotInstalled = "not_installed";
    public const string InstalledNotRunning = "installed_not_running";
    public const string Unresponsive = "unresponsive";
    public const string Running = "running";
}

/// <summary>
/// <see cref="AgentOperations.Hello"/> 的响应载荷。
/// </summary>
public sealed class AgentHelloResponse
{
    public string Channel { get; init; } = BetterGiChannel.ChannelId;

    public string AppName { get; init; } = BetterGiChannel.AppDisplayName;

    public string InstallRoot { get; init; } = string.Empty;

    public string UserRoot { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public int ProcessId { get; init; }

    public int WindowsSessionId { get; init; }

    public BetterGiInstanceType InstanceType { get; init; } = BetterGiInstanceType.Primary;

    public string PipeName { get; init; } = string.Empty;

    public DateTimeOffset StartedAt { get; init; }

    public int ApiVersion { get; init; } = BetterGiChannel.AgentApiVersion;

    public bool Ready { get; init; }

    public bool Busy { get; init; }

    public bool? AllowWrite { get; init; }
    public bool? AllowExecute { get; init; }

    public bool AgentEnabled { get; init; } = true;

    public long ConfigRevision { get; init; }

    public string[] SupportedOperations { get; init; } = [];
}

/// <summary>
/// 独立任务能力描述项（由程序集反射生成）。
/// </summary>
public sealed class AgentSoloTaskDescriptor
{
    public string Id { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string TypeName { get; init; } = string.Empty;

    public string? ConfigSection { get; init; }

    public bool HasParameterlessConstructor { get; init; }

    public bool Runnable { get; init; }
}

/// <summary>
/// 实时触发器能力描述项（由程序集反射生成）。
/// </summary>
public sealed class AgentTriggerDescriptor
{
    public string Id { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string TypeName { get; init; } = string.Empty;

    public string? ConfigSection { get; init; }
}

/// <summary>
/// <see cref="AgentOperations.Capabilities"/> 的响应载荷。
/// </summary>
public sealed class AgentCapabilitiesResponse
{
    public string Channel { get; init; } = BetterGiChannel.ChannelId;

    public int ApiVersion { get; init; } = BetterGiChannel.AgentApiVersion;

    public long ConfigRevision { get; init; }

    public string[] Operations { get; init; } = [];

    public string[] RunnableTasks { get; init; } = [];

    public AgentSoloTaskDescriptor[] SoloTasks { get; init; } = [];

    public AgentTriggerDescriptor[] RealtimeTriggers { get; init; } = [];

    public string[] ConfigSections { get; init; } = [];

    public string? SkillsDirectory { get; init; }
}

/// <summary>
/// 随包 MCP 桥接向外部 AI 客户端返回的统一实例状态报告（覆盖三态）。
/// </summary>
public sealed class AgentInstanceStatusReport
{
    public string State { get; init; } = AgentConnectionStates.NotInstalled;

    public bool Connected { get; init; }

    public string Channel { get; init; } = BetterGiChannel.ChannelId;

    public string AppName { get; init; } = BetterGiChannel.AppDisplayName;

    public string BridgePath { get; init; } = string.Empty;

    public string InstallRoot { get; init; } = string.Empty;

    public string UserRoot { get; init; } = string.Empty;

    public string MainExecutablePath { get; init; } = string.Empty;

    public string? InstalledVersion { get; init; }

    public string? SkillsDirectory { get; init; }

    public string PipeName { get; init; } = string.Empty;

    public string Message { get; init; } = string.Empty;

    public AgentHelloResponse? Instance { get; init; }
}

/// <summary>
/// 随包 MCP 桥接向外部 AI 客户端返回的统一能力查询报告。
/// </summary>
public sealed class AgentCapabilitiesReport
{
    public string State { get; init; } = AgentConnectionStates.NotInstalled;

    public bool Connected { get; init; }

    public string Channel { get; init; } = BetterGiChannel.ChannelId;

    public string InstallRoot { get; init; } = string.Empty;

    public string? SkillsDirectory { get; init; }

    public string PipeName { get; init; } = string.Empty;

    public string Message { get; init; } = string.Empty;

    public AgentCapabilitiesResponse? Capabilities { get; init; }
}
