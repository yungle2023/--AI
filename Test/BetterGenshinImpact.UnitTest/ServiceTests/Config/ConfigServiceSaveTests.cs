using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Model;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.Service.Instance;
using BetterGenshinImpact.UnitTest.ServiceTests.Agent;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Config;

/// <summary>
/// 与其它测试串行执行：本组用例会改写进程级的 <see cref="Global.StartUpPath"/> 与 <c>ConfigService.Config</c>。
/// </summary>
[CollectionDefinition("ConfigServiceSerial", DisableParallelization = true)]
public sealed class ConfigServiceSerialCollection
{
}

/// <summary>
/// <see cref="ConfigService"/> 与 <see cref="AllConfig.ConfigRevision"/> 的契约：
/// 每次捕获时比较正文，新的正文推进修订号，单独的变更通知不会推进。
/// </summary>
[Collection("ConfigServiceSerial")]
public sealed class ConfigServiceSaveTests : IAsyncLifetime
{
    private readonly string _originalStartUpPath = Global.StartUpPath;
    private string _tempRoot = string.Empty;
    private ConfigService _service = null!;
    private AllConfig _config = null!;

    public Task InitializeAsync()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"bgi-config-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        Global.StartUpPath = _tempRoot;

        ConfigService.ResetStaticConfigForTesting();
        _service = new ConfigService();
        _config = _service.Get();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _service.ShutdownForTestingAsync(resetStaticConfig: true);
        Global.StartUpPath = _originalStartUpPath;

        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Save_ShouldAdvanceRevisionExactlyOncePerPersistedChange()
    {
        var baseline = _config.ConfigRevision;

        // 1. 无改动的显式保存：不推进
        _service.Save();
        Assert.Equal(baseline, _config.ConfigRevision);

        // 2. 变更通知只登记，修订号在保存捕获正文时推进
        _config.AutoPickConfig.Enabled = !_config.AutoPickConfig.Enabled;
        Assert.Equal(baseline, _config.ConfigRevision);

        // 3. 防抖窗口内显式保存：捕获新正文时推进一次
        _service.Save();
        Assert.Equal(baseline + 1, _config.ConfigRevision);

        // 4. 已落盘后再保存：无改动，不推进
        _service.Save();
        Assert.Equal(baseline + 1, _config.ConfigRevision);
    }

    [Fact]
    public void Save_ShouldAdvanceRevisionForUnnotifiedChanges()
    {
        var baseline = _config.ConfigRevision;
        var originalAction = _config.OnAnyChangedAction;

        try
        {
            // 模拟直接修改集合等不触发变更通知的改动
            _config.OnAnyChangedAction = null;
            _config.AutoPickConfig.Enabled = !_config.AutoPickConfig.Enabled;
            Assert.Equal(baseline, _config.ConfigRevision);

            // 快照基线比对识别出内容变化：保存时补推进一次
            _service.Save();
            Assert.Equal(baseline + 1, _config.ConfigRevision);
        }
        finally
        {
            _config.OnAnyChangedAction = originalAction;
        }
    }

    [Fact]
    public void InterleavedCaptureAndMutations_ShouldNeverPersistDifferentConfigsWithSameRevision()
    {
        var baseline = _config.ConfigRevision;
        var configFilePath = Path.Combine(_tempRoot, "User", "config.json");

        // 第一次修改并先捕获旧快照（尚未写盘）
        var firstEnabled = !_config.AutoPickConfig.Enabled;
        _config.AutoPickConfig.Enabled = firstEnabled;
        var firstSnapshot = _service.CaptureSnapshotForTesting();
        Assert.Equal(baseline + 1, firstSnapshot.Revision);

        // 在旧快照落盘之前发生第二次修改（反转开关）
        var secondEnabled = !firstEnabled;
        _config.AutoPickConfig.Enabled = secondEnabled;
        Assert.Equal(baseline + 1, _config.ConfigRevision);

        // 先落盘第一次快照，核验磁盘为 firstEnabled 且修订号为 baseline + 1
        _service.WriteSnapshotForTesting(firstSnapshot);
        using (var doc1 = JsonDocument.Parse(File.ReadAllText(configFilePath)))
        {
            Assert.Equal(baseline + 1, doc1.RootElement.GetProperty("configRevision").GetInt64());
            Assert.Equal(firstEnabled, doc1.RootElement.GetProperty("autoPickConfig").GetProperty("enabled").GetBoolean());
        }

        // 再捕获并落盘第二次快照，核验磁盘为 secondEnabled 且修订号严格递增为 baseline + 2（绝不重复 baseline + 1）
        var secondSnapshot = _service.CaptureSnapshotForTesting();
        Assert.Equal(baseline + 2, secondSnapshot.Revision);
        _service.WriteSnapshotForTesting(secondSnapshot);
        using (var doc2 = JsonDocument.Parse(File.ReadAllText(configFilePath)))
        {
            Assert.Equal(baseline + 2, doc2.RootElement.GetProperty("configRevision").GetInt64());
            Assert.Equal(secondEnabled, doc2.RootElement.GetProperty("autoPickConfig").GetProperty("enabled").GetBoolean());
        }
    }

    [Fact]
    public void Save_ShouldSerializeLiveConfigOnceAndVersionTheCapturedBody()
    {
        // 模拟没有发出通知的编辑，并在第二次枚举时插入另一项修改。
        _config.OnAnyChangedAction = null;
        var conditions = new ObservedConditions();
        _config.PathingConditionConfig.PartyConditions = conditions;
        _service.Save();
        var baseline = _config.ConfigRevision;
        _config.AgentAccessConfig.SelectedClientId = "first";
        var enumerations = 0;
        conditions.OnEnumerated = () =>
        {
            if (++enumerations == 2)
            {
                _config.AgentAccessConfig.SelectedClientId = "interleaved";
            }
        };

        _service.Save();

        Assert.Equal(1, enumerations);
        var configPath = Path.Combine(_tempRoot, "User", "config.json");
        using var first = JsonDocument.Parse(File.ReadAllText(configPath));
        Assert.Equal("first", first.RootElement.GetProperty("agentAccessConfig").GetProperty("selectedClientId").GetString());
        Assert.Equal(baseline + 1, first.RootElement.GetProperty("configRevision").GetInt64());

        conditions.OnEnumerated = null;
        _config.AgentAccessConfig.SelectedClientId = "interleaved";
        _service.Save();
        using var second = JsonDocument.Parse(File.ReadAllText(configPath));
        Assert.Equal("interleaved", second.RootElement.GetProperty("agentAccessConfig").GetProperty("selectedClientId").GetString());
        Assert.Equal(baseline + 2, second.RootElement.GetProperty("configRevision").GetInt64());
    }

    [Fact]
    public async Task ChangeNotificationFromWorker_ShouldOnlyScheduleSave()
    {
        var conditions = new ObservedConditions();
        _config.PathingConditionConfig.PartyConditions = conditions;
        _service.Save();
        var expected = !_config.AutoPickConfig.Enabled;

        await Task.Run(() =>
        {
            var mutationThread = Environment.CurrentManagedThreadId;
            conditions.OnEnumerated = () =>
            {
                if (Environment.CurrentManagedThreadId == mutationThread)
                {
                    throw new InvalidOperationException("Unexpected enumeration inside a change notification.");
                }
            };
            try
            {
                _config.AutoPickConfig.Enabled = expected;
            }
            finally
            {
                conditions.OnEnumerated = null;
            }
        });

        _service.Flush();
        var configPath = Path.Combine(_tempRoot, "User", "config.json");
        using var saved = JsonDocument.Parse(File.ReadAllText(configPath));
        Assert.Equal(expected, saved.RootElement.GetProperty("autoPickConfig").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task ScheduledSave_PersistsPlayerChangeWithoutExplicitSave()
    {
        var expected = !_config.AutoPickConfig.Enabled;
        _config.AutoPickConfig.Enabled = expected;
        var configPath = Path.Combine(_tempRoot, "User", "config.json");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!File.Exists(configPath))
        {
            await Task.Delay(25, timeout.Token);
        }

        using var saved = JsonDocument.Parse(File.ReadAllText(configPath));
        Assert.Equal(expected, saved.RootElement.GetProperty("autoPickConfig").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task AgentSettings_UseNormalizedRootAndRejectOtherInstallations()
    {
        var handler = CreateAgentHandler();
        var session = Process.GetCurrentProcess().SessionId;
        var hello = await handler.HandleAsync(session, InstanceIpcEnvelope.Request(AgentOperations.Hello));
        Assert.Equal(_tempRoot, hello.Data!.Value<string>("installRoot"));
        var wrongRoot = await handler.HandleAsync(session, InstanceIpcEnvelope.Request(AgentOperations.GetSetting,
            new { key = "autoPickConfig.enabled", installRoot = Path.Combine(_tempRoot, "other") }));
        Assert.Equal("install_root_mismatch", wrongRoot.ErrorCode);
    }

    [Theory]
    [InlineData("notificationConfig.enabled", true, "unknown_setting")]
    [InlineData("autoPickConfig.enabled", "false", "invalid_value")]
    [InlineData("autoSkipConfig.enabled", 1, "invalid_value")]
    public async Task AgentSet_RejectsUnknownSettingsAndNonBooleanValues(string key, object value, string error)
    {
        var handler = CreateAgentHandler();
        var response = await SetAsync(handler, key, value, _config.ConfigRevision);
        Assert.Equal(false, response.Success);
        Assert.Equal(error, response.ErrorCode);
        Assert.False(File.Exists(Path.Combine(_tempRoot, "User", "config.json")));
    }

    [Theory]
    [InlineData("autoPickConfig.enabled")]
    [InlineData("autoSkipConfig.enabled")]
    public async Task AgentSettings_KeepUiChangeOnConflictAndPersistSuccessfulWrite(string key)
    {
        var handler = CreateAgentHandler();
        var before = ReadSetting(await GetAsync(handler, key));
        var isAutoPick = key == "autoPickConfig.enabled";
        var changed = !before.Value;
        if (isAutoPick)
        {
            _config.AutoPickConfig.Enabled = changed;
        }
        else
        {
            _config.AutoSkipConfig.Enabled = changed;
        }

        var stale = await SetAsync(handler, key, before.Value, before.CurrentRevision);
        Assert.Equal(false, stale.Success);
        Assert.Equal("revision_conflict", stale.ErrorCode);
        var current = ReadSetting(stale);
        Assert.Equal(changed, current.Value);
        Assert.Equal(before.CurrentRevision + 1, current.CurrentRevision);

        var savedResponse = await SetAsync(handler, key, before.Value, current.CurrentRevision);
        Assert.Equal(true, savedResponse.Success);
        var saved = ReadSetting(savedResponse);
        Assert.True(saved.Saved);
        Assert.Equal(before.Value, saved.Value);
        Assert.Equal(current.CurrentRevision + 1, saved.CurrentRevision);
        Assert.Equal(before.Value, isAutoPick ? _config.AutoPickConfig.Enabled : _config.AutoSkipConfig.Enabled);
        var repeated = ReadSetting(await SetAsync(handler, key, before.Value, saved.CurrentRevision));
        Assert.True(repeated.Saved);
        Assert.Equal(saved.CurrentRevision, repeated.CurrentRevision);

        await _service.ShutdownForTestingAsync();
        _service = new ConfigService();
        _config = _service.Get();
        var restarted = ReadSetting(await GetAsync(CreateAgentHandler(), key));
        Assert.Equal(saved.Value, restarted.Value);
        Assert.Equal(saved.CurrentRevision, restarted.CurrentRevision);
    }

    [Fact]
    public async Task AgentSet_WhenFileIsLocked_LeavesValueUnchangedAndDoesNotReuseRevision()
    {
        const string key = "autoPickConfig.enabled";
        var handler = CreateAgentHandler();
        _service.Save();
        var before = ReadSetting(await GetAsync(handler, key));
        await using (File.Open(Path.Combine(_tempRoot, "User", "config.json"), FileMode.Open,
                         FileAccess.Read, FileShare.Read))
        {
            var response = await SetAsync(handler, key, !before.Value, before.CurrentRevision);
            Assert.Equal("save_failed", response.ErrorCode);
            var failed = ReadSetting(response);
            Assert.False(failed.Saved);
            Assert.Equal(before.Value, failed.Value);
            Assert.Equal(before.CurrentRevision + 1, failed.CurrentRevision);
            Assert.Equal(before.Value, _config.AutoPickConfig.Enabled);
            Assert.Equal(before.CurrentRevision, _service.Read().ConfigRevision);
        }

        var afterFailure = ReadSetting(await GetAsync(handler, key));
        var saved = ReadSetting(await SetAsync(handler, key, !before.Value, afterFailure.CurrentRevision));
        Assert.True(saved.Saved);
        Assert.Equal(afterFailure.CurrentRevision + 1, saved.CurrentRevision);
    }

    [Fact]
    public async Task AgentSet_WhenUiQueueTimesOut_DoesNotApplyAfterUiResumes()
    {
        using var resumeUi = new ManualResetEventSlim();
        var dispatcherReady = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiThread = new Thread(() =>
        {
            dispatcherReady.SetResult(Dispatcher.CurrentDispatcher);
            resumeUi.Wait();
            Dispatcher.Run();
        }) { IsBackground = true };
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();
        var dispatcher = await dispatcherReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            const string key = "autoPickConfig.enabled";
            var handler = CreateAgentHandler(dispatcher: dispatcher);
            var before = _config.AutoPickConfig.Enabled;
            var revision = _config.ConfigRevision;
            var response = await SetAsync(handler, key, !before, revision);
            Assert.Equal("ui_timeout", response.ErrorCode);

            resumeUi.Set();
            var readBack = ReadSetting(await GetAsync(handler, key));
            Assert.Equal(before, readBack.Value);
            Assert.Equal(revision, readBack.CurrentRevision);
        }
        finally
        {
            resumeUi.Set();
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
            Assert.True(uiThread.Join(TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public async Task PublishedBridge_ForwardsSettingValueAndConflictPayload()
    {
        const string key = "autoPickConfig.enabled";
        var session = Process.GetCurrentProcess().SessionId;
        var pipeName = $"BetterGI.Modular.v2.settings-{Guid.NewGuid():N}.root";
        var handler = CreateAgentHandler(pipeName);
        var bridge = AgentIpcAndBridgeTests.RequirePublishedBridge();
        var info = new ProcessStartInfo(bridge)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        };
        info.Environment[AgentPipeClient.PipeNameEnvVar] = pipeName;
        info.Environment[AgentPipeClient.InstallRootEnvVar] = _tempRoot;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var server = AgentIpcAndBridgeTests.RunModularPipeLoopAsync(pipeName, handler, session, timeout.Token);
        using var process = Process.Start(info)!;
        try
        {
            var nextId = 0;
            async Task<JObject> CallAsync(string method, object parameters)
            {
                var id = ++nextId;
                await process.StandardInput.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(
                    new { jsonrpc = "2.0", id, method, @params = parameters }));
                while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
                {
                    var response = JObject.Parse(line);
                    if (response.Value<int?>("id") == id)
                    {
                        return Assert.IsType<JObject>(response["result"]);
                    }
                }

                throw new EndOfStreamException("Bridge closed before replying.");
            }

            async Task<JObject> ToolAsync(string name, object arguments)
            {
                var result = await CallAsync("tools/call", new { name, arguments });
                return JObject.Parse(result["content"]![0]!.Value<string>("text")!);
            }

            await CallAsync("initialize", new
            {
                protocolVersion = "2024-11-05",
                capabilities = new { },
                clientInfo = new { name = "agent-settings-test", version = "1.0" }
            });
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            var before = await ToolAsync("get_setting", new { key });
            Assert.Null(before.Property("saved"));
            var value = !before.Value<bool>("value");
            var expectedRevision = before.Value<long>("currentRevision");
            var saved = await ToolAsync("set_setting", new { key, value, expectedRevision });
            Assert.True(saved.Value<bool>("saved"));
            Assert.Equal(value, saved.Value<bool>("value"));
            var stale = await ToolAsync("set_setting", new { key, value = !value, expectedRevision });
            Assert.Equal("revision_conflict", stale.Value<string>("errorCode"));
            Assert.Equal(value, stale.Value<bool>("value"));
            Assert.Equal(saved.Value<long>("currentRevision"), stale.Value<long>("currentRevision"));
            var invalid = await ToolAsync("set_setting", new { key, value = "true", expectedRevision });
            Assert.Equal("invalid_value", invalid.Value<string>("errorCode"));
        }
        finally
        {
            process.StandardInput.Close();
            if (!process.WaitForExit(2000))
            {
                process.Kill();
            }

            timeout.Cancel();
            try
            {
                await server;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
            }
        }
    }

    private AgentRequestHandler CreateAgentHandler(string pipeName = "bettergi-setting-test", Dispatcher? dispatcher = null)
        => new(new InstanceContext(BetterGiInstanceType.Primary, pipeName, Process.GetCurrentProcess().SessionId),
            isApplicationReady: () => true, getConfigRevision: () => _config.ConfigRevision, isTaskBusy: () => false,
            getInstallRoot: () => _tempRoot + Path.DirectorySeparatorChar, configService: _service, dispatcher: dispatcher);

    private Task<InstanceIpcEnvelope> GetAsync(AgentRequestHandler handler, string key)
        => handler.HandleAsync(Process.GetCurrentProcess().SessionId,
            InstanceIpcEnvelope.Request(AgentOperations.GetSetting, new { key, installRoot = _tempRoot }));

    private Task<InstanceIpcEnvelope> SetAsync(AgentRequestHandler handler, string key, object value, long expectedRevision)
        => handler.HandleAsync(Process.GetCurrentProcess().SessionId,
            InstanceIpcEnvelope.Request(AgentOperations.SetSetting, new { key, value, expectedRevision, installRoot = _tempRoot }));

    private static AgentSettingValue ReadSetting(InstanceIpcEnvelope response)
        => response.Data!.ToObject<AgentSettingValue>(InstanceIpcProtocol.Serializer)!;

    private sealed class ObservedConditions : ObservableCollection<Condition>, IEnumerable<Condition>
    {
        public Action? OnEnumerated { get; set; }

        IEnumerator<Condition> IEnumerable<Condition>.GetEnumerator()
        {
            OnEnumerated?.Invoke();
            return GetEnumerator();
        }
    }
}
