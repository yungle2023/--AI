using System.ComponentModel;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Service.Agent;
using ModelContextProtocol.Server;
using Newtonsoft.Json;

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
