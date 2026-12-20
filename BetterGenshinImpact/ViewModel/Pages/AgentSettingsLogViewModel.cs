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

namespace BetterGenshinImpact.ViewModel.Pages;

public sealed record AgentSettingsChangeField(
    string Key,
    string Label,
    string BeforeText,
    string AfterText,
    bool Secret,
    bool HighRisk,
    bool Indirect)
{
    public string Line => $"{Label}（{Key}）　{BeforeText} → {AfterText}";
    public string Badge => string.Join(" · ", new[]
    {
        HighRisk ? I18nService.Instance.Translate("高风险") : "",
        Secret ? I18nService.Instance.Translate("密钥") : "",
        Indirect ? I18nService.Instance.Translate("联动") : ""
    }.Where(text => text.Length > 0));
    public bool HasBadge => !string.IsNullOrEmpty(Badge);
}

public sealed partial class AgentSettingsChangeEntry(
    string id,
    string timeText,
    string sourceText,
    string summary,
    bool hasHighRisk,
    bool undone,
    bool partialUndo,
    bool canUndo,
    AgentSettingsChangeField[] fields) : ObservableObject
{
    public string Id { get; } = id;
    public string TimeText { get; } = timeText;
    public string SourceText { get; } = sourceText;
    public string Summary { get; } = summary;
    public bool HasHighRisk { get; } = hasHighRisk;
    public bool Undone { get; } = undone;
    public bool CanUndo { get; } = canUndo;
    public AgentSettingsChangeField[] Fields { get; } = fields;
    public string UndoButtonText => !Undone
        ? I18nService.Instance.Translate("撤销此次修改")
        : I18nService.Instance.Translate(partialUndo ? "部分撤销" : "已撤销");
    public string ExpandButtonText => Expanded
        ? I18nService.Instance.Translate("收起")
        : I18nService.Instance.Translate("展开明细");

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ExpandButtonText))]
    private bool _expanded;
}

/// <summary>
/// 「连接 AI」页内置的「AI 设置修改记录」子视图模型：读取 User/settings-changes.jsonl，支持展开查看明细与一键撤销。
/// </summary>
public sealed partial class AgentSettingsLogViewModel(
    Func<string> getUserRoot,
    Func<ConfigService?>? getConfig = null,
    Action<string>? reportStatus = null) : ObservableObject
{
    private static string T(string key) => I18nService.Instance.Translate(key);

    private AgentSettingsChangeLog CreateLog() => new(AgentSettingsChangeLog.DefaultPath(getUserRoot()));

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasEntries), nameof(IsEmpty))]
    private AgentSettingsChangeEntry[] _entries = [];

    [ObservableProperty] private string _emptyMessage = T("暂无 AI 设置修改记录");
    [ObservableProperty] private string _badLineNotice = "";
    [ObservableProperty] private string _statusText = "";

    public bool HasEntries => Entries.Length > 0;
    public bool IsEmpty => Entries.Length == 0;

    [RelayCommand]
    public void Reload()
    {
        var all = CreateLog().ReadAll(out var badLines);
        BadLineNotice = badLines > 0
            ? string.Format(T("已跳过 {0} 行损坏的修改记录。"), badLines)
            : "";

        var hasConfig = getConfig?.Invoke() is not null;
        var undoById = all.Where(r => r.UndoOf != null).ToLookup(r => r.UndoOf!);
        var list = new List<AgentSettingsChangeEntry>(all.Count);
        foreach (var record in all.AsEnumerable().Reverse())
        {
            var undo = undoById[record.Id].LastOrDefault();
            var undone = undo != null;
            var hasHighRisk = record.Changes.Any(c => c.HighRisk);
            var hasUndoable = record.Changes.Any(c => !c.Secret);
            var canUndo = hasConfig && !undone && hasUndoable && record.Source == "agent";
            var sourceText = record.Source == "player_undo" ? T("玩家撤销") : T("AI 修改");
            var summary = string.Format(T("共修改 {0} 项"), record.Changes.Count);
            if (!string.IsNullOrEmpty(record.UndoOf))
            {
                summary += $"  ·  {T("撤销")} {record.UndoOf}";
            }

            var fields = record.Changes.Select(c => new AgentSettingsChangeField(
                c.Key,
                string.IsNullOrWhiteSpace(c.Label) ? c.Key : c.Label,
                FormatToken(c.Before),
                FormatToken(c.After),
                c.Secret,
                c.HighRisk,
                c.Indirect)).ToArray();

            list.Add(new AgentSettingsChangeEntry(
                record.Id,
                record.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                sourceText,
                summary,
                hasHighRisk,
                undone,
                undo != null && AgentSettingsChangeLog.IsPartialUndo(record, undo),
                canUndo,
                fields));
        }

        Entries = list.ToArray();
        EmptyMessage = Entries.Length == 0 ? T("暂无 AI 设置修改记录") : "";
    }

    [RelayCommand]
    private void ToggleExpand(AgentSettingsChangeEntry? entry)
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
            PublishStatus(T("当前页面未连接配置服务，无法撤销。"));
            return;
        }

        var service = new AgentSettingsService(config, CreateLog());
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

            PublishStatus(message);
            return;
        }

        var restoredCount = (outcome.Data["changes"] as JArray)?.Count(c => (bool?)c["changed"] == true) ?? 0;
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

        if (outcome.Data.Value<string>("logWarning") is { Length: > 0 } warning)
        {
            status += $" {warning}";
        }

        PublishStatus(status);
    }

    private void PublishStatus(string text)
    {
        StatusText = text;
        reportStatus?.Invoke(text);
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

        if (token.Type == JTokenType.Boolean)
        {
            return token.Value<bool>() ? T("开启") : T("关闭");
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
