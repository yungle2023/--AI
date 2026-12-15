using System;
using System.IO;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;

namespace BetterGenshinImpact.Service.Agent;

/// <summary>仅管理本窗口提交的任务。使用原生任务槽、验号和库存归档，不构造脚本配置组。</summary>
internal sealed class ManagementOperations(PlanService plans, AgentRunService runs,
    Func<(AllConfig Config, long Revision)> capture)
{
    private readonly ManagementRoster _roster = new(plans);
    internal bool Busy => runs.IsTaskBusy;
    internal string? RunId { get; private set; }
    internal AgentRunSnapshot? Current => RunId == null ? null : runs.GetRun(RunId);

    internal void Start(string action, string uid, string version)
    {
        if (Busy) throw new InvalidOperationException("已有任务正在运行，请稍后再试。");
        _roster.RequireActive(uid, version);
        if (action is "scan" or "switchScan" &&
            !File.Exists(Path.Combine(plans.UserRoot, "JsScript", BackpackScannerReportPaths.ScriptFolderName, "manifest.json")))
            throw new InvalidOperationException("未发现 BackpackScanner，请先在脚本仓库安装。");

        var (config, revision) = capture();
        SavedAccountTarget Target() => _roster.SwitchTarget(uid, version);
        var result = action switch
        {
            "verify" => runs.SubmitAccountIdentity(null, null, revision, config),
            "switch" => runs.SubmitAccountIdentity(uid, null, revision, config, Target),
            "scan" => runs.SubmitInventoryScan(uid, revision, config),
            "switchScan" => runs.SubmitSwitchAndInventoryScan(uid, revision, config, Target),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        if (!result.Success || result.Snapshot == null)
            throw new InvalidOperationException(result.ErrorMessage ?? "任务提交失败。");
        RunId = result.Snapshot.RunId;
    }

    internal async Task StopAsync()
    {
        if (RunId is { } id && runs.ActiveSnapshot?.RunId == id)
            await runs.StopRunAsync(id);
    }
}
