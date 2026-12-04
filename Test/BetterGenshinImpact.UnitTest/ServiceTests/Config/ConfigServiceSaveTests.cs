using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Model;
using BetterGenshinImpact.Service;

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
