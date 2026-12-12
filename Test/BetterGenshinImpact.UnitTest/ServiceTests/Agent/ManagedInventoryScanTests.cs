using System.Dynamic;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.Service.Agent;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Agent;

public sealed class ManagedInventoryScanTests : IDisposable
{
    private const string FirstUid = "188806053";
    private const string SecondUid = "206677049";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"bettergi-scan-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Scan_UsesActualAccountFolder_AndStoresEveryVerifiedRunByUid()
    {
        var verified = new List<string>();
        var scan = new ManagedInventoryScan(new InventorySnapshotIngestor(_root), (uid, _) =>
        {
            verified.Add(uid);
            return Task.CompletedTask;
        }, _root);
        // Explicit empty account writes under record/ itself, matching the JS script.
        var project = Project("");
        await scan.RunAsync(FirstUid, project, _ => WriteReport("", 100), CancellationToken.None);
        await scan.RunAsync(FirstUid, project, _ => WriteReport("", 120), CancellationToken.None);
        await scan.RunAsync(SecondUid, project, _ => WriteReport("", 20), CancellationToken.None);

        var store = new InventoryStore(_root);
        Assert.Equal(120, store.Load(FirstUid)!.Find("摩拉")!.Count);
        Assert.Equal(100, store.LoadPrevious(FirstUid)!.Find("摩拉")!.Count);
        Assert.Equal(20, store.Load(SecondUid)!.Find("摩拉")!.Count);
        Assert.Equal([FirstUid, FirstUid, FirstUid, FirstUid, SecondUid, SecondUid], verified);
    }

    [Fact]
    public async Task Scan_CancelAfterReportOrUnchangedBaseline_DoesNotWriteAttemptOrReplaceCurrent()
    {
        var scan = new ManagedInventoryScan(new InventorySnapshotIngestor(_root),
            (_, _) => Task.CompletedTask, _root);
        var project = Project("自定义账户");
        await scan.RunAsync(FirstUid, project, _ => WriteReport("自定义账户", 100), CancellationToken.None);
        var unchanged = await Assert.ThrowsAsync<AgentTaskFailureException>(() =>
            scan.RunAsync(SecondUid, project, _ => Task.CompletedTask, CancellationToken.None));
        Assert.Equal("inventory_report_unchanged", unchanged.ErrorCode);

        using var cancel = new CancellationTokenSource();
        var afterScan = 0;
        var cancellingScan = new ManagedInventoryScan(new InventorySnapshotIngestor(_root), (_, _) =>
        {
            if (++afterScan == 2) cancel.Cancel();
            return Task.CompletedTask;
        }, _root);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cancellingScan.RunAsync(FirstUid, project, _ => WriteReport("自定义账户", 200), cancel.Token));

        var store = new InventoryStore(_root);
        Assert.Equal(100, store.Load(FirstUid)!.Find("摩拉")!.Count);
        Assert.Null(store.LoadAttempt(FirstUid));
        Assert.Null(store.LoadAttempt(SecondUid));
        Assert.Null(store.Load(SecondUid));
    }

    [Fact]
    public async Task Scan_RejectsUIDMismatchAfterReadingFreshReport()
    {
        var verification = 0;
        var scan = new ManagedInventoryScan(new InventorySnapshotIngestor(_root), (_, _) =>
        {
            if (++verification == 2) throw new AgentTaskFailureException("uid_mismatch", "账号已切换");
            return Task.CompletedTask;
        }, _root);
        var error = await Assert.ThrowsAsync<AgentTaskFailureException>(() =>
            scan.RunAsync(FirstUid, Project("甲"), _ => WriteReport("甲", 200), CancellationToken.None));
        Assert.Equal("uid_mismatch", error.ErrorCode);
        Assert.Null(new InventoryStore(_root).Load(FirstUid));
    }

    private static ScriptGroupProject Project(string account)
    {
        var settings = new ExpandoObject();
        ((IDictionary<string, object?>)settings)["account"] = account;
        return new ScriptGroupProject("扫描", "BackpackScanner", "Javascript") { JsScriptSettingsObject = settings };
    }

    private Task WriteReport(string account, int count)
    {
        var dir = Path.Combine(_root, "BackpackScanner", "record", account);
        Directory.CreateDirectory(dir);
        var time = DateTime.Now.ToString(BackpackScannerReportParser.TimestampFormat, System.Globalization.CultureInfo.InvariantCulture);
        var path = Path.Combine(dir, "扫描结果.txt");
        return File.WriteAllTextAsync(path, $"背包扫描结果\n时间：{time}   耗时：0.1s\n【抽卡资源&摩拉】1/2 种\n  摩拉 ×{count}");
    }
}
