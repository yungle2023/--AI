using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Service.Agent;
using ModelContextProtocol.Server;

namespace BetterGI.McpBridge;

public sealed partial class BridgeMcpTools
{
    private const string Topics = "index, capabilities, first-run, settings, handoff, accounts, daily, routes, combat, resin, tcg, inventory, characters, scripts, troubleshooting, experience";

    [McpServerTool(Name = "read_guide", ReadOnly = true)]
    [Description("读取模块化新版随包指引，不启动软件。只取当前任务所需的一个主题。可选 topic 为 " + Topics)]
    public async Task<string> ReadGuideAsync(string topic = "index", CancellationToken ct = default)
    {
        if (Array.IndexOf(Topics.Split(", "), topic) < 0) return "unknown_topic: " + Topics;
        var root = Path.Combine(_pipeClient.InstallRoot, BetterGiChannel.SkillsRelativeDir, "bettergi-dispatch");
        var path = topic == "index" ? Path.Combine(root, "SKILL.md") : Path.Combine(root, "references", topic + ".md");
        try
        {
            return await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "guide_unavailable: 未能读取该主题，请检查当前模块化安装包的技能文件。";
        }
    }
}
