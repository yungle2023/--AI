using System.Security.Cryptography;
using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.ViewModel.Windows;
using Newtonsoft.Json;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Agent;

public sealed class ManagementOverviewTests : IDisposable
{
    private const string A = "123451234", B = "987651234", Day = "2026-12-14";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"bgi-overview-{Guid.NewGuid():N}");
    private readonly PlanService _plans;
    private readonly ManagementOverviewReader _reader;

    public ManagementOverviewTests()
    {
        _plans = new PlanService(new Clock(), _root);
        _reader = new ManagementOverviewReader(_plans);
    }

    [Fact]
    public void EmptyInstallationStaysEmpty()
    {
        Assert.Empty(_reader.Read().Accounts);
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public void BrowsingSameSuffixAccountsPreservesSelectionGoalsAndFiles()
    {
        _plans.Register(A, "甲");
        _plans.Register(B, "乙");
        _plans.Save(A, Day, 0, [new("one", PlanService.Builtin, "claim_mail", "邮件", true)], "user");
        new GoalService(_root).Save(A, 0, [new("摩拉", 160), new("未覆盖", 5)],
            [new("char", "角色甲", null, false, [], new(81, 1, 10, 8), true)],
            [new("weapon", "已归档", 90, true, [])]);
        new InventorySnapshotIngestor(_root).IngestReportText(A,
            "时间：2026-12-14 08:00:00  耗时：1s\n【抽卡资源&摩拉】2/6 种\n  原石 ×1\n  摩拉 ×100\n" +
            "【狗粮经验】1/2 种\n  祝圣精华 ×4\n  祝圣油膏 ×0");
        var before = Hashes();
        var cards = _reader.Read().Accounts.Select(ManagementCenterViewModel.ToCard).ToArray();
        var a = cards.Single(c => c.Uid == A);
        var b = cards.Single(c => c.Uid == B);
        Assert.Equal(a.MaskedUid, b.MaskedUid);
        Assert.Equal("邮件", Assert.Single(a.Steps).Title);
        Assert.Contains("81", Assert.Single(a.Training).Detail);
        Assert.Equal(62.5, a.Stock.Single(s => s.Name == "摩拉").Progress);
        Assert.False(a.Stock.Single(s => s.Name == "未覆盖").Known);
        Assert.True(b.NoStock && b.NoTraining && b.NoSteps);
        Assert.Equal(before, Hashes());
    }

    [Fact]
    public async Task RefreshRetainsFullUidWhenSelectionChanges()
    {
        _plans.Register(A, "甲");
        _plans.Register(B, "乙");
        var vm = new ManagementCenterViewModel(_plans);
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.Selected = vm.Accounts.Single(a => a.Uid == B);
        _plans.Register(B, "新备注");
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(B, vm.Selected?.Uid);
        Assert.Equal("新备注", vm.Selected?.Name);
        _plans.Unregister(B);
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(A, vm.Selected?.Uid);
    }

    [Fact]
    public void PreviousRevisionDoesNotImplyCurrentPlanCompleted()
    {
        _plans.Register(A);
        _plans.Save(A, Day, 0, [new("one", PlanService.Builtin, "claim_mail", "邮件", true)], "user");
        _plans.Save(A, Day, 1, [new("two", PlanService.Builtin, "claim_daily_rewards", "奖励", true)], "user");
        Write("AgentRuns", "run_old.json", new AgentRunSnapshot
        {
            RunId = "run_old", RunKind = "account_plan", Uid = A, Day = Day, PlanId = A + "/" + Day,
            PlanRevision = 1, State = "succeeded", CreatedAt = DateTimeOffset.Now
        });
        var card = ManagementCenterViewModel.ToCard(Assert.Single(_reader.Read().Accounts));
        Assert.Equal("v2", card.Version);
        Assert.Contains("v1", card.RunTime);
        Assert.Contains("版本不同", card.RunState);
    }

    [Fact]
    public void ReadingLegacyRosterAndInterruptedBatchNeverPerformsRecovery()
    {
        Write("Plans", "accounts.json", new Dictionary<string, object> { [A] = new { note = "甲", login = "old" }, [B] = "乙" });
        Write("AgentRuns", "run_batch.json", new AgentRunSnapshot
        {
            RunId = "run_batch", RunKind = "account_plan_batch", State = "running", CreatedAt = DateTimeOffset.Now,
            Accounts = [new(A, Day, 1, [], [], "succeeded"), new(B, Day, 2, [], [], "running")]
        });
        var before = Hashes();
        var snapshot = _reader.Read();
        Assert.Equal("succeeded", snapshot.Accounts.Single(r => r.Uid == A).LatestPlanRun?.State);
        Assert.Equal("running", snapshot.Accounts.Single(r => r.Uid == B).LatestPlanRun?.State);
        Assert.Equal(before, Hashes());
    }

    [Fact]
    public void CorruptGoalsAndMismatchedPlanAreIsolated()
    {
        _plans.Register(A);
        _plans.Register(B);
        Write("Goals", A + ".json", new { uid = B });
        Write("Plans/" + A, Day + ".json", new AgentAccountPlan(B, Day, 1, null, DateTimeOffset.Now, "user", []));
        var snapshot = _reader.Read();
        var a = snapshot.Accounts.Single(c => c.Uid == A);
        var b = snapshot.Accounts.Single(c => c.Uid == B);
        Assert.True(a.PlanError && a.GoalError);
        Assert.Null(a.Plan);
        Assert.Null(a.Goals);
        Assert.False(b.PlanError || b.GoalError);
    }

    private void Write(string folder, string file, object value)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, folder));
        File.WriteAllText(Path.Combine(dir.FullName, file), JsonConvert.SerializeObject(value));
    }

    private string[] Hashes() => Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
        .OrderBy(f => f).Select(f => f + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))).ToArray();

    private sealed class Clock : IServerTimeProvider
    {
        public DateTimeOffset GetServerTimeNow() => new(2026, 12, 14, 4, 0, 0, GetServerTimeOffset());
        public TimeSpan GetServerTimeOffset() => TimeSpan.FromHours(8);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
