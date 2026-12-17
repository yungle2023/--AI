using System;
using System.Collections.Generic;
using System.Linq;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.Service.I18n;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.ViewModel.Windows;

public sealed record SettingsChangeField(
    string Key,
    string Label,
    string BeforeText,
    string AfterText,
    bool Secret,
    bool HighRisk)
{
    public string Line => $"{Label}（{Key}）：{BeforeText} → {AfterText}";
    public string Badge => HighRisk ? I18nService.Instance.Translate("高风险")
        : Secret ? I18nService.Instance.Translate("密钥") : "";
    public bool HasBadge => !string.IsNullOrEmpty(Badge);
}

public sealed partial class SettingsChangeEntry(
    string id,
    string timeText,
    string sourceText,
    string summary,
    bool hasHighRisk,
    bool undone,
    bool canUndo,
    SettingsChangeField[] fields) : ObservableObject
{
    public string Id { get; } = id;
    public string TimeText { get; } = timeText;
    public string SourceText { get; } = sourceText;
    public string Summary { get; } = summary;
    public bool HasHighRisk { get; } = hasHighRisk;
    public bool Undone { get; } = undone;
    public bool CanUndo { get; } = canUndo;
    public SettingsChangeField[] Fields { get; } = fields;
    public string UndoButtonText => Undone
        ? I18nService.Instance.Translate("已撤销")
        : I18nService.Instance.Translate("撤销此次修改");
    public string ExpandButtonText => Expanded
        ? I18nService.Instance.Translate("收起")
        : I18nService.Instance.Translate("展开明细");

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ExpandButtonText))]
    private bool _expanded;
}

/// <summary>
/// 管理中心「AI 修改记录」页子视图模型：读取 settings-changes.jsonl，支持展开查看明细和一键撤销。
/// </summary>
public sealed partial class SettingsChangeLog(
    PlanService plans,
    Func<ConfigService?>? getConfig = null,
    Action<string>? reportStatus = null) : ObservableObject
{
    private static string T(string key) => I18nService.Instance.Translate(key);
    private readonly AgentSettingsChangeLog _log = new(AgentSettingsChangeLog.DefaultPath(plans.UserRoot));

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasEntries), nameof(IsEmpty))]
    private SettingsChangeEntry[] _entries = [];

    [ObservableProperty] private string _emptyMessage = T("暂无 AI 设置修改记录");
    [ObservableProperty] private string _badLineNotice = "";

    public bool HasEntries => Entries.Length > 0;
    public bool IsEmpty => Entries.Length == 0;

    internal void Reload()
    {
        var all = _log.ReadAll(out var badLines);
        BadLineNotice = badLines > 0
            ? string.Format(T("已跳过 {0} 行损坏的修改记录。"), badLines)
            : "";

        var hasConfig = getConfig?.Invoke() is not null;
        var list = new List<SettingsChangeEntry>(all.Count);
        foreach (var record in all.AsEnumerable().Reverse())
        {
            var undone = AgentSettingsChangeLog.IsUndone(all, record.Id);
            var hasHighRisk = record.Changes.Any(c => c.HighRisk);
            var hasUndoable = record.Changes.Any(c => !c.Secret);
            var canUndo = hasConfig && !undone && hasUndoable && record.Source == "agent";
            var sourceText = record.Source == "player_undo" ? T("玩家撤销") : T("AI 修改");
            var summary = string.Format(T("共修改 {0} 项"), record.Changes.Count);
            if (!string.IsNullOrEmpty(record.UndoOf))
            {
                summary += $"  ·  {T("撤销")} {record.UndoOf}";
            }

            var fields = record.Changes.Select(c => new SettingsChangeField(
                c.Key,
                string.IsNullOrWhiteSpace(c.Label) ? c.Key : c.Label,
                FormatToken(c.Before),
                FormatToken(c.After),
                c.Secret,
                c.HighRisk)).ToArray();

            list.Add(new SettingsChangeEntry(
                record.Id,
                record.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                sourceText,
                summary,
                hasHighRisk,
                undone,
                canUndo,
                fields));
        }

        Entries = list.ToArray();
        EmptyMessage = Entries.Length == 0 ? T("暂无 AI 设置修改记录") : "";
    }

    [RelayCommand]
    private void ToggleExpand(SettingsChangeEntry? entry)
    {
        if (entry is not null)
        {
            entry.Expanded = !entry.Expanded;
        }
    }

    [RelayCommand]
    private void Undo(string? changeId)
    {
        if (string.IsNullOrWhiteSpace(changeId))
        {
            return;
        }

        var config = getConfig?.Invoke();
        if (config is null)
        {
            reportStatus?.Invoke(T("当前窗口未连接配置服务，无法撤销。"));
            return;
        }

        var service = new AgentSettingsService(config, _log);
        var outcome = service.Undo(changeId);
        Reload();

        if (!outcome.Success)
        {
            var skipped = FormatSkipped(outcome.Data["skipped"] as JArray);
            var message = outcome.ErrorMessage ?? T("撤销失败。");
            if (!string.IsNullOrEmpty(skipped))
            {
                message = $"{message}（{skipped}）";
            }

            reportStatus?.Invoke(message);
            return;
        }

        var restoredCount = (outcome.Data["changes"] as JArray)?.Count ?? 0;
        var skippedText = FormatSkipped(outcome.Data["skipped"] as JArray);
        var status = string.Format(T("已撤销 {0} 项设置。"), restoredCount);
        if (!string.IsNullOrEmpty(skippedText))
        {
            status += $" {T("已跳过：")}{skippedText}";
        }

        if (outcome.Data.Value<bool?>("restartRequired") == true)
        {
            status += $" {T("部分高风险项可能需要重启后生效。")}";
        }

        reportStatus?.Invoke(status);
    }

    private static string FormatSkipped(JArray? skipped)
    {
        if (skipped is null || skipped.Count == 0)
        {
            return "";
        }

        return string.Join("；", skipped.Select(item =>
            $"{item.Value<string>("key")}({item.Value<string>("reason")})"));
    }

    private static string FormatToken(JToken? token)
    {
        if (token is null || token.Type == JTokenType.Null)
        {
            return "null";
        }

        if (token.Type == JTokenType.String)
        {
            var text = token.Value<string>() ?? "";
            return text.Length == 0 ? "\"\"" : text;
        }

        var json = token.ToString(Formatting.None);
        return json.Length > 120 ? json[..117] + "..." : json;
    }
}
