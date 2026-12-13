using BetterGenshinImpact.Service.Agent;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Agent;

public sealed class GoalServiceTests : IDisposable
{
    private const string Uid = "188806053";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"bettergi-goals-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("""{"characters":[{"id":"c","name":"角色"}]}""")]
    [InlineData("""{"characters":[null]}""")]
    [InlineData("""{"weapons":[null]}""")]
    [InlineData("""{"reserves":[null]}""")]
    [InlineData("""{"reserves":[{"name":"摩拉"},{"name":" 摩拉 "}]}""")]
    [InlineData("""{"characters":[{"id":"c","name":"角色","groups":[null]}]}""")]
    [InlineData("""{"weapons":[{"id":"w","name":"武器","groups":[{"name":"等级"}]}]}""")]
    [InlineData("""{"characters":[{"id":"c","name":"角色","groups":[{"name":"等级","materials":[null]}]}]}""")]
    [InlineData("""{"characters":[{"id":"c","name":"角色","groups":[{"name":"等级","materials":[{"name":"摩拉"},{"name":"摩拉"}]}]}]}""")]
    public void CorruptCardsRejectReadsAndDoNotOverwriteFile(string fields)
    {
        var goals = new GoalService(_root);
        var file = Path.Combine(_root, "Goals", Uid + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var document = Newtonsoft.Json.Linq.JObject.Parse(fields);
        document["uid"] = Uid;
        document["goalRevision"] = 1;
        document["characters"] ??= new Newtonsoft.Json.Linq.JArray();
        document["reserves"] ??= new Newtonsoft.Json.Linq.JArray();
        var text = document.ToString();
        File.WriteAllText(file, text);
        Assert.Equal("invalid_goals_file", Assert.Throws<PlanException>(() => goals.Get(Uid, true)).Code);
        Assert.Equal("invalid_goals_file", Assert.Throws<PlanException>(() => goals.Save(Uid, 1, [], [])).Code);
        Assert.Equal(text, File.ReadAllText(file));
    }

    [Fact]
    public void Goals_RejectACharacterWithoutMaterials_AndPreserveTheRevision()
    {
        var service = new GoalService(_root);
        var error = Assert.Throws<PlanException>(() =>
            service.Save(Uid, 0, [], [new CharacterGoal("empty", "角色", null, false, [])]));
        Assert.Equal("invalid_goals", error.Code);
        Assert.Equal(0, service.Get(Uid).Goals.GoalRevision);
    }

    [Fact]
    public void Goals_HoldOldBalancesWhenThePlayerChangesTheTarget()
    {
        var service = new GoalService(_root);
        var materials = new MaterialGoalGroup("角色等级", [new("摩拉", 100)]);
        var card = new CharacterGoal("role", "角色", null, false, [materials],
            new CharacterTrainingTarget(80, null, null, 8), false);
        service.Save(Uid, 0, [], [card]);
        Assert.Single(service.Get(Uid).CharacterBalances[0].Materials);

        var changed = service.Save(Uid, 1, [], [card with
        {
            TrainingTarget = card.TrainingTarget! with { Level = 90 }, NeedsMaterialReview = true
        }]);
        Assert.Equal(100, changed.Characters[0].Groups[0].Materials[0].Required);
        Assert.Empty(service.Get(Uid).CharacterBalances[0].Materials);
        new InventorySnapshotIngestor(_root).IngestReportText(Uid,
            "时间：2026-12-12 08:00:00  耗时：1s\n【抽卡资源&摩拉】2/6 种\n  原石 ×1\n  摩拉 ×30");
        var pending = Assert.Single(service.Get(Uid, includePendingInventory: true).CharacterBalances[0].Materials);
        Assert.Equal(30, pending.Count);
        Assert.Null(pending.Missing);

        var legacyPayload = card with { TrainingTarget = null, NeedsMaterialReview = null };
        var legacySaved = service.Save(Uid, 2, [], [legacyPayload]);
        Assert.Equal(90, legacySaved.Characters[0].TrainingTarget?.Level);
        Assert.True(legacySaved.Characters[0].NeedsMaterialReview);

        service.Save(Uid, 3, [], [legacySaved.Characters[0] with { NeedsMaterialReview = false }]);
        Assert.Single(new GoalService(_root).Get(Uid).CharacterBalances[0].Materials);
    }

    [Fact]
    public void Goals_ReopenByUid_RejectStaleRevision_AndReconcileAgainstTheCurrentInventory()
    {
        var goals = new GoalService(_root);
        string name = "大英雄的经验";
        var group = new MaterialGoalGroup("角色等级", [new(name, 120), new("智识之冕", 1)]);
        var card = new CharacterGoal("character-1", "角色", "80 → 90", false, [group]);
        var saved = goals.Save(Uid, 0, [new(name, 150)], [card]);
        Assert.Equal(1, saved.GoalRevision);
        Assert.Equal("goal_revision_conflict",
            Assert.Throws<PlanException>(() => new GoalService(_root).Save(Uid, 0, [], [])).Code);
        Assert.Equal(0, goals.Get("206677049").Goals.GoalRevision);
        Assert.All(goals.Get(Uid).CharacterBalances[0].Materials, item => Assert.Equal("unknown", item.State));

        new InventorySnapshotIngestor(_root).IngestReportText(Uid,
            $"时间：2026-12-12 08:00:00  耗时：1s\n【养成道具】1/1 种\n  {name} ×100");
        var current = new GoalService(_root).Get(Uid);
        Assert.Equal(50, current.ReserveBalances[0].Missing);
        Assert.Equal(20, current.CharacterBalances[0].Materials[0].Missing);
        Assert.Equal(120, current.Goals.Characters[0].Groups[0].Materials[0].Required);
        Assert.Null(current.CharacterBalances[0].Materials[1].Missing);
        Assert.Equal(1, current.Goals.GoalRevision);
    }
}
