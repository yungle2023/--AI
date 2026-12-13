using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace BetterGenshinImpact.Service.Agent;

/// <summary>
/// 把 BackpackScanner 文本报告写入按 UID 隔离的库存快照。
/// 第一期入口：读 <c>扫描结果.txt</c>（配置组跑完后落盘）。宿主当前不捕获 JS 返回值；
/// 若日后拿到 <c>scan()</c> 返回对象，可另开从 tabStatus/pages 构建快照的路径。
/// </summary>
internal sealed class InventorySnapshotIngestor
{
    private readonly InventoryStore _store;

    internal InventorySnapshotIngestor() : this(new InventoryStore())
    {
    }

    internal InventorySnapshotIngestor(InventoryStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    internal InventorySnapshotIngestor(string userRoot) : this(new InventoryStore(userRoot))
    {
    }

    internal InventorySaveResult IngestReportText(
        string uid,
        string reportText,
        string sourceVersion = "unknown",
        string? sourceHash = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uid);
        var snapshot = BackpackScannerReportParser.Parse(reportText, uid, sourceVersion, sourceHash);
        return _store.Save(snapshot);
    }

    internal InventorySaveResult IngestReportFile(
        string uid,
        string reportPath,
        string sourceVersion = "unknown",
        string? sourceHash = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reportPath);
        if (!File.Exists(reportPath))
            throw new FileNotFoundException("找不到背包扫描结果文件", reportPath);

        var text = File.ReadAllText(reportPath);
        return IngestReportText(uid, text, sourceVersion, sourceHash);
    }
    internal (InventorySnapshot Snapshot, InventorySaveResult Save) IngestVerifiedReport(
        string uid, InventoryReportFile report, DateTimeOffset verifiedAt, CancellationToken ct = default,
        bool hasNewReportContent = false, string? sourceVersion = null)
    {
        var snapshot = BackpackScannerReportParser.Parse(report.Text, PlanService.Uid(uid),
            string.IsNullOrWhiteSpace(sourceVersion) ? "unknown" : sourceVersion.Trim(), report.Hash);
        // The script records the local start time at second precision.
        var earliest = verifiedAt.AddTicks(-(verifiedAt.Ticks % TimeSpan.TicksPerSecond));
        // Tolerate file-clock skew only when this managed execution changed the report content.
        var fileTimeLimit = hasNewReportContent ? report.ModifiedAt.AddMilliseconds(100) : report.ModifiedAt;
        if (fileTimeLimit < verifiedAt ||
            !DateTimeOffset.TryParseExact(snapshot.ScannedAt, BackpackScannerReportParser.TimestampFormat,
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var startedAt) ||
            startedAt < earliest || startedAt > fileTimeLimit)
            throw new PlanException("stale_inventory_report", "扫描报告的时间与本次验号不符，请重新扫描。");

        return (snapshot, _store.Save(snapshot, ct));
    }
}

internal sealed record InventoryReportFile(string Text, string Hash, DateTimeOffset ModifiedAt)
{
    internal static InventoryReportFile? Read(string path)
    {
        if (!File.Exists(path)) return null;
        var before = File.GetLastWriteTimeUtc(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var bytes = new MemoryStream();
        file.CopyTo(bytes);
        if (File.GetLastWriteTimeUtc(path) != before)
            throw new PlanException("inventory_report_changed", "扫描报告在读取期间被改写，请重新扫描。");
        var data = bytes.ToArray();
        return new(Encoding.UTF8.GetString(data).TrimStart('\uFEFF'),
            Convert.ToHexString(SHA256.HashData(data)), before);
    }

    internal bool Matches(InventoryReportFile? other) =>
        other is not null && ModifiedAt == other.ModifiedAt && Hash == other.Hash;
}
