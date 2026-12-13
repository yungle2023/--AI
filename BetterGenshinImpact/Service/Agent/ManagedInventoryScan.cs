using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Script.Group;

namespace BetterGenshinImpact.Service.Agent;

internal sealed class ManagedInventoryScan(
    InventorySnapshotIngestor ingestor,
    Func<string, CancellationToken, Task> verifyMainUi,
    string scriptRoot,
    Func<Func<InventorySaveResult>, CancellationToken, InventorySaveResult>? commit = null)
{
    internal static bool IsScanner(ScriptGroupProject project) =>
        project.Type == "Javascript" &&
        string.Equals(project.FolderName, BackpackScannerReportPaths.ScriptFolderName, StringComparison.OrdinalIgnoreCase);

    internal async Task<InventorySaveResult> RunAsync(string uid, ScriptGroupProject project,
        Func<CancellationToken, Task> execute, CancellationToken ct)
    {
        await verifyMainUi(uid, ct);
        var verifiedAt = DateTimeOffset.Now;
        var settings = (IDictionary<string, object?>?)project.JsScriptSettingsObject;
        string? accountName = null;
        if (settings is not null && settings.TryGetValue("account", out var account) && account is not null)
            accountName = Convert.ToString(account, System.Globalization.CultureInfo.InvariantCulture);
        var path = BackpackScannerReportPaths.ResolveResultPath(scriptRoot, accountName);
        var version = project.Project?.Manifest.Version;
        var baseline = InventoryReportFile.Read(path);

        await execute(ct);
        ct.ThrowIfCancellationRequested();
        var report = InventoryReportFile.Read(path);
        await verifyMainUi(uid, ct);
        ct.ThrowIfCancellationRequested();
        if (report is null || report.Matches(baseline))
            throw new AgentTaskFailureException("inventory_report_unchanged", "本次扫描未产出新报告。");
        try
        {
            InventorySaveResult Save() => ingestor.IngestVerifiedReport(uid, report, verifiedAt, ct,
                hasNewReportContent: report.Hash != baseline?.Hash, sourceVersion: version).Save;
            var result = commit is null ? Save() : commit(Save, ct);
            if (result.AttemptPath is not null || result.CurrentPath is null)
                throw new AgentTaskFailureException("inventory_incomplete", "本次库存报告不完整，已保留为最近尝试。");
            return result;
        }
        catch (PlanException ex)
        {
            throw new AgentTaskFailureException(ex.Code, ex.Message);
        }
    }
}
