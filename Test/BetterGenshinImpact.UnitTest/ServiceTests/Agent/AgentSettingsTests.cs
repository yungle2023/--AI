using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.Service.Instance;
using BetterGenshinImpact.ViewModel.Pages;
using Newtonsoft.Json.Linq;
using Xunit.Abstractions;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Agent;

[Collection("ConfigServiceSerial")]
public sealed class AgentSettingsTests(ITestOutputHelper output) : IAsyncLifetime
{
    private readonly string _originalStartUpPath = Global.StartUpPath;
    private string _tempRoot = string.Empty;
    private ConfigService _service = null!;
    private AllConfig _config = null!;
    private AgentSettingsChangeLog _log = null!;
    private AgentSettingsService _settings = null!;

    public Task InitializeAsync()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"bgi-agent-settings-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        Global.StartUpPath = _tempRoot;

        ConfigService.ResetStaticConfigForTesting();
        _service = new ConfigService();
        _config = _service.Get();
        _log = new AgentSettingsChangeLog(AgentSettingsChangeLog.DefaultPath(Path.Combine(_tempRoot, "User")));
        _settings = new AgentSettingsService(_service, _log);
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
    public void Catalog_ShouldEnumerateAllConfigLeavesAndReportTextCoverage()
    {
        var leaves = AgentSettingsCatalog.Instance.Leaves;
        Assert.InRange(leaves.Count, 500, 2000);
        foreach (var leaf in leaves)
        {
            Assert.False(string.IsNullOrWhiteSpace(leaf.Key));
            Assert.False(string.IsNullOrWhiteSpace(leaf.Type));
            Assert.Contains(leaf.Policy, new[] { AgentSettingsPolicy.Writable, AgentSettingsPolicy.ReadOnly, AgentSettingsPolicy.Secret });
        }

        var missing = leaves.Where(l => string.IsNullOrWhiteSpace(l.Label) && string.IsNullOrWhiteSpace(l.Description))
            .Select(l => l.Key)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();
        var covered = leaves.Count - missing.Length;
        output.WriteLine($"设置目录叶子总数：{leaves.Count}，有标签或说明：{covered}（{covered * 100.0 / leaves.Count:F1}%），缺失：{missing.Length}");

        var repoRoot = FindRepoRoot();
        if (repoRoot is not null)
        {
            var resultsDir = Path.Combine(repoRoot, ".local", "test-results");
            Directory.CreateDirectory(resultsDir);
            File.WriteAllLines(Path.Combine(resultsDir, "settings-catalog-missing.txt"), missing, new UTF8Encoding(false));
        }
    }

    [Fact]
    public void Policy_ShouldEnforceReadOnlySecretAndHighRiskBoundaries()
    {
        var rev = _service.ReadCurrentRevision();

        foreach (var forbiddenKey in new[]
        {
            "agentAccessConfig.allowWrite",
            "agentAccessConfig.enabled",
            "agentAccessConfig.allowExecute",
            "configRevision",
            "tpConfig.stepIntervalMilliseconds",
            "autoPickConfig.whiteListEnabled"
        })
        {
            var leaf = AgentSettingsCatalog.Instance.Find(forbiddenKey);
            Assert.NotNull(leaf);
            Assert.Equal(AgentSettingsPolicy.ReadOnly, leaf!.Policy);

            var res = _settings.Set(new JObject { [forbiddenKey] = forbiddenKey == "configRevision" ? 99 : false }, rev, dryRun: false);
            Assert.False(res.Success);
            Assert.Equal("setting_forbidden", res.ErrorCode);
        }

        // 密钥类：读取只返回 {isSet}，写入明文落盘
        var tokenKey = "notificationConfig.telegramBotToken";
        var before = _settings.Get([tokenKey]);
        Assert.True(before.Success);
        Assert.Equal(false, before.Data["values"]?[tokenKey]?["isSet"]?.Value<bool>());

        var write = _settings.Set(new JObject { [tokenKey] = "123456:SECRET_TOKEN" }, before.Data.Value<long>("revision"), dryRun: false);
        Assert.True(write.Success, write.ErrorMessage);
        Assert.Equal(true, write.Data["changes"]?[0]?["after"]?["isSet"]?.Value<bool>());

        var after = _settings.Get([tokenKey]);
        var afterToken = Assert.IsType<JObject>(after.Data["values"]?[tokenKey]);
        Assert.Equal(true, afterToken["isSet"]?.Value<bool>());
        Assert.DoesNotContain("SECRET_TOKEN", afterToken.ToString());
        Assert.Equal("123456:SECRET_TOKEN", _config.NotificationConfig.TelegramBotToken);
        var diskDoc = JObject.Parse(File.ReadAllText(Path.Combine(_tempRoot, "User", "config.json")));
        Assert.Equal("123456:SECRET_TOKEN", diskDoc["notificationConfig"]?["telegramBotToken"]?.Value<string>());

        // logSyncCookie 是布尔开关，不能误判为 secret
        var logSync = AgentSettingsCatalog.Instance.Find("otherConfig.miyousheConfig.logSyncCookie");
        Assert.NotNull(logSync);
        Assert.Equal(AgentSettingsPolicy.Writable, logSync!.Policy);

        // 审查全部 secret 键：必须不含 bool/number，且包含预期核心密钥键
        var secretKeys = AgentSettingsCatalog.Instance.Leaves
            .Where(l => l.IsSecret)
            .Select(l => l.Key)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();
        output.WriteLine($"Secret 键共 {secretKeys.Length} 项：{string.Join(", ", secretKeys)}");
        Assert.All(AgentSettingsCatalog.Instance.Leaves.Where(l => l.IsSecret), l =>
        {
            Assert.NotEqual("bool", l.Type);
            Assert.NotEqual("int", l.Type);
            Assert.NotEqual("number", l.Type);
        });
        foreach (var expectedSecret in new[]
        {
            "autoComboBuildConfig.apiKey",
            "notificationConfig.dingDingSecret",
            "notificationConfig.dingdingWebhookUrl",
            "notificationConfig.discordBotToken",
            "notificationConfig.discordWebhookUrl",
            "notificationConfig.feishuAppSecret",
            "notificationConfig.feishuWebhookUrl",
            "notificationConfig.gotifyAppToken",
            "notificationConfig.oneBotToken",
            "notificationConfig.qqClientSecret",
            "notificationConfig.serverChanSendKey",
            "notificationConfig.smtpPassword",
            "notificationConfig.telegramBotToken",
            "notificationConfig.webhookEndpoint",
            "notificationConfig.wechatClawbotBotToken",
            "notificationConfig.workweixinWebhookUrl",
            "notificationConfig.xxtuiApiKey",
            "otherConfig.miyousheConfig.cookie"
        })
        {
            Assert.Contains(expectedSecret, secretKeys, StringComparer.OrdinalIgnoreCase);
        }

        // 高风险键与重启标记
        var hwLeaf = AgentSettingsCatalog.Instance.Find("hardwareAccelerationConfig");
        Assert.NotNull(hwLeaf);
        Assert.True(hwLeaf!.HighRisk);
        Assert.True(hwLeaf.RestartRequired);

        var startLeaf = AgentSettingsCatalog.Instance.Leaves.First(l =>
            l.Key.StartsWith("genshinStartConfig.", StringComparison.OrdinalIgnoreCase) && l.Policy == AgentSettingsPolicy.Writable && l.Type == "bool");
        Assert.True(startLeaf.HighRisk);
        var currentStart = _settings.Get([startLeaf.Key]);
        var startWrite = _settings.Set(
            new JObject { [startLeaf.Key] = !currentStart.Data["values"]![startLeaf.Key]!.Value<bool>() },
            currentStart.Data.Value<long>("revision"),
            dryRun: false);
        Assert.True(startWrite.Success, startWrite.ErrorMessage);
        Assert.Contains(startLeaf.Key, startWrite.Data["highRiskKeys"]!.Values<string>());
    }

    [Fact]
    public void RoundTrip_ShouldPersistAndReloadEveryWritableSetting()
    {
        var writable = AgentSettingsCatalog.Instance.Leaves
            .Where(l => l.Policy == AgentSettingsPolicy.Writable)
            .ToArray();

        var failures = new List<string>();
        var verified = 0;

        // 分批写入（每批 40 个）既快又能验证全量字段
        var currentRev = _service.ReadCurrentRevision();
        var docRes = _service.ReadAgentDocument();
        var batch = new JObject();
        var expectedByKey = new Dictionary<string, JToken>(StringComparer.OrdinalIgnoreCase);
        var leafByKey = new Dictionary<string, SettingLeaf>(StringComparer.OrdinalIgnoreCase);

        void FlushBatch()
        {
            if (!batch.HasValues) return;
            var res = _settings.Set(batch, currentRev, dryRun: false);
            if (!res.Success)
            {
                // 若整批因个别字段失败，逐项定位
                foreach (var prop in batch.Properties().ToArray())
                {
                    var single = _settings.Set(new JObject { [prop.Name] = prop.Value.DeepClone() }, currentRev, dryRun: false);
                    if (!single.Success)
                    {
                        failures.Add($"{prop.Name} ({leafByKey[prop.Name].Type}): {single.ErrorCode} {single.ErrorMessage} {single.Data}");
                    }
                    else
                    {
                        currentRev = single.Data.Value<long>("revision");
                        CheckOne(leafByKey[prop.Name], expectedByKey[prop.Name], ReadDisk(), _settings.Get([prop.Name]).Data["values"]!);
                    }
                }
            }
            else
            {
                currentRev = res.Data.Value<long>("revision");
                var disk = ReadDisk();
                var values = _settings.Get(expectedByKey.Keys).Data["values"]!;
                foreach (var kv in expectedByKey)
                {
                    CheckOne(leafByKey[kv.Key], kv.Value, disk, values);
                }
            }

            batch = new JObject();
            expectedByKey.Clear();
            leafByKey.Clear();
        }

        JObject ReadDisk()
        {
            // 配置服务会在后台原子替换文件。每批只打开一次并允许替换，核验同一份快照。
            using var stream = File.Open(Path.Combine(_tempRoot, "User", "config.json"),
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return JObject.Parse(reader.ReadToEnd());
        }

        void CheckOne(SettingLeaf leaf, JToken expected, JObject disk, JToken values)
        {
            JToken? diskVal = disk;
            foreach (var seg in leaf.JsonPath) diskVal = diskVal?[seg];

            var liveParent = leaf.ResolveParent(_config);
            var liveClr = liveParent is null ? null : leaf.Steps[^1].Get(liveParent);
            var liveNode = liveClr is null ? null
                : leaf.UsesStringEnum ? JsonValue.Create(liveClr.ToString())
                : JsonSerializer.SerializeToNode(liveClr, leaf.ValueType, ConfigService.JsonOptions);
            var liveVal = liveNode is null ? JValue.CreateNull() : JToken.Parse(liveNode.ToJsonString());

            var readBack = values[leaf.Key];

            if (!TokensEquivalent(expected, liveVal) || !TokensEquivalent(liveVal, diskVal) || !TokensEquivalent(liveVal, readBack))
            {
                failures.Add($"{leaf.Key} ({leaf.Type}): expected={expected} live={liveVal} disk={diskVal} read={readBack}");
                return;
            }

            verified++;
        }

        foreach (var leaf in writable)
        {
            // 互斥设置分批提交，确保两项都实际开启并分别通过四方比对。
            if (leaf.Key.EndsWith(".skipFightEndCheckWhenEnemyVisible", StringComparison.Ordinal))
                FlushBatch();
            var cur = ReadNode(docRes.Document, leaf.JsonPath);
            var next = BuildNextValue(leaf, cur);
            if (next is null) continue;
            batch[leaf.Key] = next;
            expectedByKey[leaf.Key] = next;
            leafByKey[leaf.Key] = leaf;
            if (batch.Count >= 40) FlushBatch();
        }

        FlushBatch();

        output.WriteLine($"全字段往返已验证 {verified} / 总计 {writable.Length}，失败 {failures.Count}");
        foreach (var f in failures.Take(40))
        {
            output.WriteLine("  FAIL: " + f);
        }

        Assert.Empty(failures);
        Assert.Equal(writable.Length, verified);
    }

    [Fact]
    public void Batch_ShouldBeAtomicAndSupportConflictAndDryRun()
    {
        var beforePick = _config.AutoPickConfig.Enabled;
        var beforeKey = _config.AutoPickConfig.PickKey;
        var rev = _service.ReadCurrentRevision();

        // 含非法值时整批回滚，合法项不变，修订号不变
        var badBatch = _settings.Set(new JObject
        {
            ["autoPickConfig.enabled"] = !beforePick,
            ["autoPickConfig.itemIconLeftOffset"] = "not-an-int"
        }, rev, dryRun: false);
        Assert.False(badBatch.Success);
        Assert.Equal("invalid_value", badBatch.ErrorCode);
        Assert.Equal(beforePick, _config.AutoPickConfig.Enabled);
        Assert.Equal(rev, _service.ReadCurrentRevision());
        Assert.False(File.Exists(Path.Combine(_tempRoot, "User", "config.json")));

        // dryRun 只预演不落盘
        var dry = _settings.Set(new JObject
        {
            ["autoPickConfig.enabled"] = !beforePick,
            ["autoPickConfig.pickKey"] = "G"
        }, rev, dryRun: true);
        Assert.True(dry.Success, dry.ErrorMessage);
        Assert.False(dry.Data.Value<bool>("saved"));
        Assert.True(dry.Data.Value<bool>("dryRun"));
        Assert.Equal(beforePick, _config.AutoPickConfig.Enabled);
        Assert.Equal(beforeKey, _config.AutoPickConfig.PickKey);
        Assert.False(File.Exists(Path.Combine(_tempRoot, "User", "config.json")));
        Assert.Empty(_log.ReadAll(out _));

        // 正常提交
        var ok = _settings.Set(new JObject
        {
            ["autoPickConfig.enabled"] = !beforePick,
            ["autoPickConfig.pickKey"] = "G"
        }, rev, dryRun: false);
        Assert.True(ok.Success, ok.ErrorMessage);
        Assert.True(ok.Data.Value<bool>("saved"));
        Assert.Equal(rev + 1, ok.Data.Value<long>("revision"));

        // 旧修订号返回 revision_conflict
        var conflict = _settings.Set(new JObject { ["autoPickConfig.pickKey"] = "E" }, rev, dryRun: false);
        Assert.False(conflict.Success);
        Assert.Equal("revision_conflict", conflict.ErrorCode);
        Assert.Equal(rev + 1, conflict.Data.Value<long>("currentRevision"));
    }

    [Theory]
    [InlineData("autoFightConfig.finishDetectConfig.", true)]
    [InlineData("autoFightConfig.finishDetectConfig.", false)]
    [InlineData("autoLeyLineOutcropConfig.fightConfig.finishDetectConfig.", true)]
    [InlineData("autoLeyLineOutcropConfig.fightConfig.finishDetectConfig.", false)]
    public void LinkedSettings_PreviewSaveReloadAndUndoAgree(string prefix, bool rotateFirst)
    {
        var rotate = prefix + "rotateFindEnemyEnabled";
        var skip = prefix + "skipFightEndCheckWhenEnemyVisible";
        var first = rotateFirst ? rotate : skip;
        var second = rotateFirst ? skip : rotate;
        var setup = _settings.Set(new JObject { [first] = true }, _service.ReadCurrentRevision(), false);
        Assert.True(setup.Success, setup.ErrorMessage);
        var revision = setup.Data.Value<long>("revision");
        var request = new JObject { [second] = true };
        var preview = _settings.Set(request, revision, true);
        Assert.True(preview.Success, preview.ErrorMessage);
        Assert.Equal(revision, _service.ReadCurrentRevision());
        Assert.Single(_log.ReadAll(out _));
        CheckValues(true, false);

        var saved = _settings.Set(request, revision, false);
        Assert.True(saved.Success, saved.ErrorMessage);
        Assert.Equal(revision + 1, saved.Data.Value<long>("revision"));
        Assert.True(JToken.DeepEquals(preview.Data["changes"], saved.Data["changes"]));
        Assert.Collection(saved.Data["changes"]!,
            direct =>
            {
                Assert.Equal(second, direct.Value<string>("key"));
                Assert.False(direct.Value<bool>("indirect"));
            },
            linked =>
            {
                Assert.Equal(first, linked.Value<string>("key"));
                Assert.True(linked.Value<bool>("indirect"));
                Assert.True(linked.Value<bool>("before"));
                Assert.False(linked.Value<bool>("after"));
            });
        CheckValues(false, true);
        var logged = _settings.ListChanges(1).Data["items"]![0]!["changes"]!;
        Assert.Contains(logged, c => c.Value<string>("key") == first && c.Value<bool>("indirect"));

        var undo = _settings.Undo(saved.Data.Value<string>("changeId")!);
        Assert.True(undo.Success, undo.ErrorMessage);
        Assert.Equal(revision + 2, _service.ReadCurrentRevision());
        CheckValues(true, false);

        void CheckValues(bool firstValue, bool secondValue)
        {
            var live = _settings.Get([first, second]).Data["values"]!;
            var disk = _service.Read();
            foreach (var (key, expected) in new[] { (first, firstValue), (second, secondValue) })
            {
                Assert.Equal(expected, live.Value<bool>(key));
                var leaf = AgentSettingsCatalog.Instance.Find(key)!;
                Assert.Equal(expected, Assert.IsType<bool>(leaf.Steps[^1].Get(leaf.ResolveParent(disk)!)));
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ContradictoryOrClampedValues_RejectEntireBatch(bool dryRun)
    {
        var rev = _service.ReadCurrentRevision();
        foreach (var values in new[]
        {
            new JObject
            {
                ["autoFightConfig.finishDetectConfig.rotateFindEnemyEnabled"] = true,
                ["autoFightConfig.finishDetectConfig.skipFightEndCheckWhenEnemyVisible"] = true
            },
            new JObject { ["autoBossConfig.runCount"] = 0 }
        })
        {
            values["autoPickConfig.pickKey"] = "G";
            var result = _settings.Set(values, rev, dryRun);
            Assert.Equal("invalid_value", result.ErrorCode);
            Assert.Equal(rev, _service.ReadCurrentRevision());
            Assert.Equal("F", _config.AutoPickConfig.PickKey);
            Assert.Empty(_log.ReadAll(out _));
            Assert.False(File.Exists(Path.Combine(_tempRoot, "User", "config.json")));
        }
    }

    [Fact]
    public void Undo_DeclinesSideEffectOnSubsequentlyEditedResinSetting()
    {
        var saved = _settings.Set(new JObject { ["autoBossConfig.specifyRunCount"] = true },
            _service.ReadCurrentRevision(), false);
        Assert.True(saved.Success, saved.ErrorMessage);
        _config.AutoBossConfig.UseFragileResin = true;
        var revision = _service.ReadCurrentRevision();
        var undo = _settings.Undo(saved.Data.Value<string>("changeId")!);
        Assert.False(undo.Success);
        Assert.Contains("autoBossConfig.useFragileResin", undo.ErrorMessage);
        Assert.True(_config.AutoBossConfig.SpecifyRunCount);
        Assert.True(_config.AutoBossConfig.UseFragileResin);
        Assert.Equal(revision, _service.ReadCurrentRevision());
        Assert.Single(_log.ReadAll(out _));
    }

    [Fact]
    public void ClearingAbsentStatueName_DoesNotCreateStatueOrAdvanceRevision()
    {
        var revision = _service.ReadCurrentRevision();
        Assert.Null(_config.TpConfig.ReviveStatueOfTheSeven);
        var request = new JObject { ["tpConfig.reviveStatueOfTheSeven.name"] = JValue.CreateNull() };
        foreach (var dryRun in new[] { true, false })
        {
            var result = _settings.Set(request, revision, dryRun);
            Assert.True(result.Success, result.ErrorMessage);
            Assert.False(Assert.Single(result.Data["changes"]!).Value<bool>("changed"));
            Assert.Equal(revision, result.Data.Value<long>("revision"));
            Assert.Null(_config.TpConfig.ReviveStatueOfTheSeven);
            Assert.Empty(_log.ReadAll(out _));
        }
        Assert.Null(_service.Read().TpConfig.ReviveStatueOfTheSeven);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Undo_NewStatueRestoresNullUnlessPlayerChangedAnyField(bool playerEdit)
    {
        Assert.Null(_config.TpConfig.ReviveStatueOfTheSeven);
        var saved = _settings.Set(new JObject
        {
            ["tpConfig.reviveStatueOfTheSeven.id"] = "test",
            ["autoPickConfig.pickKey"] = "G"
        }, _service.ReadCurrentRevision(), false);
        Assert.True(saved.Success, saved.ErrorMessage);
        Assert.Equal("test", _config.TpConfig.ReviveStatueOfTheSeven!.Id);
        // Name 最初没有值，未出现在本次修改明细中。玩家后续编辑该属性也应保护整个对象。
        if (playerEdit) _config.TpConfig.ReviveStatueOfTheSeven.Name = "玩家选择";
        var undo = _settings.Undo(saved.Data.Value<string>("changeId")!);
        Assert.True(undo.Success, undo.ErrorMessage);
        Assert.Equal("F", _config.AutoPickConfig.PickKey);
        var disk = _service.Read();
        if (playerEdit)
        {
            Assert.Equal("test", _config.TpConfig.ReviveStatueOfTheSeven!.Id);
            Assert.Equal("玩家选择", disk.TpConfig.ReviveStatueOfTheSeven!.Name);
            Assert.NotEmpty(undo.Data["skipped"]!);
        }
        else
        {
            Assert.Null(_config.TpConfig.ReviveStatueOfTheSeven);
            Assert.Null(disk.TpConfig.ReviveStatueOfTheSeven);
        }
    }

    [Fact]
    public void ChangeLogAndUndo_ShouldMaskSecretsSkipBadLinesAndRespectPlayerEdits()
    {
        var origKey = _config.AutoPickConfig.PickKey;
        var origEnabled = _config.AutoPickConfig.Enabled;
        var rev = _service.ReadCurrentRevision();

        var write = _settings.Set(new JObject
        {
            ["autoPickConfig.pickKey"] = "G",
            ["autoPickConfig.enabled"] = !origEnabled,
            ["notificationConfig.telegramBotToken"] = "999:TOPSECRET"
        }, rev, dryRun: false);
        Assert.True(write.Success, write.ErrorMessage);
        var changeId = write.Data.Value<string>("changeId")!;
        Assert.False(string.IsNullOrEmpty(changeId));

        // 检查密钥已打码
        var logContent = File.ReadAllText(_log.Path);
        Assert.DoesNotContain("TOPSECRET", logContent);
        Assert.Contains("***", logContent);

        // 注入坏行，确认 ListChanges 和 ViewModel 都能跳过
        File.AppendAllText(_log.Path, "{not-valid-json\n", new UTF8Encoding(false));
        var listed = _settings.ListChanges(20);
        Assert.True(listed.Success);
        Assert.Equal(1, listed.Data.Value<int>("skippedBadLines"));
        Assert.Single((JArray)listed.Data["items"]!);

        // 玩家手动改动了 autoPickConfig.enabled 并保存，再撤销该条记录
        _config.AutoPickConfig.Enabled = origEnabled;
        _service.Save();

        var logVm = new AgentSettingsLogViewModel(() => Path.Combine(_tempRoot, "User"), () => _service);
        logVm.Reload();
        Assert.False(string.IsNullOrEmpty(logVm.BadLineNotice));
        var entry = Assert.Single(logVm.Entries);
        Assert.Equal(changeId, entry.Id);
        Assert.True(entry.CanUndo);

        // 执行撤销：pickKey 恢复原值；enabled（已被玩家改过）与 telegramBotToken（密钥）应被跳过
        logVm.UndoCommand.Execute(changeId);
        Assert.Equal(origKey, _config.AutoPickConfig.PickKey);
        Assert.Equal(origEnabled, _config.AutoPickConfig.Enabled);
        Assert.Equal("999:TOPSECRET", _config.NotificationConfig.TelegramBotToken);
        Assert.Equal(2, logVm.Entries.Length);

        var undoEntry = logVm.Entries[0];
        var origEntry = logVm.Entries[1];
        Assert.Equal("玩家撤销", undoEntry.SourceText);
        Assert.True(origEntry.Undone);
        Assert.Equal("部分撤销", origEntry.UndoButtonText);
        Assert.True((bool?)_settings.ListChanges(10).Data["items"]![1]!["partialUndo"]);
        Assert.False(origEntry.CanUndo);
        Assert.Contains("已跳过", logVm.StatusText);
    }

    [Fact]
    public async Task PublishedBridge_ShouldExpose33ToolsAndServeNewSettingsTools()
    {
        var session = Process.GetCurrentProcess().SessionId;
        var pipeName = $"BetterGI.Modular.v2.settingsv2-{Guid.NewGuid():N}.root";
        var handler = new AgentRequestHandler(
            new InstanceContext(BetterGiInstanceType.Primary, pipeName, session),
            isApplicationReady: () => true,
            getConfigRevision: _service.ReadCurrentRevision,
            isTaskBusy: () => false,
            getInstallRoot: () => _tempRoot,
            configService: _service);

        var bridge = AgentIpcAndBridgeTests.RequirePublishedBridge();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var server = AgentIpcAndBridgeTests.RunModularPipeLoopAsync(pipeName, handler, session, cts.Token);
        using var proc = AgentRunServiceTests.StartBridgeProcess(bridge, _tempRoot, pipeName);
        var rpcId = 1;

        Task<JObject> CallRawAsync(string method, object parameters)
        {
            var id = ++rpcId;
            return CallJsonRpcAsync(proc, id, method, parameters, cts.Token);
        }

        Task<JObject> CallToolAsync(string name, object args) =>
            AgentRunServiceTests.CallMcpToolAsync(proc, ++rpcId, name, args, cts.Token);

        try
        {
            await AgentRunServiceTests.InitializeMcpAsync(proc, cts.Token);

            // 1. 验证 tools/list 共 33 项，含设置工具和一条龙只读检查
            var toolsResult = await CallRawAsync("tools/list", new { });
            var toolNames = toolsResult["tools"]!.Select(t => t.Value<string>("name")!).ToArray();
            Assert.Equal(33, toolNames.Length);
            Assert.Contains("inspect_one_dragon", toolNames);
            Assert.Contains("list_settings", toolNames);
            Assert.Contains("get_settings", toolNames);
            Assert.Contains("set_settings", toolNames);
            Assert.Contains("list_setting_changes", toolNames);

            // 2. list_settings 搜索「拾取」并检查 notCovered
            var search = await CallToolAsync("list_settings", new { query = "拾取" });
            Assert.True(search.Value<bool>("success"), search.ToString());
            Assert.True(search.Value<int>("total") >= 1);
            Assert.Contains(search["items"]!, i => i.Value<string>("key") == "autoPickConfig.pickKey");
            Assert.True(((JArray)search["notCovered"]!).Count >= 4);

            // 3. get_settings 读取多个键 + 未知键
            var got = await CallToolAsync("get_settings", new { keys = new[] { "autoPickConfig.pickKey", "notificationConfig.telegramBotToken", "noSuch.key" } });
            Assert.True(got.Value<bool>("success"), got.ToString());
            Assert.Equal("F", got["values"]?["autoPickConfig.pickKey"]?.Value<string>());
            Assert.Equal(false, got["values"]?["notificationConfig.telegramBotToken"]?["isSet"]?.Value<bool>());
            Assert.Contains("noSuch.key", got["unknown"]!.Values<string>());

            // 4. set_settings 批量修改（含枚举字符串或普通键）
            var rev = got.Value<long>("revision");
            var saved = await CallToolAsync("set_settings", new
            {
                changes = new Dictionary<string, object> { ["autoPickConfig.pickKey"] = "G" },
                expectedRevision = rev,
                dryRun = false
            });
            Assert.True(saved.Value<bool>("success"), saved.ToString());
            Assert.True(saved.Value<bool>("saved"));
            Assert.Equal("G", _config.AutoPickConfig.PickKey);

            // 5. list_setting_changes 查询修改记录
            var history = await CallToolAsync("list_setting_changes", new { limit = 5 });
            Assert.True(history.Value<bool>("success"), history.ToString());
            Assert.Single((JArray)history["items"]!);

            // 6. 旧 get_setting / set_setting 也支持非布尔键和 secret 键
            var legacyGet = await CallToolAsync("get_setting", new { key = "autoPickConfig.pickKey" });
            Assert.True(legacyGet.Value<bool>("success"));
            Assert.Equal("G", legacyGet.Value<string>("value"));
            var legacySet = await CallToolAsync("set_setting", new
            {
                key = "autoPickConfig.pickKey",
                value = "E",
                expectedRevision = legacyGet.Value<long>("currentRevision")
            });
            Assert.True(legacySet.Value<bool>("saved"));
            Assert.Equal("E", _config.AutoPickConfig.PickKey);

            // 7. 预演、旧单键工具、修改历史和玩家窗口应说明同一组联动变化。
            const string rotate = "autoFightConfig.finishDetectConfig.rotateFindEnemyEnabled";
            const string skip = "autoFightConfig.finishDetectConfig.skipFightEndCheckWhenEnemyVisible";
            var start = await CallToolAsync("set_setting", new
            {
                key = rotate, value = true, expectedRevision = legacySet.Value<long>("currentRevision")
            });
            var expectedRevision = start.Value<long>("currentRevision");
            var preview = await CallToolAsync("set_settings", new
            {
                changes = new Dictionary<string, bool> { [skip] = true }, expectedRevision, dryRun = true
            });
            Assert.True(preview.Value<bool>("success"), preview.ToString());
            Assert.True(_config.AutoFightConfig.FinishDetectConfig.RotateFindEnemyEnabled);
            Assert.Null(preview["changeId"]);
            var applied = await CallToolAsync("set_setting", new { key = skip, value = true, expectedRevision });
            Assert.True(applied.Value<bool>("saved"), applied.ToString());
            Assert.True(applied.Value<bool>("value"));
            Assert.True(JToken.DeepEquals(preview["changes"], applied["changes"]));
            Assert.Contains(applied["changes"]!, c => (string?)c["key"] == rotate && (bool?)c["indirect"] == true
                && (bool?)c["before"] == true && (bool?)c["after"] == false);
            var last = (await CallToolAsync("list_setting_changes", new { limit = 1 }))["items"]![0]!;
            Assert.Equal(applied.Value<string>("changeId"), last.Value<string>("id"));
            Assert.Contains(last["changes"]!, c => (string?)c["key"] == rotate && (bool?)c["indirect"] == true);
            var logVm = new AgentSettingsLogViewModel(() => Path.Combine(_tempRoot, "User"), () => _service);
            logVm.Reload();
            var row = logVm.Entries[0];
            Assert.Equal(applied.Value<string>("changeId"), row.Id);
            Assert.Contains(row.Fields, field => field.Key == rotate && field.Indirect && field.HasBadge);
            Assert.Contains("开启 → 关闭", row.Fields.Single(field => field.Key == rotate).Line);
            logVm.UndoCommand.Execute(row.Id);
            Assert.Equal("已撤销", logVm.Entries.Single(e => e.Id == row.Id).UndoButtonText);
            var restored = (await CallToolAsync("get_settings", new { keys = new[] { rotate, skip } }))["values"]!;
            Assert.True((bool?)restored[rotate]);
            Assert.False((bool?)restored[skip]);
        }
        finally
        {
            proc.StandardInput.Close();
            if (!proc.WaitForExit(2000)) proc.Kill();
            cts.Cancel();
            try { await server; } catch (OperationCanceledException) { }
        }
    }

    private static async Task<JObject> CallJsonRpcAsync(Process proc, int id, string method, object parameters, CancellationToken ct)
    {
        await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }));
        await proc.StandardInput.FlushAsync();
        while (await proc.StandardOutput.ReadLineAsync(ct) is { } line)
        {
            var resp = JObject.Parse(line);
            if (resp.Value<int?>("id") == id)
            {
                return (JObject)resp["result"]!;
            }
        }

        throw new EndOfStreamException("Bridge closed before replying.");
    }

    private static JsonNode? ReadNode(JsonObject document, string[] path)
    {
        JsonNode? node = document;
        foreach (var seg in path)
        {
            node = (node as JsonObject)?[seg];
            if (node is null) return null;
        }

        return node;
    }

    private static JToken? BuildNextValue(SettingLeaf leaf, JsonNode? current)
    {
        var t = Nullable.GetUnderlyingType(leaf.ValueType) ?? leaf.ValueType;
        if (t == typeof(bool))
        {
            return new JValue(!(current?.GetValue<bool>() ?? false));
        }

        if (t.IsEnum)
        {
            long curVal = 0;
            if (current is JsonValue jv)
            {
                if (jv.TryGetValue<long>(out var num))
                {
                    curVal = num;
                }
                else if (jv.TryGetValue<string>(out var s) && Enum.TryParse(t, s, ignoreCase: true, out var parsed))
                {
                    curVal = Convert.ToInt64(parsed);
                }
            }

            var alt = leaf.EnumValues?.FirstOrDefault(e => e.Value != curVal);
            var targetNum = alt is { Name: not null } ? alt.Value.Value : curVal;
            var targetClr = Enum.ToObject(t, targetNum);
            if (leaf.UsesStringEnum)
            {
                return new JValue(targetClr.ToString());
            }

            var serialized = JsonSerializer.SerializeToNode(targetClr, t, ConfigService.JsonOptions);
            return serialized is null ? JValue.CreateNull() : JToken.Parse(serialized.ToJsonString());
        }

        if (t == typeof(string))
        {
            var curStr = current?.GetValue<string>() ?? "";
            return new JValue(curStr + "_t");
        }

        if (t == typeof(byte))
        {
            var v = current?.GetValue<byte>() ?? 0;
            return new JValue(v == byte.MaxValue ? v - 1 : v + 1);
        }

        if (t == typeof(short) || t == typeof(int) || t == typeof(long)
            || t == typeof(ushort) || t == typeof(uint) || t == typeof(ulong))
        {
            var v = current is null ? 0L : Convert.ToInt64(current.GetValue<decimal>());
            return new JValue(v >= int.MaxValue - 1 ? v - 1 : v + 1);
        }

        if (t == typeof(float) || t == typeof(double) || t == typeof(decimal))
        {
            var v = current is null ? 0.0 : current.GetValue<double>();
            return new JValue(double.IsFinite(v) ? v + 1.0 : 1.0);
        }

        // array / object：保持当前结构原样写回以验证反序列化与落盘；父容器默认 null 的坐标数组给有效三元组
        if (current is null && t == typeof(decimal[]))
        {
            return new JArray(0m, 0m, 0m);
        }

        return current is null ? JValue.CreateNull() : JToken.Parse(current.ToJsonString());
    }

    private static bool TokensEquivalent(JToken? a, JToken? b)
    {
        if (JToken.DeepEquals(a, b)) return true;
        if (a is { Type: JTokenType.Integer or JTokenType.Float } && b is { Type: JTokenType.Integer or JTokenType.Float })
        {
            return Math.Abs(a.Value<double>() - b.Value<double>()) < 1e-6;
        }

        return false;
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BetterGenshinImpact.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName;
    }
}
