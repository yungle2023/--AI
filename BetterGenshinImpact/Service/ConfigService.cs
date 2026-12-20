using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.Service.Interface;
using BetterGenshinImpact.View.Windows;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Application = System.Windows.Application;

namespace BetterGenshinImpact.Service;

/// <summary>
/// 配置读写服务。
/// <para>
/// 保存链路（详见 Docs/design/config-persistence.md）：
/// 1. 任意线程修改配置 → <see cref="RequestSave"/> 只登记改动，500ms 窗口内的多次改动合并为一次写盘；
/// 2. 快照（序列化）在 UI 线程生成，避免与 UI 线程上的集合修改竞争；
/// 3. 写盘在后台线程完成，先写临时文件再原子替换，避免写一半导致配置损坏。
/// </para>
/// </summary>
public class ConfigService : IConfigService
{
    private const string ConfigRelativePath = @"User/config.json";
    private const string ConfigFileName = "config.json";
    private const string BackupFolderName = "backup";
    private const string ConfigRevisionPropertyName = "configRevision";

    /// <summary>
    /// 防抖窗口：窗口内的多次改动合并为一次写盘
    /// </summary>
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// 等待 UI 线程生成快照的最长时间，超时后退回当前线程生成
    /// </summary>
    private static readonly TimeSpan UiSnapshotTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// 残留临时文件的清理阈值（避免误删其他实例正在写的临时文件）
    /// </summary>
    private static readonly TimeSpan StaleTempFileAge = TimeSpan.FromMinutes(1);

    private const int MaxSnapshotFailures = 3;
    private const int ReplaceRetryCount = 5;
    private const int ReplaceRetryDelayMs = 50;

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters =
        {
            new OpenCvPointJsonConverter(),
            new OpenCvRectJsonConverter(),
        },
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    private readonly object _initLocker = new();

    /// <summary>
    /// 保证快照按顺序生成，使版本号顺序与内容新旧一致
    /// </summary>
    private readonly object _snapshotLocker = new();

    /// <summary>
    /// 只串行化本进程内的文件写入（写与写之间），读取不受影响
    /// </summary>
    private readonly object _fileLocker = new();

    private readonly object _scheduleLocker = new();
    private readonly Timer _saveTimer;
    private bool _saveScheduled;
    private Task _activeScheduledSaveTask = Task.CompletedTask;
    private bool _processExitSubscribed;
    private int _disposedForTesting;

    /// <summary>
    /// 每次变更通知或开始捕获快照时推进。捕获后收到的通知仍会留下待保存状态。
    /// </summary>
    private long _changeSeq;

    /// <summary>
    /// 已落盘快照对应的 <see cref="_changeSeq"/>
    /// </summary>
    private long _persistedSeq;

    /// <summary>
    /// 最近一次已冻结进快照（或初始加载基线）的 <see cref="AllConfig.ConfigRevision"/>。
    /// 由 <see cref="_snapshotLocker"/> 保护：一旦某次改动已被捕获进快照，后续新改动即使发生在旧快照落盘前，也必须推进到新的修订号。
    /// </summary>
    private long _capturedRevision;

    /// <summary>
    /// 最近一次已冻结进快照（或初始加载基线）的配置正文（剥离 <c>configRevision</c> 字段后），用于精确识别内容是否相对上一份快照发生变化。
    /// 由 <see cref="_snapshotLocker"/> 保护。
    /// </summary>
    private string? _lastCapturedBody;

    private int _snapshotFailures;

    private static AllConfig? _config;

    /// <summary>
    /// 全局唯一的配置实例，任何线程都可以读写。
    /// 写入只会登记改动并异步落盘，序列化统一在 UI 线程进行。
    /// </summary>
    public static AllConfig? Config
    {
        get => Volatile.Read(ref _config);
        private set => Volatile.Write(ref _config, value);
    }

    public ConfigService()
    {
        _saveTimer = new Timer(OnSaveTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);
    }

    private void OnSaveTimerElapsed(object? state)
    {
        if (Volatile.Read(ref _disposedForTesting) != 0)
        {
            return;
        }

        lock (_scheduleLocker)
        {
            if (Volatile.Read(ref _disposedForTesting) != 0)
            {
                return;
            }

            _saveScheduled = false;
            // 排队时只持有调度锁。保存任务捕获快照时可能与 UI 设置提交互相等待。
            _activeScheduledSaveTask = _activeScheduledSaveTask.ContinueWith(
                _ => SaveScheduledAsync(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default)
                .Unwrap();
        }
    }

    private bool HasPendingChanges => Interlocked.Read(ref _changeSeq) != Interlocked.Read(ref _persistedSeq);

    public AllConfig Get()
    {
        lock (_initLocker)
        {
            var existing = Config;
            if (existing == null)
            {
                CleanupStaleTempFiles();
                var loaded = Read();
                loaded.OnAnyChangedAction = RequestSave;
                loaded.InitEvent();
                lock (_snapshotLocker)
                {
                    _capturedRevision = loaded.ConfigRevision;
                    var document = SerializeConfig(loaded);
                    document.Remove(ConfigRevisionPropertyName);
                    _lastCapturedBody = document.ToJsonString(JsonOptions);
                }

                if (!_processExitSubscribed)
                {
                    // 覆盖 Environment.Exit 等不经过 Application.Exit 的退出路径
                    AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
                    _processExitSubscribed = true;
                }

                // 在配置、变更监听与快照基线全部就绪后再对外发布静态实例
                Config = loaded;
                existing = loaded;
            }

            return existing;
        }
    }

    /// <summary>
    /// 立即同步写盘
    /// </summary>
    public void Save()
    {
        if (Config == null)
        {
            return;
        }

        SaveNow(showDialogOnError: true);
    }

    /// <summary>
    /// 有未保存的改动时立即同步写盘
    /// </summary>
    public void Flush()
    {
        if (Config == null || !HasPendingChanges)
        {
            return;
        }

        SaveNow(showDialogOnError: true);
    }

    /// <summary>
    /// 登记一次改动并在防抖窗口结束后写盘，任意线程可调用
    /// </summary>
    public void RequestSave()
    {
        if (Volatile.Read(ref _disposedForTesting) != 0)
        {
            return;
        }

        Interlocked.Increment(ref _changeSeq);
        ScheduleSave();
    }

    /// <summary>
    /// 从磁盘读取配置。
    /// 不与写入互斥：写入是"临时文件 + 原子替换"，读取方只会看到完整的旧文件或新文件，不会被写入阻塞
    /// </summary>
    public AllConfig Read()
    {
        var filePath = Global.Absolute(ConfigRelativePath);
        try
        {
            if (!File.Exists(filePath))
            {
                return new AllConfig();
            }

            var json = File.ReadAllText(filePath);
            var config = JsonSerializer.Deserialize<AllConfig>(json, JsonOptions);
            if (config == null)
            {
                return new AllConfig();
            }

            config.AutoPickConfig.MigrateLegacyConfig();
            return config;
        }
        catch (Exception e)
        {
            Console.WriteLine(e.Message);
            Console.WriteLine(e.StackTrace);
            BackupConfigFile(filePath);
            ShowConfigExceptionDialog("读取", e);
            return new AllConfig();
        }
    }

    public void Write(AllConfig config)
    {
        if (ReferenceEquals(config, Config))
        {
            Save();
            return;
        }

        // 非当前实例：保持旧接口语义，直接序列化并写入
        try
        {
            var json = JsonSerializer.Serialize(config, JsonOptions);
            lock (_fileLocker)
            {
                WriteJsonAtomically(json);
            }
        }
        catch (Exception e)
        {
            Console.WriteLine(e.Message);
            Console.WriteLine(e.StackTrace);
            ShowConfigExceptionDialog("写入", e);
        }
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        try
        {
            if (Config != null && HasPendingChanges)
            {
                // 进程即将结束，弹窗没有意义
                SaveNow(showDialogOnError: false);
            }
        }
        catch
        {
            // 退出阶段不抛异常
        }
    }

    private void ScheduleSave()
    {
        lock (_scheduleLocker)
        {
            if (_saveScheduled || Volatile.Read(ref _disposedForTesting) != 0)
            {
                return;
            }

            _saveScheduled = true;
            _saveTimer.Change(SaveDelay, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// 防抖定时器回调（线程池线程）
    /// </summary>
    private async Task SaveScheduledAsync()
    {
        try
        {
            if (Config == null || !HasPendingChanges)
            {
                return;
            }

            ConfigSnapshot snapshot;
            try
            {
                snapshot = await CaptureSnapshotOnUiThreadAsync().ConfigureAwait(false);
                Interlocked.Exchange(ref _snapshotFailures, 0);
            }
            catch (Exception e)
            {
                // 多半是其他线程正在修改集合，稍后重试
                var failures = Interlocked.Increment(ref _snapshotFailures);
                Serilog.Log.Warning(e, "配置序列化失败（第 {Count} 次）", failures);
                if (failures < MaxSnapshotFailures)
                {
                    ScheduleSave();
                }
                else
                {
                    // 停止自动重试，等待下一次改动或退出时再尝试
                    Interlocked.Exchange(ref _snapshotFailures, 0);
                    ShowConfigExceptionDialog("序列化", e);
                }

                return;
            }

            WriteSnapshot(snapshot, showDialogOnError: true);
        }
        catch (Exception e)
        {
            // 定时器回调中的异常不能抛出
            Serilog.Log.Error(e, "配置保存失败");
        }
    }

    private void SaveNow(bool showDialogOnError)
    {
        ConfigSnapshot snapshot;
        try
        {
            snapshot = CaptureSnapshotOnUiThread();
        }
        catch (Exception)
        {
            try
            {
                // 可能与其他线程的集合修改冲突，在当前线程重试一次
                snapshot = CaptureSnapshot();
            }
            catch (Exception e)
            {
                Console.WriteLine(e.Message);
                Console.WriteLine(e.StackTrace);
                if (showDialogOnError)
                {
                    ShowConfigExceptionDialog("序列化", e);
                }

                return;
            }
        }

        WriteSnapshot(snapshot, showDialogOnError);
    }

    internal ConfigSnapshot CaptureSnapshotForTesting() => CaptureSnapshotOnUiThread();

    internal void WriteSnapshotForTesting(ConfigSnapshot snapshot) => WriteSnapshot(snapshot, showDialogOnError: false);

    internal static void ResetStaticConfigForTesting()
    {
        Config = null;
    }

    internal async Task ShutdownForTestingAsync(bool resetStaticConfig = true)
    {
        Interlocked.Exchange(ref _disposedForTesting, 1);

        Task inflight;
        lock (_scheduleLocker)
        {
            _saveScheduled = false;
            _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
            inflight = _activeScheduledSaveTask;
        }

        using (var waitHandle = new ManualResetEvent(false))
        {
            if (_saveTimer.Dispose(waitHandle))
            {
                waitHandle.WaitOne(TimeSpan.FromSeconds(5));
            }
        }

        try
        {
            await inflight.ConfigureAwait(false);
        }
        catch
        {
        }

        lock (_initLocker)
        {
            if (_processExitSubscribed)
            {
                AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
                _processExitSubscribed = false;
            }

            if (resetStaticConfig)
            {
                if (Config != null)
                {
                    Config.OnAnyChangedAction = null;
                }

                Config = null;
            }
        }
    }

    internal long ReadCurrentRevision() => CaptureSnapshot(forSave: false).Revision;

    /// <summary>
    /// 在同一次捕获中同时取得修订号与配置副本，用于提交任务时冻结生效参数。
    /// 修订号与副本源自同一份正文，之后对活动配置的修改不会影响该副本。
    /// </summary>
    internal (AllConfig Config, long Revision) CaptureFrozenConfig()
    {
        lock (_snapshotLocker)
        {
            var snapshot = CaptureSnapshot(forSave: false);
            var config = JsonSerializer.Deserialize<AllConfig>(snapshot.Json, JsonOptions)
                         ?? throw new InvalidOperationException("配置快照反序列化失败，无法冻结任务参数。");
            return (config, snapshot.Revision);
        }
    }

    internal (bool Value, long Revision) ReadAgentBoolean(string section)
    {
        var snapshot = CaptureSnapshot(forSave: false);
        var document = JsonNode.Parse(snapshot.Json)!.AsObject();
        return (document[section]!["enabled"]!.GetValue<bool>(), snapshot.Revision);
    }

    internal (bool Value, long Revision, string? ErrorCode) SaveAgentBoolean(
        string section, bool value, long expectedRevision, Action<AllConfig, bool> apply)
    {
        // 由 Dispatcher 调用。阻止后台捕获在磁盘提交与界面更新之间取得旧值。
        lock (_snapshotLocker)
        {
            var liveConfig = Config!;
            var current = CaptureSnapshot();
            var document = JsonNode.Parse(current.Json)!.AsObject();
            var setting = document[section]!.AsObject();
            var previous = setting["enabled"]!.GetValue<bool>();
            if (current.Revision != expectedRevision)
            {
                return (previous, current.Revision, "revision_conflict");
            }

            if (previous == value)
            {
                var saved = WriteSnapshot(current, showDialogOnError: false);
                return (previous, current.Revision, saved ? null : "save_failed");
            }

            // 先写候选快照，成功后才通过原属性通知界面。失败时保留旧值和已分配的修订号。
            var revision = checked(current.Revision + 1);
            setting["enabled"] = value;
            document.Remove(ConfigRevisionPropertyName);
            var body = document.ToJsonString(JsonOptions);
            document[ConfigRevisionPropertyName] = revision;
            var staged = new ConfigSnapshot(current.Seq, revision, document.ToJsonString(JsonOptions));
            var committed = WriteSnapshot(staged, showDialogOnError: false);

            _capturedRevision = revision;
            liveConfig.ConfigRevision = revision;
            if (!committed)
            {
                return (previous, revision, "save_failed");
            }

            _lastCapturedBody = body;
            apply(liveConfig, value);
            return (value, revision, null);
        }
    }

    internal (JsonObject Document, long Revision) ReadAgentDocument()
    {
        var snapshot = CaptureSnapshot(forSave: false);
        return (JsonNode.Parse(snapshot.Json)!.AsObject(), snapshot.Revision);
    }

    /// <summary>
    /// 批量保存 AI 提交的设置。须由 UI 线程调用。先校验并落盘，成功后才改活动对象，使界面同步。
    /// <paramref name="dryRun"/> 为真时只校验，不落盘也不改活动对象。
    /// </summary>
    internal AgentSettingsSaveResult SaveAgentSettings(
        IReadOnlyList<AgentSettingChange> changes, long expectedRevision, bool dryRun, bool isUndo)
    {
        lock (_snapshotLocker)
        {
            var liveConfig = Config!;
            var current = CaptureSnapshot(forSave: false);
            if (current.Revision != expectedRevision)
                return new("revision_conflict", current.Revision, []);

            var before = JsonNode.Parse(current.Json)!.AsObject();
            var requested = changes.Select(change => change.Leaf).ToHashSet();
            // 保留请求顺序，兼容旧单键入口。额外变化按目录顺序追加，修订号单独返回。
            List<AgentSettingDiff> Compare(JsonObject after)
            {
                var diffs = new List<AgentSettingDiff>();
                // 纯计算属性（如传送点 TranX）没有独立写入入口，由对应坐标数组派生。
                // 有 setter 的受保护字段仍要参加对比，防止联动绕过只读策略。
                var linked = AgentSettingsCatalog.Instance.Leaves.Where(leaf => !requested.Contains(leaf)
                    && leaf.Key != ConfigRevisionPropertyName && leaf.Steps[^1].Set != null);
                foreach (var leaf in changes.Select(c => c.Leaf).Concat(linked))
                {
                    var oldValue = ReadAgentPath(before, leaf.JsonPath);
                    var newValue = ReadAgentPath(after, leaf.JsonPath);
                    var indirect = !requested.Contains(leaf);
                    if (!indirect || !JsonNode.DeepEquals(oldValue, newValue))
                        diffs.Add(new(leaf, oldValue, newValue, indirect));
                }
                return diffs;
            }

            JsonObject candidate;
            try
            {
                // 使用没有 InitEvent 的独立副本。先按实际提交顺序调用 setter，再取最终值，
                // 避免先改 JSON 再反序列化时由属性声明顺序决定互斥开关的结果。
                var preview = JsonSerializer.Deserialize<AllConfig>(current.Json, JsonOptions)!;
                foreach (var change in changes)
                    change.Apply(preview);
                candidate = SerializeConfig(preview);
                var reload = candidate.Deserialize<AllConfig>(JsonOptions)!;
                if (!JsonNode.DeepEquals(candidate, SerializeConfig(reload)))
                    return new("invalid_value", current.Revision, [], "设置重新加载后会变化，已取消写入。");
            }
            catch (Exception)
            {
                // 异常可能携带密钥明文，不传给调用方。
                return new("invalid_value", current.Revision, [], "配置无法应用或重新加载。");
            }

            var diffs = Compare(candidate);
            for (var i = 0; i < changes.Count; i++)
            {
                if (!JsonNode.DeepEquals(changes[i].Value, diffs[i].After))
                    return new("invalid_value", current.Revision, [],
                        $"设置 {changes[i].Leaf.Key} 会被重置，请检查取值范围或互斥项。");
            }

            foreach (var diff in diffs.Where(d => d.Indirect))
            {
                if (!diff.Leaf.CanWrite || isUndo)
                    return new("invalid_value", current.Revision, [],
                        $"操作会联动修改未获准变更的设置 {diff.Leaf.Key}，已取消写入。");
            }

            if (dryRun)
                return new(null, current.Revision, diffs);

            var seq = Interlocked.Increment(ref _changeSeq);
            if (JsonNode.DeepEquals(before, candidate))
            {
                var saved = WriteSnapshot(current with { Seq = seq }, showDialogOnError: false);
                return new(saved ? null : "save_failed", current.Revision, diffs);
            }

            var revision = checked(current.Revision + 1);
            candidate.Remove(ConfigRevisionPropertyName);
            var body = candidate.ToJsonString(JsonOptions);
            candidate[ConfigRevisionPropertyName] = revision;
            var staged = new ConfigSnapshot(seq, revision, candidate.ToJsonString(JsonOptions));
            var committed = WriteSnapshot(staged, showDialogOnError: false);
            // 沿用配置服务的修订号约定。写盘失败时不复用已分配的号码，设置正文保持原样。
            _capturedRevision = revision;
            liveConfig.ConfigRevision = revision;
            if (!committed)
                return new("save_failed", revision, []);

            _lastCapturedBody = body;
            foreach (var change in changes)
            {
                try
                {
                    change.Apply(liveConfig);
                }
                catch (Exception e)
                {
                    Debug.WriteLine($"AI 设置应用失败：{change.Leaf.Key}：{e.GetType().Name}");
                }
            }

            // 活动对象的界面回调不在离线副本中，不能把预演结果当成实际回读。
            var post = CaptureSnapshot(forSave: false);
            if (post.Revision == revision)
                return new(null, revision, diffs);

            var actual = JsonNode.Parse(post.Json)!.AsObject();
            var synced = WriteSnapshot(post with { Seq = Interlocked.Increment(ref _changeSeq) }, showDialogOnError: false);
            return new("apply_failed", post.Revision, Compare(actual), synced
                ? "活动设置与预演不一致，已按实际值同步。请重新读取设置。"
                : "活动设置与预演不一致，且同步写盘失败。请在软件中检查并保存。");
        }
    }

    private static JsonNode? ReadAgentPath(JsonObject document, string[] path)
    {
        JsonNode? node = document;
        foreach (var segment in path)
        {
            node = (node as JsonObject)?[segment];
            if (node is null)
            {
                return null;
            }
        }

        return node;
    }

    private ConfigSnapshot CaptureSnapshot(bool forSave = true)
    {
        lock (_snapshotLocker)
        {
            var current = Config!;
            var seq = forSave ? Interlocked.Increment(ref _changeSeq) : Interlocked.Read(ref _changeSeq);
            var document = SerializeConfig(current);
            document.Remove(ConfigRevisionPropertyName);
            var body = document.ToJsonString(JsonOptions);
            var revision = string.Equals(body, _lastCapturedBody, StringComparison.Ordinal)
                ? _capturedRevision
                : checked(_capturedRevision + 1);

            // 版本与正文来自同一次捕获。生成落盘 JSON 时只修改已经捕获的文档。
            document[ConfigRevisionPropertyName] = revision;
            var json = document.ToJsonString(JsonOptions);
            _lastCapturedBody = body;
            _capturedRevision = revision;
            current.ConfigRevision = revision;
            return new ConfigSnapshot(seq, revision, json);
        }
    }

    private static JsonObject SerializeConfig(AllConfig config)
        => JsonSerializer.SerializeToNode(config, JsonOptions)!.AsObject();

    /// <summary>
    /// 在 UI 线程上执行时使用：异常以返回值带回调用方，避免进入 Dispatcher 的未处理异常流程
    /// </summary>
    private SnapshotResult TryCaptureSnapshot()
    {
        try
        {
            return new SnapshotResult(CaptureSnapshot(), null);
        }
        catch (Exception e)
        {
            return new SnapshotResult(null, e);
        }
    }

    private static ConfigSnapshot Unwrap(SnapshotResult result)
    {
        if (result.Error != null)
        {
            ExceptionDispatchInfo.Capture(result.Error).Throw();
        }

        return result.Snapshot!;
    }

    private static bool CanCaptureOnCurrentThread(out Dispatcher? dispatcher)
    {
        dispatcher = Application.Current?.Dispatcher;
        return dispatcher == null || dispatcher.CheckAccess() || dispatcher.HasShutdownStarted;
    }

    private ConfigSnapshot CaptureSnapshotOnUiThread()
    {
        if (CanCaptureOnCurrentThread(out var dispatcher))
        {
            return CaptureSnapshot();
        }

        SnapshotResult? result = null;
        try
        {
            result = dispatcher!.Invoke(TryCaptureSnapshot, DispatcherPriority.Send, CancellationToken.None, UiSnapshotTimeout);
        }
        catch (Exception e) when (e is OperationCanceledException or TimeoutException)
        {
            // Dispatcher 关闭或 UI 线程繁忙
        }

        // 超时未执行时 Invoke 返回 null，退回当前线程生成
        return result == null ? CaptureSnapshot() : Unwrap(result);
    }

    private async Task<ConfigSnapshot> CaptureSnapshotOnUiThreadAsync()
    {
        if (CanCaptureOnCurrentThread(out var dispatcher))
        {
            return CaptureSnapshot();
        }

        var operation = dispatcher!.InvokeAsync(TryCaptureSnapshot, DispatcherPriority.Background);
        try
        {
            return Unwrap(await operation.Task.WaitAsync(UiSnapshotTimeout).ConfigureAwait(false));
        }
        catch (TimeoutException)
        {
            // UI 线程长时间繁忙：未开始执行则取消并在当前线程生成，已开始则等它完成
            if (operation.Abort())
            {
                return CaptureSnapshot();
            }

            return Unwrap(await operation.Task.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Dispatcher 已关闭
            return CaptureSnapshot();
        }
    }

    private bool WriteSnapshot(ConfigSnapshot snapshot, bool showDialogOnError)
    {
        lock (_fileLocker)
        {
            if (snapshot.Seq <= Interlocked.Read(ref _persistedSeq))
            {
                // 更新的快照已经落盘
                return false;
            }

            try
            {
                WriteJsonAtomically(snapshot.Json);
                Interlocked.Exchange(ref _persistedSeq, snapshot.Seq);
                return true;
            }
            catch (Exception e)
            {
                // 未更新 _persistedSeq，下次改动或退出时会再次尝试
                Console.WriteLine(e.Message);
                Console.WriteLine(e.StackTrace);
                Serilog.Log.Error(e, "配置写入失败");
                if (showDialogOnError)
                {
                    ShowConfigExceptionDialog("写入", e);
                }
                return false;
            }
        }
    }

    /// <summary>
    /// 先写临时文件再原子替换，读取方只会看到完整的旧文件或新文件
    /// </summary>
    private static void WriteJsonAtomically(string json)
    {
        var file = Global.Absolute(ConfigRelativePath);
        var directory = Path.GetDirectoryName(file)!;
        AgentStartupAuthorization.CreateDirectoryPreservingProtectedOwnership(directory);

        // 带上进程号和 GUID，避免主实例与桌面分身等多个实例互相踩到同一个临时文件
        var tempFile = Path.Combine(directory, $"{ConfigFileName}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = Utf8NoBom.GetBytes(json);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            AgentStartupAuthorization.PreserveProtectedParentOwnership(new FileInfo(tempFile));
            ReplaceWithRetry(tempFile, file);
        }
        finally
        {
            TryDeleteFile(tempFile);
        }
    }

    private static void ReplaceWithRetry(string source, string destination)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // 同卷 rename，替换是原子的
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception e) when (attempt < ReplaceRetryCount && e is IOException or UnauthorizedAccessException)
            {
                // 目标文件可能正被其他进程读取（未开放删除共享），稍后重试
                Thread.Sleep(ReplaceRetryDelayMs);
            }
        }
    }

    private static void CleanupStaleTempFiles()
    {
        try
        {
            var directory = Path.GetDirectoryName(Global.Absolute(ConfigRelativePath))!;
            if (!Directory.Exists(directory))
            {
                return;
            }

            var threshold = DateTime.UtcNow - StaleTempFileAge;
            foreach (var tempFile in Directory.EnumerateFiles(directory, $"{ConfigFileName}.*.tmp"))
            {
                if (File.GetLastWriteTimeUtc(tempFile) < threshold)
                {
                    TryDeleteFile(tempFile);
                }
            }
        }
        catch (Exception e)
        {
            Console.WriteLine(e.Message);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 清理失败不影响主流程
        }
    }

    private static void BackupConfigFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return;
            }

            var directoryPath = Path.GetDirectoryName(filePath);
            if (string.IsNullOrWhiteSpace(directoryPath))
            {
                return;
            }

            var backupDirectory = Path.Combine(directoryPath, BackupFolderName);
            Directory.CreateDirectory(backupDirectory);

            var backupFileName = $"config_{DateTime.Now:yyyyMMdd_HHmmss_fff}.json.bak";
            var backupFilePath = Path.Combine(backupDirectory, backupFileName);
            File.Copy(filePath, backupFilePath, false);
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex.Message);
            Console.WriteLine(ex.StackTrace);
        }
    }

    private static void ShowConfigExceptionDialog(string operation, Exception exception)
    {
        var current = Application.Current;
        if (current?.Dispatcher == null)
        {
            return;
        }

        var coreException = exception.GetBaseException();
        var coreStack = string.IsNullOrWhiteSpace(coreException.StackTrace) ? "无可用堆栈信息" : coreException.StackTrace;
        var message = $"配置文件{operation}失败\n错误：{coreException.Message}\n堆栈：\n{coreStack}";
        _ = ThemedMessageBox.ErrorAsync(message, "配置文件异常");
    }

    /// <param name="Seq">生成快照时的改动版本号</param>
    /// <param name="Revision">快照携带的持久化配置修订号</param>
    /// <param name="Json">序列化后的配置内容</param>
    internal sealed record ConfigSnapshot(long Seq, long Revision, string Json);

    private sealed record SnapshotResult(ConfigSnapshot? Snapshot, Exception? Error);
}

public class OpenCvRectJsonConverter : JsonConverter<Rect>
{
    public override unsafe Rect Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        RectHelper helper = JsonSerializer.Deserialize<RectHelper>(ref reader, options);
        return *(Rect*)&helper;
    }

    public override unsafe void Write(Utf8JsonWriter writer, Rect value, JsonSerializerOptions options)
    {
        RectHelper helper = *(RectHelper*)&value;
        JsonSerializer.Serialize(writer, helper, options);
    }

    // DO NOT MODIFY: Keep the layout same as OpenCvSharp.Rect
    private struct RectHelper
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }
}

public class OpenCvPointJsonConverter : JsonConverter<Point>
{
    public override unsafe Point Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        PointHelper helper = JsonSerializer.Deserialize<PointHelper>(ref reader, options);
        return *(Point*)&helper;
    }

    public override unsafe void Write(Utf8JsonWriter writer, Point value, JsonSerializerOptions options)
    {
        PointHelper helper = *(PointHelper*)&value;
        JsonSerializer.Serialize(writer, helper, options);
    }

    // DO NOT MODIFY: Keep the layout same as OpenCvSharp.Point
    private struct PointHelper
    {
        public int X { get; set; }
        public int Y { get; set; }
    }
}
