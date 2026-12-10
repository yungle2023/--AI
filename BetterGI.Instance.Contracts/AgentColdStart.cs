using System;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.Service.Agent;

internal static class AgentColdStart
{
    internal static async Task<AgentRunOperationReport?> EnsureReadyAsync(
        string installRoot,
        Func<CancellationToken, Task<AgentInstanceStatusReport>> probeAsync,
        Func<CancellationToken, Task<bool>> launchAsync,
        TimeSpan timeout,
        TimeSpan pollInterval,
        CancellationToken cancellationToken,
        bool requireAllowExecute = true)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;

        try
        {
            var status = await probeAsync(token).ConfigureAwait(false);
            if (status.State == AgentConnectionStates.NotInstalled)
                return Error("not_installed", "未找到 BetterGI 模块化新版的安装。");

            if (status.State == AgentConnectionStates.InstalledNotRunning &&
                !await launchAsync(token).ConfigureAwait(false))
            {
                return Error("startup_not_authorized", "尚未开启免 UAC 启动。请在受保护安装目录的「连接 AI」页开启授权。");
            }

            while (true)
            {
                if (status.Instance is { } instance)
                {
                    if (!string.Equals(installRoot, instance.InstallRoot, StringComparison.OrdinalIgnoreCase))
                        return Error("install_root_mismatch", "正在运行的 BetterGI 来自另一个安装目录。");
                    if (instance.Ready)
                    {
                        if (!instance.AgentEnabled)
                            return Error("agent_disabled_by_user", "玩家已在 BetterGI 中关闭 AI 接入。");
                        if (requireAllowExecute && instance.AllowExecute is false)
                            return Error("agent_execute_denied", "玩家已在 BetterGI 中关闭 AI 启动新运行。");
                        return null;
                    }
                }

                await Task.Delay(pollInterval, token).ConfigureAwait(false);
                status = await probeAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Error("startup_timeout", "等待 BetterGI 启动并连接超时。");
        }
    }

    internal static AgentRunOperationReport Error(string code, string message) =>
        new() { Success = false, ErrorCode = code, ErrorMessage = message };
}
