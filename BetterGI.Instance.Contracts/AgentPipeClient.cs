using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Service.Instance;

namespace BetterGenshinImpact.Service.Agent;

/// <summary>
/// 面向本机命名管道的轻量请求转发客户端（零业务逻辑，仅做协议收发与三态探测）。
/// </summary>
public sealed class AgentPipeClient
{
    public const string InstallRootEnvVar = "BETTERGI_MODULAR_ROOT";
    public const string PipeNameEnvVar = "BETTERGI_MODULAR_PIPE";

    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(3);

    private readonly string _bridgePath;
    private readonly string _installRoot;
    private readonly string _pipeName;
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _requestTimeout;

    [SupportedOSPlatform("windows")]
    public AgentPipeClient(
        string? bridgePath = null,
        string? installRootOverride = null,
        string? pipeNameOverride = null,
        TimeSpan? connectTimeout = null,
        TimeSpan? requestTimeout = null)
    {
        _bridgePath = Path.GetFullPath(
            !string.IsNullOrWhiteSpace(bridgePath)
                ? bridgePath
                : Environment.ProcessPath
                  ?? Path.Combine(AppContext.BaseDirectory, BetterGiChannel.McpBridgeExecutableName));

        var resolvedRoot = !string.IsNullOrWhiteSpace(installRootOverride)
            ? installRootOverride
            : Environment.GetEnvironmentVariable(InstallRootEnvVar);

        _installRoot = Path.TrimEndingDirectorySeparator(!string.IsNullOrWhiteSpace(resolvedRoot)
            ? Path.GetFullPath(resolvedRoot)
            : ResolveInstallRootFromBridgePath(_bridgePath));

        var resolvedPipe = !string.IsNullOrWhiteSpace(pipeNameOverride)
            ? pipeNameOverride
            : Environment.GetEnvironmentVariable(PipeNameEnvVar);

        _pipeName = !string.IsNullOrWhiteSpace(resolvedPipe)
            ? resolvedPipe.Trim()
            : InstancePipeNames.ForCurrentUser();

        _connectTimeout = connectTimeout ?? DefaultConnectTimeout;
        _requestTimeout = requestTimeout ?? DefaultRequestTimeout;
    }

    public string BridgePath => _bridgePath;

    public string InstallRoot => _installRoot;

    public string PipeName => _pipeName;

    public static string ResolveInstallRootFromBridgePath(string bridgePath)
    {
        var fullBridgePath = Path.GetFullPath(bridgePath);
        var bridgeDir = Path.GetDirectoryName(fullBridgePath)
                        ?? AppContext.BaseDirectory;
        var trimmedDir = Path.TrimEndingDirectorySeparator(bridgeDir);
        var dirName = Path.GetFileName(trimmedDir);

        // 标准随包布局：<InstallRoot>\Automation\BetterGI.McpBridge.exe
        if (string.Equals(dirName, BetterGiChannel.AutomationFolderName, StringComparison.OrdinalIgnoreCase))
        {
            var parent = Directory.GetParent(trimmedDir)?.FullName;
            if (!string.IsNullOrWhiteSpace(parent))
            {
                return parent;
            }
        }

        return trimmedDir;
    }

    public async Task<AgentInstanceStatusReport> ProbeStatusAsync(
        CancellationToken cancellationToken = default)
    {
        var mainExePath = Path.Combine(_installRoot, BetterGiChannel.MainExecutableName);
        var userRoot = Path.Combine(_installRoot, "User");
        var skillsDir = ResolveSkillsDirectory(_installRoot);
        var isMainExePresent = File.Exists(mainExePath);
        var installedVersion = isMainExePresent ? TryReadFileVersion(mainExePath) : null;

        var helloResult = await TrySendAsync<AgentHelloResponse>(
                AgentOperations.Hello,
                data: null,
                cancellationToken)
            .ConfigureAwait(false);

        if (helloResult.Success && helloResult.Payload is { } hello)
        {
            if (!string.Equals(hello.Channel, BetterGiChannel.ChannelId, StringComparison.Ordinal))
            {
                return new AgentInstanceStatusReport
                {
                    State = isMainExePresent
                        ? AgentConnectionStates.InstalledNotRunning
                        : AgentConnectionStates.NotInstalled,
                    Connected = false,
                    BridgePath = _bridgePath,
                    InstallRoot = _installRoot,
                    UserRoot = userRoot,
                    MainExecutablePath = mainExePath,
                    InstalledVersion = installedVersion,
                    SkillsDirectory = skillsDir,
                    PipeName = _pipeName,
                    Message = $"命名管道返回了不匹配的渠道标识（预期 {BetterGiChannel.ChannelId}，实际 {hello.Channel}），已拒绝连接。"
                };
            }

            return new AgentInstanceStatusReport
            {
                State = AgentConnectionStates.Running,
                Connected = true,
                Channel = hello.Channel,
                AppName = hello.AppName,
                BridgePath = _bridgePath,
                InstallRoot = hello.InstallRoot,
                UserRoot = hello.UserRoot,
                MainExecutablePath = Path.Combine(hello.InstallRoot, BetterGiChannel.MainExecutableName),
                InstalledVersion = hello.Version,
                SkillsDirectory = ResolveSkillsDirectory(hello.InstallRoot) ?? skillsDir,
                PipeName = _pipeName,
                Message = hello.Ready
                    ? "已连接正在运行的 BetterGI 模块化新版主实例。"
                    : "已连接 BetterGI 模块化新版进程，软件正在初始化中。",
                Instance = hello
            };
        }

        if (helloResult.ErrorCode == "unresponsive")
        {
            return new AgentInstanceStatusReport
            {
                State = AgentConnectionStates.Unresponsive,
                Connected = false,
                BridgePath = _bridgePath,
                InstallRoot = _installRoot,
                UserRoot = userRoot,
                MainExecutablePath = mainExePath,
                InstalledVersion = installedVersion,
                SkillsDirectory = skillsDir,
                PipeName = _pipeName,
                Message = helloResult.ErrorMessage
                          ?? $"已连接到本机命名管道（{_pipeName}），但 BetterGI 模块化新版主实例在超时时间内未响应请求。"
            };
        }

        if (!isMainExePresent)
        {
            return new AgentInstanceStatusReport
            {
                State = AgentConnectionStates.NotInstalled,
                Connected = false,
                BridgePath = _bridgePath,
                InstallRoot = _installRoot,
                UserRoot = userRoot,
                MainExecutablePath = mainExePath,
                SkillsDirectory = skillsDir,
                PipeName = _pipeName,
                Message = $"未在预期安装目录（{_installRoot}）找到 {BetterGiChannel.MainExecutableName}，安装不完整或主程序已被移动。"
            };
        }

        return new AgentInstanceStatusReport
        {
            State = AgentConnectionStates.InstalledNotRunning,
            Connected = false,
            BridgePath = _bridgePath,
            InstallRoot = _installRoot,
            UserRoot = userRoot,
            MainExecutablePath = mainExePath,
            InstalledVersion = installedVersion,
            SkillsDirectory = skillsDir,
            PipeName = _pipeName,
            Message = helloResult.ErrorMessage
                      ?? $"BetterGI 模块化新版已安装在 {_installRoot}，但当前未运行。请先启动 BetterGI.exe。"
        };
    }

    public async Task<AgentCapabilitiesReport> GetCapabilitiesAsync(
        CancellationToken cancellationToken = default)
    {
        var mainExePath = Path.Combine(_installRoot, BetterGiChannel.MainExecutableName);
        var skillsDir = ResolveSkillsDirectory(_installRoot);
        var isMainExePresent = File.Exists(mainExePath);

        var result = await TrySendAsync<AgentCapabilitiesResponse>(
                AgentOperations.Capabilities,
                data: null,
                cancellationToken)
            .ConfigureAwait(false);

        if (result.Success && result.Payload is { } capabilities)
        {
            if (!string.Equals(capabilities.Channel, BetterGiChannel.ChannelId, StringComparison.Ordinal))
            {
                return new AgentCapabilitiesReport
                {
                    State = isMainExePresent
                        ? AgentConnectionStates.InstalledNotRunning
                        : AgentConnectionStates.NotInstalled,
                    Connected = false,
                    InstallRoot = _installRoot,
                    SkillsDirectory = skillsDir,
                    PipeName = _pipeName,
                    Message = $"命名管道返回了不匹配的渠道标识（预期 {BetterGiChannel.ChannelId}，实际 {capabilities.Channel}）。"
                };
            }

            return new AgentCapabilitiesReport
            {
                State = AgentConnectionStates.Running,
                Connected = true,
                Channel = capabilities.Channel,
                InstallRoot = _installRoot,
                SkillsDirectory = capabilities.SkillsDirectory ?? skillsDir,
                PipeName = _pipeName,
                Message = "已从正在运行的 BetterGI 模块化新版读取实时能力清单。",
                Capabilities = capabilities
            };
        }

        var offlineState = result.ErrorCode == "unresponsive"
            ? AgentConnectionStates.Unresponsive
            : isMainExePresent
                ? AgentConnectionStates.InstalledNotRunning
                : AgentConnectionStates.NotInstalled;

        return new AgentCapabilitiesReport
        {
            State = offlineState,
            Connected = false,
            InstallRoot = _installRoot,
            SkillsDirectory = skillsDir,
            PipeName = _pipeName,
            Message = offlineState == AgentConnectionStates.Unresponsive
                ? result.ErrorMessage ?? $"已连接命名管道（{_pipeName}），但实例未在超时时间内返回能力清单。"
                : isMainExePresent
                    ? result.ErrorMessage
                      ?? $"BetterGI 模块化新版已安装在 {_installRoot}，但当前未运行；启动软件后可读取实时任务与配置能力清单。"
                    : $"未在预期安装目录（{_installRoot}）找到 {BetterGiChannel.MainExecutableName}。"
        };
    }

    public async Task<(bool Success, TResponse? Payload, string? ErrorCode, string? ErrorMessage)> TrySendAsync<TResponse>(
        string operation,
        object? data,
        CancellationToken cancellationToken = default)
        where TResponse : class
    {
        var request = InstanceIpcEnvelope.Request(operation, data);
        var connected = false;

        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                _pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.WriteThrough);

            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connectCts.CancelAfter(_connectTimeout);
                await client.ConnectAsync(connectCts.Token).ConfigureAwait(false);
                connected = true;
            }

            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestCts.CancelAfter(_requestTimeout);

            await InstanceIpcProtocol.WriteJsonAsync(client, request, requestCts.Token).ConfigureAwait(false);
            var frame = await InstanceIpcProtocol.ReadFrameAsync(client, requestCts.Token).ConfigureAwait(false);
            if (frame is null)
            {
                return (false, null, "pipe_closed", "BetterGI 命名管道在返回响应前已关闭。");
            }

            var response = InstanceIpcProtocol.ReadJson(frame.Value);
            if (response.Operation != InstanceOperations.Response || response.RequestId != request.RequestId)
            {
                return (false, null, "protocol_mismatch", "命名管道响应信封不匹配。");
            }

            if (response.Success != true)
            {
                return (
                    false,
                    response.Data?.ToObject<TResponse>(InstanceIpcProtocol.Serializer),
                    response.ErrorCode ?? "remote_error",
                    response.ErrorMessage ?? "BetterGI 拒绝了请求。");
            }

            var payload = response.Data?.ToObject<TResponse>(InstanceIpcProtocol.Serializer);
            if (payload is null)
            {
                return (false, null, "empty_payload", "BetterGI 响应缺少有效载荷。");
            }

            return (true, payload, null, null);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return connected
                ? (false, null, "unresponsive", $"已连接到命名管道（{_pipeName}），但实例在 {_requestTimeout.TotalMilliseconds:0} ms 内未响应。")
                : (false, null, "not_running", null);
        }
        catch (IOException)
        {
            return (false, null, "not_running", null);
        }
        catch (UnauthorizedAccessException ex)
        {
            return (false, null, "pipe_access_denied", $"无法访问本机 BetterGI 命名管道（{_pipeName}）：{ex.Message}");
        }
    }

    private static string? ResolveSkillsDirectory(string installRoot)
    {
        var candidate = Path.Combine(installRoot, BetterGiChannel.SkillsRelativeDir);
        return Directory.Exists(candidate) ? candidate : null;
    }

    private static string? TryReadFileVersion(string executablePath)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(executablePath);
            return !string.IsNullOrWhiteSpace(info.ProductVersion)
                ? info.ProductVersion
                : info.FileVersion;
        }
        catch
        {
            return null;
        }
    }
}
