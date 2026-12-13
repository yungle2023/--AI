using System.Text;
using System.Globalization;
using System.Text.RegularExpressions;
using BetterGenshinImpact.Service.Agent;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Agent;

public sealed class InventoryIngestServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"bettergi-ingest-{Guid.NewGuid():N}");
    private readonly string _userRoot;
    private readonly string _scriptRoot;
    private readonly Dictionary<string, AgentRunSnapshot> _runs = new(StringComparer.Ordinal);

    public InventoryIngestServiceTests()
    {
        Directory.CreateDirectory(_root);
        _userRoot = Path.Combine(_root, "User");
        _scriptRoot = Path.Combine(_userRoot, "JsScript");
        Directory.CreateDirectory(_scriptRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public void Paths_SanitizeAccountFolder_MatchesScriptRules()
    {
        Assert.Equal("默认账户", BackpackScannerReportPaths.SanitizeAccountFolderName("默认账户"));
        Assert.Equal("abc", BackpackScannerReportPaths.SanitizeAccountFolderName("a/b:c*"));
        Assert.Equal("", BackpackScannerReportPaths.SanitizeAccountFolderName("CON"));
        var path = BackpackScannerReportPaths.ResolveResultPath(_scriptRoot, "默认账户");
        Assert.Contains("BackpackScanner", path, StringComparison.Ordinal);
        Assert.Contains("默认账户", path, StringComparison.Ordinal);
        Assert.EndsWith("扫描结果.txt", path, StringComparison.Ordinal);
    }

    [Fact]
    public void Ingest_SucceededRun_UsesObservedUid_NotAccountName()
    {
        const string uid = "188806053";
        const string accountFolder = "脚本账户名甲";
        PlaceReport(accountFolder, ReadFixture("backpack-scanner-scan-result-sample.txt"));
        _runs["run-ok"] = SucceededIdentity("run-ok", uid, "verify_account",
            endedAt: Local("2026-12-11 16:00:00"));

        var report = CreateService().Ingest("run-ok", accountName: accountFolder);

        Assert.True(report.Success);
        Assert.Equal(uid, report.Uid);
        Assert.NotEqual(accountFolder, report.Uid);
        Assert.True(report.CurrentReplaced);
        Assert.Equal("usable", report.Integrity);
        Assert.True(report.LatestIdentityRunAccepted);
        Assert.Contains("不表示已绑定扫描瞬间", report.AttributionNote, StringComparison.Ordinal);

        var store = new InventoryStore(_userRoot);
        Assert.Equal(4, store.Load(uid)!.Find("黑晶号角")!.Count);
        Assert.Throws<PlanException>(() => store.Load(accountFolder));
    }

    [Fact]
    public void Ingest_RejectsStaleVerification_WhenLaterSwitchSucceeded()
    {
        PlaceReport("默认账户", ReadFixture("backpack-scanner-scan-result-sample.txt"));
        _runs["run-old"] = SucceededIdentity("run-old", "188806053", "verify_account",
            endedAt: Local("2026-12-11 16:00:00"));
        _runs["run-switch"] = SucceededIdentity("run-switch", "206677049", "switch_account",
            endedAt: Local("2026-12-11 16:10:00"));

        var stale = CreateService().Ingest("run-old");
        Assert.False(stale.Success);
        Assert.Equal("stale_uid_verification", stale.ErrorCode);
        Assert.Null(new InventoryStore(_userRoot).Load("188806053"));

        var fresh = CreateService().Ingest("run-switch");
        Assert.True(fresh.Success);
        Assert.Equal("206677049", fresh.Uid);
    }

    [Fact]
    public void Ingest_RejectsOlderVerify_WhenNewerVerifyExists()
    {
        PlaceReport("默认账户", ReadFixture("backpack-scanner-scan-result-sample.txt"));
        _runs["run-a"] = SucceededIdentity("run-a", "188806053", "verify_account",
            endedAt: Local("2026-12-11 16:00:00"));
        _runs["run-b"] = SucceededIdentity("run-b", "188806053", "verify_account",
            endedAt: Local("2026-12-11 16:05:00"));

        Assert.Equal("stale_uid_verification", CreateService().Ingest("run-a").ErrorCode);
        Assert.True(CreateService().Ingest("run-b").Success);
    }

    [Fact]
    public void Ingest_RejectsPlanRunId_EvenIfObservedUidPresent()
    {
        PlaceReport("默认账户", ReadFixture("backpack-scanner-scan-result-sample.txt"));
        _runs["plan-1"] = new AgentRunSnapshot
        {
            RunId = "plan-1",
            State = AgentRunStates.Succeeded,
            ObservedUid = "188806053",
            TaskId = "account_plan",
            TaskName = "account_plan",
            EndedAt = DateTimeOffset.Parse("2026-12-12T00:20:00+08:00"),
            CreatedAt = DateTimeOffset.Parse("2026-12-12T00:19:00+08:00")
        };

        Assert.Equal("uid_not_verified", CreateService().Ingest("plan-1").ErrorCode);
    }

    [Fact]
    public void Ingest_RejectsWhenUidNotVerified()
    {
        PlaceReport("默认账户", ReadFixture("backpack-scanner-scan-result-sample.txt"));
        _runs["run-fail"] = new AgentRunSnapshot
        {
            RunId = "run-fail",
            State = AgentRunStates.Failed,
            ObservedUid = "188806053",
            TaskId = "verify_account",
            TaskName = "verify_account"
        };
        _runs["run-no-uid"] = new AgentRunSnapshot
        {
            RunId = "run-no-uid",
            State = AgentRunStates.Succeeded,
            ObservedUid = null,
            TaskId = "verify_account",
            TaskName = "verify_account"
        };

        var service = CreateService();
        Assert.Equal("uid_not_verified", service.Ingest("run-fail").ErrorCode);
        Assert.Equal("uid_not_verified", service.Ingest("run-no-uid").ErrorCode);
        Assert.Equal("run_not_found", service.Ingest("missing").ErrorCode);
        Assert.Null(new InventoryStore(_userRoot).Load("188806053"));
    }

    [Fact]
    public void Ingest_MissingReport_DoesNotFabricate()
    {
        _runs["run-ok"] = SucceededIdentity("run-ok", "188806053", "verify_account");
        var report = CreateService().Ingest("run-ok", accountName: "默认账户");
        Assert.False(report.Success);
        Assert.Equal("report_not_found", report.ErrorCode);
    }

    [Fact]
    public void Ingest_Incomplete_KeepsValidSnapshot()
    {
        const string uid = "188806053";
        PlaceReport("默认账户", ReadFixture("backpack-scanner-scan-result-sample.txt"));
        _runs["run-ok"] = SucceededIdentity("run-ok", uid, "verify_account");
        var service = CreateService();
        Assert.True(service.Ingest("run-ok").CurrentReplaced);

        PlaceReport("默认账户", ReadFixture("backpack-scanner-cancelled-with-unknown.txt"));
        var incomplete = service.Ingest("run-ok");
        Assert.True(incomplete.Success);
        Assert.False(incomplete.CurrentReplaced);
        Assert.Equal("incomplete", incomplete.Integrity);

        var store = new InventoryStore(_userRoot);
        Assert.Equal(InventoryReportIntegrity.Usable, store.Load(uid)!.Integrity);
        Assert.Equal(4, store.Load(uid)!.Find("黑晶号角")!.Count);
        Assert.Equal(InventoryReportIntegrity.Incomplete, store.LoadAttempt(uid)!.Integrity);
    }

    [Fact]
    public void Ingest_RejectsReportPathOutsideRecordRoot()
    {
        _runs["run-ok"] = SucceededIdentity("run-ok", "188806053", "verify_account");
        var outside = Path.Combine(_root, "escape.txt");
        File.WriteAllText(outside, "x");
        var report = CreateService().Ingest("run-ok", reportPath: outside);
        Assert.Equal("invalid_report_path", report.ErrorCode);
    }

    [Fact]
    public void Query_ReturnsNotFound_WithoutFabricating()
    {
        var query = new InventoryQueryService(_userRoot);
        var missing = query.Get("188806053");
        Assert.True(missing.Success);
        Assert.False(missing.Found);
        Assert.Equal("188806053", missing.Uid);
        Assert.Null(missing.Items);

        Assert.Equal("invalid_uid", query.Get("0123").ErrorCode);
    }

    [Fact]
    public void Query_ReturnsCurrentValidSnapshot_AndSurfacesAttempt()
    {
        const string uid = "188806053";
        PlaceReport("默认账户", ReadFixture("backpack-scanner-scan-result-sample.txt"));
        _runs["run-ok"] = SucceededIdentity("run-ok", uid, "verify_account");
        Assert.True(CreateService().Ingest("run-ok").CurrentReplaced);

        PlaceReport("默认账户", ReadFixture("backpack-scanner-cancelled-with-unknown.txt"));
        Assert.False(CreateService().Ingest("run-ok").CurrentReplaced);

        var found = new InventoryQueryService(_userRoot).Get(uid);
        Assert.True(found.Success);
        Assert.True(found.Found);
        Assert.Equal("usable", found.Integrity);
        Assert.Equal(4, found.Items!.First(i => i.Name == "黑晶号角").Count);
        Assert.Equal("confirmed", found.Items!.First(i => i.Name == "沉重号角").State);
        Assert.Equal(232, found.Items!.First(i => i.Name == "沉重号角").Count);

        Assert.False(found.HasPrevious);
        Assert.True(found.HasAttempt);
        Assert.NotNull(found.Attempt);
        Assert.Equal("attempt", found.Attempt!.Kind);
        Assert.Equal("incomplete", found.Attempt.Integrity);
        Assert.Equal("unknown", found.Attempt.Items!.First(i => i.Name == "沉重号角").State);
        Assert.Contains("避免把未知覆盖成确认", found.MergePolicyNote, StringComparison.Ordinal);
    }

    [Fact]
    public void Query_ReturnsPrevious_AfterSecondValidIngest()
    {
        const string uid = "188806053";
        PlaceReport("默认账户", ReadFixture("backpack-scanner-scan-result-sample.txt"));
        _runs["run-ok"] = SucceededIdentity("run-ok", uid, "verify_account");
        Assert.True(CreateService().Ingest("run-ok").CurrentReplaced);

        var secondText = ReadFixture("backpack-scanner-scan-result-sample.txt")
            .Replace("2026-12-11 16:54:12", "2026-12-12 02:00:00");
        PlaceReport("默认账户", secondText);
        Assert.True(CreateService().Ingest("run-ok").CurrentReplaced);

        var found = new InventoryQueryService(_userRoot).Get(uid);
        Assert.True(found.HasPrevious);
        Assert.Equal("previous", found.Previous!.Kind);
        Assert.Equal("usable", found.Previous.Integrity);
        Assert.Equal("2026-12-11 16:54:12", found.Previous.ScannedAt);
        Assert.Equal("2026-12-12 02:00:00", found.ScannedAt);
    }

    [Fact]
    public void Query_NotFound_StillSurfacesAttempt_WhenOnlyIncompleteExists()
    {
        const string uid = "188806053";
        PlaceReport("默认账户", ReadFixture("backpack-scanner-cancelled-with-unknown.txt"));
        _runs["run-ok"] = SucceededIdentity("run-ok", uid, "verify_account");
        Assert.False(CreateService().Ingest("run-ok").CurrentReplaced);

        var found = new InventoryQueryService(_userRoot).Get(uid);
        Assert.True(found.Success);
        Assert.False(found.Found);
        Assert.True(found.HasAttempt);
        Assert.Equal("incomplete", found.Attempt!.Integrity);
        Assert.Null(found.Items);
    }

    [Theory]
    [InlineData("running", null)]
    [InlineData("failed", "uid_mismatch")]
    [InlineData("failed", "uid_unverified")]
    [InlineData("cancelled", "cancelled")]
    public void PlanWithoutObservedUidInvalidatesEarlierIdentity(string state, string? error)
    {
        const string a = "111111111", b = "222222222";
        var report = ReadFixture("backpack-scanner-scan-result-sample.txt");
        PlaceReport("默认账户", report);
        var store = new InventoryStore(_userRoot);
        foreach (var uid in new[] { a, b })
            new InventorySnapshotIngestor(store).IngestReportText(uid, report.Replace("2026-12-11", "2026-12-10"));
        var beforeA = File.ReadAllBytes(store.SnapshotPath(a));
        var beforeB = File.ReadAllBytes(store.SnapshotPath(b));
        _runs["old"] = SucceededIdentity("old", a, "verify_account");
        _runs["plan"] = SucceededIdentity("plan", a, "account_plan", Local("2026-12-11 16:05:00")) with
        {
            RunKind = "account_plan", Uid = a, SwitchAccount = false, ObservedUid = null,
            State = state, ErrorCode = error
        };
        var rejected = CreateService().Ingest("old");
        Assert.Equal("stale_uid_verification", rejected.ErrorCode);
        Assert.False(rejected.CurrentReplaced);
        Assert.Null(AccountIdentityState.VerifiedUid(AccountIdentityState.Latest(_runs.Values)));
        Assert.Equal(beforeA, File.ReadAllBytes(store.SnapshotPath(a)));
        Assert.Equal(beforeB, File.ReadAllBytes(store.SnapshotPath(b)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PriorHostCannotAuthorizeImport(bool reusedPid)
    {
        _runs["old"] = SucceededIdentity("old", "111111111", "verify_account") with
        {
            HostProcessId = reusedPid ? Environment.ProcessId : Environment.ProcessId + 1,
            CreatedAt = AccountIdentityState.HostStartedAt.AddMinutes(reusedPid ? -2 : 1)
        };
        var service = new InventoryIngestService(_userRoot, id => _runs[id], () => _runs.Values, () => _scriptRoot);
        Assert.Equal("stale_uid_verification", service.Ingest("old").ErrorCode);
    }

    [Theory]
    [InlineData("scan_inventory", "succeeded")]
    [InlineData("scan_inventory", "failed")]
    [InlineData("account_plan", "succeeded")]
    [InlineData("account_plan_batch", "cancelled")]
    [InlineData("switch_account", "running")]
    public void AccountOperationsInvalidateEarlierManualImport(string task, string state)
    {
        const string a = "111111111", b = "222222222";
        PlaceReport("默认账户", ReadFixture("backpack-scanner-scan-result-sample.txt"));
        _runs["a"] = SucceededIdentity("a", a, "verify_account");
        _runs["b"] = SucceededIdentity("b", b, task, Local("2026-12-11 16:55:00")) with
        {
            State = state, Uid = b, SwitchAccount = task != "account_plan_batch",
            RunKind = task == "scan_inventory" ? "inventory_scan" : task
        };
        Assert.Equal("stale_uid_verification", CreateService().Ingest("a").ErrorCode);
        var store = new InventoryStore(_userRoot);
        Assert.Null(store.Load(a));
        Assert.Null(store.Load(b));
        var identity = AccountIdentityState.Latest(_runs.Values);
        Assert.Equal(state == "succeeded" ? b : null, AccountIdentityState.VerifiedUid(identity));
    }

    [Fact]
    public void ManualReportDoesNotAssumeInstalledScriptVersion()
    {
        const string uid = "111111111";
        PlaceReport("默认账户", ReadFixture("backpack-scanner-scan-result-sample.txt"));
        _runs["a"] = SucceededIdentity("a", uid, "verify_account");
        Assert.True(CreateService().Ingest("a").CurrentReplaced);
        Assert.Equal("unknown", new InventoryStore(_userRoot).Load(uid)!.SourceVersion);
    }

    [Fact]
    public void IndependentPageRefreshesFromPlanAndManualIngest()
    {
        using var semaphore = new SemaphoreSlim(1);
        var runs = new AgentRunService(getInstallRoot: () => _root, taskSemaphore: semaphore, useGlobalCancellationContext: false);
        var plans = new PlanService(null!, _userRoot);
        var folder = Path.Combine(_userRoot, "AgentRuns");
        Directory.CreateDirectory(folder);
        var now = DateTimeOffset.Now;
        var a = SucceededIdentity("first", "111111111", "verify_account", now.AddMinutes(1)) with
            { RunKind = "account_identity" };
        var b = SucceededIdentity("second", "222222222", "account_plan", now.AddMinutes(2)) with
            { RunKind = "account_plan", Uid = "222222222", SwitchAccount = true };
        AgentRunService.WriteJsonAtomically(Path.Combine(folder, "first.json"), a);
        var vm = new ViewModel.Pages.IndependentAccountTasksViewModel(plans, runs, null!);
        vm.ReadStatus();
        Assert.Equal(a.ObservedUid, vm.VerifiedUid);
        AgentRunService.WriteJsonAtomically(Path.Combine(folder, "second.json"), b);
        Assert.NotNull(runs.GetRun("second"));
        vm.ReadStatus();
        Assert.Equal(b.ObservedUid, vm.VerifiedUid);
        Assert.Contains("暂无", vm.SnapshotText);
        var text = ReadFixture("backpack-scanner-scan-result-sample.txt");
        new InventorySnapshotIngestor(_userRoot).IngestReportText(b.Uid!, text);
        vm.ReadStatus();
        Assert.Contains("16:54:12", vm.SnapshotText);
        var failed = b with { RunId = "failed", CreatedAt = now.AddMinutes(3), EndedAt = now.AddMinutes(4),
            State = AgentRunStates.Failed, SwitchAccount = false, ObservedUid = null, ErrorCode = "uid_mismatch" };
        AgentRunService.WriteJsonAtomically(Path.Combine(folder, "failed.json"), failed);
        Assert.NotNull(runs.GetRun("failed"));
        vm.ReadStatus();
        Assert.True(string.IsNullOrEmpty(vm.VerifiedUid));
    }

    private InventoryIngestService CreateService() =>
        new(new InventorySnapshotIngestor(_userRoot),
            id => _runs.TryGetValue(id, out var run) ? run : null,
            () => _runs.Values,
            () => _scriptRoot, hostStartedAt: Local("2026-12-01 00:00:00"));

    [Fact]
    public void Ingest_RejectsPreviousAccountReport_EvenWhenFileWasCopiedAfterSwitch()
    {
        const string uid = "206677049";
        var report = PlaceReport("默认账户", ReadFixture("backpack-scanner-scan-result-sample.txt"));
        File.SetLastWriteTimeUtc(report, Local("2026-12-11 17:05:00").UtcDateTime);
        _runs["switch"] = SucceededIdentity("switch", uid, "switch_account", Local("2026-12-11 17:00:00"));
        Assert.Equal("stale_inventory_report", CreateService().Ingest("switch").ErrorCode);
        Assert.Null(new InventoryStore(_userRoot).Load(uid));
    }

    [Fact]
    public void NewManagedContent_AllowsSmallFileClockSkew_WithoutRelaxingReportStart()
    {
        const string uid = "188806053";
        var scanStart = Local("2026-12-11 16:54:12");
        var text = ReadFixture("backpack-scanner-scan-result-sample.txt");
        var verifiedAt = scanStart.AddMilliseconds(4);
        var report = new InventoryReportFile(text, "new-hash", scanStart.AddMilliseconds(-8));
        var ingestor = new InventorySnapshotIngestor(_userRoot);

        Assert.Equal("stale_inventory_report", Assert.Throws<PlanException>(() =>
            ingestor.IngestVerifiedReport(uid, report, verifiedAt)).Code);
        var tooOld = report with { Text = text.Replace("2026-12-11 16:54:12", "2026-12-11 16:54:11") };
        Assert.Equal("stale_inventory_report", Assert.Throws<PlanException>(() =>
            ingestor.IngestVerifiedReport(uid, tooOld, verifiedAt, hasNewReportContent: true)).Code);
        var largeSkew = report with { ModifiedAt = scanStart.AddMilliseconds(-125) };
        Assert.Equal("stale_inventory_report", Assert.Throws<PlanException>(() =>
            ingestor.IngestVerifiedReport(uid, largeSkew, verifiedAt, hasNewReportContent: true)).Code);
        Assert.True(ingestor.IngestVerifiedReport(uid, report, verifiedAt, hasNewReportContent: true).Save.CurrentReplaced);
    }

    [Fact]
    public void Query_FilteredMissingSparseMaterial_IsUnknown()
    {
        const string uid = "188806053";
        PlaceReport("默认账户", ReadFixture("backpack-scanner-scan-result-sample.txt"));
        _runs["run-ok"] = SucceededIdentity("run-ok", uid, "verify_account");
        Assert.True(CreateService().Ingest("run-ok").CurrentReplaced);
        var query = new InventoryQueryService(_userRoot);
        var item = Assert.Single(query.Get(uid, names: ["智识之冕"], tabs: ["狗粮经验"]).Items!);
        Assert.Equal("unknown", item.State);
        Assert.Null(item.Count);
    }

    private string PlaceReport(string accountFolder, string text)
    {
        var dir = Path.Combine(_scriptRoot, "BackpackScanner", "record", accountFolder);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "扫描结果.txt");
        File.WriteAllText(path, text, Encoding.UTF8);
        var timestamp = Regex.Match(text, @"时间：([\d-]+ [\d:]+)").Groups[1].Value;
        File.SetLastWriteTimeUtc(path, Local(timestamp).AddSeconds(30).UtcDateTime);
        return path;
    }

    private static DateTimeOffset Local(string value) => DateTimeOffset.ParseExact(value, "yyyy-MM-dd HH:mm:ss",
        CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal);

    private static AgentRunSnapshot SucceededIdentity(
        string runId,
        string observedUid,
        string taskId,
        DateTimeOffset? endedAt = null)
    {
        var end = endedAt ?? Local("2026-12-11 16:00:00");
        return new AgentRunSnapshot
        {
            RunId = runId,
            HostProcessId = Environment.ProcessId,
            State = AgentRunStates.Succeeded,
            ObservedUid = observedUid,
            TaskId = taskId,
            TaskName = taskId,
            CreatedAt = end.AddMinutes(-1),
            EndedAt = end
        };
    }

    private static string ReadFixture(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "ServiceTests", "Agent", "Fixtures", name);
        if (!File.Exists(path))
        {
            path = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "ServiceTests", "Agent", "Fixtures", name));
        }
        return File.ReadAllText(path, Encoding.UTF8);
    }
}
