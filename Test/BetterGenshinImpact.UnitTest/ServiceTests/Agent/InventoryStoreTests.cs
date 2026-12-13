using System.Text;
using BetterGenshinImpact.Service.Agent;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Agent;

public sealed class InventoryStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"bettergi-inv-{Guid.NewGuid():N}");
    private readonly InventoryStore _store;

    public InventoryStoreTests()
    {
        Directory.CreateDirectory(_root);
        _store = new InventoryStore(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public void Parser_FullSample_MapsConfirmedAndAbsent_WithoutInferringCoverageFromKindCounts()
    {
        var text = ReadFixture("backpack-scanner-scan-result-sample.txt");
        var snapshot = BackpackScannerReportParser.Parse(text, "188806053", "1.2.0", "abc");

        Assert.Equal("188806053", snapshot.Uid);
        Assert.Equal("2026-12-11 16:54:12", snapshot.ScannedAt);
        Assert.Equal(14.8, snapshot.ElapsedSeconds);
        Assert.Equal("BackpackScanner", snapshot.SourceScript);
        Assert.Equal("1.2.0", snapshot.SourceVersion);
        Assert.Equal("abc", snapshot.SourceHash);
        Assert.Empty(snapshot.Problems);
        Assert.Equal(InventoryReportIntegrity.Usable, snapshot.Integrity);
        Assert.False(snapshot.CoverageFromScriptReturn);

        var horn = snapshot.Find("黑晶号角");
        Assert.NotNull(horn);
        Assert.Equal(InventoryItemState.Confirmed, horn!.State);
        Assert.Equal(4, horn.Count);
        Assert.Equal("养成道具", horn.Tab);

        var zero = snapshot.Find("玉玉心羽鲈");
        Assert.NotNull(zero);
        Assert.Equal(InventoryItemState.ConfirmedAbsent, zero!.State);
        Assert.Equal(0, zero.Count);

        Assert.True(snapshot.Items.Count(i => i.State == InventoryItemState.ConfirmedAbsent) >= 100);

        // a/b 只是种类计数，不得推断 complete/partial
        Assert.Equal(3, snapshot.TabKindCounts["锻造矿"].ObservedKinds);
        Assert.Equal(3, snapshot.TabKindCounts["锻造矿"].CatalogKinds);
        Assert.Equal(4, snapshot.TabKindCounts["抽卡资源&摩拉"].ObservedKinds);
        Assert.Equal(6, snapshot.TabKindCounts["抽卡资源&摩拉"].CatalogKinds);
        Assert.Equal("unknown", snapshot.TabStatus["锻造矿"]);
        Assert.Equal("unknown", snapshot.TabStatus["抽卡资源&摩拉"]);
        Assert.DoesNotContain(snapshot.TabStatus.Values, v => v is "complete" or "partial");
    }

    [Fact]
    public void Parser_CancelledSample_KeepsUnverifiedUnknown_AndDoesNotTrustZeroAsAbsent()
    {
        // 与真实脚本约定一致：取消/未完结时未核实项写 ×?，不会误写 ×0。
        var text = ReadFixture("backpack-scanner-cancelled-with-unknown.txt");
        var snapshot = BackpackScannerReportParser.Parse(text, "206677049");

        Assert.Equal(InventoryReportIntegrity.Incomplete, snapshot.Integrity);
        Assert.Equal(InventoryItemState.Confirmed, snapshot.Find("黑晶号角")!.State);
        Assert.Equal(InventoryItemState.Unknown, snapshot.Find("沉重号角")!.State);
        Assert.Null(snapshot.Find("沉重号角")!.Count);
        Assert.Equal(InventoryItemState.Unknown, snapshot.Find("地脉的旧枝")!.State);
        Assert.Null(snapshot.Find("地脉的旧枝")!.Count);
        Assert.Contains(snapshot.Problems, p => p.Contains("位移无法判定", StringComparison.Ordinal));
        Assert.Contains(snapshot.Problems, p => p.Contains("扫描已取消", StringComparison.Ordinal));
        Assert.Equal("incomplete", snapshot.TabStatus["养成道具"]);
        Assert.Equal(2, snapshot.TabKindCounts["养成道具"].ObservedKinds);
        Assert.Equal(468, snapshot.TabKindCounts["养成道具"].CatalogKinds);
    }

    [Fact]
    public void Parser_HeaderDiagnosticsAreNotInventoryRows()
    {
        const string report = """
                              背包扫描结果
                              时间：2026-12-12 00:10:00   耗时：3.2s
                              关注材料：
                                关注项 ×500
                                「未识别」
                                    养成道具：最前 ×7
                              【异常重复】1 组
                                误识别 ×2
                              统计：
                              【问题】1 条
                                · 覆盖未完成
                              【养成道具】1/468 种
                                黑晶号角 ×4
                              """;
        var result = BackpackScannerReportParser.Parse(report, "188806053");
        Assert.Equal(InventoryReportIntegrity.Incomplete, result.Integrity);
        Assert.Equal("黑晶号角", Assert.Single(result.Items).Name);
    }

    [Fact]
    public void Parser_IncompleteReportWithLiteralZero_TreatsZeroAsUnknown()
    {
        // 防御性：即便文本里同时出现取消与 ×0（真实 1.2.0 不应如此），也不把 ×0 当成确认未持有。
        const string text = """
                            背包扫描结果
                            ==============
                            时间：2026-12-12 00:10:00   耗时：3.2s

                            【养成道具】1/468 种
                              黑晶号角 ×4
                              地脉的旧枝 ×0

                            【问题】1 条
                              · 扫描已取消
                            """;

        var snapshot = BackpackScannerReportParser.Parse(text, "206677049");
        Assert.Equal(InventoryReportIntegrity.Incomplete, snapshot.Integrity);
        Assert.Equal(InventoryItemState.Confirmed, snapshot.Find("黑晶号角")!.State);
        Assert.Equal(InventoryItemState.Unknown, snapshot.Find("地脉的旧枝")!.State);
        Assert.Null(snapshot.Find("地脉的旧枝")!.Count);
    }

    [Theory]
    [InlineData("  黑铜号角")]
    [InlineData("【抽卡资源&摩拉】")]
    public void TruncatedReportOnlyUpdatesAttempt(string cut)
    {
        const string uid = "111111111";
        var text = ReadFixture("backpack-scanner-scan-result-sample.txt");
        var ingestor = new InventorySnapshotIngestor(_store);
        Assert.True(ingestor.IngestReportText(uid, text, sourceHash: "full").CurrentReplaced);
        var shorter = text[..text.IndexOf(cut, StringComparison.Ordinal)].Replace("16:54:12", "16:55:12");
        Assert.False(ingestor.IngestReportText(uid, shorter, sourceHash: "cut").CurrentReplaced);
        Assert.Equal("full", _store.Load(uid)!.SourceHash);
        Assert.Equal("cut", _store.LoadAttempt(uid)!.SourceHash);
        Assert.Null(_store.LoadPrevious(uid));
    }

    [Theory]
    [InlineData("  摩拉 ×45", true)]
    [InlineData("  摩拉 ×45\n  原石 ×0", true)]
    [InlineData("  摩拉 ×45\n  摩拉 ×0", false)]
    [InlineData("  摩拉 ×45\n  原石 ×oops", false)]
    [InlineData("  摩拉 ×0", false)]
    public void SparseTabValidatesReportedKindsAndRows(string rows, bool acceptable)
    {
        var text = $"背包扫描结果\n时间：2026-12-11 16:54:12  耗时：1s\n统计：\n  抽卡资源&摩拉  1 种\n【抽卡资源&摩拉】1/6 种\n{rows}";
        Assert.Equal(acceptable, BackpackScannerReportParser.Parse(text, "111111111").IsAcceptableAsCurrent);
    }

    [Theory]
    [InlineData("1.2.0", 0, 45)]
    [InlineData("1.2.0", 1, 45)]
    [InlineData("1.2.0", 1, 0)]
    [InlineData("1.2.0", 0, 0)]
    [InlineData("unknown", 0, 45)]
    public void CurrencyBalancesCountSuccessfulZeroReadings(string version, int primogems, int mora)
    {
        const string uid = "111111111";
        var text = CurrencyReport($"  原石 ×{primogems}\n  摩拉 ×{mora}");
        Assert.True(new InventorySnapshotIngestor(_store).IngestReportText(uid, text, version).CurrentReplaced);
        var saved = new InventoryStore(_root).Load(uid)!;
        Assert.Equal(primogems, saved.Find("原石")!.Count);
        Assert.Equal(mora, saved.Find("摩拉")!.Count);
        Assert.Equal(2, saved.TabKindCounts["抽卡资源&摩拉"].ObservedKinds);
    }

    private static string CurrencyReport(string rows) =>
        $"背包扫描结果\n时间：2026-12-11 16:54:12  耗时：1s\n统计：\n  抽卡资源&摩拉  2 种\n【抽卡资源&摩拉】2/6 种\n{rows}";

    [Theory]
    [InlineData("  原石 ×?\n  摩拉 ×45")]
    [InlineData("  原石 ×0\n  原石 ×45")]
    [InlineData("  摩拉 ×45")]
    [InlineData("  摩拉 ×45\n  纠缠之缘 ×1")]
    [InlineData("  原石 ×0\n  摩拉 ×45\n  纠缠之缘 ×1")]
    public void CurrencyBalanceExceptionDoesNotHideInvalidRows(string rows)
    {
        Assert.False(BackpackScannerReportParser.Parse(CurrencyReport(rows), "111111111", "1.2.0")
            .IsAcceptableAsCurrent);
    }

    [Theory]
    [InlineData("missingBoth")]
    [InlineData("missingCounts")]
    [InlineData("missingStatus")]
    [InlineData("wrongTab")]
    [InlineData("partial")]
    [InlineData("truncated")]
    public void InvalidTabEvidenceCannotPreventSameSourceRepair(string damage)
    {
        const string uid = "111111111";
        var text = ReadFixture("backpack-scanner-scan-result-sample.txt");
        var ingestor = new InventorySnapshotIngestor(_store);
        Assert.True(ingestor.IngestReportText(uid, text, "1.2.0", "same").CurrentReplaced);
        var path = _store.SnapshotPath(uid);
        var doc = JObject.Parse(File.ReadAllText(path));
        var count = doc["items"]!.Count();
        if (damage is "missingBoth" or "truncated")
            doc["items"] = new JArray(doc["items"]![0]!);
        if (damage is "missingBoth" or "missingCounts") doc.Remove("tabKindCounts");
        if (damage is "missingBoth" or "missingStatus") doc.Remove("tabStatus");
        if (damage == "partial") doc["tabStatus"]!["食物"] = "incomplete";
        if (damage == "wrongTab")
        {
            ((JObject)doc["tabStatus"]!).Remove("食物");
            doc["tabStatus"]!["其他"] = "unknown";
        }
        File.WriteAllText(path, doc.ToString());
        var damaged = _store.LoadSet(uid);
        Assert.Null(damaged.Current);
        Assert.Single(damaged.Warnings);
        Assert.True(ingestor.IngestReportText(uid, text, "1.2.0", "same").CurrentReplaced);
        Assert.Equal(count, _store.Load(uid)!.Items.Count);
        Assert.Null(_store.LoadPrevious(uid));
        Assert.False(ingestor.IngestReportText(uid, text, "1.2.0", "same").CurrentReplaced);
    }

    [Fact]
    public void UnrecognizedFoodCandidateRemainsAnAttemptOnly()
    {
        const string uid = "111111111";
        var ingestor = new InventorySnapshotIngestor(_store);
        const string header = "背包扫描结果\n时间：2026-12-11 16:54:12  耗时：1s\n";
        var good = header + "【食物】1/2 种\n  巡林官精选 ×1\n  奇怪的米窝窝 ×0";
        Assert.True(ingestor.IngestReportText(uid, good, "1.2.0", "good").CurrentReplaced);
        var bad = header + "  「未识别」\n      食物：「巡林官精选」后，最后 ×?\n【问题】1 条\n" +
            "  · 食物：扫描覆盖或识别证据不完整\n【食物】2/2 种\n  巡林官精选 ×1\n  奇怪的米窝窝 ×?";
        Assert.False(ingestor.IngestReportText(uid, bad, "1.2.0", "bad").CurrentReplaced);
        Assert.Equal("good", _store.Load(uid)!.SourceHash);
        Assert.Equal(InventoryItemState.Unknown, _store.LoadAttempt(uid)!.Find("奇怪的米窝窝")!.State);
    }

    [Fact]
    public void BrokenSidecarsDoNotBlockCurrent()
    {
        const string uid = "111111111";
        var text = ReadFixture("backpack-scanner-scan-result-sample.txt");
        new InventorySnapshotIngestor(_store).IngestReportText(uid, text);
        File.WriteAllText(_store.AttemptSnapshotPath(uid), "{");
        File.WriteAllText(_store.PreviousSnapshotPath(uid), """{"uid":"222222222"}""");
        var report = new InventoryQueryService(_store).Get(uid);
        Assert.True(report.Found);
        Assert.False(report.HasPrevious);
        Assert.False(report.HasAttempt);
        Assert.Equal(2, report.StorageWarnings.Length);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"uid":"111111111","integrity":"incomplete","scannedAt":"2026-12-11 16:54:12","items":[{"name":"X","count":90,"state":"confirmed"}]}""")]
    [InlineData("""{"uid":"111111111","integrity":"usable","scannedAt":"bad","items":[{"name":"X","count":90,"state":"confirmed"}]}""")]
    [InlineData("""{"uid":"111111111","integrity":"usable","scannedAt":"2026-12-11 16:54:12","items":[null]}""")]
    public void InvalidSnapshotProducesUnknownAndCanBeRepaired(string corrupt)
    {
        const string uid = "111111111";
        Directory.CreateDirectory(_store.DirectoryFor(uid));
        File.WriteAllText(_store.SnapshotPath(uid), corrupt);
        var goals = new GoalService(_root);
        goals.Save(uid, 0, [new("X", 100)], []);
        Assert.Null(goals.Get(uid).ReserveBalances.Single().Missing);
        var report = new InventoryQueryService(_store).Get(uid);
        Assert.False(report.Found);
        Assert.Single(report.StorageWarnings);
        var text = ReadFixture("backpack-scanner-scan-result-sample.txt");
        Assert.True(new InventorySnapshotIngestor(_store).IngestReportText(uid, text).CurrentReplaced);
        Assert.NotNull(_store.Load(uid));
        Assert.Null(_store.LoadPrevious(uid));
    }

    [Fact]
    public void Store_RoundTrip_AndKeepsPreviousWhenValidOverwrite()
    {
        const string uid = "188806053";
        var first = BackpackScannerReportParser.Parse(
            ReadFixture("backpack-scanner-scan-result-sample.txt"), uid, "1.2.0");
        var firstSave = _store.Save(first);
        Assert.True(firstSave.CurrentReplaced);

        var loaded = _store.Load(uid)!;
        Assert.Equal(4, loaded.Find("黑晶号角")!.Count);
        Assert.Equal(0, loaded.Find("玉玉心羽鲈")!.Count);
        Assert.Null(_store.LoadPrevious(uid));

        // 构造第二份仍 usable 的结果（改时间），应替换当前并保留 previous
        var secondText = ReadFixture("backpack-scanner-scan-result-sample.txt")
            .Replace("2026-12-11 16:54:12", "2026-12-12 01:00:00");
        var second = BackpackScannerReportParser.Parse(secondText, uid, "1.2.0");
        var secondSave = _store.Save(second);
        Assert.True(secondSave.CurrentReplaced);

        var current = _store.Load(uid)!;
        Assert.Equal("2026-12-12 01:00:00", current.ScannedAt);
        Assert.Equal(4, current.Find("黑晶号角")!.Count);

        var previous = _store.LoadPrevious(uid)!;
        Assert.Equal("2026-12-11 16:54:12", previous.ScannedAt);
        Assert.Equal(0, previous.Find("玉玉心羽鲈")!.Count);
    }

    [Fact]
    public void Store_IncompleteAttempt_DoesNotReplaceCurrentValidSnapshot()
    {
        const string uid = "188806053";
        var valid = BackpackScannerReportParser.Parse(
            ReadFixture("backpack-scanner-scan-result-sample.txt"), uid, "1.2.0");
        _store.Save(valid);

        var incomplete = BackpackScannerReportParser.Parse(
            ReadFixture("backpack-scanner-cancelled-with-unknown.txt"), uid, "1.2.0");
        var result = _store.Save(incomplete);

        Assert.False(result.CurrentReplaced);
        Assert.NotNull(result.AttemptPath);
        Assert.True(File.Exists(_store.AttemptSnapshotPath(uid)));

        var current = _store.Load(uid)!;
        Assert.Equal(InventoryReportIntegrity.Usable, current.Integrity);
        Assert.Equal(4, current.Find("黑晶号角")!.Count);
        Assert.Equal(0, current.Find("玉玉心羽鲈")!.Count);
        // 完整样例里本就有「沉重号角」；未替换时仍应是已确认数量，而不是 attempt 里的 Unknown
        Assert.Equal(InventoryItemState.Confirmed, current.Find("沉重号角")!.State);
        Assert.Equal(232, current.Find("沉重号角")!.Count);

        var attempt = _store.LoadAttempt(uid)!;
        Assert.Equal(InventoryReportIntegrity.Incomplete, attempt.Integrity);
        Assert.Equal(InventoryItemState.Unknown, attempt.Find("沉重号角")!.State);
        Assert.Null(_store.LoadPrevious(uid));
    }

    [Fact]
    public void Store_IsolatesAccountsByUid()
    {
        var a = BackpackScannerReportParser.Parse(
            ReadFixture("backpack-scanner-scan-result-sample.txt"), "188806053");
        var b = BackpackScannerReportParser.Parse(
            ReadFixture("backpack-scanner-cancelled-with-unknown.txt"), "206677049");
        Assert.True(_store.Save(a).CurrentReplaced);
        Assert.False(_store.Save(b).CurrentReplaced);

        Assert.NotNull(_store.Load("188806053")!.Find("玉玉心羽鲈"));
        Assert.Null(_store.Load("206677049"));
        Assert.Equal(InventoryItemState.Unknown, _store.LoadAttempt("206677049")!.Find("沉重号角")!.State);
    }

    [Fact]
    public void Ingestor_FromFixtureFile_WritesUsableSnapshot()
    {
        const string uid = "188806053";
        var fixture = Path.Combine(
            Path.GetDirectoryName(typeof(InventoryStoreTests).Assembly.Location)!,
            "ServiceTests", "Agent", "Fixtures", "backpack-scanner-scan-result-sample.txt");
        if (!File.Exists(fixture))
        {
            fixture = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "ServiceTests", "Agent", "Fixtures",
                "backpack-scanner-scan-result-sample.txt"));
        }

        var ingestor = new InventorySnapshotIngestor(_store);
        var result = ingestor.IngestReportFile(uid, fixture, "1.2.0", "content-hash");
        Assert.True(result.CurrentReplaced);
        var loaded = _store.Load(uid)!;
        Assert.Equal("content-hash", loaded.SourceHash);
        Assert.Equal(4, loaded.Find("黑晶号角")!.Count);
        Assert.Equal(InventoryReportIntegrity.Usable, loaded.Integrity);
    }

    [Fact]
    public void Ingestor_CancelledText_KeepsPriorValidSnapshot()
    {
        const string uid = "188806053";
        var ingestor = new InventorySnapshotIngestor(_store);
        Assert.True(ingestor.IngestReportText(
            uid, ReadFixture("backpack-scanner-scan-result-sample.txt")).CurrentReplaced);

        var cancelled = ingestor.IngestReportText(
            uid, ReadFixture("backpack-scanner-cancelled-with-unknown.txt"));
        Assert.False(cancelled.CurrentReplaced);
        Assert.Equal(4, _store.Load(uid)!.Find("黑晶号角")!.Count);
        Assert.Equal(InventoryReportIntegrity.Incomplete, _store.LoadAttempt(uid)!.Integrity);
    }

    private static string ReadFixture(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "ServiceTests", "Agent", "Fixtures", name);
        if (!File.Exists(path))
        {
            path = Path.Combine(
                Path.GetDirectoryName(typeof(InventoryStoreTests).Assembly.Location)!,
                "ServiceTests", "Agent", "Fixtures", name);
        }
        if (!File.Exists(path))
        {
            // 源码树回退，避免未复制 Content 时本地调试失败。
            path = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "ServiceTests", "Agent", "Fixtures", name));
        }
        return File.ReadAllText(path, Encoding.UTF8);
    }
}
