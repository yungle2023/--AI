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
}

internal sealed class SettingChangeRecord
{
    public string Id { get; set; } = "";
    public DateTimeOffset Time { get; set; }
    public string Source { get; set; } = "agent";
    public long RevisionBefore { get; set; }
    public long RevisionAfter { get; set; }
    public string? UndoOf { get; set; }
    public List<SettingChangeItem> Changes { get; set; } = [];
}

/// <summary>
/// AI 修改记录，只追加的 JSON Lines 文件。读取时跳过坏行。
/// </summary>
internal sealed class AgentSettingsChangeLog(string path)
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private readonly object _locker = new();

    internal string Path { get; } = path;

    internal static string DefaultPath(string userRoot) =>
        System.IO.Path.Combine(userRoot, "ManagementCenter", "settings-changes.jsonl");

    internal static string NewId() => $"chg_{DateTime.Now:yyyyMMddHHmmssfff}_{Guid.NewGuid().ToString("N")[..8]}";

    internal void Append(SettingChangeRecord record)
    {
        lock (_locker)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var line = JsonConvert.SerializeObject(record, Formatting.None);
            File.AppendAllText(Path, line + "\n", Utf8NoBom);
        }
    }

    /// <summary>读取全部记录（时间正序）。<paramref name="badLines"/> 返回被跳过的坏行数。</summary>
    internal List<SettingChangeRecord> ReadAll(out int badLines)
    {
        badLines = 0;
        var result = new List<SettingChangeRecord>();
        lock (_locker)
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
                    if (record is null || string.IsNullOrEmpty(record.Id))
                    {
                        badLines++;
                        continue;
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
}
