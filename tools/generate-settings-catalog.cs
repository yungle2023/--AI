// 生成 AI 设置目录所需的说明文本：从源码注释和 XAML 页面提取标签、页面与说明。
// 运行（需要 .NET 10 SDK 的单文件模式）：dotnet run tools/generate-settings-catalog.cs
// 输出 BetterGenshinImpact/Service/Agent/Settings/settings-catalog.json，需提交进仓库。
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

var toolsDir = AppContext.BaseDirectory;
var repo = FindRepoRoot(Directory.GetCurrentDirectory());
var root = Path.Combine(repo, "BetterGenshinImpact");
var output = args.Length > 0 ? args[0] : Path.Combine(root, "Service", "Agent", "Settings", "settings-catalog.json");
var utf8 = new UTF8Encoding(false);

static string FindRepoRoot(string start)
{
    var dir = new DirectoryInfo(start);
    while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BetterGenshinImpact.sln"))) dir = dir.Parent;
    return dir?.FullName ?? throw new InvalidOperationException("请在项目源码目录内运行。");
}

static bool Excluded(string path) => path.Contains(@"\obj\") || path.Contains(@"\bin\") || path.Contains("/obj/") || path.Contains("/bin/");

static string CleanI18n(string? text)
{
    if (string.IsNullOrWhiteSpace(text)) return "";
    var t = text.Trim();
    var m = Regex.Match(t, @"^\{i18n:T\s+(.*)\}$", RegexOptions.Singleline);
    if (m.Success) return m.Groups[1].Value.Trim();
    if (t.StartsWith('{') && t.EndsWith('}')) return "";
    return t;
}

// ---------- docs ----------
var docs = new SortedDictionary<string, string>(StringComparer.Ordinal);
var propPrivate = new Regex(@"^(?:\[[^\]]*\]\s*)*(?:public|private|internal|protected)\s+[\w<>\[\]\?,\.\s]+?\s+_(\w+)\s*(?:=|;)");
var propAuto = new Regex(@"^(?:\[[^\]]*\]\s*)*public\s+[\w<>\[\]\?,\.\s]+?\s+(\w+)\s*\{\s*get");
foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories).Where(f => !Excluded(f)))
{
    var ns = "";
    var cls = "";
    var summary = new List<string>();
    var inSummary = false;
    var pending = false;
    foreach (var raw in File.ReadAllLines(file, utf8))
    {
        var line = raw.Trim();
        var nm = Regex.Match(line, @"^namespace\s+([\w\.]+)");
        if (nm.Success) { ns = nm.Groups[1].Value; continue; }
        var cm = Regex.Match(line, @"\bclass\s+(\w+)");
        if (cm.Success && !line.StartsWith("///")) cls = cm.Groups[1].Value;
        if (line.StartsWith("///"))
        {
            var body = line[3..].Trim();
            if (body.Contains("<summary>")) { summary.Clear(); inSummary = true; }
            if (inSummary) summary.Add(body);
            if (body.Contains("</summary>")) { inSummary = false; pending = true; }
            continue;
        }
        if (line.Length == 0 || line.StartsWith("//")) continue;
        string? prop = null;
        var pm = propPrivate.Match(line);
        if (pm.Success) prop = char.ToUpperInvariant(pm.Groups[1].Value[0]) + pm.Groups[1].Value[1..];
        else
        {
            var am = propAuto.Match(line);
            if (am.Success) prop = am.Groups[1].Value;
        }
        if (pending && prop != null && cls.Length > 0 && ns.Length > 0)
        {
            var text = Regex.Replace(string.Join(' ', summary), "<[^>]+>", " ");
            text = Regex.Replace(text, @"\s+", " ").Trim();
            var key = $"{ns}.{cls}.{prop}";
            if (text.Length > 0) docs.TryAdd(key, text);
        }
        if (line.StartsWith('[') && prop == null) continue;
        pending = false;
    }
}

// ---------- 页面标题 ----------
var pageTitles = new Dictionary<string, string>();
var mainXaml = Path.Combine(root, "View", "MainWindow.xaml");
if (File.Exists(mainXaml))
{
    var text = File.ReadAllText(mainXaml, utf8);
    var navPattern = new Regex(@"<ui:NavigationViewItem\s+Content=""([^""]*)""[^>]*?TargetPageType=""\{x:Type pages:(\w+)\}""", RegexOptions.Singleline);
    foreach (Match m in navPattern.Matches(text))
    {
        var title = CleanI18n(m.Groups[1].Value);
        if (title.Length > 0) pageTitles[m.Groups[2].Value] = title;
    }
}

// ---------- ui ----------
var ui = new SortedDictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
var skipped = new List<string>();
var bindingPattern = new Regex(@"Binding\s+(?:Path=)?Config\.([A-Za-z0-9_.]+)");

static List<string> TextBlocks(XmlNode node)
{
    var result = new List<string>();
    foreach (XmlNode child in node.ChildNodes)
    {
        if (child is not XmlElement el || !el.LocalName.EndsWith("TextBlock")) continue;
        var clean = CleanI18n(el.GetAttribute("Text"));
        if (clean.Length > 0) result.Add(clean);
    }
    return result;
}

foreach (var file in Directory.EnumerateFiles(root, "*.xaml", SearchOption.AllDirectories).Where(f => !Excluded(f)))
{
    var xml = new XmlDocument();
    try { xml.Load(file); }
    catch { skipped.Add(Path.GetFileName(file)); continue; }
    var pageName = Path.GetFileNameWithoutExtension(file);
    var page = pageTitles.TryGetValue(pageName, out var title) ? title : pageName;
    foreach (XmlElement element in xml.SelectNodes("//*")!)
    {
        foreach (XmlAttribute attr in element.Attributes)
        {
            var m = bindingPattern.Match(attr.Value);
            if (!m.Success) continue;
            var path = m.Groups[1].Value;
            if (ui.ContainsKey(path)) continue;
            var texts = new List<string>();
            XmlNode? node = element.ParentNode;
            for (var i = 0; i < 2 && node != null && texts.Count == 0; i++)
            {
                texts = TextBlocks(node);
                node = node.ParentNode;
            }
            ui[path] = new Dictionary<string, string>
            {
                ["page"] = page,
                ["label"] = texts.Count > 0 ? texts[0] : "",
                ["description"] = texts.Count > 1 ? texts[1] : "",
            };
        }
    }
}

var commit = "";
try
{
    var psi = new System.Diagnostics.ProcessStartInfo("git", $"-C \"{root}\" rev-parse --short HEAD") { RedirectStandardOutput = true };
    using var p = System.Diagnostics.Process.Start(psi)!;
    commit = p.StandardOutput.ReadToEnd().Trim();
    p.WaitForExit();
}
catch { }

var catalog = new SortedDictionary<string, object>
{
    ["docs"] = docs.ToDictionary(k => k.Key, k => new Dictionary<string, string> { ["summary"] = k.Value }),
    ["generatedFrom"] = commit,
    ["ui"] = ui,
};
Directory.CreateDirectory(Path.GetDirectoryName(output)!);
File.WriteAllText(output, JsonSerializer.Serialize(catalog, new JsonSerializerOptions
{
    WriteIndented = true,
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
}), utf8);
Console.WriteLine($"docs: {docs.Count}; ui: {ui.Count}; skipped xaml: {skipped.Count}");
if (skipped.Count > 0) Console.WriteLine("skipped: " + string.Join(", ", skipped));
Console.WriteLine("written " + output);
