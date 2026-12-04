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
public sealed class BridgeMcpTools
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
    [Description("读取 BetterGI 白名单设置的当前值和快照修订号。")]
    public Task<string> GetSettingAsync(
        [Description("设置键，例如 autoPickConfig.enabled 或 autoSkipConfig.enabled。")] string key,
        CancellationToken cancellationToken)
        => SendSettingAsync(AgentOperations.GetSetting, new { key, installRoot = _pipeClient.InstallRoot }, cancellationToken);

    [McpServerTool(Name = "set_setting")]
    [Description("保存 BetterGI 白名单布尔设置。必须传入 get_setting 返回的 currentRevision。")]
    public Task<string> SetSettingAsync(
        [Description("要修改的白名单设置键。")] string key,
        [Description("JSON 布尔值。")] JsonElement value,
        [Description("get_setting 返回的 currentRevision。")] long expectedRevision,
        CancellationToken cancellationToken)
        => SendSettingAsync(AgentOperations.SetSetting, new
        {
            key,
            value = JToken.Parse(value.GetRawText()),
            expectedRevision,
            installRoot = _pipeClient.InstallRoot
        }, cancellationToken);

    private async Task<string> SendSettingAsync(string operation, object request, CancellationToken cancellationToken)
    {
        var result = await _pipeClient.TrySendAsync<AgentSettingValue>(operation, request, cancellationToken)
            .ConfigureAwait(false);
        return JsonConvert.SerializeObject(new
        {
            result.Success,
            Key = result.Payload?.Key,
            Value = result.Payload?.Value,
            CurrentRevision = result.Payload?.CurrentRevision,
            Saved = result.Payload?.Saved,
            result.ErrorCode,
            result.ErrorMessage
        }, InstanceJsonSettings.IndentedCamelCase);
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
