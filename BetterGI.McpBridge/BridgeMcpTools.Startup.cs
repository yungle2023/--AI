using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.Service.Instance;
using ModelContextProtocol.Server;
using Newtonsoft.Json;

namespace BetterGI.McpBridge;

public sealed partial class BridgeMcpTools
{
    [McpServerTool(Name = "start_game")]
    [Description("启动原神与截图器，返回可用 get_run 查询的运行编号。BetterGI 已退出时，仅在玩家已在正式安装版开启免 UAC 启动授权后，才会先唤醒当前安装。")]
    public async Task<string> StartGameAsync(
        [Description("可选：请求超时后重试时沿用同一编号，以防重复投递。")] string? clientRequestId = null,
        CancellationToken cancellationToken = default)
    {
        AgentRunOperationReport? error;
        try
        {
            error = await AgentColdStart.EnsureReadyAsync(
                _pipeClient.InstallRoot,
                _pipeClient.ProbeStatusAsync,
                token => Task.Run(() =>
                    string.Equals(_pipeClient.PipeName, InstancePipeNames.ForCurrentUser(), StringComparison.Ordinal) &&
                    AgentStartupAuthorization.TryLaunch(_pipeClient.InstallRoot, token), token),
                TimeSpan.FromSeconds(35), TimeSpan.FromMilliseconds(300), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            error = AgentColdStart.Error("startup_failed", $"无法使用授权启动 BetterGI：{ex.Message}");
        }

        if (error is not null)
            return JsonConvert.SerializeObject(error, InstanceJsonSettings.IndentedCamelCase);

        return await SendRunAsync(AgentOperations.SubmitRun, new
        {
            taskId = AgentTaskIds.StartGame,
            clientRequestId,
            installRoot = _pipeClient.InstallRoot
        }, cancellationToken).ConfigureAwait(false);
    }
}
