using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Syntax;

namespace BetterGenshinImpact.Service.Agent;

public enum AgentClientConfigFormat
{
    McpJson,
    CodexToml,
    DshYaml,
    StdioCommand,
    PowerShell,
    HermesYaml
}

public sealed class AgentClientProfile
{
    public string Id { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public string SkillHint { get; init; } = string.Empty;

    public AgentClientConfigFormat Format { get; init; }

    public string? ConfigFilePath { get; init; }

    public bool CanWriteDirectly => !string.IsNullOrWhiteSpace(ConfigFilePath);

    public bool IsClientDetected { get; init; }

    public bool IsConfiguredForCurrentInstall { get; init; }
}

public sealed class AgentConfigWriteResult
{
    public bool Success { get; init; }

    public string TargetPath { get; init; } = string.Empty;

    public string? BackupPath { get; init; }

    public string Message { get; init; } = string.Empty;
}

public sealed class AgentSelfTestResult
{
    public bool Success { get; init; }

    public string State { get; init; } = AgentConnectionStates.NotInstalled;

    public long LatencyMs { get; init; }

    public int? ConnectedProcessId { get; init; }

    public long? ConfigRevision { get; init; }

    public int SoloTaskCount { get; init; }

    public int TriggerCount { get; init; }

    public bool SkillFilePresent { get; init; }

    public string Summary { get; init; } = string.Empty;

    public string DetailText { get; init; } = string.Empty;
}

/// <summary>
/// 负责按当前实际安装位置生成主流外部 AI 客户端的本机 MCP 配置、执行非破坏式合并写入，并拉起随包桥接做真实链路自检。
/// </summary>
public sealed partial class AgentClientConfigService
{
    public const string DoubaoId = "doubao";
    public const string WorkBuddyId = "workbuddy";
    public const string OpenClawId = "openclaw";
    public const string ClaudeCodeId = "claude_code";
    public const string AntigravityGlobalId = "antigravity_global";
    public const string HermesId = "hermes";
    public const string ClaudeDesktopId = "claude_desktop";
    public const string CursorId = "cursor";
    public const string AntigravityId = "antigravity";
    public const string CodexId = "codex";
    public const string DshId = "dsh";
    public const string GenericJsonId = "generic_json";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public string GetInstallRoot(string? installRootOverride = null)
    {
        return Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(
                !string.IsNullOrWhiteSpace(installRootOverride)
                    ? installRootOverride
                    : Global.StartUpPath));
    }

    public string GetBridgeExecutablePath(string? installRootOverride = null)
    {
        return Path.Combine(GetInstallRoot(installRootOverride), BetterGiChannel.McpBridgeRelativePath);
    }

    public string GetSkillsDirectoryPath(string? installRootOverride = null)
    {
        return Path.Combine(GetInstallRoot(installRootOverride), BetterGiChannel.SkillsRelativeDir);
    }

    public string GetDispatchSkillFilePath(string? installRootOverride = null)
    {
        return Path.Combine(GetSkillsDirectoryPath(installRootOverride), "bettergi-dispatch", "SKILL.md");
    }

    public IReadOnlyList<AgentClientProfile> GetProfiles(string? installRootOverride = null)
    {
        var bridgePath = GetBridgeExecutablePath(installRootOverride);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var claudePath = Path.Combine(appData, "Claude", "claude_desktop_config.json");
        var cursorPath = Path.Combine(userProfile, ".cursor", "mcp.json");
        var antigravityPath = Path.Combine(userProfile, ".gemini", "antigravity", "mcp_config.json");
        var geminiConfig = Path.Combine(userProfile, ".gemini", "config");
        var codexPath = Path.Combine(ClientHome("CODEX_HOME", ".codex"), "config.toml");
        var dshPath = Path.Combine(userProfile, ".dsh", "profiles", "desktop", "cordis.patch.yml");

        return
        [
            BuildProfile(
                ClaudeDesktopId,
                "Claude Desktop",
                "写入 %APPDATA%\\Claude\\claude_desktop_config.json（保留已有其他 MCP 服务）",
                AgentClientConfigFormat.McpJson,
                claudePath,
                bridgePath),
            Manual(DoubaoId, "豆包 · 电脑端", AgentClientConfigFormat.StdioCommand,
                "在使用本地电脑的工作会话中检查自定义连接器。选 STDIO，名称填 bettergi_modular，将下方路径原样粘贴到命令框，参数和环境变量留空。保存并在会话中启用。仅支持网址时无法连接。"),
            Manual(WorkBuddyId, "腾讯 WorkBuddy", AgentClientConfigFormat.McpJson,
                "在连接器中添加自定义 MCP。支持 JSON 时合并下方服务；若为 STDIO 表单，名称填 bettergi_modular，点击「复制命令路径」填写命令，参数留空。仅支持远程服务时无法连接。"),
            BuildProfile(
                DshId, "DeepSeek Harness (DSH)",
                "仅更新 DSH 桌面会话。游戏日常插件独立配置，普通 DeepSeek 网页聊天无法直接使用此本地服务。",
                AgentClientConfigFormat.DshYaml, dshPath, bridgePath),
            Manual(OpenClawId, "OpenClaw（小龙虾）", AgentClientConfigFormat.PowerShell,
                "在运行本机网关的 Windows 用户下用 PowerShell 注册并探测。若已有同名服务，先核对原配置。确认当前智能体允许调用该服务。",
                Path.Combine(ClientHome("OPENCLAW_STATE_DIR", ".openclaw"), "skills")),
            Manual(ClaudeCodeId, "Claude Code", AgentClientConfigFormat.PowerShell,
                "在 Windows PowerShell 运行下方 Claude Code 用户级注册命令，再用 /mcp 检查。已有同名服务时先核对，避免重复添加。",
                Path.Combine(ClientHome("CLAUDE_CONFIG_DIR", ".claude"), "skills")),
            BuildProfile(
                CodexId, "OpenAI Codex · 桌面端 / CLI",
                "写入当前 Codex 用户配置。若工作区使用其他配置目录，请在实际生效的配置中合并。",
                AgentClientConfigFormat.CodexToml, codexPath, bridgePath,
                Path.Combine(userProfile, ".agents", "skills")),
            BuildProfile(
                AntigravityGlobalId, "Google Antigravity · 全局",
                "请先在 MCP 管理页核对实际配置路径。旧版路径有独立入口，两者无需重复写入。",
                AgentClientConfigFormat.McpJson, Path.Combine(geminiConfig, "mcp_config.json"), bridgePath,
                Path.Combine(geminiConfig, "skills")),
            Manual(HermesId, "Hermes Agent", AgentClientConfigFormat.HermesYaml,
                $"将下方 YAML 合并到当前配置（默认 {Path.Combine(ClientHome("HERMES_HOME", ".hermes"), "config.yaml")}）。已有 mcp_servers 时只合并 bettergi_modular 子项，保留其他服务。",
                Path.Combine(ClientHome("HERMES_HOME", ".hermes"), "skills")),
            BuildProfile(
                CursorId,
                "Cursor",
                "写入 %USERPROFILE%\\.cursor\\mcp.json（保留已有其他 MCP 服务）",
                AgentClientConfigFormat.McpJson,
                cursorPath,
                bridgePath),
            BuildProfile(
                AntigravityId,
                "Google Antigravity · 旧版",
                "仅用于仍读取旧路径的版本。新版请选全局入口。",
                AgentClientConfigFormat.McpJson,
                antigravityPath,
                bridgePath),
            Manual(GenericJsonId, "通用标准 MCP JSON", AgentClientConfigFormat.McpJson,
                "适用于支持本机 stdio 和 mcpServers 的其他客户端。只合并 bettergi_modular，保留已有服务。")
        ];
    }

    public string GenerateSnippet(string profileId, string? installRootOverride = null)
    {
        var bridgePath = GetBridgeExecutablePath(installRootOverride);
        var quotedPath = "'" + bridgePath.Replace("'", "''") + "'";
        var name = BetterGiChannel.McpServerName;
        switch (profileId.ToLowerInvariant())
        {
            case DoubaoId:
                return bridgePath;
            case OpenClawId:
                return $"openclaw mcp add {name} --command {quotedPath}{Environment.NewLine}openclaw mcp doctor {name} --probe";
            case ClaudeCodeId:
                return $"claude mcp add --transport stdio --scope user {name} -- {quotedPath}";
            case HermesId:
                return $"mcp_servers:\n  {name}:\n    command: {quotedPath}\n    args: []\n";
        }
        if (string.Equals(profileId, CodexId, StringComparison.OrdinalIgnoreCase))
        {
            return BuildCodexTomlBlock(bridgePath);
        }

        if (string.Equals(profileId, DshId, StringComparison.OrdinalIgnoreCase))
        {
            return DshConnectionConfig.Generate(bridgePath);
        }

        return MergeJsonConfig(existingJson: null, bridgePath);
    }

    public static string MergeJsonConfig(string? existingJson, string bridgeExecutablePath)
    {
        var fullBridgePath = Path.GetFullPath(bridgeExecutablePath);
        JObject root;

        if (string.IsNullOrWhiteSpace(existingJson))
        {
            root = new JObject();
        }
        else
        {
            var parsed = JToken.Parse(existingJson, new JsonLoadSettings
            {
                CommentHandling = CommentHandling.Ignore,
                DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error,
                LineInfoHandling = LineInfoHandling.Ignore
            });
            root = parsed as JObject
                   ?? throw new InvalidDataException("现有客户端配置文件根节点不是 JSON 对象，已取消修改以避免破坏原配置。");
        }

        if (root["mcpServers"] is not (null or JObject))
        {
            throw new InvalidDataException("现有 mcpServers 结构异常，已取消写入。");
        }

        var mcpServers = (JObject)(root["mcpServers"] ??= new JObject());
        var previous = mcpServers[BetterGiChannel.McpServerName];
        if (previous is not (null or JObject) || previous?["url"] != null || previous?["serverUrl"] != null
            || (previous?["type"] is { } type && !string.Equals(type.ToString(), "stdio", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("已存在同名的非本地服务或无效配置，请先核对客户端设置。");
        }
        var server = (JObject)(mcpServers[BetterGiChannel.McpServerName] ??= new JObject());
        server["command"] = fullBridgePath;
        server["args"] = new JArray();

        return root.ToString(Formatting.Indented) + Environment.NewLine;
    }

    public static string MergeCodexTomlConfig(string? existingToml, string bridgeExecutablePath)
    {
        var fullBridgePath = Path.GetFullPath(bridgeExecutablePath);
        var block = BuildCodexTomlBlock(fullBridgePath).TrimEnd();
        if (string.IsNullOrWhiteSpace(existingToml))
        {
            var fresh = block + Environment.NewLine;
            ValidateMergedCodexToml(fresh, fullBridgePath);
            return fresh;
        }

        var doc = Toml.Parse(existingToml);
        if (doc.HasErrors)
        {
            throw new InvalidDataException($"现有 Codex config.toml 存在 TOML 语法错误，已拒绝覆盖以保护原文件：{doc.Diagnostics}");
        }

        if (!Toml.TryToModel(existingToml, out TomlTable? _, out var existingDiag) || existingDiag?.HasErrors == true)
        {
            throw new InvalidDataException($"现有 Codex config.toml 存在重复表或键值冲突，已拒绝覆盖以保护原文件：{existingDiag}");
        }

        var edits = new List<(int Start, int End, string Replacement)>();
        var insertedInPlace = false;

        // 顶层内联表已完整定义 mcp_servers，必须在表内合并。
        // 其他顶层点分键可移除目标项后，再由下方生成独立表。
        foreach (var kv in doc.KeyValues)
        {
            var keyPath = GetKeySegments(kv.Key);
            if (keyPath.Count == 1 && keyPath[0] == "mcp_servers" && kv.Value is InlineTableSyntax inlineServers)
            {
                var mergedInline = MergeInlineMcpServers(existingToml, inlineServers, fullBridgePath);
                ValidateMergedCodexToml(mergedInline, fullBridgePath);
                return mergedInline;
            }

            if (keyPath.Count >= 2
                && string.Equals(keyPath[0], "mcp_servers", StringComparison.Ordinal)
                && string.Equals(keyPath[1], BetterGiChannel.McpServerName, StringComparison.Ordinal))
            {
                var (lineStart, lineEnd) = ExpandToFullLine(existingToml, kv.Span.Offset, kv.Span.Offset + kv.Span.Length);
                edits.Add((lineStart, lineEnd, string.Empty));
            }
        }

        // 2. 遍历所有 [table] / [[table_array]] 语法节点（支持行尾注释、引号键、空格与子表）
        var tables = doc.Tables.ToList();
        for (var i = 0; i < tables.Count; i++)
        {
            var table = tables[i];
            var tablePath = GetKeySegments(table.Name);

            // 若存在 [mcp_servers] 父表且其内部直接定义了 bettergi_modular = { ... } 或 bettergi_modular.* = ...，一并移除该键值行
            if (tablePath.Count == 1 && string.Equals(tablePath[0], "mcp_servers", StringComparison.Ordinal))
            {
                foreach (var kv in table.Items)
                {
                    var itemPath = GetKeySegments(kv.Key);
                    if (itemPath.Count >= 1
                        && string.Equals(itemPath[0], BetterGiChannel.McpServerName, StringComparison.Ordinal))
                    {
                        var (lineStart, lineEnd) = ExpandToFullLine(existingToml, kv.Span.Offset, kv.Span.Offset + kv.Span.Length);
                        edits.Add((lineStart, lineEnd, string.Empty));
                    }
                }

                continue;
            }

            var isTargetTable = tablePath.Count >= 2
                                && string.Equals(tablePath[0], "mcp_servers", StringComparison.Ordinal)
                                && string.Equals(tablePath[1], BetterGiChannel.McpServerName, StringComparison.Ordinal);
            if (!isTargetTable)
            {
                continue;
            }

            var sectionStart = FindLineStart(existingToml, table.Span.Offset);
            var sectionEnd = ComputeTableSectionEnd(existingToml, table, i + 1 < tables.Count ? tables[i + 1] : null);

            if (!insertedInPlace)
            {
                edits.Add((sectionStart, sectionEnd, block + Environment.NewLine));
                insertedInPlace = true;
            }
            else
            {
                edits.Add((sectionStart, sectionEnd, string.Empty));
            }
        }

        var sb = new StringBuilder(existingToml.Length + block.Length + 8);
        var cursor = 0;
        foreach (var edit in edits.OrderBy(e => e.Start))
        {
            if (edit.Start < cursor)
            {
                continue;
            }

            if (edit.Start > cursor)
            {
                sb.Append(existingToml, cursor, edit.Start - cursor);
            }

            sb.Append(edit.Replacement);
            cursor = edit.End;
        }

        if (cursor < existingToml.Length)
        {
            sb.Append(existingToml, cursor, existingToml.Length - cursor);
        }

        var merged = sb.ToString();
        if (!insertedInPlace)
        {
            merged = merged.TrimEnd();
            merged = merged.Length == 0
                ? block + Environment.NewLine
                : merged + Environment.NewLine + Environment.NewLine + block + Environment.NewLine;
        }
        else
        {
            merged = merged.TrimEnd() + Environment.NewLine;
        }

        ValidateMergedCodexToml(merged, fullBridgePath);
        return merged;
    }

    public AgentConfigWriteResult WriteClientConfig(
        string profileId,
        string? installRootOverride = null,
        string? targetPathOverride = null)
    {
        var bridgePath = GetBridgeExecutablePath(installRootOverride);
        var profile = GetProfiles(installRootOverride)
            .FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));

        if (profile is null)
        {
            return new AgentConfigWriteResult
            {
                Success = false,
                Message = $"未知的客户端类型：{profileId}"
            };
        }

        var targetPath = !string.IsNullOrWhiteSpace(targetPathOverride)
            ? Path.GetFullPath(targetPathOverride)
            : profile.ConfigFilePath;

        if (!profile.CanWriteDirectly || string.IsNullOrWhiteSpace(targetPath))
        {
            return new AgentConfigWriteResult
            {
                Success = false,
                Message = "该客户端需要手动接入，请按页面说明使用配置片段。"
            };
        }

        try
        {
            var parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            string? existingContent = null;
            string? backupPath = null;
            if (File.Exists(targetPath))
            {
                existingContent = File.ReadAllText(targetPath, Encoding.UTF8);
                backupPath = $"{targetPath}.bak";

                // 只保留首次写入前的原始内容：后续写入不覆盖备份，避免玩家最初的配置被逐次覆盖丢失
                if (!File.Exists(backupPath))
                {
                    File.Copy(targetPath, backupPath, overwrite: false);
                }
            }

            var updatedContent = profile.Format switch
            {
                AgentClientConfigFormat.CodexToml => MergeCodexTomlConfig(existingContent, bridgePath),
                AgentClientConfigFormat.DshYaml => DshConnectionConfig.Merge(existingContent, bridgePath),
                _ => MergeJsonConfig(existingContent, bridgePath)
            };

            var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tempPath, updatedContent, Utf8NoBom);
            File.Move(tempPath, targetPath, overwrite: true);

            return new AgentConfigWriteResult
            {
                Success = true,
                TargetPath = targetPath,
                BackupPath = backupPath,
                Message = $"已写入 {profile.DisplayName} 配置：{targetPath}。"
                          + (profile.Format == AgentClientConfigFormat.DshYaml
                              ? "请重启 DSH 桌面应用，再打开新对话使用。"
                              : "重启或刷新该 AI 客户端后即可在新对话中使用。")
            };
        }
        catch (Exception ex)
        {
            return new AgentConfigWriteResult
            {
                Success = false,
                TargetPath = targetPath,
                Message = $"写入客户端配置失败：{ex.Message}"
            };
        }
    }

    public async Task<AgentSelfTestResult> RunSelfTestAsync(
        string? installRootOverride = null,
        string? pipeNameOverride = null,
        CancellationToken cancellationToken = default)
    {
        var installRoot = GetInstallRoot(installRootOverride);
        var bridgePath = GetBridgeExecutablePath(installRoot);
        var skillFilePath = GetDispatchSkillFilePath(installRoot);
        var skillPresent = File.Exists(skillFilePath);

        if (!File.Exists(bridgePath))
        {
            return new AgentSelfTestResult
            {
                Success = false,
                State = AgentConnectionStates.NotInstalled,
                SkillFilePresent = skillPresent,
                Summary = "未找到随包 MCP 桥接程序",
                DetailText = $"预期路径不存在：{bridgePath}"
            };
        }

        var sw = Stopwatch.StartNew();
        var psi = new ProcessStartInfo
        {
            FileName = bridgePath,
            WorkingDirectory = Path.GetDirectoryName(bridgePath) ?? installRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };

        // 随包桥接位于 <InstallRoot>\Automation\BetterGI.McpBridge.exe，直接依靠其自身 Environment.ProcessPath 向上解析安装目录，
        // 从而在包含中文和空格的任意安装路径下真实检验无环境变量依赖的自定位能力。
        if (!string.IsNullOrWhiteSpace(pipeNameOverride))
        {
            psi.Environment[AgentPipeClient.PipeNameEnvVar] = pipeNameOverride;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

        Process? proc = null;
        try
        {
            proc = Process.Start(psi)
                   ?? throw new InvalidOperationException("无法拉起 BetterGI.McpBridge.exe 子进程。");

            await proc.StandardInput.WriteLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2024-11-05\",\"capabilities\":{},\"clientInfo\":{\"name\":\"bettergi-self-test\",\"version\":\"1.0.0\"}}}");
            await proc.StandardInput.FlushAsync();
            var initLine = await ReadResponseLineAsync(proc.StandardOutput, 1, timeoutCts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(initLine))
            {
                var err = await proc.StandardError.ReadToEndAsync(timeoutCts.Token).ConfigureAwait(false);
                return new AgentSelfTestResult
                {
                    Success = false,
                    LatencyMs = sw.ElapsedMilliseconds,
                    SkillFilePresent = skillPresent,
                    Summary = "桥接进程未能完成 MCP 初始化握手",
                    DetailText = string.IsNullOrWhiteSpace(err) ? "标准输出为空。" : err.Trim()
                };
            }

            await proc.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
            await proc.StandardInput.WriteLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"get_instance\",\"arguments\":{}}}");
            await proc.StandardInput.FlushAsync();
            var instanceLine = await ReadResponseLineAsync(proc.StandardOutput, 2, timeoutCts.Token).ConfigureAwait(false);

            await proc.StandardInput.WriteLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"list_capabilities\",\"arguments\":{}}}");
            await proc.StandardInput.FlushAsync();
            var capsLine = await ReadResponseLineAsync(proc.StandardOutput, 3, timeoutCts.Token).ConfigureAwait(false);

            await proc.StandardInput.WriteLineAsync(
                """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"read_guide","arguments":{"topic":"index"}}}""");
            await proc.StandardInput.FlushAsync();
            var guideLine = await ReadResponseLineAsync(proc.StandardOutput, 4, timeoutCts.Token).ConfigureAwait(false);

            proc.StandardInput.Close();
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            sw.Stop();

            var instanceJson = ExtractToolContentText(instanceLine);
            var capsJson = ExtractToolContentText(capsLine);
            var statusReport = JsonConvert.DeserializeObject<AgentInstanceStatusReport>(instanceJson)
                               ?? throw new InvalidDataException("无法解析 get_instance 响应。");
            var capsReport = !string.IsNullOrWhiteSpace(capsJson)
                ? JsonConvert.DeserializeObject<AgentCapabilitiesReport>(capsJson)
                : null;

            var soloCount = capsReport?.Capabilities?.SoloTasks.Length ?? 0;
            var triggerCount = capsReport?.Capabilities?.RealtimeTriggers.Length ?? 0;
            var agentEnabled = statusReport.Instance?.AgentEnabled ?? false;

            var isConnectedAndHealthy = statusReport.Connected
                                        && string.Equals(statusReport.State, AgentConnectionStates.Running, StringComparison.Ordinal);
            var isCapabilitiesHealthy = capsReport is { Connected: true, Capabilities: not null }
                                        && string.Equals(capsReport.State, AgentConnectionStates.Running, StringComparison.Ordinal);

            var guideMatches = skillPresent && !string.IsNullOrWhiteSpace(guideLine)
                && JObject.Parse(guideLine)["result"]?["content"]?[0]?["text"]?.Value<string>() is { Length: > 0 } guide
                && guide.Contains("name: bettergi-dispatch", StringComparison.Ordinal)
                && guide == File.ReadAllText(skillFilePath);
            var summary = !isConnectedAndHealthy
                ? $"桥接握手成功，但本体状态为 {statusReport.State}：{statusReport.Message}"
                : !agentEnabled
                    ? $"已连通新版主实例（PID {statusReport.Instance!.ProcessId}），但外部 AI 接入开关已关闭，本次测试判为未通过"
                    : !isCapabilitiesHealthy
                        ? $"已连通新版主实例（PID {statusReport.Instance!.ProcessId}），但读取实时能力清单失败：{capsReport?.Message ?? "能力响应为空"}"
                        : !guideMatches
                            ? "实例已连通，但 read_guide 未能返回当前安装的技能入口，请检查桥接与技能版本。"
                            : $"本机桥接与随包指引自检通过（{sw.ElapsedMilliseconds} ms），PID {statusReport.Instance!.ProcessId}，识别 {soloCount} 项独立任务与 {triggerCount} 项实时触发器";

            var detailText = isCapabilitiesHealthy || string.IsNullOrWhiteSpace(capsJson)
                ? instanceJson
                : $"{instanceJson}{Environment.NewLine}{Environment.NewLine}// list_capabilities:{Environment.NewLine}{capsJson}";

            return new AgentSelfTestResult
            {
                Success = isConnectedAndHealthy && agentEnabled && isCapabilitiesHealthy && guideMatches,
                State = statusReport.State,
                LatencyMs = sw.ElapsedMilliseconds,
                ConnectedProcessId = statusReport.Instance?.ProcessId,
                ConfigRevision = statusReport.Instance?.ConfigRevision,
                SoloTaskCount = soloCount,
                TriggerCount = triggerCount,
                SkillFilePresent = skillPresent,
                Summary = summary,
                DetailText = detailText
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new AgentSelfTestResult
            {
                Success = false,
                LatencyMs = sw.ElapsedMilliseconds,
                SkillFilePresent = skillPresent,
                Summary = $"连接自检异常：{ex.Message}",
                DetailText = ex.ToString()
            };
        }
        finally
        {
            if (proc is not null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill();
                    }
                }
                catch
                {
                }

                proc.Dispose();
            }
        }
    }

    /// <summary>
    /// 读取指定 id 的 JSON-RPC 响应；跳过服务端通知等无关行，避免多行输出导致错位。
    /// </summary>
    private static async Task<string?> ReadResponseLineAsync(
        TextReader reader,
        int id,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line))
            {
                return line;
            }

            try
            {
                var message = JObject.Parse(line);
                if (message["id"] is null)
                {
                    // 通知或日志行，继续等待
                    continue;
                }

                if (message["id"]!.Value<int>() == id)
                {
                    return line;
                }

                // 其它请求的响应，继续等待
            }
            catch (JsonException)
            {
                // 非 JSON 行交给调用方按错误处理
                return line;
            }
        }
    }

    private static string ExtractToolContentText(string? rpcLine)
    {
        if (string.IsNullOrWhiteSpace(rpcLine))
        {
            throw new InvalidDataException("MCP 工具调用返回了空行。");
        }

        var rpc = JObject.Parse(rpcLine);
        var text = rpc["result"]?["content"]?[0]?["text"]?.Value<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidDataException($"MCP 响应缺少文本内容：{rpcLine}");
        }

        return text;
    }

    private static string BuildCodexTomlBlock(string bridgeExecutablePath)
    {
        var command = FormatCodexCommand(Path.GetFullPath(bridgeExecutablePath));
        return string.Join(
            Environment.NewLine,
            $"[mcp_servers.{BetterGiChannel.McpServerName}]",
            $"command = {command}",
            "args = []") + Environment.NewLine;
    }

    private static string FormatCodexCommand(string fullPath)
        => fullPath.Contains('\'')
            ? $"\"{fullPath.Replace("\\", "\\\\").Replace("\"", "\\\"")}\""
            : $"'{fullPath}'";

    private static string MergeInlineMcpServers(string toml, InlineTableSyntax servers, string fullBridgePath)
    {
        var entries = new List<string>();
        foreach (var item in servers.Items)
        {
            if (item?.KeyValue is not { } entry)
            {
                continue;
            }

            var key = GetKeySegments(entry.Key);
            if (key.Count > 0 && key[0] != BetterGiChannel.McpServerName)
            {
                entries.Add(entry.ToString().Trim());
            }
        }

        entries.Add($"{BetterGiChannel.McpServerName} = {{ command = {FormatCodexCommand(fullBridgePath)}, args = [] }}");
        var start = servers.OpenBrace!.Span.Offset;
        var end = servers.CloseBrace!.Span.Offset + servers.CloseBrace.Span.Length;
        return $"{toml[..start]}{{ {string.Join(", ", entries)} }}{toml[end..]}";
    }

    private static AgentClientProfile BuildProfile(
        string id,
        string displayName,
        string description,
        AgentClientConfigFormat format,
        string configFilePath,
        string expectedBridgePath,
        string? skillsDirectory = null)
    {
        var parentDir = Path.GetDirectoryName(configFilePath);
        var detected = File.Exists(configFilePath)
                       || (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir));
        var configured = IsFileConfiguredForBridge(configFilePath, format, expectedBridgePath);

        return new AgentClientProfile
        {
            Id = id,
            DisplayName = displayName,
            Description = description,
            SkillHint = SkillInstructions(skillsDirectory),
            Format = format,
            ConfigFilePath = configFilePath,
            IsClientDetected = detected,
            IsConfiguredForCurrentInstall = configured
        };
    }

    private static bool IsFileConfiguredForBridge(
        string configFilePath,
        AgentClientConfigFormat format,
        string expectedBridgePath)
    {
        if (!File.Exists(configFilePath))
        {
            return false;
        }

        try
        {
            var content = File.ReadAllText(configFilePath, Encoding.UTF8);
            var normalizedExpected = Path.GetFullPath(expectedBridgePath);

            if (format == AgentClientConfigFormat.DshYaml)
            {
                return DshConnectionConfig.IsConfigured(content, normalizedExpected);
            }

            if (format == AgentClientConfigFormat.McpJson)
            {
                var root = JObject.Parse(content);
                var command = root["mcpServers"]?[BetterGiChannel.McpServerName]?["command"]?.Value<string>();
                return !string.IsNullOrWhiteSpace(command)
                       && string.Equals(
                           Path.GetFullPath(command),
                           normalizedExpected,
                           StringComparison.OrdinalIgnoreCase);
            }

            if (!Toml.TryToModel(content, out TomlTable? model, out var diag) || diag?.HasErrors == true || model is null)
            {
                return false;
            }

            if (model.TryGetValue("mcp_servers", out var serversObj)
                && serversObj is TomlTable serversTable
                && serversTable.TryGetValue(BetterGiChannel.McpServerName, out var bgiObj)
                && bgiObj is TomlTable bgiTable
                && bgiTable.TryGetValue("command", out var cmdObj)
                && cmdObj is string cmdStr
                && !string.IsNullOrWhiteSpace(cmdStr))
            {
                return string.Equals(
                    Path.GetFullPath(cmdStr),
                    normalizedExpected,
                    StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static void ValidateMergedCodexToml(string mergedToml, string expectedBridgePath)
    {
        if (!Toml.TryToModel(mergedToml, out TomlTable? model, out var diagnostics)
            || diagnostics?.HasErrors == true
            || model is null)
        {
            throw new InvalidDataException($"合并后的 Codex TOML 未通过语法与唯一性校验：{diagnostics}");
        }

        if (!model.TryGetValue("mcp_servers", out var serversObj)
            || serversObj is not TomlTable serversTable
            || !serversTable.TryGetValue(BetterGiChannel.McpServerName, out var bgiObj)
            || bgiObj is not TomlTable bgiTable
            || !bgiTable.TryGetValue("command", out var cmdObj)
            || cmdObj is not string cmdStr
            || !string.Equals(Path.GetFullPath(cmdStr), expectedBridgePath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("合并后的 Codex TOML 缺少有效的 mcp_servers.bettergi_modular.command 配置。");
        }
    }

    private static IReadOnlyList<string> GetKeySegments(KeySyntax? keySyntax)
    {
        if (keySyntax is null)
        {
            return [];
        }

        var result = new List<string>(1 + keySyntax.DotKeys.ChildrenCount);
        var first = ExtractSingleKeyText(keySyntax.Key);
        if (first is not null)
        {
            result.Add(first);
        }

        foreach (var dotItem in keySyntax.DotKeys)
        {
            var segment = ExtractSingleKeyText(dotItem?.Key);
            if (segment is not null)
            {
                result.Add(segment);
            }
        }

        return result;
    }

    private static string? ExtractSingleKeyText(BareKeyOrStringValueSyntax? syntax)
    {
        return syntax switch
        {
            BareKeySyntax bare => bare.Key?.Text,
            StringValueSyntax str => str.Value,
            _ => null
        };
    }

    private static int FindLineStart(string text, int offset)
    {
        var idx = Math.Clamp(offset, 0, text.Length);
        while (idx > 0 && text[idx - 1] is not '\n' and not '\r')
        {
            idx--;
        }

        return idx;
    }

    private static (int Start, int End) ExpandToFullLine(string text, int startOffset, int endOffset)
    {
        var start = FindLineStart(text, startOffset);
        var end = Math.Clamp(endOffset, start, text.Length);
        while (end < text.Length && text[end] is not '\r' and not '\n')
        {
            end++;
        }

        if (end < text.Length && text[end] == '\r')
        {
            end++;
        }

        if (end < text.Length && text[end] == '\n')
        {
            end++;
        }

        return (start, end);
    }

    private static int ComputeTableSectionEnd(string text, TableSyntaxBase currentTable, TableSyntaxBase? nextTable)
    {
        if (nextTable is null)
        {
            return text.Length;
        }

        // 结束于下一张表表头所在行的行首；若两表之间存在归属下一张表的独立前置注释块，保留在下一张表之前
        var currentSpanEnd = Math.Clamp(currentTable.Span.Offset + currentTable.Span.Length, 0, text.Length);
        var nextHeaderLineStart = FindLineStart(text, nextTable.Span.Offset);
        if (currentSpanEnd >= nextHeaderLineStart)
        {
            return nextHeaderLineStart;
        }

        var (_, afterCurrentEndLine) = ExpandToFullLine(text, currentSpanEnd, currentSpanEnd);
        return Math.Min(afterCurrentEndLine, nextHeaderLineStart);
    }
}
