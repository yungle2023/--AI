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
    public const string SubmitRun = "agent.submitRun";
    public const string GetRun = "agent.getRun";
    public const string StopRun = "agent.stopRun";

    public static readonly string[] Supported =
    [
        Hello,
        Capabilities,
        GetSetting,
        SetSetting
    ];
}

public sealed record AgentSettingValue(string Key, bool Value, long CurrentRevision, bool? Saved = null);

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
