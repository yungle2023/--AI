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
internal sealed partial class AgentRequestHandler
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
    private readonly AgentRunService? _runService;
    private readonly Dispatcher? _dispatcher;
    private readonly PlanService? _plans;
    private bool AllowWrite => _configService?.Get().AgentAccessConfig.AllowWrite ?? true;
    private bool AllowExecute => _configService?.Get().AgentAccessConfig.AllowExecute ?? true;

    internal AgentRequestHandler(
        InstanceContext context,
        Func<bool> isApplicationReady,
        Func<long> getConfigRevision,
        Func<bool>? isTaskBusy = null,
        Func<bool>? isAgentEnabled = null,
        Func<string>? getInstallRoot = null,
        Func<string>? getVersion = null,
        ConfigService? configService = null,
        Dispatcher? dispatcher = null,
        AgentRunService? runService = null,
        PlanService? plans = null)
    {
        _context = context;
        _isApplicationReady = isApplicationReady;
        _getConfigRevision = getConfigRevision;
        _isTaskBusy = isTaskBusy ?? (() => TaskControl.TaskSemaphore.CurrentCount == 0 || (runService?.HasActiveRun ?? false));
        _isAgentEnabled = isAgentEnabled ?? (() => true);
        _getInstallRoot = getInstallRoot ?? (() => Global.StartUpPath);
        _getVersion = getVersion ?? (() => Global.Version ?? typeof(AgentRequestHandler).Assembly.GetName().Version!.ToString(3));
        _configService = configService;
        _dispatcher = dispatcher;
        _runService = runService;
        _plans = plans;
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
            AgentOperations.SubmitRun =>
                await DispatchSubmitRunAsync(request, cancellationToken).ConfigureAwait(false),
            AgentOperations.ListPlanTemplates or AgentOperations.GetPlan or AgentOperations.ImportPlan or
                AgentOperations.ListLocalAssets or AgentOperations.InspectTask or AgentOperations.CreateScriptGroup or
                AgentOperations.SavePlan or AgentOperations.PreflightPlan or AgentOperations.SubmitPlan or AgentOperations.SubmitPlanBatch or AgentOperations.ListRuns or
                AgentOperations.VerifyAccount or AgentOperations.SwitchAccount or AgentOperations.IngestInventorySnapshot or
                AgentOperations.GetCharacterCatalog or AgentOperations.GetCharacterArchive or AgentOperations.StageCharacterImport or
                AgentOperations.GetInventorySnapshot or AgentOperations.ScanInventory or AgentOperations.GetGoals or AgentOperations.SaveGoals =>
                await DispatchPlanAsync(request, cancellationToken).ConfigureAwait(false),
            AgentOperations.GetRun => HandleGetRun(request),
            AgentOperations.StopRun =>
                await HandleStopRunAsync(request, cancellationToken).ConfigureAwait(false),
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

        if (!TryValidateInstallRoot(request, out var rootMismatch))
        {
            return rootMismatch!;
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

            if (!AllowWrite)
                return InstanceIpcEnvelope.Failure(request, "agent_write_denied", "玩家已关闭外部 AI 写入权限。");

            var result = _configService.SaveAgentBoolean(setting.Section, value.Value, expectedRevision, setting.Apply);
            var data = new AgentSettingValue(key, result.Value, result.Revision, result.ErrorCode is null);
            return result.ErrorCode switch
            {
                "revision_conflict" => InstanceIpcEnvelope.Failure(request, result.ErrorCode, "配置已改变，请重新读取。", data),
                "save_failed" => InstanceIpcEnvelope.Failure(request, result.ErrorCode, "配置写入失败，已保留当前设置值。", data),
                _ => InstanceIpcEnvelope.Response(request, data)
            };
        }

        return await RunOnUiDispatcherAsync(request, AccessSetting, "BetterGI 界面未及时处理设置请求。", cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<InstanceIpcEnvelope> DispatchSubmitRunAsync(
        InstanceIpcEnvelope request,
        CancellationToken cancellationToken)
    {
        if (_runService is null || !_isApplicationReady())
        {
            return InstanceIpcEnvelope.Failure(request, "not_ready", "BetterGI 任务运行服务尚未就绪。");
        }

        if (!TryValidateInstallRoot(request, out var rootMismatch))
        {
            return rootMismatch!;
        }

        var taskIdToken = request.Data?["taskId"];
        if (taskIdToken?.Type != JTokenType.String || string.IsNullOrWhiteSpace(taskIdToken.Value<string>()))
        {
            return InstanceIpcEnvelope.Failure(request, "invalid_task", "taskId 必须为非空字符串。");
        }

        var taskId = taskIdToken.Value<string>()!.Trim();
        if (!AgentRunService.IsSupportedTask(taskId))
        {
            return InstanceIpcEnvelope.Failure(request, "unknown_task", $"任务不在当前可投递白名单中：{taskId}");
        }

        string? clientRequestId = null;
        var clientRequestToken = request.Data?["clientRequestId"];
        if (clientRequestToken is not null && clientRequestToken.Type != JTokenType.Null)
        {
            if (clientRequestToken.Type != JTokenType.String
                || !AgentRunService.TryNormalizeClientRequestId(clientRequestToken.Value<string>(), out clientRequestId))
            {
                return InstanceIpcEnvelope.Failure(
                    request,
                    "invalid_client_request_id",
                    "clientRequestId 必须为不超过 128 个字符的单行字符串。");
            }
        }

        long? expectedRevision = null;
        var revisionToken = request.Data?["expectedRevision"];
        if (revisionToken is not null && revisionToken.Type != JTokenType.Null)
        {
            if (revisionToken.Type != JTokenType.Integer
                || !long.TryParse(
                    revisionToken.ToString(Formatting.None),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var parsedRevision)
                || parsedRevision < 1)
            {
                return InstanceIpcEnvelope.Failure(request, "invalid_revision", "expectedRevision 必须为正的 64 位整数。");
            }

            expectedRevision = parsedRevision;
        }

        InstanceIpcEnvelope SubmitOnUi()
        {
            if (!_isAgentEnabled())
            {
                return InstanceIpcEnvelope.Failure(request, "agent_disabled_by_user", "玩家已暂停外部 AI 控制接入。");
            }

            if (!AllowExecute)
                return InstanceIpcEnvelope.Failure(request, "agent_execute_denied", "玩家已关闭外部 AI 启动权限。");

            // 修订号与生效配置必须来自同一次捕获：任务执行只使用这份冻结副本，
            // 提交之后、任务初始化之前的设置改动不会再让运行记录与实际参数不一致。
            AllConfig? frozenConfig = null;
            long currentRevision;
            if (_configService is not null)
            {
                (frozenConfig, currentRevision) = _configService.CaptureFrozenConfig();
            }
            else
            {
                currentRevision = _getConfigRevision();
            }

            var outcome = _runService.SubmitRun(taskId, currentRevision, expectedRevision, clientRequestId, frozenConfig);
            return outcome.Success
                ? InstanceIpcEnvelope.Response(request, outcome.Snapshot)
                : InstanceIpcEnvelope.Failure(
                    request,
                    outcome.ErrorCode ?? "submit_failed",
                    outcome.ErrorMessage ?? "任务提交失败。",
                    outcome.Snapshot);
        }

        return await RunOnUiDispatcherAsync(request, SubmitOnUi, "BetterGI 界面未及时处理任务提交请求。", cancellationToken)
            .ConfigureAwait(false);
    }

    private InstanceIpcEnvelope HandleGetRun(InstanceIpcEnvelope request)
    {
        if (_runService is null || !_isApplicationReady())
        {
            return InstanceIpcEnvelope.Failure(request, "not_ready", "BetterGI 任务运行服务尚未就绪。");
        }

        if (!TryValidateInstallRoot(request, out var rootMismatch))
        {
            return rootMismatch!;
        }

        if (!TryReadRunId(request, out var runId, out var invalidRunEnvelope))
        {
            return invalidRunEnvelope!;
        }

        var snapshot = _runService.GetRun(runId!);
        return snapshot is not null
            ? InstanceIpcEnvelope.Response(request, snapshot)
            : InstanceIpcEnvelope.Failure(request, "run_not_found", $"未找到运行记录：{runId}");
    }

    private async Task<InstanceIpcEnvelope> HandleStopRunAsync(
        InstanceIpcEnvelope request,
        CancellationToken cancellationToken)
    {
        if (_runService is null || !_isApplicationReady())
        {
            return InstanceIpcEnvelope.Failure(request, "not_ready", "BetterGI 任务运行服务尚未就绪。");
        }

        if (!TryValidateInstallRoot(request, out var rootMismatch))
        {
            return rootMismatch!;
        }

        if (!TryReadRunId(request, out var runId, out var invalidRunEnvelope))
        {
            return invalidRunEnvelope!;
        }

        var snapshot = await _runService.StopRunAsync(runId!, cancellationToken).ConfigureAwait(false);
        return snapshot is not null
            ? InstanceIpcEnvelope.Response(request, snapshot)
            : InstanceIpcEnvelope.Failure(request, "run_not_found", $"未找到运行记录：{runId}");
    }

    private async Task<InstanceIpcEnvelope> RunOnUiDispatcherAsync(
        InstanceIpcEnvelope request,
        Func<InstanceIpcEnvelope> callback,
        string timeoutMessage,
        CancellationToken cancellationToken)
    {
        var dispatcher = _dispatcher ?? Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            cancellationToken.ThrowIfCancellationRequested();
            return callback();
        }

        using var dispatchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        dispatchCts.CancelAfter(SettingDispatchTimeout);
        try
        {
            // 超时只取消尚未开始的操作。已进入 UI 线程的变更要等待明确结果。
            return await dispatcher.InvokeAsync(callback, DispatcherPriority.Normal, dispatchCts.Token)
                .Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return InstanceIpcEnvelope.Failure(request, "ui_timeout", timeoutMessage);
        }
    }

    private bool TryValidateInstallRoot(InstanceIpcEnvelope request, out InstanceIpcEnvelope? errorEnvelope)
    {
        var bridgeRoot = request.Data?["installRoot"];
        if (bridgeRoot?.Type != JTokenType.String
            || !Path.IsPathFullyQualified(bridgeRoot.Value<string>()!)
            || !string.Equals(
                NormalizeRoot(bridgeRoot.Value<string>()!),
                NormalizeRoot(_getInstallRoot()),
                StringComparison.OrdinalIgnoreCase))
        {
            errorEnvelope = InstanceIpcEnvelope.Failure(
                request,
                "install_root_mismatch",
                "桥接程序与运行中的 BetterGI 安装目录不同。");
            return false;
        }

        errorEnvelope = null;
        return true;
    }

    private static bool TryReadRunId(
        InstanceIpcEnvelope request,
        out string? runId,
        out InstanceIpcEnvelope? errorEnvelope)
    {
        var runIdToken = request.Data?["runId"];
        var candidate = runIdToken?.Type == JTokenType.String ? runIdToken.Value<string>()?.Trim() : null;
        if (!AgentRunService.IsValidRunId(candidate))
        {
            runId = null;
            errorEnvelope = InstanceIpcEnvelope.Failure(request, "invalid_run_id", "runId 必须为合法的运行标识。");
            return false;
        }

        runId = candidate;
        errorEnvelope = null;
        return true;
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
            AllowWrite = AllowWrite,
            AllowExecute = AllowExecute,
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
