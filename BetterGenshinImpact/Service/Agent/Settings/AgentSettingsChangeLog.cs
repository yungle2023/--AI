using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.Agent;

internal sealed class SettingChangeItem
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public JToken? Before { get; set; }
    public JToken? After { get; set; }
    public bool Secret { get; set; }
    public bool HighRisk { get; set; }
    public bool Indirect { get; set; }
}

internal sealed class SettingChangeRecord
{
    public string Id { get; set; } = "";
    public DateTimeOffset Time { get; set; }
    public string Source { get; set; } = "agent";
    public long RevisionBefore { get; set; }
    public long RevisionAfter { get; set; }
    public string? UndoOf { get; set; }
    public string? CreatedReviveStatueHash { get; set; }
    public List<SettingChangeItem> Changes { get; set; } = [];
}

/// <summary>
/// AI 修改记录，只追加的 JSON Lines 文件。读取时跳过坏行。
/// </summary>
internal sealed class AgentSettingsChangeLog(string path)
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    // 窗口与每次 IPC 请求各自创建服务实例，文件读写需要跨实例串行。
    private static readonly object Gate = new();

    internal string Path { get; } = path;

    internal static string DefaultPath(string userRoot) =>
        System.IO.Path.Combine(userRoot, "settings-changes.jsonl");

    internal static string NewId() => $"chg_{DateTime.Now:yyyyMMddHHmmssfff}_{Guid.NewGuid().ToString("N")[..8]}";

    internal void Append(SettingChangeRecord record)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var line = JsonConvert.SerializeObject(record, Formatting.None);
            // 文件末行可能被外部编辑器去掉换行，也可能因中断而不完整。
            // 仅补分隔符，不改已有内容，确保下一条记录可以独立读取。
            using var file = new FileStream(Path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            if (file.Length > 0)
            {
                file.Seek(-1, SeekOrigin.End);
                if (file.ReadByte() != '\n') file.WriteByte((byte)'\n');
            }
            file.Write(Utf8NoBom.GetBytes(line + "\n"));
        }
    }

    /// <summary>读取全部记录（时间正序）。<paramref name="badLines"/> 返回被跳过的坏行数。</summary>
    internal List<SettingChangeRecord> ReadAll(out int badLines)
    {
        badLines = 0;
        var result = new List<SettingChangeRecord>();
        lock (Gate)
        {
            if (!File.Exists(Path))
            {
                return result;
            }

            foreach (var line in File.ReadAllLines(Path, Utf8NoBom))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    var record = JsonConvert.DeserializeObject<SettingChangeRecord>(line);
                    if (record is null || string.IsNullOrWhiteSpace(record.Id)
                        || record.Changes is not { Count: > 0 }
                        || record.Changes.Any(item => item is null || string.IsNullOrWhiteSpace(item.Key))
                        || record.Changes.Select(item => item.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() != record.Changes.Count)
                    {
                        badLines++;
                        continue;
                    }

                    // 兼容历史记录，即使旧版未标记密钥也不向界面和桥接回显其内容。
                    foreach (var item in record.Changes)
                    {
                        if (item.Secret || AgentSettingsCatalog.Instance.Find(item.Key)?.IsSecret == true)
                        {
                            item.Secret = true;
                            item.Before = item.After = "***";
                        }
                    }
                    result.Add(record);
                }
                catch (JsonException)
                {
                    badLines++;
                }
            }
        }

        return result;
    }

    internal static bool IsUndone(IEnumerable<SettingChangeRecord> all, string id) =>
        all.Any(record => record.UndoOf == id);

    // 历史记录不含跳过列表，按实际撤销记录中的键判断是否完整恢复。
    internal static bool IsPartialUndo(SettingChangeRecord original, SettingChangeRecord undo)
    {
        var restored = undo.Changes.Select(item => item.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return original.Changes.Any(item => !restored.Contains(item.Key));
    }
}
