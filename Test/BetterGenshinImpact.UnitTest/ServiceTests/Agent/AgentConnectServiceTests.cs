using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.Service.Instance;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Agent;

public class AgentConnectServiceTests
{
    [Theory]
    [InlineData("")]
    [InlineData("# 初始配置\n")]
    [InlineData("[] # 空补丁\n")]
    [InlineData("---\n- insert: [{ id: other }]\n...\n")]
    public void DshConfig_ShouldRegisterBridgeInEmptyOrExistingPatch(string existing)
    {
        var bridge = @"D:\Games\玩家的新版's\Automation\BetterGI.McpBridge.exe";
        var merged = DshConnectionConfig.Merge(existing, bridge);

        Assert.True(DshConnectionConfig.IsConfigured(merged, bridge));
        Assert.Contains("failOnStartupError: false", merged);
        if (existing.Contains("# 空补丁"))
        {
            Assert.Contains("# 空补丁", merged);
        }
        if (existing.Contains("id: other"))
        {
            Assert.Contains("- insert: [{ id: other }]", merged);
            Assert.EndsWith("...\n", merged);
        }
        Assert.Equal(merged, DshConnectionConfig.Merge(merged, bridge));
    }

    [Fact]
    public void WriteDshConfig_ShouldOnlyChangeModularCommandAndKeepOriginalBackup()
    {
        const string original = """
        # 已安装插件
        - insert:
            - id: bettergi-mcp
              name: '@deepseek-ai/dsh-mcp-client'
              config: { serverName: bettergi, transport: stdio, command: 'D:\BetterGI\old.exe' }
            - id: bettergi-modular-mcp
              name: '@deepseek-ai/dsh-mcp-client'
              config:
                serverName: bettergi_modular
                transport: stdio
                command: 'D:\Old\Automation\BetterGI.McpBridge.exe' # 保留注释
                args: []
                failOnStartupError: false
        - insert:
            - id: unrelated
        """;
        var tempDir = Path.Combine(Path.GetTempPath(), $"dsh-connect-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var target = Path.Combine(tempDir, "cordis.patch.yml");
        File.WriteAllText(target, original, Encoding.UTF8);
        try
        {
            var service = new AgentClientConfigService();
            var install = Path.Combine(tempDir, "新版's");
            var bridge = service.GetBridgeExecutablePath(install);
            var profile = Assert.Single(service.GetProfiles(install), p => p.Id == AgentClientConfigService.DshId);
            Assert.EndsWith(@"\.dsh\profiles\desktop\cordis.patch.yml", profile.ConfigFilePath);
            Assert.True(DshConnectionConfig.IsConfigured(service.GenerateSnippet(profile.Id, install), bridge));

            var result = service.WriteClientConfig(profile.Id, install, target);
            Assert.True(result.Success, result.Message);
            var first = File.ReadAllText(target, Encoding.UTF8);
            Assert.Equal(original.Replace(@"D:\Old\Automation\BetterGI.McpBridge.exe", bridge.Replace("'", "''")), first);
            Assert.True(DshConnectionConfig.IsConfigured(first, bridge));
            Assert.True(service.WriteClientConfig(profile.Id, install, target).Success);
            Assert.Equal(first, File.ReadAllText(target, Encoding.UTF8));
            Assert.Equal(original, File.ReadAllText(result.BackupPath!, Encoding.UTF8));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("- insert: [{ id: bettergi-modular-mcp, name: other-plugin }]\n", "不兼容")]
    [InlineData("- defaults: &shared { serverName: bettergi_modular, transport: stdio, command: 'old.exe' }\n- insert: [{ id: bettergi-modular-mcp, name: '@deepseek-ai/dsh-mcp-client', config: *shared }]\n", "共享")]
    public void WriteDshConfig_ShouldLeaveConflictingRegistrationUntouched(string original, string error)
    {
        var target = Path.GetTempFileName();
        File.WriteAllText(target, original, Encoding.UTF8);
        try
        {
            var result = new AgentClientConfigService().WriteClientConfig(AgentClientConfigService.DshId,
                installRootOverride: @"D:\BetterGI.Modular", targetPathOverride: target);
            Assert.False(result.Success);
            Assert.Contains(error, result.Message);
            Assert.Equal(original, File.ReadAllText(target, Encoding.UTF8));
        }
        finally
        {
            File.Delete(target);
            File.Delete(target + ".bak");
        }
    }

    [Fact]
    public void MergeJsonConfig_ShouldPreserveExistingServersAndTopLevelSettings()
    {
        const string existingJson = """
        {
          "theme": "dark",
          "mcpServers": {
            "filesystem": {
              "command": "npx",
              "args": ["-y", "@modelcontextprotocol/server-filesystem", "D:\\Docs"]
            }
          }
        }
        """;

        var bridgePath = @"C:\Program Files\BetterGI 新版\Automation\BetterGI.McpBridge.exe";
        var merged = AgentClientConfigService.MergeJsonConfig(existingJson, bridgePath);

        var parsed = JObject.Parse(merged);
        Assert.Equal("dark", parsed["theme"]?.Value<string>());
        Assert.Equal("npx", parsed["mcpServers"]?["filesystem"]?["command"]?.Value<string>());
        Assert.Equal(bridgePath, parsed["mcpServers"]?["bettergi_modular"]?["command"]?.Value<string>());
    }

    [Fact]
    public void MergeCodexTomlConfig_ShouldReplaceExistingSectionIdempotentlyAndPreserveOtherSections()
    {
        const string existingToml = """
        model = "gpt-5"

        [mcp_servers.other_tool]
        command = 'C:\Tools\other.exe'
        args = ["--stdio"]

        [mcp_servers.bettergi_modular]
        command = 'C:\OldPath\mcp\server.mjs'
        args = ["legacy"]

        [projects."C:\\Work"]
        trust_level = "trusted"
        """;

        var newBridgePath = @"D:\Games\原神模块化新版\Automation\BetterGI.McpBridge.exe";
        var mergedOnce = AgentClientConfigService.MergeCodexTomlConfig(existingToml, newBridgePath);
        var mergedTwice = AgentClientConfigService.MergeCodexTomlConfig(mergedOnce, newBridgePath);

        Assert.Equal(mergedOnce, mergedTwice);
        Assert.Contains("model = \"gpt-5\"", mergedTwice);
        Assert.Contains("[mcp_servers.other_tool]", mergedTwice);
        Assert.Contains("[projects.\"C:\\\\Work\"]", mergedTwice);
        Assert.DoesNotContain("OldPath", mergedTwice);
        Assert.Contains($"command = '{newBridgePath}'", mergedTwice);

        var headerOccurrences = mergedTwice
            .Split('\n')
            .Count(line => line.Trim() == "[mcp_servers.bettergi_modular]");
        Assert.Equal(1, headerOccurrences);
    }

    [Fact]
    public void MergeCodexTomlConfig_ShouldHandleTrailingCommentsQuotedHeadersSubtablesAndRejectBrokenToml()
    {
        const string commentedToml = """
        model = "gpt-5" # 顶层注释

        [mcp_servers.other_tool] # 保留其它工具
        command = 'C:\Tools\other.exe'

        [mcp_servers.bettergi_modular] # 旧版行尾注释
        command = 'C:\OldPath\mcp\server.mjs'
        args = ["legacy"]

        [ mcp_servers . "bettergi_modular" . env ] # 旧版子表也应一并清理
        FOO = "bar"

        # 归属下一节的前置注释应保留
        [projects."C:\\Work"]
        trust_level = "trusted"
        """;

        var newBridgePath = @"D:\Games\BetterGI.Modular\Automation\BetterGI.McpBridge.exe";
        var merged = AgentClientConfigService.MergeCodexTomlConfig(commentedToml, newBridgePath);

        Assert.True(
            Tomlyn.Toml.TryToModel(merged, out Tomlyn.Model.TomlTable? parsedModel, out var diag) && !diag.HasErrors,
            $"合并结果必须是合法 TOML：{diag}\n---\n{merged}");
        Assert.NotNull(parsedModel);
        Assert.DoesNotContain("OldPath", merged);
        Assert.DoesNotContain("FOO", merged);
        Assert.Contains("# 归属下一节的前置注释应保留", merged);

        var servers = Assert.IsType<Tomlyn.Model.TomlTable>(parsedModel!["mcp_servers"]);
        var modular = Assert.IsType<Tomlyn.Model.TomlTable>(servers["bettergi_modular"]);
        Assert.Equal(newBridgePath, modular["command"]);
        Assert.False(modular.ContainsKey("env"));

        // 现有文件本身存在语法损坏时，WriteClientConfig 必须拒绝覆盖并保留原文件不变
        var tempDir = Path.Combine(Path.GetTempPath(), $"bgi-broken-toml-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var brokenTomlPath = Path.Combine(tempDir, "config.toml");
        const string brokenToml = "[mcp_servers.bettergi_modular\ncommand = 'unclosed_header'";
        File.WriteAllText(brokenTomlPath, brokenToml, Encoding.UTF8);

        try
        {
            var service = new AgentClientConfigService();
            var writeResult = service.WriteClientConfig(
                AgentClientConfigService.CodexId,
                installRootOverride: @"D:\Games\BetterGI.Modular",
                targetPathOverride: brokenTomlPath);

            Assert.False(writeResult.Success);
            Assert.Equal(brokenToml, File.ReadAllText(brokenTomlPath, Encoding.UTF8));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(""", "bettergi_modular".command = 'old', bettergi_modular.args = ['old']""")]
    public void MergeCodexTomlConfig_ShouldMergeTopLevelInlineServersAndKeepOtherEntries(string targetEntry)
    {
        var existing = $$"""
        mcp_servers = { "other.tool" = { command = 'some-tool', args = ['a,b'] }{{targetEntry}} } # keep
        model = 'gpt-5'
        """;
        var bridge = @"D:\Games\BetterGI.Modular\Automation\BetterGI.McpBridge.exe";

        var merged = AgentClientConfigService.MergeCodexTomlConfig(existing, bridge);

        Assert.Equal(merged, AgentClientConfigService.MergeCodexTomlConfig(merged, bridge));
        Assert.Contains("# keep", merged);
        var parsed = Tomlyn.Toml.ToModel(merged);
        Assert.Equal("gpt-5", parsed["model"]);
        var servers = Assert.IsType<Tomlyn.Model.TomlTable>(parsed["mcp_servers"]);
        var other = Assert.IsType<Tomlyn.Model.TomlTable>(servers["other.tool"]);
        Assert.Equal("some-tool", other["command"]);
        Assert.Equal("a,b", Assert.Single(Assert.IsType<Tomlyn.Model.TomlArray>(other["args"])));
        var target = Assert.IsType<Tomlyn.Model.TomlTable>(servers["bettergi_modular"]);
        Assert.Equal(bridge, target["command"]);
        Assert.Empty(Assert.IsType<Tomlyn.Model.TomlArray>(target["args"]));
    }

    [Fact]
    public void WriteClientConfig_ShouldCreateBackupAndDetectCurrentInstallBinding()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"bgi-cfg-write-{Guid.NewGuid():N}");
        var fakeInstallRoot = Path.Combine(tempDir, "BetterGI.Modular");
        var targetConfigPath = Path.Combine(tempDir, "Claude", "claude_desktop_config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(targetConfigPath)!);
        File.WriteAllText(targetConfigPath, "{\"mcpServers\":{\"keep_me\":{\"command\":\"demo\"}}}", Encoding.UTF8);

        try
        {
            var service = new AgentClientConfigService();
            var result = service.WriteClientConfig(
                AgentClientConfigService.ClaudeDesktopId,
                installRootOverride: fakeInstallRoot,
                targetPathOverride: targetConfigPath);

            Assert.True(result.Success);
            Assert.NotNull(result.BackupPath);
            Assert.True(File.Exists(result.BackupPath!));

            var backupJson = JObject.Parse(File.ReadAllText(result.BackupPath!, Encoding.UTF8));
            Assert.Null(backupJson["mcpServers"]?["bettergi_modular"]);

            var writtenJson = JObject.Parse(File.ReadAllText(targetConfigPath, Encoding.UTF8));
            Assert.Equal("demo", writtenJson["mcpServers"]?["keep_me"]?["command"]?.Value<string>());
            Assert.Equal(
                Path.Combine(fakeInstallRoot, "Automation", "BetterGI.McpBridge.exe"),
                writtenJson["mcpServers"]?["bettergi_modular"]?["command"]?.Value<string>());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AgentRequestHandler_WhenDisabledByUser_ShouldStillIdentifyViaHelloButBlockCapabilities()
    {
        var currentSession = Process.GetCurrentProcess().SessionId;
        var context = new InstanceContext(BetterGiInstanceType.Primary, "BetterGI.Modular.Test.Toggle", currentSession);
        var enabled = false;
        var handler = new AgentRequestHandler(
            context,
            isApplicationReady: () => true,
            getConfigRevision: () => 3,
            isTaskBusy: () => false,
            isAgentEnabled: () => enabled);

        var helloResp = await handler.HandleAsync(currentSession, InstanceIpcEnvelope.Request(AgentOperations.Hello));
        Assert.Equal(true, helloResp.Success);
        var hello = helloResp.Data!.ToObject<AgentHelloResponse>(InstanceIpcProtocol.Serializer)!;
        Assert.False(hello.AgentEnabled);
        Assert.Equal("modular", hello.Channel);

        var blockedCaps = await handler.HandleAsync(currentSession, InstanceIpcEnvelope.Request(AgentOperations.Capabilities));
        Assert.Equal(false, blockedCaps.Success);
        Assert.Equal("agent_disabled_by_user", blockedCaps.ErrorCode);

        enabled = true;
        var allowedCaps = await handler.HandleAsync(currentSession, InstanceIpcEnvelope.Request(AgentOperations.Capabilities));
        Assert.Equal(true, allowedCaps.Success);
    }

    [Fact]
    public async Task SelfTest_WhenHelloSucceedsButCapabilitiesFails_ShouldReturnFalseWithFailureReason()
    {
        var builtBridge = AgentIpcAndBridgeTests.RequirePublishedBridge();

        var installRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(builtBridge)!, ".."));
        var testPipe = $"BetterGI.Modular.v2.capfail-{Guid.NewGuid():N}.root";

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pipeServerTask = Task.Run(async () =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                await using var server = new NamedPipeServerStream(
                    testPipe,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(cts.Token);
                var frame = await InstanceIpcProtocol.ReadFrameAsync(server, cts.Token);
                if (frame is null)
                {
                    continue;
                }

                var req = InstanceIpcProtocol.ReadJson(frame.Value);
                var resp = req.Operation == AgentOperations.Hello
                    ? InstanceIpcEnvelope.Response(req, new AgentHelloResponse
                    {
                        Channel = BetterGiChannel.ChannelId,
                        AppName = BetterGiChannel.AppDisplayName,
                        InstallRoot = installRoot,
                        UserRoot = Path.Combine(installRoot, "User"),
                        Version = "0.67.0",
                        ProcessId = Environment.ProcessId,
                        WindowsSessionId = Process.GetCurrentProcess().SessionId,
                        PipeName = testPipe,
                        StartedAt = DateTimeOffset.UtcNow,
                        Ready = true,
                        Busy = false,
                        AgentEnabled = true,
                        ConfigRevision = 5
                    })
                    : InstanceIpcEnvelope.Failure(req, "capability_probe_failed", "模拟能力目录读取失败");

                await InstanceIpcProtocol.WriteJsonAsync(server, resp, cts.Token);
            }
        }, cts.Token);

        try
        {
            var service = new AgentClientConfigService();
            var selfTest = await service.RunSelfTestAsync(
                installRootOverride: installRoot,
                pipeNameOverride: testPipe,
                cancellationToken: cts.Token);

            Assert.False(selfTest.Success);
            Assert.Equal(AgentConnectionStates.Running, selfTest.State);
            Assert.Contains("模拟能力目录读取失败", selfTest.Summary);
        }
        finally
        {
            cts.Cancel();
            try
            {
                await pipeServerTask;
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task CleanStandaloneInstallDirectoryWithSpacesAndChinese_ShouldPassFullSelfTest()
    {
        var builtBridge = AgentIpcAndBridgeTests.RequirePublishedBridge();
        var builtSkill = Path.Combine(
            AppContext.BaseDirectory,
            "Automation",
            "skills",
            "bettergi-dispatch",
            "SKILL.md");

        Assert.True(File.Exists(builtSkill), $"未找到随包技能文件：{builtSkill}");

        // 在仓库外创建带空格和中文名的干净模拟安装目录，不传 BETTERGI_MODULAR_ROOT，验证桥接纯靠自身路径自定位
        var cleanBase = Path.Combine(Path.GetTempPath(), $"Clean PC 新电脑安装验证 {Guid.NewGuid():N}");
        var cleanInstallRoot = Path.Combine(cleanBase, "BetterGI.Modular");
        var cleanAutomationDir = Path.Combine(cleanInstallRoot, "Automation");
        var cleanSkillDir = Path.Combine(cleanAutomationDir, "skills", "bettergi-dispatch");
        Directory.CreateDirectory(cleanSkillDir);

        await File.WriteAllBytesAsync(Path.Combine(cleanInstallRoot, "BetterGI.exe"), [0x4D, 0x5A]);
        File.Copy(builtBridge, Path.Combine(cleanAutomationDir, "BetterGI.McpBridge.exe"), overwrite: true);
        File.Copy(builtSkill, Path.Combine(cleanSkillDir, "SKILL.md"), overwrite: true);

        var testPipe = $"BetterGI.Modular.v2.cleanpc-{Guid.NewGuid():N}.root";
        var currentSession = Process.GetCurrentProcess().SessionId;
        var context = new InstanceContext(BetterGiInstanceType.Primary, testPipe, currentSession);
        var handler = new AgentRequestHandler(
            context,
            isApplicationReady: () => true,
            getConfigRevision: () => 15,
            isTaskBusy: () => false,
            isAgentEnabled: () => true,
            getInstallRoot: () => cleanInstallRoot,
            getVersion: () => "0.67.0");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pipeServerTask = Task.Run(async () =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                await using var server = new NamedPipeServerStream(
                    testPipe,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(cts.Token);
                var frame = await InstanceIpcProtocol.ReadFrameAsync(server, cts.Token);
                if (frame is null)
                {
                    continue;
                }

                var req = InstanceIpcProtocol.ReadJson(frame.Value);
                var resp = await handler.HandleAsync(currentSession, req, cts.Token);
                await InstanceIpcProtocol.WriteJsonAsync(server, resp, cts.Token);
            }
        }, cts.Token);

        try
        {
            var service = new AgentClientConfigService();
            var selfTest = await service.RunSelfTestAsync(
                installRootOverride: cleanInstallRoot,
                pipeNameOverride: testPipe,
                cancellationToken: cts.Token);

            Assert.True(selfTest.Success, selfTest.DetailText);
            Assert.Equal(AgentConnectionStates.Running, selfTest.State);
            Assert.True(selfTest.SkillFilePresent);
            Assert.Equal(Environment.ProcessId, selfTest.ConnectedProcessId);
            Assert.Equal(15, selfTest.ConfigRevision);
            Assert.True(selfTest.SoloTaskCount >= 15);
            Assert.True(selfTest.TriggerCount >= 5);
        }
        finally
        {
            cts.Cancel();
            try
            {
                await pipeServerTask;
            }
            catch
            {
            }

            if (Directory.Exists(cleanBase))
            {
                Directory.Delete(cleanBase, recursive: true);
            }
        }
    }
}
