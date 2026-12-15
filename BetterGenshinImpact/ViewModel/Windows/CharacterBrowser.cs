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
using Newtonsoft.Json;

namespace BetterGenshinImpact.ViewModel.Windows;

public sealed record ProfileLine(string Label, string Value, string Origin);
public sealed record ProfileTile(string Name, string Meta, int Level, string Normal, string Skill, string Burst,
    string Element, Brush Accent, Brush? Portrait, ProfileLine[] Details)
{
    public string Initial => Name[..1];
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
    private readonly string _portraitDir;
    private CharacterFile? _doc;
    private ProfileTile[] _all = [];
    internal string? AccountId => _doc?.Uid;
    internal CharacterBrowser(PlanService plans)
    {
        _archive = new(plans);
        _root = Path.Combine(plans.UserRoot, "ManagementCenter");
        _portraitDir = Path.Combine(_root, "Portraits");
    }

    [ObservableProperty] private ProfileTile[] _tiles = [];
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
        _all = [];
        Reviewing = HasPending = CanImport = NeedsUid = false;
        ReviewRows = [];
        Message = Confirmation = ReviewTitle = ReviewWarning = "";
        if (changed) { Query = ""; IncompleteOnly = false; }
        if (uid != null)
        {
            try
            {
                var file = _archive.Read(uid);
                var sheet = LoadSheet(uid);
                _all = file.Characters.Select(row => Tile(row, sheet.GetValueOrDefault(row.Name)))
                    .OrderByDescending(t => t.Level).ThenBy(t => t.Name).ToArray();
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
        Tiles = _all.Where(t => (!IncompleteOnly || t.Incomplete) &&
            (t.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || t.Element.Contains(q))).ToArray();
        Current = Tiles.FirstOrDefault(t => t.Name == keep) ?? Tiles.FirstOrDefault();
        Summary = $"{T("已收录")} {_all.Length}  ·  {T("天赋齐全")} {_all.Count(t => !t.Incomplete)}  ·  {T("当前显示")} {Tiles.Length}";
        OnPropertyChanged(nameof(EmptyHint));
    }

    public string EmptyHint => _doc == null ? T("请选择有效账号") : _all.Length == 0
        ? T("暂无角色。可将截图发给 AI 整理，或导入角色资料文件。") : Tiles.Length == 0 ? T("没有符合筛选条件的角色") : "";

    private ProfileTile Tile(CharacterProfile row, Brush? fallback)
    {
        var facts = row.Facts.ToDictionary(f => f.Key);
        string Get(string key) => facts.GetValueOrDefault(key)?.Value ?? "—";
        var element = Get("element");
        var brush = element switch
        {
            "火" => Brushes.Coral, "水" => Brushes.SkyBlue, "岩" => Brushes.Goldenrod,
            "冰" => Brushes.LightSeaGreen, "雷" => Brushes.MediumPurple, "风" => Brushes.MediumAquamarine,
            "草" => Brushes.YellowGreen, _ => Brushes.SlateGray
        };
        var meta = $"{element}   ·   Lv.{Get("level")}   ·   {T("命座")} {Get("constellation")}";
        var details = CharacterArchive.Labels.Select(kv => new ProfileLine(T(kv.Value), Get(kv.Key),
            facts.TryGetValue(kv.Key, out var f) ? $"{f.Source}  ·  {f.ImportedAt.ToLocalTime():yyyy-MM-dd HH:mm}" : T("待补充"))).ToArray();
        return new(row.Name, meta, int.TryParse(Get("level"), out var lv) ? lv : 0, Get("normal"), Get("skill"),
            Get("burst"), element, brush, Portrait(row.Name) ?? fallback, details);
    }

    // 可选的本地头像图集。仅从当前 UID 下的固定文件取图，外部 AI 无法指定路径。
    private Dictionary<string, Brush> LoadSheet(string uid)
    {
        var dir = Path.Combine(_portraitDir, uid);
        var layout = Path.Combine(dir, "sheet.json");
        var result = new Dictionary<string, Brush>();
        if (!File.Exists(layout)) return result;
        try
        {
            var cells = JsonConvert.DeserializeObject<Dictionary<string, double[]>>(File.ReadAllText(layout));
            if (cells == null) return result;
            using var stream = File.OpenRead(Path.Combine(dir, "sheet.jpg"));
            var image = new BitmapImage();
            image.BeginInit();
            image.DecodePixelWidth = 720;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            foreach (var (name, cell) in cells)
            {
                if (cell is not [var x, var y, var w, var h] || cell.Any(n => !double.IsFinite(n)) ||
                    x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > 1 || y + h > 1) continue;
                var brush = new ImageBrush(image) { Viewbox = new System.Windows.Rect(x, y, w, h) };
                brush.Freeze();
                result[name] = brush;
            }
        }
        catch (Exception ex) { Serilog.Log.Debug(ex, "跳过无法读取的本地头像图集"); }
        return result;
    }

    private Brush? Portrait(string name)
    {
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        var path = Path.Combine(_portraitDir, name + ".png");
        if (!File.Exists(path)) return null;
        try
        {
            using var file = File.OpenRead(path);
            var image = new BitmapImage();
            image.BeginInit();
            image.DecodePixelWidth = 120;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = file;
            image.EndInit();
            image.Freeze();
            return new ImageBrush(image) { Stretch = Stretch.UniformToFill };
        }
        catch (Exception ex) { Serilog.Log.Debug(ex, "跳过无法读取的本地头像"); return null; }
    }

    private void Describe(CharacterFile file, CharacterDraft draft)
    {
        HasPending = true;
        NeedsUid = draft.SourceUid == null;
        var known = file.Characters.ToDictionary(c => c.Name);
        ReviewRows = draft.Characters.Select(row =>
        {
            var old = known.GetValueOrDefault(row.Name)?.Facts.ToDictionary(f => f.Key) ?? new();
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
        ReviewTitle = $"{draft.Source}  ·  {T("本批")} {ReviewRows.Length}  ·  {T("新增角色")} {ReviewRows.Count(c => !known.ContainsKey(c.Name))}  ·  {T("冲突")} {ReviewRows.Sum(c => c.Choices.Length)}";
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
