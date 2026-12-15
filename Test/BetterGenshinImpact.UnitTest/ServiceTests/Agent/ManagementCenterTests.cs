using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.ViewModel.Windows;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Agent;

public sealed class ManagementCenterTests : IDisposable
{
    private const string A = "123451234", B = "987651234", C = "123450000";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"center-{Guid.NewGuid():N}");
    private readonly PlanService _plans;
    private readonly ManagementRoster _roster;

    public ManagementCenterTests()
    {
        _plans = new PlanService(new Clock(), Path.Combine(_root, "User"));
        _plans.Register(A, "甲", "test-a", ["alpha"]);
        _plans.Register(B, "乙", "test-b");
        _roster = new ManagementRoster(_plans);
    }

    [Fact]
    public void ChangesNeverWriteBackToSourceOrReimportRemovedAccounts()
    {
        var path = Path.Combine(_plans.UserRoot, "Plans", "accounts.json");
        var before = File.ReadAllBytes(path);
        var seed = _roster.Read();
        Assert.False(Directory.Exists(Path.Combine(_plans.UserRoot, "ManagementCenter")));
        var next = seed.Entries.Single(x => x.Uid == A) with { Note = "新名字", IncludeInBatch = true };
        _roster.Save(seed.Version, next, false);
        Assert.Throws<InvalidOperationException>(() => _roster.SetRemoved(seed.Version, A, true));
        _roster.SetRemoved(_roster.Read().Version, A, true);
        var reopened = new ManagementOverviewReader(_plans).Read();
        Assert.Equal(B, Assert.Single(reopened.Accounts).Uid);
        Assert.Throws<InvalidOperationException>(() => _roster.SwitchTarget(A, reopened.Roster.Version));
        _roster.SetRemoved(reopened.Roster.Version, A, false);
        var current = _roster.Read();
        var restored = current.Entries.Single(x => x.Uid == A);
        Assert.False(restored.IncludeInBatch);
        Assert.Equal("新名字", restored.Note);
        Assert.Contains("alpha", _roster.SwitchTarget(A, current.Version).Labels);
        Assert.Equal(before, File.ReadAllBytes(path));
        _plans.Register(C, "旧线增加的账号");
        Assert.DoesNotContain(_roster.Read().Entries, entry => entry.Uid == C);
    }

    [Fact]
    public void DuplicateAliasAndInvalidIdsLeaveRegistryUnchanged()
    {
        var seed = _roster.Read();
        Assert.Throws<PlanException>(() => _roster.Save(seed.Version, new(C, "丙", "a l p * h a", []), true));
        Assert.Throws<PlanException>(() => _roster.Save(seed.Version, new("bad", "丙", null, []), true));
        Assert.Throws<InvalidOperationException>(() => _roster.Save(seed.Version, new(A, "丙", null, []), true));
        Assert.Equal(seed.Version, _roster.Read().Version);
    }

    [Fact]
    public async Task AddEditReorderRemoveRestoreWorkThroughWindowCommands()
    {
        var vm = new ManagementCenterViewModel(_plans);
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.NavigateCommand.Execute("accounts");
        vm.EditCommand.Execute("new");
        Assert.False(vm.CanBrowse);
        vm.InputUid = C;
        vm.InputNote = "本地账号";
        vm.InputLogin = "saved-row";
        vm.InputAliases = "abc\r\ndef";
        await vm.SaveAccountCommand.ExecuteAsync(null);
        Assert.Equal(C, vm.Selected?.Uid);
        Assert.Equal(["abc", "def"], _roster.Read().Entries.Single(x => x.Uid == C).Aliases);
        Assert.True(vm.CanBrowse);
        await vm.ChangeAccountCommand.ExecuteAsync("up");
        Assert.Equal(C, vm.Accounts[1].Uid);
        vm.EditCommand.Execute("edit");
        vm.InputUid = A;
        vm.InputNote = "已编辑";
        await vm.SaveAccountCommand.ExecuteAsync(null);
        Assert.Equal(C, vm.Selected?.Uid);
        Assert.Equal("已编辑", vm.Selected?.Name);
        await vm.ChangeAccountCommand.ExecuteAsync("remove");
        Assert.Empty(vm.Removed);
        await vm.ChangeAccountCommand.ExecuteAsync("ask");
        await vm.ChangeAccountCommand.ExecuteAsync("remove");
        Assert.Equal(C, Assert.Single(vm.Removed).Uid);
        await vm.RestoreCommand.ExecuteAsync(C);
        Assert.Equal(C, vm.Selected?.Uid);
        Assert.Empty(vm.Removed);
    }

    [Fact]
    public void DeltasRequireSameAccountTabAndReliableCounts()
    {
        var current = Snapshot(A, "食物", 0);
        Assert.Equal(-10L, Assert.Single(InventoryBrowser.Build(current, Snapshot(A, "食物", 10))).Change);
        Assert.Null(Assert.Single(InventoryBrowser.Build(current, Snapshot(B, "食物", 10))).Change);
        Assert.Null(Assert.Single(InventoryBrowser.Build(current, Snapshot(A, "材料", 10))).Change);
        Assert.Null(Assert.Single(InventoryBrowser.Build(current, Snapshot(A, "食物", null))).Change);
        Assert.Null(Assert.Single(InventoryBrowser.Build(Snapshot(A, "食物", null), current)).Count);
    }

    [Fact]
    public void CategoryPagingAndSearchResetOnAccountChange()
    {
        var browser = new InventoryBrowser();
        var current = new InventorySnapshot { Uid = A, Items = Enumerable.Range(1, 25).Select(i =>
            new InventoryItemEntry($"样例{i}", InventoryItemState.Confirmed, i, "食物")).ToArray() };
        browser.Bind(new(A, null, null, null, current, null, false, false, false, false, null, null, []));
        browser.CategoryIndex = 0;
        Assert.Contains("未覆盖", browser.EmptyMessage);
        browser.CategoryIndex = 3;
        Assert.Equal(12, browser.Tiles.Length);
        browser.NextPageCommand.Execute(null);
        Assert.Equal("样例13", browser.Tiles[0].Name);
        browser.Query = "样例25";
        Assert.Equal("样例25", Assert.Single(browser.Tiles).Name);
        browser.ChangesOnly = true;
        Assert.Empty(browser.Tiles);
        browser.Bind(new(B, null, null, null, Snapshot(B, "锻造矿", 2), null, false, false, false, false, null, null, []));
        Assert.Empty(browser.Query);
        Assert.False(browser.ChangesOnly);
        Assert.Equal("养成道具", Assert.Single(browser.Tiles).Category);
    }

    [Theory]
    [InlineData(123451234, "succeeded", 1)]
    [InlineData(987651234, "failed", 0)]
    public async Task SwitchAndScanUsesSelectedProfileAndStopsOnMismatch(int observed, string expected, int scans)
    {
        InstallScannerStub();
        using var slot = new SemaphoreSlim(1);
        var scanCount = 0;
        var runs = new AgentRunService(() => _root, slot, (_, _) => Task.CompletedTask,
            accountExecutor: (_, target, _) =>
            {
                Assert.Equal(A, target!.Uid);
                Assert.Contains("alpha", target.Labels);
                return Task.FromResult(observed);
            }, inventoryScanExecutor: (uid, _, _) =>
            {
                Assert.Equal(A, uid);
                scanCount++;
                return Task.CompletedTask;
            });
        var operations = new ManagementOperations(_plans, runs, () => (new AllConfig(), 1));
        operations.Start("switchScan", A, _roster.Read().Version);
        await WaitAsync(operations);
        Assert.Equal(expected, operations.Current?.State);
        Assert.Equal(scans, scanCount);
        Assert.Single(runs.ListKnownRuns());
    }

    [Fact]
    public async Task MissingScannerDoesNotStartAndStopTargetsOwnRun()
    {
        using var slot = new SemaphoreSlim(1);
        var runs = new AgentRunService(() => _root, slot, (_, _) => Task.CompletedTask,
            inventoryScanExecutor: (_, _, ct) => Task.Delay(Timeout.Infinite, ct));
        var own = new ManagementOperations(_plans, runs, () => (new AllConfig(), 1));
        var other = new ManagementOperations(_plans, runs, () => (new AllConfig(), 1));
        var version = _roster.Read().Version;
        Assert.Throws<InvalidOperationException>(() => own.Start("scan", A, version));
        Assert.Null(own.RunId);
        InstallScannerStub();
        own.Start("scan", A, version);
        await other.StopAsync();
        Assert.True(own.Busy);
        Assert.Throws<InvalidOperationException>(() => other.Start("scan", B, version));
        await own.StopAsync();
        await WaitAsync(own);
        Assert.Equal("cancelled", own.Current?.State);
    }

    private static async Task WaitAsync(ManagementOperations operations)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (operations.Busy || !AgentRunStates.IsTerminal(operations.Current?.State))
            await Task.Delay(20, timeout.Token);
    }

    private void InstallScannerStub()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_plans.UserRoot, "JsScript", "BackpackScanner"));
        File.WriteAllText(Path.Combine(dir.FullName, "manifest.json"), "{}");
    }

    private static InventorySnapshot Snapshot(string uid, string tab, int? count) => new()
    {
        Uid = uid, ScannedAt = "2026-12-14 10:00:00",
        Items = [new("道具", count == null ? InventoryItemState.Unknown : count == 0 ?
            InventoryItemState.ConfirmedAbsent : InventoryItemState.Confirmed, count, tab)]
    };

    private sealed class Clock : IServerTimeProvider
    {
        public DateTimeOffset GetServerTimeNow() => new(2026, 12, 15, 8, 0, 0, GetServerTimeOffset());
        public TimeSpan GetServerTimeOffset() => TimeSpan.FromHours(8);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
