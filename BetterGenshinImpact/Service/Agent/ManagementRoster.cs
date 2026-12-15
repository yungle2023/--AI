using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace BetterGenshinImpact.Service.Agent;

internal sealed record CenterAccount(string Uid, string? Note, string? LoginLabel, string[] Aliases,
    bool Removed = false, bool IncludeInBatch = false);
internal sealed record CenterRoster(string Version, CenterAccount[] Entries);

/// <summary>首次编辑前只读借用本机账号，之后管理中心独立保存，永不修改 Plans 下的名册。</summary>
internal sealed class ManagementRoster(PlanService plans)
{
    private static readonly object Gate = new();
    private readonly string _path = Path.Combine(plans.UserRoot, "ManagementCenter", "accounts.json");
    private sealed record Document(int Schema, CenterAccount[] Entries);

    internal CenterRoster Read()
    {
        lock (Gate)
        {
            CenterAccount[] entries;
            if (File.Exists(_path))
            {
                var doc = JsonConvert.DeserializeObject<Document>(File.ReadAllText(_path));
                if (doc is not { Schema: 1, Entries: not null })
                    throw new InvalidDataException("管理中心名册损坏或版本不支持。");
                entries = doc.Entries;
            }
            else
                entries = plans.ReadAccountDefaults().Select(x => new CenterAccount(
                    x.Uid, x.Record.Note, x.Record.SavedAccountText, x.Record.OcrAliases)).ToArray();

            if (entries.Any(x => x == null || x.Aliases == null || x.Aliases.Any(s => s == null)) ||
                entries.Select(x => PlanService.Uid(x.Uid)).Distinct().Count() != entries.Length)
                throw new InvalidDataException("管理中心名册存在无效或重复账号。");
            var version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(entries))));
            return new(version, entries);
        }
    }

    internal void Save(string version, CenterAccount input, bool add)
    {
        Change(version, entries =>
        {
            var uid = PlanService.Uid(input.Uid.Trim());
            var index = entries.FindIndex(x => x.Uid == uid);
            if (add && index >= 0)
                throw new InvalidOperationException(entries[index].Removed ? "该账号已移除，请在下方恢复。" : "该 UID 已存在。");
            if (!add && (index < 0 || entries[index].Removed)) throw Stale();
            var note = input.Note?.Trim();
            if (note is { Length: > 32 } || note?.Any(char.IsControl) == true)
                throw new InvalidOperationException("备注最多 32 个字符，不能含控制字符。");
            var login = PlanService.CleanSavedLabel(input.LoginLabel ?? "");
            var aliases = input.Aliases.Select(PlanService.CleanSavedLabel).OfType<string>()
                .DistinctBy(PlanService.SavedAccountKey).ToArray();
            if (aliases.Length > 0 && login == null) throw new InvalidOperationException("请先填写游戏登录列表中的账号显示文字。");
            var next = new CenterAccount(uid, note, login, aliases, false, input.IncludeInBatch);
            if (add) entries.Add(next);
            else entries[index] = next;
        });
    }

    internal void SetRemoved(string version, string uid, bool removed) => Change(version, entries =>
    {
        var index = entries.FindIndex(x => x.Uid == uid && x.Removed != removed);
        if (index < 0) throw Stale();
        entries[index] = entries[index] with { Removed = removed, IncludeInBatch = false };
    });

    internal void Move(string version, string uid, int offset) => Change(version, entries =>
    {
        if (offset is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(offset));
        var from = entries.FindIndex(x => x.Uid == uid && !x.Removed);
        if (from < 0) throw Stale();
        var to = from + offset;
        while (to >= 0 && to < entries.Count && entries[to].Removed) to += offset;
        if (to < 0 || to >= entries.Count) throw new InvalidOperationException("已到达列表边界。");
        (entries[from], entries[to]) = (entries[to], entries[from]);
    });

    private static InvalidOperationException Stale() => new("账号资料已变化，请刷新后重试。");

    private void Change(string version, Action<List<CenterAccount>> edit)
    {
        lock (Gate)
        {
            var current = Read();
            if (current.Version != version) throw Stale();
            var entries = current.Entries.ToList();
            edit(entries);
            Validate(entries);
            AgentRunService.WriteJsonAtomically(_path, new Document(1, entries.ToArray()));
        }
    }

    // 已移除的账号仍可能出现在游戏登录列表中，继续防止它的匹配文字被其他 UID 占用。
    private static SortedDictionary<string, PlanAccountRecord> Validate(IEnumerable<CenterAccount> entries)
    {
        var accounts = new SortedDictionary<string, PlanAccountRecord>(StringComparer.Ordinal);
        foreach (var entry in entries)
            accounts.Add(entry.Uid, new PlanAccountRecord { SavedAccountText = entry.LoginLabel, OcrAliases = entry.Aliases });
        PlanService.ValidateSavedAccountLabels(accounts);
        return accounts;
    }

    internal CenterAccount RequireActive(string uid, string version)
    {
        var current = Read();
        if (current.Version != version) throw Stale();
        return current.Entries.SingleOrDefault(x => !x.Removed && x.Uid == uid) ?? throw Stale();
    }

    internal SavedAccountTarget SwitchTarget(string uid, string version)
    {
        var current = Read();
        if (current.Version != version) throw Stale();
        var entry = current.Entries.SingleOrDefault(x => !x.Removed && x.Uid == uid) ?? throw Stale();
        if (string.IsNullOrWhiteSpace(entry.LoginLabel))
            throw new InvalidOperationException("请先在账号管理中填写游戏登录列表显示文字。");
        var accounts = Validate(current.Entries);
        return new(uid, PlanService.Labels(accounts[uid]).ToHashSet(StringComparer.Ordinal),
            accounts.Values.SelectMany(PlanService.Labels).ToHashSet(StringComparer.Ordinal),
            accounts.Keys.ToHashSet(StringComparer.Ordinal));
    }
}
