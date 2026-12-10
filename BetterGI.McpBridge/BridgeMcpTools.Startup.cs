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
    [McpServerTool(Name = "start_app")]
    [Description("唤醒已开启免 UAC 启动授权的 BetterGI 模块化新版主程序并等待连接就绪，不启动原神、不占用任务运行槽位。若软件已在运行则直接返回当前实例状态。")]
    public async Task<string> StartAppAsync(CancellationToken cancellationToken = default)
    {
        var error = await WakeInstanceAsync(requireAllowExecute: false, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return JsonConvert.SerializeObject(new
            {
                Success = false,
                error.ErrorCode,
                error.ErrorMessage
            }, InstanceJsonSettings.IndentedCamelCase);
        }

        var report = await _pipeClient.ProbeStatusAsync(cancellationToken).ConfigureAwait(false);
        return JsonConvert.SerializeObject(new
        {
            Success = report.Connected && string.Equals(report.State, AgentConnectionStates.Running, StringComparison.Ordinal),
            report.State,
            report.Connected,
            report.Channel,
            report.AppName,
            report.BridgePath,
            report.InstallRoot,
            report.SkillsDirectory,
            report.PipeName,
            report.Instance,
            report.Message
        }, InstanceJsonSettings.IndentedCamelCase);
    }

    [McpServerTool(Name = "start_game")]
    [Description("启动原神与截图器，返回可用 get_run 查询的运行编号。BetterGI 已退出时，仅在玩家已开启免 UAC 启动授权后，才会先唤醒当前安装。")]
    public async Task<string> StartGameAsync(
        [Description("可选：请求超时后重试时沿用同一编号，以防重复投递。")] string? clientRequestId = null,
        CancellationToken cancellationToken = default)
    {
        var error = await WakeInstanceAsync(requireAllowExecute: true, cancellationToken).ConfigureAwait(false);
        if (error is not null)
            return JsonConvert.SerializeObject(error, InstanceJsonSettings.IndentedCamelCase);

        return await SendRunAsync(AgentOperations.SubmitRun, new
        {
            taskId = AgentTaskIds.StartGame,
            clientRequestId,
            installRoot = _pipeClient.InstallRoot
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AgentRunOperationReport?> WakeInstanceAsync(bool requireAllowExecute, CancellationToken cancellationToken)
    {
        try
        {
            return await AgentColdStart.EnsureReadyAsync(
                _pipeClient.InstallRoot,
                _pipeClient.ProbeStatusAsync,
                token => Task.Run(() =>
                    string.Equals(_pipeClient.PipeName, InstancePipeNames.ForCurrentUser(), StringComparison.Ordinal) &&
                    AgentStartupAuthorization.TryLaunch(_pipeClient.InstallRoot, token), token),
                TimeSpan.FromSeconds(35), TimeSpan.FromMilliseconds(300), cancellationToken,
                requireAllowExecute: requireAllowExecute).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return AgentColdStart.Error("startup_failed", $"无法使用授权启动 BetterGI：{ex.Message}");
        }
    }
}
