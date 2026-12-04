using System;
using System.IO;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.Service.Instance;

namespace BetterGenshinImpact.Service.Agent;

/// <summary>
/// 处理来自随包 MCP 桥接的 <c>agent.*</c> 命名管道请求。
/// 强制校验：当前实例必须为 <see cref="BetterGiInstanceType.Primary"/>，且客户端必须位于同一 Windows Session。
/// </summary>
internal sealed class AgentRequestHandler
{
    private readonly InstanceContext _context;
    private readonly Func<bool> _isApplicationReady;
    private readonly Func<bool> _isTaskBusy;
    private readonly Func<bool> _isAgentEnabled;
    private readonly Func<long> _getConfigRevision;
    private readonly Func<string> _getInstallRoot;
    private readonly Func<string> _getVersion;

    internal AgentRequestHandler(
        InstanceContext context,
        Func<bool> isApplicationReady,
        Func<long> getConfigRevision,
        Func<bool>? isTaskBusy = null,
        Func<bool>? isAgentEnabled = null,
        Func<string>? getInstallRoot = null,
        Func<string>? getVersion = null)
    {
        _context = context;
        _isApplicationReady = isApplicationReady;
        _getConfigRevision = getConfigRevision;
        _isTaskBusy = isTaskBusy ?? (() => TaskControl.TaskSemaphore.CurrentCount == 0);
        _isAgentEnabled = isAgentEnabled ?? (() => true);
        _getInstallRoot = getInstallRoot ?? (() => Global.StartUpPath);
        _getVersion = getVersion ?? (() => Global.Version ?? "0.67.0");
    }

    internal InstanceIpcEnvelope Handle(
        int? clientSessionId,
        InstanceIpcEnvelope request)
    {
        if (_context.InstanceType != BetterGiInstanceType.Primary)
        {
            return InstanceIpcEnvelope.Failure(
                request,
                "not_primary_instance",
                $"仅 Primary 主实例支持 {request.Operation}，当前实例类型为 {_context.InstanceType}。");
        }

        if (clientSessionId is not { } sessionId || sessionId != _context.WindowsSessionId)
        {
            return InstanceIpcEnvelope.Failure(
                request,
                "cross_session_denied",
                "拒绝跨 Windows Session 访问 BetterGI 控制接口。");
        }

        if (request.Operation == AgentOperations.Hello)
        {
            return HandleHello(request);
        }

        if (!_isAgentEnabled())
        {
            return InstanceIpcEnvelope.Failure(
                request,
                "agent_disabled_by_user",
                "玩家已在软件「连接 AI」页面暂停外部 AI 控制接入。");
        }

        return request.Operation switch
        {
            AgentOperations.Capabilities => HandleCapabilities(request),
            _ => InstanceIpcEnvelope.Failure(
                request,
                "unsupported_agent_operation",
                $"不支持的 Agent 操作：{request.Operation}")
        };
    }

    private InstanceIpcEnvelope HandleHello(InstanceIpcEnvelope request)
    {
        var installRoot = Path.GetFullPath(_getInstallRoot());
        var userRoot = Path.Combine(installRoot, "User");

        var hello = new AgentHelloResponse
        {
            Channel = BetterGiChannel.ChannelId,
            AppName = BetterGiChannel.AppDisplayName,
            InstallRoot = installRoot,
            UserRoot = userRoot,
            Version = _getVersion(),
            ProcessId = _context.ProcessId,
            WindowsSessionId = _context.WindowsSessionId,
            InstanceType = _context.InstanceType,
            PipeName = _context.RootPipeName,
            StartedAt = _context.StartedAt,
            ApiVersion = BetterGiChannel.AgentApiVersion,
            Ready = _isApplicationReady(),
            Busy = _isTaskBusy(),
            AgentEnabled = _isAgentEnabled(),
            ConfigRevision = _getConfigRevision(),
            SupportedOperations = AgentOperations.Phase1Supported
        };

        return InstanceIpcEnvelope.Response(request, hello);
    }

    private InstanceIpcEnvelope HandleCapabilities(InstanceIpcEnvelope request)
    {
        var installRoot = Path.GetFullPath(_getInstallRoot());
        var capabilities = CapabilityCatalog.Build(_getConfigRevision(), installRoot);
        return InstanceIpcEnvelope.Response(request, capabilities);
    }
}
