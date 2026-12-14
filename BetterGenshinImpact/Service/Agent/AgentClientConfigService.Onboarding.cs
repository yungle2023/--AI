using System;
using System.IO;
using System.IO.Compression;

namespace BetterGenshinImpact.Service.Agent;

public sealed partial class AgentClientConfigService
{
    private static string ClientHome(string variable, string fallback)
    {
        var custom = Environment.GetEnvironmentVariable(variable);
        return !string.IsNullOrWhiteSpace(custom) && Path.IsPathFullyQualified(custom)
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), fallback);
    }

    private static string SkillInstructions(string? skillsDirectory) =>
        skillsDirectory is null
            ? "若客户端支持导入 Skill，可导入下方 ZIP 或解压后选择 bettergi-dispatch 文件夹。"
            : $"可将 ZIP 内的 bettergi-dispatch 文件夹放入 {skillsDirectory}，使用独立配置时以当前客户端目录为准。";

    private static AgentClientProfile Manual(string id, string name, AgentClientConfigFormat format,
        string description, string? skillsDirectory = null) => new()
    {
        Id = id,
        DisplayName = name,
        Format = format,
        Description = description,
        SkillHint = SkillInstructions(skillsDirectory)
    };

    public string BuildConnectionPrompt(string? installRootOverride = null) =>
        $"仅使用本会话原生提供的 {BetterGiChannel.McpServerName} 工具验收连接。"
        + "禁止使用终端、启动子进程、读取本地文件或切换到其他服务。"
        + $"先调用 get_instance，报告 channel、installRoot、state 并核对渠道为 modular、目录为「{GetInstallRoot(installRootOverride)}」。"
        + "再用 read_guide 依次读取 index 和 routes，说明生存位留空时是否继承全局。"
        + "若工具缺失或身份不符，指出具体缺项并停止。全程不启动软件或游戏，不修改配置，不提交任务。";

    // 仅导出固定入口。完整指引由当前安装的 read_guide 提供，避免客户端长期保留旧规则。
    public static void ExportSkill(Stream output)
    {
        using var skill = typeof(AgentClientConfigService).Assembly
            .GetManifestResourceStream("BetterGI.ClientSkill.md")
            ?? throw new InvalidDataException("安装包缺少客户端技能入口。");
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        using var entry = zip.CreateEntry("bettergi-dispatch/SKILL.md").Open();
        skill.CopyTo(entry);
    }
}
