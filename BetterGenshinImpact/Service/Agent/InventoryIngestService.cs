using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace BetterGenshinImpact.Service.Agent;

/// <summary>
/// 将已落盘的 BackpackScanner 文本报告按<strong>当前最近一次 Agent 成功核验</strong>的 observedUid 写入库存快照。
/// <para>
/// runId 必须是「最近一次成功的 verify_account / switch_account」；其后若还有成功切号或更新的核验，旧 runId 会被拒绝。
/// Agent 无法观测游戏内手动切号；该限制会写在返回的 AttributionNote 中。
/// </para>
/// 不启动游戏、不调用扫描脚本；缺少核验 UID 或结果文件时拒绝，不猜测、不编造。
/// </summary>
internal sealed class InventoryIngestService
{
    internal const string AttributionNoteText =
        "LatestIdentityRunAccepted=true 只表示 runId 通过了「Agent 最近一次成功验号/切号」校验，不表示已绑定扫描瞬间的游戏账号；无法检测游戏内手动切号。旧 runId 会被拒绝。";

    private readonly InventorySnapshotIngestor _ingestor;
    private readonly Func<string, AgentRunSnapshot?> _getRun;
    private readonly Func<IEnumerable<AgentRunSnapshot>> _listRuns;
    private readonly Func<string> _scriptRoot;

    internal InventoryIngestService(
        InventorySnapshotIngestor ingestor,
        Func<string, AgentRunSnapshot?> getRun,
        Func<IEnumerable<AgentRunSnapshot>> listRuns,
        Func<string>? scriptRoot = null)
    {
        _ingestor = ingestor ?? throw new ArgumentNullException(nameof(ingestor));
        _getRun = getRun ?? throw new ArgumentNullException(nameof(getRun));
        _listRuns = listRuns ?? throw new ArgumentNullException(nameof(listRuns));
        _scriptRoot = scriptRoot ?? (() => BetterGenshinImpact.Core.Config.Global.ScriptPath());
    }

    internal InventoryIngestService(
        string userRoot,
        Func<string, AgentRunSnapshot?> getRun,
        Func<IEnumerable<AgentRunSnapshot>> listRuns,
        Func<string>? scriptRoot = null)
        : this(new InventorySnapshotIngestor(userRoot), getRun, listRuns, scriptRoot)
    {
    }

    /// <param name="runId">必须是最近一次成功的 verify_account / switch_account，且带 observedUid。</param>
    /// <param name="accountName">BackpackScanner 设置里的「账户名称」，只用于定位 record 子目录，不是 UID。</param>
    /// <param name="reportPath">可选；若提供则必须落在 BackpackScanner/record 之下。</param>
    internal InventoryIngestReport Ingest(
        string runId,
        string? accountName = null,
        string? reportPath = null)
    {
        if (string.IsNullOrWhiteSpace(runId))
            return Fail("invalid_argument", "runId 不能为空。");

        var run = _getRun(runId.Trim());
        if (run is null)
            return Fail("run_not_found", $"找不到运行记录：{runId.Trim()}");

        if (!string.Equals(run.State, AgentRunStates.Succeeded, StringComparison.Ordinal))
            return Fail("uid_not_verified",
                $"运行 {run.RunId} 状态为 {run.State}，尚未成功核验 UID，拒绝写入库存。");

        if (!IsIdentityBindingRun(run))
            return Fail("uid_not_verified",
                $"运行 {run.RunId} 的 taskId 为 {run.TaskId}，库存入库只接受 verify_account / switch_account 的成功核验。");

        var uid = run.ObservedUid?.Trim();
        if (string.IsNullOrWhiteSpace(uid))
            return Fail("uid_not_verified",
                $"运行 {run.RunId} 没有 observedUid，请先成功完成 verify_account 或 switch_account。");

        var freshness = EvaluateFreshness(run);
        if (freshness is not null)
            return freshness;

        string path;
        try
        {
            path = ResolveReportPath(accountName, reportPath);
        }
        catch (PlanException ex)
        {
            return Fail(ex.Code, ex.Message);
        }

        InventorySnapshot snapshot;
        InventorySaveResult save;
        try
        {
            var report = InventoryReportFile.Read(path);
            if (report is null)
                return Fail("report_not_found", $"未找到背包扫描结果文件：{path}。请先在本机跑完 BackpackScanner。");
            freshness = EvaluateFreshness(run);
            if (freshness is not null) return freshness;
            (snapshot, save) = _ingestor.IngestVerifiedReport(uid, report, BindingTime(run));
        }
        catch (PlanException ex)
        {
            return Fail(ex.Code, ex.Message);
        }

        return new InventoryIngestReport
        {
            Success = true,
            Uid = uid,
            RunId = run.RunId,
            ReportPath = path,
            AccountName = accountName ?? BackpackScannerReportPaths.DefaultAccountName,
            CurrentReplaced = save.CurrentReplaced,
            CurrentPath = save.CurrentPath,
            AttemptPath = save.AttemptPath,
            Integrity = ToIntegrityString(snapshot.Integrity),
            ItemCount = snapshot.Items.Count,
            ScannedAt = snapshot.ScannedAt,
            ConfirmedCount = CountState(snapshot, InventoryItemState.Confirmed),
            ConfirmedAbsentCount = CountState(snapshot, InventoryItemState.ConfirmedAbsent),
            UnknownCount = CountState(snapshot, InventoryItemState.Unknown),
            LatestIdentityRunAccepted = true,
            AttributionNote = AttributionNoteText
        };
    }

    private InventoryIngestReport? EvaluateFreshness(AgentRunSnapshot candidate)
    {
        var known = _listRuns()?.ToArray() ?? Array.Empty<AgentRunSnapshot>();
        // 确保候选本身也在集合里（单测可能只塞字典）。
        if (known.All(r => !string.Equals(r.RunId, candidate.RunId, StringComparison.Ordinal)))
        {
            known = known.Append(candidate).ToArray();
        }

        var succeededIdentity = known
            .Where(IsSucceededIdentityBinding)
            .OrderByDescending(BindingTime)
            .ThenByDescending(r => r.RunId, StringComparer.Ordinal)
            .ToArray();

        if (succeededIdentity.Length == 0)
            return Fail("uid_not_verified", "没有可用的成功验号/切号记录。");

        var latest = succeededIdentity[0];
        if (!string.Equals(latest.RunId, candidate.RunId, StringComparison.Ordinal))
        {
            return Fail("stale_uid_verification",
                $"runId {candidate.RunId} 不是最近一次成功核验。最近一次为 {latest.RunId}" +
                $"（taskId={latest.TaskId}, observedUid={latest.ObservedUid}）。" +
                "核验之后可能已切号或 UID 已更新，拒绝用旧 UID 归档扫描结果。请先 verify_account/switch_account，再用其 runId。");
        }

        // 显式：最近一次之后不应再有成功切号（在「最近一次」定义下已不可能；保留给不同 UID 的边界说明）。
        var laterSwitch = known.FirstOrDefault(r =>
            string.Equals(r.TaskId, "switch_account", StringComparison.Ordinal) &&
            string.Equals(r.State, AgentRunStates.Succeeded, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(r.ObservedUid) &&
            BindingTime(r) > BindingTime(candidate));
        if (laterSwitch is not null)
        {
            return Fail("stale_uid_verification",
                $"核验 {candidate.RunId} 之后存在成功切号 {laterSwitch.RunId}（observedUid={laterSwitch.ObservedUid}），拒绝入库。");
        }

        return null;
    }

    internal static bool IsIdentityBindingRun(AgentRunSnapshot run) =>
        string.Equals(run.TaskId, "verify_account", StringComparison.Ordinal) ||
        string.Equals(run.TaskId, "switch_account", StringComparison.Ordinal);

    private static bool IsSucceededIdentityBinding(AgentRunSnapshot run) =>
        IsIdentityBindingRun(run) &&
        string.Equals(run.State, AgentRunStates.Succeeded, StringComparison.Ordinal) &&
        !string.IsNullOrWhiteSpace(run.ObservedUid);

    private static DateTimeOffset BindingTime(AgentRunSnapshot run) =>
        run.EndedAt ?? run.CreatedAt;

    private string ResolveReportPath(string? accountName, string? reportPath)
    {
        var scriptRoot = _scriptRoot();
        if (string.IsNullOrWhiteSpace(reportPath))
            return BackpackScannerReportPaths.ResolveResultPath(scriptRoot, accountName);

        var full = Path.GetFullPath(reportPath.Trim());
        var recordRoot = Path.GetFullPath(
            Path.Combine(scriptRoot, BackpackScannerReportPaths.ScriptFolderName, "record"));
        var rootPrefix = recordRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                         + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(full), BackpackScannerReportPaths.ResultFileName, StringComparison.Ordinal))
        {
            throw new PlanException("invalid_report_path",
                "reportPath 必须位于 User\\JsScript\\BackpackScanner\\record\\ 之下。");
        }

        return full;
    }

    private static int CountState(InventorySnapshot snapshot, InventoryItemState state)
    {
        var n = 0;
        foreach (var item in snapshot.Items)
            if (item.State == state) n++;
        return n;
    }

    private static string ToIntegrityString(InventoryReportIntegrity value) => value switch
    {
        InventoryReportIntegrity.Usable => "usable",
        InventoryReportIntegrity.Incomplete => "incomplete",
        _ => "coverage_unknown"
    };

    private static InventoryIngestReport Fail(string code, string message) => new()
    {
        Success = false,
        ErrorCode = code,
        ErrorMessage = message,
        LatestIdentityRunAccepted = false,
        AttributionNote = AttributionNoteText
    };
}

internal sealed class InventoryIngestReport
{
    public bool Success { get; init; }
    public string? Uid { get; init; }
    public string? RunId { get; init; }
    public string? ReportPath { get; init; }
    public string? AccountName { get; init; }
    public bool CurrentReplaced { get; init; }
    public string? CurrentPath { get; init; }
    public string? AttemptPath { get; init; }
    public string? Integrity { get; init; }
    public int? ItemCount { get; init; }
    public string? ScannedAt { get; init; }
    public int? ConfirmedCount { get; init; }
    public int? ConfirmedAbsentCount { get; init; }
    public int? UnknownCount { get; init; }
    /// <summary>runId 是否为 Agent 记录中最近一次成功验号/切号；true 不表示扫描时仍是该 UID。</summary>
    public bool? LatestIdentityRunAccepted { get; init; }
    public string? AttributionNote { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}
