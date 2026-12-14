using System.IO.Compression;
using BetterGenshinImpact.Service.Agent;
using Newtonsoft.Json.Linq;
using YamlDotNet.RepresentationModel;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Agent;

public class AgentOnboardingTests
{
    private readonly AgentClientConfigService _service = new();
    private const string Root = @"C:\中文 模块化\O'Brien $test";
    private const string Bridge = Root + @"\Automation\BetterGI.McpBridge.exe";

    [Fact]
    public void ExistingClientsKeepTheirIdsAndAntigravityPathsStaySeparate()
    {
        var profiles = _service.GetProfiles(Root).ToDictionary(p => p.Id);
        foreach (var id in new[] { "claude_desktop", "cursor", "codex", "antigravity", "antigravity_global", "dsh" })
            Assert.True(profiles[id].CanWriteDirectly);
        Assert.EndsWith(@".gemini\antigravity\mcp_config.json", profiles["antigravity"].ConfigFilePath);
        Assert.EndsWith(@".gemini\config\mcp_config.json", profiles["antigravity_global"].ConfigFilePath);
        Assert.All(profiles.Values, p => Assert.NotEmpty(p.SkillHint));
    }

    [Theory]
    [InlineData("doubao")]
    [InlineData("workbuddy")]
    [InlineData("openclaw")]
    [InlineData("claude_code")]
    [InlineData("hermes")]
    [InlineData("generic_json")]
    public void ManualClientsCannotWriteEvenWithOverride(string id)
    {
        var profile = Assert.Single(_service.GetProfiles(Root), p => p.Id == id);
        Assert.False(profile.CanWriteDirectly);
        var target = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Assert.False(_service.WriteClientConfig(id, Root, target).Success);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public void FormCommandIsUnescapedAndWorkBuddyJsonRoundTrips()
    {
        Assert.Equal(Bridge, _service.GenerateSnippet("doubao", Root));
        var json = JObject.Parse(_service.GenerateSnippet("workbuddy", Root));
        Assert.Equal(Bridge, (string?)json["mcpServers"]!["bettergi_modular"]!["command"]);
    }

    [Fact]
    public void CliRegistrationsQuotePathsForWindowsPowerShell()
    {
        var arg = "'" + Bridge.Replace("'", "''") + "'";
        Assert.Equal($"claude mcp add --transport stdio --scope user bettergi_modular -- {arg}",
            _service.GenerateSnippet("claude_code", Root));
        Assert.Equal($"openclaw mcp add bettergi_modular --command {arg}{Environment.NewLine}openclaw mcp doctor bettergi_modular --probe",
            _service.GenerateSnippet("openclaw", Root));
    }

    [Fact]
    public void HermesUsesYamlAndPreservesLiteralWindowsPath()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(_service.GenerateSnippet("hermes", Root)));
        var server = stream.Documents.Single().RootNode["mcp_servers"]["bettergi_modular"];
        Assert.Equal(Bridge, ((YamlScalarNode)server["command"]).Value);
        Assert.Empty(((YamlSequenceNode)server["args"]).Children);
    }

    [Fact]
    public void JsonUpdatePreservesDisabledFlagsAndClientSettings()
    {
        const string old = """{"mcpServers":{"bettergi_modular":{"command":"old","disabled":true,"args":["old"],"env":{"KEEP":"value"}}}}""";
        var merged = AgentClientConfigService.MergeJsonConfig(old, Bridge);
        var server = JObject.Parse(merged)["mcpServers"]!["bettergi_modular"]!;
        Assert.Equal(Bridge, (string?)server["command"]);
        Assert.Empty((JArray)server["args"]!);
        Assert.True((bool)server["disabled"]!);
        Assert.Equal("value", (string?)server["env"]!["KEEP"]);
        Assert.Equal(merged, AgentClientConfigService.MergeJsonConfig(merged, Bridge));
    }

    [Theory]
    [InlineData("""{"mcpServers":[]}""")]
    [InlineData("""{"mcpServers":{"bettergi_modular":{"serverUrl":"https://example.org"}}}""")]
    [InlineData("""{"mcpServers":{},"mcpServers":{}}""")]
    public void ConflictsDoNotReplaceAntigravitySettings(string original)
    {
        var directory = Directory.CreateTempSubdirectory();
        var target = Path.Combine(directory.FullName, "mcp_config.json");
        try
        {
            File.WriteAllText(target, original);
            Assert.False(_service.WriteClientConfig("antigravity_global", Root, target).Success);
            Assert.Equal(original, File.ReadAllText(target));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void ExportContainsOnlyPortableEntryWithoutLocalProfile()
    {
        using var data = new MemoryStream();
        AgentClientConfigService.ExportSkill(data);
        data.Position = 0;
        using var archive = new ZipArchive(data);
        var entry = Assert.Single(archive.Entries);
        Assert.Equal("bettergi-dispatch/SKILL.md", entry.FullName);
        using var reader = new StreamReader(entry.Open());
        var content = reader.ReadToEnd();
        Assert.Contains("name: bettergi-dispatch", content);
        Assert.Contains("read_guide", content);
        Assert.Contains("bettergi_modular", content);
        Assert.DoesNotContain(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), content);
    }

    [Fact]
    public void AcceptanceRequiresNativeToolsAndDoesNotAuthorizeTasks()
    {
        var prompt = _service.BuildConnectionPrompt(Root);
        foreach (var key in new[] { Root, "原生", "禁止使用终端", "get_instance", "read_guide", "routes", "不提交任务" })
            Assert.Contains(key, prompt);
    }
}
