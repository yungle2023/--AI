using System.Diagnostics;
using System.IO.Pipes;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.Service.Instance;
using BetterGenshinImpact.Service.Instance.MessageHandlers;
using Microsoft.Extensions.Logging.Abstractions;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Agent;

public class AgentIpcAndBridgeTests
{
    internal static string LocateRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "BetterGenshinImpact.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException($"无法从 {AppContext.BaseDirectory} 向上定位包含 BetterGenshinImpact.sln 的仓库根目录。");
    }

    [Fact]
    public void ChannelIdentifiers_ShouldIsolateModularFromOfficialAndDev()
    {
        const string sid = "S-1-5-21-111-222-333-1001";

        var modularPipe = InstancePipeNames.ForUserSid(sid);
        var officialPipe = $"BetterGI.v2.user-{sid}.root";
        var oldDevPipe = $"BetterGI.Dev.v2.user-{sid}.root";

        Assert.NotEqual(officialPipe, modularPipe);
        Assert.NotEqual(oldDevPipe, modularPipe);
        Assert.StartsWith("BetterGI.Modular.v2.user-", modularPipe);

        var mutexName = WebViewInstanceStore.MutexName("小号A");
        Assert.StartsWith(@"Local\BetterGI.Modular.WebView.", mutexName);
        Assert.Equal("BetterGIModular", UrlProtocolHelper.ProtocolName);
    }

    [Fact]
    public void ResolveInstallRoot_ShouldStepUpFromAutomationSubdirectory()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"bgi-modular-test-{Guid.NewGuid():N}");
        var bridgePath = Path.Combine(tempRoot, "Automation", "BetterGI.McpBridge.exe");

        var resolved = AgentPipeClient.ResolveInstallRootFromBridgePath(bridgePath);

        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(tempRoot)), resolved);
    }

    [Fact]
    public async Task InstanceRequestHandler_ShouldRouteAgentOperationsOverRealPipeConnection()
    {
        var pipeName = $"BetterGI.Modular.v2.route-{Guid.NewGuid():N}.root";
        var currentSession = Process.GetCurrentProcess().SessionId;
        var context = new InstanceContext(BetterGiInstanceType.Primary, pipeName, currentSession);
        var agentHandler = new AgentRequestHandler(
            context,
            isApplicationReady: () => true,
            getConfigRevision: () => 21,
            isTaskBusy: () => false);
        var requestHandler = new InstanceRequestHandler(
            context,
            new InstanceMessageState(),
            relativeMouseMessageHandler: null!,
            agentHandler,
            enqueueActivation: _ => { },
            dispatchWebViewMessage: _ => { },
            NullLogger.Instance);

        await using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
        await using var client = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);

        var acceptTask = server.WaitForConnectionAsync();
        await client.ConnectAsync();
        await acceptTask;

        await using var instanceConnection = new InstanceConnection(server, owner: null!, NullLogger.Instance);

        var helloEnvelope = await requestHandler.HandleAsync(
            instanceConnection,
            InstanceIpcEnvelope.Request(AgentOperations.Hello),
            CancellationToken.None);
        Assert.NotNull(helloEnvelope);
        Assert.Equal(true, helloEnvelope!.Success);
        var hello = helloEnvelope.Data!.ToObject<AgentHelloResponse>(InstanceIpcProtocol.Serializer)!;
        Assert.Equal("modular", hello.Channel);
        Assert.Equal(21, hello.ConfigRevision);

        var capsEnvelope = await requestHandler.HandleAsync(
            instanceConnection,
            InstanceIpcEnvelope.Request(AgentOperations.Capabilities),
            CancellationToken.None);
        Assert.NotNull(capsEnvelope);
        Assert.Equal(true, capsEnvelope!.Success);
        var caps = capsEnvelope!.Data!.ToObject<AgentCapabilitiesResponse>(InstanceIpcProtocol.Serializer)!;
        Assert.Contains(caps.SoloTasks, t => t.Id == "auto_ley_line_outcrop" && t.Name == "自动地脉花");
    }

    [Fact]
    public void AgentRequestHandler_ShouldEnforcePrimaryAndSameSession()
    {
        var currentSession = Process.GetCurrentProcess().SessionId;

        var webViewContext = new InstanceContext(
            BetterGiInstanceType.WebView,
            "BetterGI.Modular.Test.WebView",
            currentSession,
            "账号A");
        var webViewHandler = new AgentRequestHandler(
            webViewContext,
            isApplicationReady: () => true,
            getConfigRevision: () => 5,
            isTaskBusy: () => false);

        var nonPrimaryResp = webViewHandler.Handle(
            currentSession,
            InstanceIpcEnvelope.Request(AgentOperations.Hello));
        Assert.Equal(false, nonPrimaryResp.Success);
        Assert.Equal("not_primary_instance", nonPrimaryResp.ErrorCode);

        var primaryContext = new InstanceContext(
            BetterGiInstanceType.Primary,
            "BetterGI.Modular.Test.Primary",
            currentSession);
        var primaryHandler = new AgentRequestHandler(
            primaryContext,
            isApplicationReady: () => true,
            getConfigRevision: () => 7,
            isTaskBusy: () => false);

        var crossSessionResp = primaryHandler.Handle(
            currentSession + 1,
            InstanceIpcEnvelope.Request(AgentOperations.Hello));
        Assert.Equal(false, crossSessionResp.Success);
        Assert.Equal("cross_session_denied", crossSessionResp.ErrorCode);

        var okResp = primaryHandler.Handle(
            currentSession,
            InstanceIpcEnvelope.Request(AgentOperations.Hello));
        Assert.Equal(true, okResp.Success);
        var hello = okResp.Data!.ToObject<AgentHelloResponse>(InstanceIpcProtocol.Serializer)!;
        Assert.Equal("modular", hello.Channel);
        Assert.Equal(7, hello.ConfigRevision);
        Assert.True(hello.Ready);
        Assert.False(hello.Busy);
    }

    [Fact]
    public void CapabilityCatalog_ShouldReflectSoloTasksTriggersRealNamesAndConfigSections()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"bgi-cap-{Guid.NewGuid():N}");
        var skillsDir = Path.Combine(tempRoot, "Automation", "skills");
        Directory.CreateDirectory(skillsDir);

        try
        {
            var capabilities = CapabilityCatalog.Build(configRevision: 12, installRoot: tempRoot);

            Assert.Equal("modular", capabilities.Channel);
            Assert.Equal(12, capabilities.ConfigRevision);
            Assert.Equal(skillsDir, capabilities.SkillsDirectory);
            Assert.Contains(capabilities.SoloTasks, t =>
                t.Id == "auto_ley_line_outcrop"
                && t.Name == "自动地脉花"
                && t.ConfigSection == "AutoLeyLineOutcropConfig");
            Assert.Contains(capabilities.SoloTasks, t =>
                t.Id == "auto_domain"
                && t.Name == "自动秘境"
                && t.ConfigSection == "AutoDomainConfig");
            Assert.Contains(capabilities.RealtimeTriggers, t =>
                t.Id == "auto_pick"
                && t.Name == "自动拾取"
                && t.ConfigSection == "AutoPickConfig");
            Assert.Contains("AutoPickConfig", capabilities.ConfigSections);
            Assert.Contains("AutoLeyLineOutcropConfig", capabilities.ConfigSections);
            Assert.DoesNotContain(capabilities.RealtimeTriggers, t => t.TypeName.EndsWith("TestTrigger", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void AllConfig_ConfigRevision_ShouldChangeWithoutRecursiveNotification()
    {
        var config = new AllConfig();
        var notifyCount = 0;
        config.OnAnyChangedAction = () => notifyCount++;
        config.InitEvent();

        Assert.Equal(1, config.ConfigRevision);

        config.AutoPickConfig.Enabled = !config.AutoPickConfig.Enabled;
        Assert.Equal(1, notifyCount);

        config.ConfigRevision = 2;
        Assert.Equal(2, config.ConfigRevision);
        Assert.Equal(1, notifyCount);
    }

    [Fact]
    public async Task AgentPipeClient_ShouldReportUnresponsiveWhenPipeAcceptsButStalls()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"bgi-stall-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        await File.WriteAllBytesAsync(Path.Combine(tempRoot, "BetterGI.exe"), [0x4D, 0x5A]);
        var stalledPipe = $"BetterGI.Modular.v2.stall-{Guid.NewGuid():N}.root";

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var server = new NamedPipeServerStream(
            stalledPipe,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

        var serverStallTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(cts.Token);
            await Task.Delay(TimeSpan.FromSeconds(2), cts.Token);
        }, cts.Token);

        try
        {
            var client = new AgentPipeClient(
                bridgePath: Path.Combine(tempRoot, "Automation", "BetterGI.McpBridge.exe"),
                installRootOverride: tempRoot,
                pipeNameOverride: stalledPipe,
                connectTimeout: TimeSpan.FromMilliseconds(300),
                requestTimeout: TimeSpan.FromMilliseconds(200));

            var status = await client.ProbeStatusAsync(cts.Token);
            Assert.Equal(AgentConnectionStates.Unresponsive, status.State);
            Assert.False(status.Connected);
        }
        finally
        {
            cts.Cancel();
            await IgnoreCancellationAsync(serverStallTask);
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AgentPipeClient_ShouldHandleStatesAndCoexistWithOfficialAndDevPipes()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"bgi-coexist-{Guid.NewGuid():N}");
        var automationDir = Path.Combine(tempRoot, "Automation");
        var skillsDir = Path.Combine(automationDir, "skills");
        Directory.CreateDirectory(skillsDir);
        var bridgePath = Path.Combine(automationDir, "BetterGI.McpBridge.exe");
        var mainExePath = Path.Combine(tempRoot, "BetterGI.exe");

        var testSuffix = Guid.NewGuid().ToString("N");
        var officialPipe = $"BetterGI.v2.test-{testSuffix}.root";
        var devPipe = $"BetterGI.Dev.v2.test-{testSuffix}.root";
        var modularPipe = $"BetterGI.Modular.v2.test-{testSuffix}.root";

        using var backgroundPipesCts = new CancellationTokenSource();

        // 同机同时开启模拟的「官方原版」和「旧开发版」命名管道
        var officialServerTask = RunForeignPipeLoopAsync(officialPipe, "official", backgroundPipesCts.Token);
        var devServerTask = RunForeignPipeLoopAsync(devPipe, "dev", backgroundPipesCts.Token);

        try
        {
            var client = new AgentPipeClient(
                bridgePath: bridgePath,
                installRootOverride: tempRoot,
                pipeNameOverride: modularPipe,
                connectTimeout: TimeSpan.FromMilliseconds(150),
                requestTimeout: TimeSpan.FromSeconds(2));

            // 状态 1：主程序尚未安装（BetterGI.exe 不存在），即使官方版/旧开发版在线，也必须报 not_installed
            var state1 = await client.ProbeStatusAsync();
            Assert.Equal(AgentConnectionStates.NotInstalled, state1.State);
            Assert.False(state1.Connected);

            // 创建主程序占位，模拟已安装但未启动模块化新版
            await File.WriteAllBytesAsync(mainExePath, [0x4D, 0x5A]);

            // 状态 2：官方版和旧开发版仍在运行，模块化新版未启动 -> 必须报 installed_not_running
            var state2 = await client.ProbeStatusAsync();
            Assert.Equal(AgentConnectionStates.InstalledNotRunning, state2.State);
            Assert.False(state2.Connected);
            Assert.Equal(Path.GetFullPath(tempRoot), state2.InstallRoot);

            // 状态 3：启动模块化新版管道 -> 精准认出 modular 实例并读取 capabilities
            using (var modularCts = new CancellationTokenSource())
            {
                var currentSession = Process.GetCurrentProcess().SessionId;
                var modularContext = new InstanceContext(
                    BetterGiInstanceType.Primary,
                    modularPipe,
                    currentSession);
                var modularHandler = new AgentRequestHandler(
                    modularContext,
                    isApplicationReady: () => true,
                    getConfigRevision: () => 9,
                    isTaskBusy: () => false,
                    getInstallRoot: () => tempRoot,
                    getVersion: () => "0.67.0-modular");

                var modularServerTask = RunModularPipeLoopAsync(modularPipe, modularHandler, currentSession, modularCts.Token);

                var state3 = await client.ProbeStatusAsync();
                Assert.Equal(AgentConnectionStates.Running, state3.State);
                Assert.True(state3.Connected);
                Assert.NotNull(state3.Instance);
                Assert.Equal("modular", state3.Instance!.Channel);
                Assert.Equal("0.67.0-modular", state3.Instance.Version);
                Assert.Equal(9, state3.Instance.ConfigRevision);

                var capReport = await client.GetCapabilitiesAsync();
                Assert.Equal(AgentConnectionStates.Running, capReport.State);
                Assert.True(capReport.Connected);
                Assert.NotNull(capReport.Capabilities);
                Assert.Contains(capReport.Capabilities!.SoloTasks, t => t.Id == "auto_ley_line_outcrop" && t.Name == "自动地脉花");

                // 关闭模块化新版管道
                modularCts.Cancel();
                await IgnoreCancellationAsync(modularServerTask);
            }

            // 状态 4：关闭模块化新版后（官方版和旧开发版仍在线），桥接准确回落到 installed_not_running
            var state4 = await client.ProbeStatusAsync();
            Assert.Equal(AgentConnectionStates.InstalledNotRunning, state4.State);
            Assert.False(state4.Connected);

            // 额外防串连校验：即便误指向返回 channel="dev" 的异构管道，也必须拒绝识别为 running
            var wrongPipeClient = new AgentPipeClient(
                bridgePath: bridgePath,
                installRootOverride: tempRoot,
                pipeNameOverride: devPipe,
                connectTimeout: TimeSpan.FromMilliseconds(300));
            var wrongPipeStatus = await wrongPipeClient.ProbeStatusAsync();
            Assert.Equal(AgentConnectionStates.InstalledNotRunning, wrongPipeStatus.State);
            Assert.False(wrongPipeStatus.Connected);
        }
        finally
        {
            backgroundPipesCts.Cancel();
            await IgnoreCancellationAsync(officialServerTask);
            await IgnoreCancellationAsync(devServerTask);
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PublishedMcpBridgeExe_ShouldServeLiveRunningStateOverStdioJsonRpc()
    {
        var repoRoot = LocateRepoRoot();
        var publishedBridge = Path.Combine(
            repoRoot,
            "BetterGenshinImpact",
            "bin",
            "x64",
            "Release",
            "net8.0-windows10.0.22621.0",
            "Automation",
            "BetterGI.McpBridge.exe");

        Assert.True(
            File.Exists(publishedBridge),
            $"未找到已发布的单文件桥接产物：{publishedBridge}。测试前必须先生成 Automation/BetterGI.McpBridge.exe。");

        var installRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(publishedBridge)!, ".."));
        var modularPipe = $"BetterGI.Modular.v2.e2e-{Guid.NewGuid():N}.root";
        var currentSession = Process.GetCurrentProcess().SessionId;
        var context = new InstanceContext(BetterGiInstanceType.Primary, modularPipe, currentSession);
        var handler = new AgentRequestHandler(
            context,
            isApplicationReady: () => true,
            getConfigRevision: () => 42,
            isTaskBusy: () => false,
            getInstallRoot: () => installRoot,
            getVersion: () => "0.67.0");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = RunModularPipeLoopAsync(modularPipe, handler, currentSession, cts.Token);

        var psi = new ProcessStartInfo
        {
            FileName = publishedBridge,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new System.Text.UTF8Encoding(false),
            StandardOutputEncoding = new System.Text.UTF8Encoding(false)
        };
        psi.Environment[AgentPipeClient.PipeNameEnvVar] = modularPipe;

        using var proc = Process.Start(psi)!;
        try
        {
            await proc.StandardInput.WriteLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2024-11-05\",\"capabilities\":{},\"clientInfo\":{\"name\":\"xunit-mcp\",\"version\":\"1.0.0\"}}}");
            await proc.StandardInput.FlushAsync();
            var initResp = await proc.StandardOutput.ReadLineAsync(cts.Token);
            Assert.NotNull(initResp);
            Assert.Contains("bettergi_modular", initResp);

            await proc.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
            await proc.StandardInput.WriteLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"get_instance\",\"arguments\":{}}}");
            await proc.StandardInput.FlushAsync();
            var getInstanceLine = await proc.StandardOutput.ReadLineAsync(cts.Token);
            Assert.NotNull(getInstanceLine);
            var instanceText = Newtonsoft.Json.Linq.JObject.Parse(getInstanceLine!)["result"]?["content"]?[0]?["text"]?.ToString();
            Assert.False(string.IsNullOrWhiteSpace(instanceText));
            var instanceReport = Newtonsoft.Json.JsonConvert.DeserializeObject<AgentInstanceStatusReport>(instanceText!)!;
            Assert.Equal(AgentConnectionStates.Running, instanceReport.State);
            Assert.True(instanceReport.Connected);
            Assert.Equal(42, instanceReport.Instance?.ConfigRevision);

            await proc.StandardInput.WriteLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"list_capabilities\",\"arguments\":{}}}");
            await proc.StandardInput.FlushAsync();
            var capsLine = await proc.StandardOutput.ReadLineAsync(cts.Token);
            Assert.NotNull(capsLine);
            var capsText = Newtonsoft.Json.Linq.JObject.Parse(capsLine!)["result"]?["content"]?[0]?["text"]?.ToString();
            Assert.False(string.IsNullOrWhiteSpace(capsText));
            var capsReport = Newtonsoft.Json.JsonConvert.DeserializeObject<AgentCapabilitiesReport>(capsText!)!;
            Assert.Equal(AgentConnectionStates.Running, capsReport.State);
            Assert.Contains(capsReport.Capabilities!.SoloTasks, t => t.Id == "auto_ley_line_outcrop" && t.Name == "自动地脉花");

            proc.StandardInput.Close();
            await proc.WaitForExitAsync(cts.Token);
        }
        finally
        {
            if (!proc.HasExited)
            {
                proc.Kill();
            }

            cts.Cancel();
            await IgnoreCancellationAsync(serverTask);
        }
    }

    private static async Task RunModularPipeLoopAsync(
        string pipeName,
        AgentRequestHandler handler,
        int sessionId,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await using var server = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
            await server.WaitForConnectionAsync(cancellationToken);
            var frame = await InstanceIpcProtocol.ReadFrameAsync(server, cancellationToken);
            if (frame is null)
            {
                continue;
            }

            var req = InstanceIpcProtocol.ReadJson(frame.Value);
            var resp = handler.Handle(sessionId, req);
            await InstanceIpcProtocol.WriteJsonAsync(server, resp, cancellationToken);
        }
    }

    private static async Task RunForeignPipeLoopAsync(
        string pipeName,
        string foreignChannel,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await using var server = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
            await server.WaitForConnectionAsync(cancellationToken);
            var frame = await InstanceIpcProtocol.ReadFrameAsync(server, cancellationToken);
            if (frame is null)
            {
                continue;
            }

            var req = InstanceIpcProtocol.ReadJson(frame.Value);
            var resp = InstanceIpcEnvelope.Response(req, new AgentHelloResponse
            {
                Channel = foreignChannel,
                AppName = $"BetterGI.{foreignChannel}",
                Version = "0.67.0"
            });
            await InstanceIpcProtocol.WriteJsonAsync(server, resp, cancellationToken);
        }
    }

    private static async Task IgnoreCancellationAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }
}
