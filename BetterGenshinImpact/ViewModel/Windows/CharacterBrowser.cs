using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.Service.I18n;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using System.Threading.Tasks;

namespace BetterGenshinImpact.ViewModel.Windows;

public sealed record ProfileLine(string Label, string Value, string Origin);
public sealed record ProfileTile(string Name, string Meta, int Level, string Normal, string Skill, string Burst,
    string Element, Brush Accent, Brush? Portrait, ProfileLine[] Details, string? CharacterId,
    bool Recorded, string Bio, string Goal, string SourceInfo, bool Planned, int Rank, int TotalPriority)
{
    public string Initial => Name[..1];
    public bool HasGoal => Goal.Length != 0;
    public string PriorityGoal => HasGoal
        ? I18nService.Instance.Translate("目标") + "   " + Goal.Replace("   ·   ", "  ")
        : I18nService.Instance.Translate("尚未设置具体目标");
    public bool Ranked => Rank > 0;
    public bool CanMoveUp => Rank > 1;
    public bool CanMoveDown => Rank > 0 && Rank < TotalPriority;
    public bool CanPlan => CharacterId != null && !Ranked && !HasGoal;
    public bool CanFocus => CharacterId != null;
    public string PlanLabel => I18nService.Instance.Translate(Planned ? "取消意向" : "加入意向");
    public string FocusLabel => I18nService.Instance.Translate(Ranked ? "移出当前" : "加入当前养成");
    public string Badge => Ranked ? $"#{Rank}" : Planned ? I18nService.Instance.Translate("意向") : "";
    public bool Incomplete => Normal == "—" || Skill == "—" || Burst == "—";
}

public sealed partial class FactChoice(string name, string key, string text) : ObservableObject
{
    public string Name => name;
    public string Key => key;
    public string Text => text;
    [ObservableProperty] private bool _replace;
}

public sealed partial class ReviewRow(string name, string values, FactChoice[] choices) : ObservableObject
{
    public string Name => name;
    public string Values => values;
    public FactChoice[] Choices => choices;
    [ObservableProperty] private bool _include = true;
}

public sealed partial class CharacterBrowser : ObservableObject
{
    private readonly CharacterArchive _archive;
    private readonly string _root;
    private readonly CatalogPortraits _portraits;
    private readonly GoalService _goals;
    private readonly Dictionary<string, Brush> _images = new();
    private ProfileTile[] _catalog = [];
    private ProfileTile[] _targets = [];
    private CharacterFile? _doc;
    private ProfileTile[] _all = [];
    internal string? AccountId => _doc?.Uid;
    internal CharacterBrowser(PlanService plans)
    {
        _archive = new(plans);
        _root = Path.Combine(plans.UserRoot, "ManagementCenter");
        _portraits = new(plans.UserRoot);
        _goals = new(plans.UserRoot);
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(NoPriority))] private ProfileTile[] _priority = [];
    public bool NoPriority => Priority.Length == 0;
    [ObservableProperty] private int _scope;
    [ObservableProperty] private string _syncText = T("同步头像");
    [ObservableProperty] private ProfileTile[] _tiles = [];
    partial void OnScopeChanged(int value)
    {
        IncompleteOnly = false;
        Filter();
    }
    [ObservableProperty] private ProfileTile? _current;
    [ObservableProperty] private string _query = "";
    [ObservableProperty] private bool _incompleteOnly;
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private string _reviewTitle = "";
    [ObservableProperty] private string _reviewWarning = "";
    [ObservableProperty] private string _confirmation = "";
    [ObservableProperty] private bool _needsUid;
    [ObservableProperty] private bool _canImport;
    [ObservableProperty] private bool _hasPending;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Browsing))] private bool _reviewing;
    [ObservableProperty] private ReviewRow[] _reviewRows = [];
    public bool Browsing => !Reviewing;
    private static string T(string key) => I18nService.Instance.Translate(key);
    partial void OnQueryChanged(string value) => Filter();
    partial void OnIncompleteOnlyChanged(bool value) => Filter();

    internal void Bind(string? uid)
    {
        var changed = AccountId != uid;
        var selected = changed ? null : Current?.Name;
        _doc = null;
        _all = _catalog = _targets = Priority = [];
        Reviewing = HasPending = CanImport = NeedsUid = false;
        ReviewRows = [];
        Message = Confirmation = ReviewTitle = ReviewWarning = "";
        if (changed) { Query = ""; Scope = 0; IncompleteOnly = false; }
        if (uid != null)
        {
            try
            {
                var file = _archive.Read(uid);
                CharacterGoal[] goals;
                try { goals = _goals.GetSaved(uid)?.Characters.Where(g => !g.Archived).ToArray() ?? []; }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "养成目标读取失败");
                    goals = [];
                    Message = T("养成目标读取失败，仍可浏览角色资料。");
                }
                var targets = goals.ToLookup(g => CharacterCatalog.IdFor(g.Name) ?? "name:" + g.Name);
                var training = file.Training ?? TrainingSelection.Empty;
                ProfileTile Make(CharacterProfile row, bool recorded) => Tile(row, recorded, targets[row.Key], training);
                _all = file.Characters.Select(c => Make(c, true))
                    .OrderByDescending(t => t.Level).ThenBy(t => t.Name).ToArray();
                var byId = _all.Where(t => t.CharacterId != null).ToDictionary(t => t.CharacterId!);
                _catalog = CharacterCatalog.All.Select(c => byId.GetValueOrDefault(c.Id)
                        ?? Make(new(c.Name, [], c.Id), false))
                    .OrderByDescending(t => t.Recorded).ThenByDescending(t => t.Level).ThenBy(t => t.Name).ToArray();
                _targets = _all.Concat(_catalog.Where(t => !t.Recorded)).Where(t => t.Planned)
                    .OrderBy(t => t.Ranked ? t.Rank : int.MaxValue).ToArray();
                Priority = _targets.Where(t => t.Ranked).ToArray();
                if (file.Pending is { } draft) Describe(file, draft);
                _doc = file;
                CanImport = !HasPending;
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "角色档案读取失败");
                Message = T("角色档案读取失败，请检查文件后刷新。");
            }
        }
        Filter(selected);
    }

    private void Filter(string? keep = null)
    {
        keep ??= Current?.Name;
        var q = Query.Trim();
        var pool = Scope switch { 1 => _targets, 2 => _catalog, _ => _all };
        Tiles = pool.Where(t => (!IncompleteOnly || t.Recorded && t.Incomplete) &&
            (t.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || t.Element.Contains(q)
                || t.Bio.Contains(q) || t.CharacterId == q)).ToArray();
        Current = Tiles.FirstOrDefault(t => t.Name == keep) ?? Tiles.FirstOrDefault();
        Summary = Scope switch
        {
            2 => $"{T("公共图鉴")} {_catalog.Length}  ·  {T("当前显示")} {Tiles.Length}",
            1 => $"{T("养成意向")} {_targets.Length}  ·  {T("当前显示")} {Tiles.Length}",
            _ => $"{T("已收录")} {_all.Length}  ·  {T("天赋齐全")} {_all.Count(t => !t.Incomplete)}  ·  {T("当前显示")} {Tiles.Length}"
        };
        OnPropertyChanged(nameof(EmptyHint));
    }

    public string EmptyHint => _doc == null ? T("请选择有效账号") : Tiles.Length > 0 ? "" :
        Scope == 1 && _targets.Length == 0 ? T("在我的角色或公共图鉴中添加养成意向") :
        Scope == 0 && _all.Length == 0 ? T("暂无角色。可将截图发给 AI 整理，或浏览公共图鉴。") : T("没有符合筛选条件的角色");

    [RelayCommand]
    private void ToggleIntent()
    {
        if (Current is { CanPlan: true } item) UpdateTraining(item, item.Planned ? "forget" : "add");
    }

    [RelayCommand]
    private void TogglePriority(ProfileTile? item)
    {
        if (item != null) UpdateTraining(item, item.Ranked ? "defer" : "focus");
    }

    [RelayCommand]
    private void MoveEarlier(ProfileTile item) => UpdateTraining(item, "up");

    [RelayCommand]
    private void MoveLater(ProfileTile item) => UpdateTraining(item, "down");

    private void UpdateTraining(ProfileTile item, string action)
    {
        if (_doc == null || Reviewing || item.CharacterId == null ||
            !(_catalog.Any(t => ReferenceEquals(t, item)) || _all.Any(t => ReferenceEquals(t, item)))) return;
        TryChange(doc => _archive.SetTraining(doc.Uid, doc.Revision, item.CharacterId, action), false);
    }

    private ProfileTile Tile(CharacterProfile row, bool recorded, IEnumerable<CharacterGoal> goals, TrainingSelection training)
    {
        var template = CharacterCatalog.Find(row.CharacterId);
        var facts = row.Facts.ToDictionary(f => f.Key);
        string Get(string key) => facts.GetValueOrDefault(key)?.Value ?? "—";
        var element = facts.GetValueOrDefault("element")?.Value ?? template?.Element ?? "—";
        var brush = element switch
        {
            "火" => Brushes.Coral, "水" => Brushes.SkyBlue, "岩" => Brushes.Goldenrod,
            "冰" => Brushes.LightSeaGreen, "雷" => Brushes.MediumPurple, "风" => Brushes.MediumAquamarine,
            "草" => Brushes.YellowGreen, _ => Brushes.SlateGray
        };
        var meta = recorded ? $"{element}   ·   Lv.{Get("level")}   ·   {T("命座")} {Get("constellation")}"
            : $"{element}   ·   {T("本号未收录")}";
        var details = CharacterArchive.Labels.Select(kv => new ProfileLine(T(kv.Value), Get(kv.Key),
            facts.TryGetValue(kv.Key, out var f) ? $"{f.Source}  ·  {f.ImportedAt.ToLocalTime():yyyy-MM-dd HH:mm}" : T("待补充")))
            .Where(line => line.Value != "—").ToArray();
        var bio = template == null ? (row.CharacterId == CharacterCatalog.Traveler ? T("旅行者身份未区分") : T("待匹配图鉴"))
            : string.Join("   ·   ", new[] { template.Stars is int stars ? new string('★', stars) : null,
                template.Region == "未知" ? null : template.Region, template.Category }.Where(x => !string.IsNullOrEmpty(x)));
        var goal = string.Join(Environment.NewLine, goals.Select(g =>
        {
            var t = g.TrainingTarget;
            var parts = new[] { ("等级", t?.Level), ("普攻", t?.NormalAttack), ("战技", t?.ElementalSkill), ("爆发", t?.ElementalBurst) };
            var labels = parts.Where(x => x.Item2.HasValue).Select(x => $"{T(x.Item1)} {x.Item2}").ToArray();
            return labels.Length == 0 ? T("已设置材料目标") : string.Join("   ·   ", labels);
        }));
        var info = template == null ? "" : $"{T("米哈游观测枢")}  ·  ID {template.Id}";
        return new(row.Name, meta, int.TryParse(Get("level"), out var lv) ? lv : 0, Get("normal"), Get("skill"),
            Get("burst"), element, brush, Portrait(template), details, row.CharacterId, recorded, bio, goal, info,
            goal.Length > 0 || training.Intent.Contains(row.CharacterId),
            Array.IndexOf(training.Priority, row.CharacterId) + 1, training.Priority.Length);
    }

    private Brush? Portrait(CharacterTemplate? item)
    {
        if (item == null) return null;
        if (_images.TryGetValue(item.Id, out var cached)) return cached;
        if (_portraits.Read(item) is not { } bytes) return null;
        try
        {
            using var file = new MemoryStream(bytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.DecodePixelWidth = 128;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = file;
            image.EndInit();
            image.Freeze();
            var brush = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
            brush.Freeze();
            return _images[item.Id] = brush;
        }
        catch (Exception ex) { Serilog.Log.Debug(ex, "图鉴头像无法解码"); return null; }
    }

    [RelayCommand]
    private async Task SyncPortraitsAsync()
    {
        SyncText = T("同步中…");
        try
        {
            var count = await _portraits.SyncAsync();
            if (!Reviewing) Bind(AccountId);
            SyncText = $"{T("头像")} {count}/{CharacterCatalog.All.Count}";
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "公共头像更新失败");
            SyncText = T("重试同步");
        }
    }

    private void Describe(CharacterFile file, CharacterDraft draft)
    {
        HasPending = true;
        NeedsUid = draft.SourceUid == null;
        var known = file.Characters.ToDictionary(c => c.Key);
        ReviewRows = draft.Characters.Select(row =>
        {
            var old = known.GetValueOrDefault(row.Key)?.Facts.ToDictionary(f => f.Key) ?? new();
            var conflicts = new List<FactChoice>();
            var values = new List<string>();
            foreach (var f in row.Facts)
            {
                var label = T(CharacterArchive.Labels[f.Key]);
                if (!old.TryGetValue(f.Key, out var prior)) values.Add($"+ {label} {f.Value}");
                else if (prior.Value != f.Value)
                    conflicts.Add(new(row.Name, f.Key, $"{label}   {prior.Value} → {f.Value}   ({prior.Source} → {f.Source})"));
            }
            return new ReviewRow(row.Name, values.Count == 0 ? T("无新增字段") : string.Join("   ", values), conflicts.ToArray());
        }).ToArray();
        ReviewTitle = $"{draft.Source}  ·  {T("本批")} {ReviewRows.Length}  ·  {T("新增角色")} {draft.Characters.Count(c => !known.ContainsKey(c.Key))}  ·  {T("冲突")} {ReviewRows.Sum(c => c.Choices.Length)}";
        var hints = new List<string> { $"{T("目标账号")}  {file.Uid}" };
        if (draft.ReportedCount is int count) hints.Add($"{T("来源标注总数")} {count}");
        if (draft.ReportedCount < ReviewRows.Length) hints.Add(T("本批行数超过来源标注，请核对统计口径"));
        if (file.LastReportedCount is int last && last != draft.ReportedCount && draft.ReportedCount != null)
            hints.Add($"{T("与上次标注总数不同")} ({last})");
        hints.Add(NeedsUid ? T("截图未显示 UID，请核实归属后输入完整 UID。") : T("来源 UID 与账号一致"));
        ReviewWarning = string.Join("  ·  ", hints);
    }

    [RelayCommand]
    private void Review(string mode)
    {
        Reviewing = mode == "open" && HasPending;
        Confirmation = "";
        Message = "";
    }

    [RelayCommand]
    private void Import()
    {
        if (_doc == null || !CanImport) return;
        var dialog = new OpenFileDialog { Filter = "JSON (*.json)|*.json", Title = T("选择 AI 整理的角色资料") };
        var folder = Path.Combine(_root, "Imports", _doc.Uid);
        if (Directory.Exists(folder)) dialog.InitialDirectory = folder;
        var current = _doc;
        if (dialog.ShowDialog() != true || _doc != current) return;
        TryChange(doc =>
        {
            if (new FileInfo(dialog.FileName).Length > 1024000) throw new PlanException("invalid_characters", "资料过大，请分批导入。");
            _archive.Stage(doc.Uid, doc.Revision, File.ReadAllText(dialog.FileName));
        }, true);
    }

    [RelayCommand]
    private void Resolve(string action)
    {
        if (!Reviewing || !HasPending || action is not ("confirm" or "discard")) return;
        TryChange(doc =>
        {
            if (action == "discard") _archive.Discard(doc.Uid, doc.Revision);
            else _archive.Confirm(doc.Uid, doc.Revision, Confirmation.Trim(),
                ReviewRows.SelectMany(r => r.Choices).Where(f => f.Replace).Select(f => (f.Name, f.Key)).ToHashSet(),
                ReviewRows.Where(r => !r.Include).Select(r => r.Name).ToHashSet());
        }, false);
    }

    private void TryChange(Action<CharacterFile> action, bool review)
    {
        if (_doc == null) return;
        try
        {
            action(_doc);
            Bind(_doc.Uid);
            Reviewing = review && HasPending;
        }
        catch (PlanException ex) { Message = T(ex.Message); }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "角色档案更新失败");
            Message = T("更新失败，请检查文件后刷新。");
        }
    }
}
