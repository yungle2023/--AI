using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.Service.Instance;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.Agent;

/// <summary>
/// 处理来自随包 MCP 桥接的 <c>agent.*</c> 命名管道请求。
/// 强制校验：当前实例必须为 <see cref="BetterGiInstanceType.Primary"/>，且客户端必须位于同一 Windows Session。
/// </summary>
internal sealed class AgentRequestHandler
{
    private static readonly TimeSpan SettingDispatchTimeout = TimeSpan.FromSeconds(1);
    private readonly InstanceContext _context;
    private readonly Func<bool> _isApplicationReady;
    private readonly Func<bool> _isTaskBusy;
    private readonly Func<bool> _isAgentEnabled;
    private readonly Func<long> _getConfigRevision;
    private readonly Func<string> _getInstallRoot;
    private readonly Func<string> _getVersion;
    private readonly ConfigService? _configService;
    private readonly Dispatcher? _dispatcher;

    internal AgentRequestHandler(
        InstanceContext context,
        Func<bool> isApplicationReady,
        Func<long> getConfigRevision,
        Func<bool>? isTaskBusy = null,
        Func<bool>? isAgentEnabled = null,
        Func<string>? getInstallRoot = null,
        Func<string>? getVersion = null,
        ConfigService? configService = null,
        Dispatcher? dispatcher = null)
    {
        _context = context;
        _isApplicationReady = isApplicationReady;
        _getConfigRevision = getConfigRevision;
        _isTaskBusy = isTaskBusy ?? (() => TaskControl.TaskSemaphore.CurrentCount == 0);
        _isAgentEnabled = isAgentEnabled ?? (() => true);
        _getInstallRoot = getInstallRoot ?? (() => Global.StartUpPath);
        _getVersion = getVersion ?? (() => Global.Version ?? "0.67.0");
        _configService = configService;
        _dispatcher = dispatcher;
    }

    internal async Task<InstanceIpcEnvelope> HandleAsync(
        int? clientSessionId,
        InstanceIpcEnvelope request,
        CancellationToken cancellationToken = default)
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
            AgentOperations.GetSetting or AgentOperations.SetSetting =>
                await DispatchSettingAsync(request, cancellationToken).ConfigureAwait(false),
            _ => InstanceIpcEnvelope.Failure(
                request,
                "unsupported_agent_operation",
                $"不支持的 Agent 操作：{request.Operation}")
        };
    }

    private async Task<InstanceIpcEnvelope> DispatchSettingAsync(
        InstanceIpcEnvelope request, CancellationToken cancellationToken)
    {
        if (_configService is null || !_isApplicationReady())
        {
            return InstanceIpcEnvelope.Failure(request, "not_ready", "BetterGI 设置服务尚未就绪。");
        }

        var bridgeRoot = request.Data?["installRoot"];
        if (bridgeRoot?.Type != JTokenType.String
            || !Path.IsPathFullyQualified(bridgeRoot.Value<string>()!)
            || !string.Equals(NormalizeRoot(bridgeRoot.Value<string>()!), NormalizeRoot(_getInstallRoot()),
                StringComparison.OrdinalIgnoreCase))
        {
            return InstanceIpcEnvelope.Failure(request, "install_root_mismatch", "桥接程序与运行中的 BetterGI 安装目录不同。");
        }

        var keyToken = request.Data?["key"];
        var key = keyToken?.Type == JTokenType.String ? keyToken.Value<string>() : null;
        var setting = key switch
        {
            "autoPickConfig.enabled" => AutoPickSetting,
            "autoSkipConfig.enabled" => AutoSkipSetting,
            _ => null
        };
        if (setting is null || key is null)
        {
            return InstanceIpcEnvelope.Failure(request, "unknown_setting", "设置键不在当前白名单中。");
        }

        bool? value = null;
        long expectedRevision = 0;
        if (request.Operation == AgentOperations.SetSetting)
        {
            var valueToken = request.Data?["value"];
            if (valueToken?.Type != JTokenType.Boolean)
            {
                return InstanceIpcEnvelope.Failure(request, "invalid_value", "设置值必须为 JSON 布尔值。");
            }

            var revisionToken = request.Data?["expectedRevision"];
            if (revisionToken?.Type != JTokenType.Integer
                || !long.TryParse(revisionToken.ToString(Formatting.None), NumberStyles.None,
                    CultureInfo.InvariantCulture, out expectedRevision)
                || expectedRevision < 1)
            {
                return InstanceIpcEnvelope.Failure(request, "invalid_revision", "expectedRevision 必须为正的 64 位整数。");
            }

            value = valueToken.Value<bool>();
        }

        InstanceIpcEnvelope AccessSetting()
        {
            if (!_isAgentEnabled())
            {
                return InstanceIpcEnvelope.Failure(request, "agent_disabled_by_user", "玩家已暂停外部 AI 控制接入。");
            }

            if (value is null)
            {
                var current = _configService.ReadAgentBoolean(setting.Section);
                return InstanceIpcEnvelope.Response(request, new AgentSettingValue(key, current.Value, current.Revision));
            }

            var result = _configService.SaveAgentBoolean(setting.Section, value.Value, expectedRevision, setting.Apply);
            var data = new AgentSettingValue(key, result.Value, result.Revision, result.ErrorCode is null);
            return result.ErrorCode switch
            {
                "revision_conflict" => InstanceIpcEnvelope.Failure(request, result.ErrorCode, "配置已改变，请重新读取。", data),
                "save_failed" => InstanceIpcEnvelope.Failure(request, result.ErrorCode, "配置写入失败，已保留当前设置值。", data),
                _ => InstanceIpcEnvelope.Response(request, data)
            };
        }

        var dispatcher = _dispatcher ?? Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            cancellationToken.ThrowIfCancellationRequested();
            return AccessSetting();
        }

        using var dispatchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        dispatchCts.CancelAfter(SettingDispatchTimeout);
        try
        {
            // 超时只取消尚未开始的操作。已进入 UI 线程的保存要等待明确结果。
            return await dispatcher.InvokeAsync(AccessSetting, DispatcherPriority.Normal, dispatchCts.Token)
                .Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return InstanceIpcEnvelope.Failure(request, "ui_timeout", "BetterGI 界面未及时处理设置请求。");
        }
    }

    private static readonly BooleanSetting AutoPickSetting =
        new("autoPickConfig", (config, value) => config.AutoPickConfig.Enabled = value);

    private static readonly BooleanSetting AutoSkipSetting =
        new("autoSkipConfig", (config, value) => config.AutoSkipConfig.Enabled = value);

    private sealed record BooleanSetting(string Section, Action<AllConfig, bool> Apply);

    private static string NormalizeRoot(string root) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

    private InstanceIpcEnvelope HandleHello(InstanceIpcEnvelope request)
    {
        var installRoot = NormalizeRoot(_getInstallRoot());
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
            SupportedOperations = AgentOperations.Supported
        };

        return InstanceIpcEnvelope.Response(request, hello);
    }

    private InstanceIpcEnvelope HandleCapabilities(InstanceIpcEnvelope request)
    {
        var installRoot = NormalizeRoot(_getInstallRoot());
        var capabilities = CapabilityCatalog.Build(_getConfigRevision(), installRoot);
        return InstanceIpcEnvelope.Response(request, capabilities);
    }
}
