using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.Service.Instance;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Newtonsoft.Json;

namespace BetterGenshinImpact.ViewModel.Pages;

public sealed partial class IndependentAccountTasksViewModel : ObservableObject
{
    private const string Current = "current";
    private readonly PlanService _plans;
    private readonly AgentRunService _runs;
    private readonly ConfigService _config;
    private readonly InventoryStore _inventory;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private string ScannerFolder => Path.Combine(_plans.UserRoot, "JsScript", BackpackScannerReportPaths.ScriptFolderName);
    private AgentRunSnapshot? _latest;
    private long _inventoryRevision = -1;

    internal IndependentAccountTasksViewModel(PlanService plans, AgentRunService runs, ConfigService config)
    {
        _plans = plans;
        _runs = runs;
        _config = config;
        _inventory = new InventoryStore(plans.UserRoot);
        _timer.Tick += (_, _) => ReadStatus();
    }

    [ObservableProperty] private AccountTaskOption[] _accounts = [];
    [ObservableProperty] private AccountTaskOption[] _scanAccounts = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSwitch))]
    private string? _switchUid;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanScan), nameof(ScanLabel))]
    private string? _scanUid = Current;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanScan), nameof(ScanLabel), nameof(AccountHint))]
    private string? _verifiedUid;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanScan), nameof(ScannerHint))]
    private bool _scannerInstalled;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSwitch), nameof(CanScan), nameof(CanVerify))]
    private bool _busy;
    [ObservableProperty] private bool _canStop;
    [ObservableProperty] private string _snapshotText = "请先核验当前账号，或选定目标账号。";
    [ObservableProperty] private string _runSummary = "空闲";
    [ObservableProperty] private AccountTaskHistory[] _recentRuns = [];

    public bool CanVerify => !Busy;
    public bool CanSwitch => !Busy && SwitchUid is not null;
    public bool CanScan => !Busy && ScannerInstalled && ScanTarget is not null;
    private string? ScanTarget => ScanUid == Current ? VerifiedUid : ScanUid;
    private bool SwitchBeforeScan => ScanUid is not (null or Current) && ScanUid != VerifiedUid;
    public string ScanLabel => SwitchBeforeScan ? "切换后扫描" : "扫描背包";
    public string AccountHint => VerifiedUid is { } uid ? $"最近核验 · {uid}" : "当前账号待核验";
    public string ScannerHint => ScannerInstalled ? "BackpackScanner 已安装" : "从脚本仓库安装 BackpackScanner";

    internal void StartWatching()
    {
        if (_timer.IsEnabled) return;
        _plans.AccountRegistered += OnRosterChanged;
        Guard(ReadRoster);
        ReadStatus();
        ReadSnapshot();
        _timer.Start();
    }

    internal void StopWatching()
    {
        _timer.Stop();
        _plans.AccountRegistered -= OnRosterChanged;
    }

    private void OnRosterChanged() => _timer.Dispatcher.BeginInvoke(() => Guard(ReadRoster));

    private void ReadRoster()
    {
        var options = _plans.AccountRoster().Select(account => new AccountTaskOption(account.Uid,
            string.IsNullOrWhiteSpace(account.Note) ? account.Uid : $"{account.Note} · {account.Uid}")).ToArray();
        if (Accounts.SequenceEqual(options) && ScanAccounts.Length > 0) return;
        var previousSwitch = SwitchUid;
        var previousScan = ScanUid;
        Accounts = options;
        ScanAccounts = [new(Current, "当前已核验账号"), .. options];
        SwitchUid = options.Any(account => account.Uid == previousSwitch) ? previousSwitch : options.FirstOrDefault()?.Uid;
        ScanUid = options.Any(account => account.Uid == previousScan) ? previousScan : Current;
    }

    internal void ReadStatus() => Guard(() =>
    {
        ScannerInstalled = File.Exists(Path.Combine(ScannerFolder, "manifest.json"));
        var all = _runs.ListKnownRuns();
        var known = all.Where(run => run.RunKind is "account_identity" or "inventory_scan")
            .OrderByDescending(run => run.CreatedAt).ToArray();
        var latest = known.FirstOrDefault();
        Busy = _runs.IsTaskBusy;
        CanStop = latest is { EndedAt: null } && latest.HostProcessId == Environment.ProcessId;
        var identity = AccountIdentityState.Latest(all);
        var uid = identity is not null && AccountIdentityState.IsCurrentHost(identity)
            ? AccountIdentityState.VerifiedUid(identity) : null;
        var revision = InventoryStore.Revision;
        if (latest == _latest && uid == VerifiedUid && revision == _inventoryRevision) return;
        _latest = latest;
        VerifiedUid = uid;
        _inventoryRevision = revision;
        RunSummary = latest is null ? "空闲" : $"{latest.TaskName} · {TargetBoardViewModel.StatusLabel(latest.State)} · {latest.Message}";
        RecentRuns = known.Where(run => run.EndedAt.HasValue).Take(5).Select(run => new AccountTaskHistory(
            run.TaskName, TargetBoardViewModel.StatusLabel(run.State), run.CreatedAt.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            run.Message ?? "")).ToArray();
        ReadSnapshot();
    });

    partial void OnScanUidChanged(string? value) => ReadSnapshot();

    private void ReadSnapshot()
    {
        try
        {
            SnapshotText = ScanTarget is not { } uid ? "请先核验当前账号，或选定目标账号。" :
                _inventory.Load(uid) is { ScannedAt.Length: > 0 } snapshot ? $"最近有效库存 · {snapshot.ScannedAt}" : "暂无有效库存";
        }
        catch (Exception ex) when (ex is PlanException or IOException or UnauthorizedAccessException or JsonException)
        {
            SnapshotText = "无法读取该账号的库存快照。";
        }
    }

    [RelayCommand]
    private void VerifyAccount() => Submit((config, revision) => _runs.SubmitAccountIdentity(null, null, revision, config));

    [RelayCommand]
    private void SwitchAccount()
    {
        if (SwitchUid is { } uid)
            Submit((config, revision) => _runs.SubmitAccountIdentity(uid, null, revision, config, () => _plans.GetSwitchTarget(uid)));
    }

    [RelayCommand]
    private void ScanInventory()
    {
        if (!CanScan || ScanTarget is not { } uid) return;
        ScannerInstalled = File.Exists(Path.Combine(ScannerFolder, "manifest.json"));
        if (!ScannerInstalled)
        {
            RunSummary = "请先从脚本仓库安装 BackpackScanner。";
            return;
        }
        var switchFirst = SwitchBeforeScan;
        Submit((config, revision) => switchFirst
            ? _runs.SubmitSwitchAndInventoryScan(uid, revision, config, () => _plans.GetSwitchTarget(uid))
            : _runs.SubmitInventoryScan(uid, revision, config));
    }

    [RelayCommand]
    private async Task StopRunAsync()
    {
        if (!CanStop || _latest is not { } latest) return;
        await _runs.StopRunAsync(latest.RunId);
        ReadStatus();
    }

    [RelayCommand] private Task OpenScriptRepositoryAsync() => ScriptRepoUpdater.Instance.OpenRepositoryBrowserAsync();
    [RelayCommand] private Task OpenScannerRepositoryAsync() => ScriptRepoUpdater.Instance.OpenRepositoryBrowserAsync(focusInventoryScanner: true);
    [RelayCommand] private void OpenScannerDirectory() => Guard(() =>
    {
        if (Directory.Exists(ScannerFolder)) System.Diagnostics.Process.Start("explorer.exe", ScannerFolder);
    });

    private void Submit(Func<AllConfig, long, AgentSubmitRunOutcome> start) => Guard(() =>
    {
        var (config, revision) = _config.CaptureFrozenConfig();
        var result = start(config, revision);
        if (!result.Success) RunSummary = result.ErrorMessage ?? "无法启动任务。";
        else ReadStatus();
    });

    private void Guard(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is PlanException or IOException or UnauthorizedAccessException or JsonException)
        {
            RunSummary = ex.Message;
        }
    }
}

public sealed record AccountTaskOption(string Uid, string Label);
public sealed record AccountTaskHistory(string TaskName, string State, string Time, string Message);
