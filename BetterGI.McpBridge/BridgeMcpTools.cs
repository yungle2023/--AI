using System.ComponentModel;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Service.Agent;
using ModelContextProtocol.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGI.McpBridge;

/// <summary>
/// 随安装包交付的本机 MCP 桥接工具集。
/// 仅负责探测安装状态并将请求转发至 BetterGI 模块化新版主实例命名管道，绝不自行解释业务规则。
/// </summary>
[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed partial class BridgeMcpTools
{
    private readonly AgentPipeClient _pipeClient;

    public BridgeMcpTools(AgentPipeClient pipeClient)
    {
        _pipeClient = pipeClient;
    }

    [McpServerTool(Name = "get_instance", ReadOnly = true)]
    [Description("查询本机 BetterGI 模块化新版的安装位置、连接状态（not_installed / installed_not_running / running）、进程身份、版本号与配置修订号。")]
    public async Task<string> GetInstanceAsync(CancellationToken cancellationToken)
    {
        var report = await _pipeClient.ProbeStatusAsync(cancellationToken).ConfigureAwait(false);
        return JsonConvert.SerializeObject(report, InstanceJsonSettings.IndentedCamelCase);
    }

    [McpServerTool(Name = "list_capabilities", ReadOnly = true)]
    [Description("查询正在运行的 BetterGI 模块化新版主实例实时支持的独立任务、实时触发器、配置节与操作清单。若软件未启动，返回未运行提示及随包技能路径。")]
    public async Task<string> ListCapabilitiesAsync(CancellationToken cancellationToken)
    {
        var report = await _pipeClient.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        return JsonConvert.SerializeObject(report, InstanceJsonSettings.IndentedCamelCase);
    }

    [McpServerTool(Name = "get_setting", ReadOnly = true)]
    [Description("读取 BetterGI 主配置中单个设置键的当前值和快照修订号（密钥类只返回 {isSet}）。批量查询或搜索请优先使用 list_settings / get_settings。")]
    public Task<string> GetSettingAsync(
        [Description("设置键，例如 autoPickConfig.enabled 或 autoPickConfig.pickKey。")] string key,
        CancellationToken cancellationToken)
        => SendSettingAsync(AgentOperations.GetSetting, new { key, installRoot = _pipeClient.InstallRoot }, cancellationToken);

    [McpServerTool(Name = "set_setting")]
    [Description("保存 BetterGI 主配置中单个设置键的值（支持任意 JSON 值）。必须传入读取时返回的 currentRevision。批量修改或预演请优先使用 set_settings。")]
    public Task<string> SetSettingAsync(
        [Description("要修改的设置键，可先用 list_settings 搜索。")] string key,
        [Description("要写入的 JSON 值（布尔、整数、小数、字符串、枚举名/数值、数组或对象）。")] JsonElement value,
        [Description("get_setting 或 get_settings 返回的修订号。")] long expectedRevision,
        CancellationToken cancellationToken)
        => SendSettingAsync(AgentOperations.SetSetting, new
        {
            key,
            value = ReadJsonToken(value),
            expectedRevision,
            installRoot = _pipeClient.InstallRoot
        }, cancellationToken);

    private async Task<string> SendSettingAsync(string operation, object request, CancellationToken cancellationToken)
    {
        var result = await _pipeClient.TrySendAsync<JObject>(operation, request, cancellationToken)
            .ConfigureAwait(false);
        var payload = result.Payload;
        return JsonConvert.SerializeObject(new
        {
            result.Success,
            Key = payload?["key"],
            Value = payload?["value"],
            CurrentRevision = payload?["currentRevision"],
            Saved = payload?["saved"],
            Changes = payload?["changes"],
            ChangeId = payload?["changeId"],
            HighRiskKeys = payload?["highRiskKeys"],
            RestartRequired = payload?["restartRequired"],
            LogWarning = payload?["logWarning"],
            result.ErrorCode,
            result.ErrorMessage
        }, InstanceJsonSettings.IndentedCamelCase);
    }

    [McpServerTool(Name = "submit_run")]
    [Description("向正在运行的 BetterGI 模块化新版主实例异步投递白名单独立任务并立即返回 runId。任务生命周期与 AI 对话解耦，关闭对话不会中断本地执行。")]
    public Task<string> SubmitRunAsync(
        [Description("能力目录中 runnable=true 的独立任务标识，例如 auto_ley_line_outcrop、auto_domain、auto_cook。")] string taskId,
        [Description("可选：读取设置或查询实例时拿到的配置修订号，用于防止基于旧配置启动任务。")] long? expectedRevision = null,
        [Description("可选：客户端幂等请求号（最长 128 字符），通信超时重发时传入同一值可避免重复启动。")] string? clientRequestId = null,
        CancellationToken cancellationToken = default)
        => SendRunAsync(AgentOperations.SubmitRun, new
        {
            taskId,
            expectedRevision,
            clientRequestId,
            installRoot = _pipeClient.InstallRoot
        }, cancellationToken);

    [McpServerTool(Name = "get_run", ReadOnly = true)]
    [Description("按 runId 查询 BetterGI 独立任务或账号计划运行的实时状态或持久化历史结果（starting / running / stopping / succeeded / cancelled / failed）。")]
    public Task<string> GetRunAsync(
        [Description("submit_run 或 submit_plan 返回的运行标识 runId。")] string runId,
        CancellationToken cancellationToken = default)
        => SendRunAsync(AgentOperations.GetRun, new
        {
            runId,
            installRoot = _pipeClient.InstallRoot
        }, cancellationToken);

    [McpServerTool(Name = "stop_run")]
    [Description("按 runId 请求停止对应的 BetterGI 独立任务或账号计划运行。仅当该 runId 正在运行时触发取消并流转为 stopping / cancelled；若已结束则幂等返回其真实终态。")]
    public Task<string> StopRunAsync(
        [Description("要停止的运行标识 runId。")] string runId,
        CancellationToken cancellationToken = default)
        => SendRunAsync(AgentOperations.StopRun, new
        {
            runId,
            installRoot = _pipeClient.InstallRoot
        }, cancellationToken);

    private async Task<string> SendRunAsync(string operation, object request, CancellationToken cancellationToken)
    {
        var result = await _pipeClient.TrySendAsync<AgentRunSnapshot>(operation, request, cancellationToken)
            .ConfigureAwait(false);
        var report = new AgentRunOperationReport
        {
            Success = result.Success,
            Run = result.Payload,
            CurrentRevision = result.Payload?.ConfigRevision > 0 ? result.Payload.ConfigRevision : null,
            ErrorCode = result.ErrorCode,
            ErrorMessage = result.ErrorMessage ?? (result.ErrorCode == "not_running"
                ? $"BetterGI 模块化新版未在 {_pipeClient.InstallRoot} 运行，请先启动 BetterGI.exe。"
                : null)
        };
        return JsonConvert.SerializeObject(report, InstanceJsonSettings.IndentedCamelCase);
    }
}

internal static class InstanceJsonSettings
{
    internal static readonly JsonSerializerSettings IndentedCamelCase = new()
    {
        ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),
        NullValueHandling = NullValueHandling.Ignore,
        Formatting = Formatting.Indented
    };
}
