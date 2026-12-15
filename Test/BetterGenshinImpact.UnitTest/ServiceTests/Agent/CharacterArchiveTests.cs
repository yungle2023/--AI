using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.ViewModel.Windows;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Agent;

public sealed class CharacterArchiveTests : IDisposable
{
    private const string A = "123451234", B = "987651234";
    private const string First = """
        {"source":"小黑盒","sourceUid":"123451234","reportedCount":69,"characters":[
          {"name":"班尼特","level":90,"burst":13,"rating":"SS"},{"name":"甲","level":60}]}
        """;
    private const string Second = """
        {"source":"米游社","reportedCount":67,"characters":[{"name":"班尼特","constellation":0,"burst":null,"level":80}]}
        """;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"profiles-{Guid.NewGuid():N}");
    private readonly PlanService _plans;
    private readonly CharacterArchive _store;
    private readonly HashSet<(string, string)> _none = [];

    public CharacterArchiveTests()
    {
        _plans = new PlanService(new ServerTimeProvider(TimeProvider.System), _root);
        _plans.Register(A, "甲");
        _plans.Register(B, "乙");
        _store = new(_plans);
    }

    [Fact]
    public void StageNeverMergesAndReviewPreservesOtherSources()
    {
        Assert.Empty(_store.Read(A).Characters);
        Assert.False(Directory.Exists(Path.Combine(_root, "ManagementCenter")));
        _store.Stage(A, 0, First);
        Assert.Empty(new CharacterArchive(_plans).Read(A).Characters);
        Assert.Throws<PlanException>(() => _store.Stage(A, 1, Second));
        _store.Confirm(A, 1, "", _none);
        _store.Stage(A, 2, Second);
        Assert.Throws<PlanException>(() => _store.Confirm(A, 3, B, _none));
        var merged = _store.Confirm(A, 3, A, _none);
        Assert.Equal(2, merged.Characters.Length);
        var facts = merged.Characters.Single(c => c.Name == "班尼特").Facts.ToDictionary(x => x.Key);
        Assert.Equal("90", facts["level"].Value);
        Assert.Equal("13", facts["burst"].Value);
        Assert.Equal("小黑盒", facts["burst"].Source);
        Assert.Equal("米游社", facts["constellation"].Source);
        Assert.Equal("0", facts["constellation"].Value);
        Assert.Empty(_store.Read(B).Characters);
        Assert.Null(_store.Read(A).Pending);
    }

    [Fact]
    public void ConflictRequiresSelectionAndStaleActionsFail()
    {
        _store.Stage(A, 0, First);
        _store.Confirm(A, 1, "", _none);
        _store.Stage(A, 2, Second);
        Assert.Throws<PlanException>(() => _store.Discard(A, 1));
        var doc = _store.Confirm(A, 3, A, new HashSet<(string,string)> { ("班尼特", "level") });
        Assert.Equal("80", doc.Characters[0].Facts.Single(f => f.Key == "level").Value);
        Assert.Throws<PlanException>(() => _store.Stage(A, 2, First));
    }

    [Fact]
    public void SwitchClearsDraftAndFilters()
    {
        var browser = new CharacterBrowser(_plans);
        _store.Stage(A, 0, First);
        browser.Bind(A);
        browser.ReviewCommand.Execute("open");
        Assert.True(browser.Reviewing);
        browser.ResolveCommand.Execute("confirm");
        Assert.Equal(2, browser.Tiles.Length);
        browser.Query = "班";
        Assert.Equal("13", Assert.Single(browser.Tiles).Burst);
        _store.Stage(A, 2, Second);
        browser.Bind(A);
        Assert.True(browser.NeedsUid);
        Assert.Single(Assert.Single(browser.ReviewRows).Choices);
        browser.Confirmation = A;
        browser.Bind(B);
        Assert.Empty(browser.Tiles);
        Assert.Empty(browser.ReviewRows);
        Assert.Empty(browser.Confirmation);
        Assert.Empty(browser.Query);
        Assert.False(browser.HasPending);
    }

    [Fact]
    public void WrongUidAndRemovedAccountsCannotWrite()
    {
        Assert.Throws<PlanException>(() => _store.Stage(B, 0, First));
        _store.Stage(A, 0, First);
        var roster = new ManagementRoster(_plans);
        roster.SetRemoved(roster.Read().Version, A, true);
        Assert.Throws<PlanException>(() => _store.Confirm(A, 1, "", _none));
        roster.SetRemoved(roster.Read().Version, A, false);
        Assert.Empty(_store.Discard(A, 1).Characters);
    }

    [Fact]
    public void BrokenOrMisplacedFilesAreNeverReplaced()
    {
        _store.Stage(A, 0, First);
        var dir = Path.Combine(_root, "ManagementCenter", "Characters");
        var path = Path.Combine(dir, B + ".json");
        File.Copy(Path.Combine(dir, A + ".json"), path);
        Assert.Throws<InvalidDataException>(() => _store.Stage(B, 1, Second));
        File.WriteAllText(path, "{}");
        Assert.Throws<InvalidDataException>(() => _store.Stage(B, 0, Second));
        Assert.Equal("{}", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("\"level\":0")]
    [InlineData("\"level\":1,\"level\":2")]
    [InlineData("\"weaponLevel\":91")]
    [InlineData("\"burst\":16")]
    [InlineData("\"skill\":\"8\"")]
    [InlineData("\"constellation\":7")]
    [InlineData("\"level\":null")]
    [InlineData("\"unknown\":1")]
    [InlineData("\"level\":1},{\"name\":\"甲\",\"skill\":2")]
    public void InvalidRowsRejectWholeImport(string fields)
    {
        var input = "{\"source\":\"test\",\"characters\":[{\"name\":\"甲\"," + fields + "}]}";
        Assert.Throws<PlanException>(() => _store.Stage(A, 0, input));
        Assert.Equal(0, _store.Read(A).Revision);
    }

    [Fact]
    public void HeadlineCountIsIndependentOfRowsAndPlayerCanSkipMisreadCharacters()
    {
        _store.Stage(A, 0, First.Replace("69", "1"));
        Assert.Throws<PlanException>(() => _store.Confirm(A, 1, "", _none, new HashSet<string> { "甲", "班尼特" }));
        var doc = _store.Confirm(A, 1, "", _none, new HashSet<string> { "甲" });
        Assert.Equal(1, doc.LastReportedCount);
        Assert.Equal("班尼特", Assert.Single(doc.Characters).Name);
    }

    [Fact]
    public void ConflictingElementsNeverMixTalents()
    {
        var draft = """{"source":"米游社","characters":[{"name":"旅行者","element":"风","skill":10}]}""";
        _store.Stage(A, 0, draft);
        _store.Confirm(A, 1, A, _none);
        _store.Stage(A, 2, draft.Replace("风", "岩").Replace("skill", "burst"));
        Assert.Throws<PlanException>(() => _store.Confirm(A, 3, A, _none));
        Assert.DoesNotContain(_store.Read(A).Characters.Single().Facts, f => f.Key == "burst");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
