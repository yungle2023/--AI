using System;
using System.IO;
using System.Linq;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace BetterGenshinImpact.Service.Agent;

internal static class DshConnectionConfig
{
    private const string PluginId = "bettergi-modular-mcp";
    private const string PluginName = "@deepseek-ai/dsh-mcp-client";

    public static string Generate(string bridgePath) => $"""
        - insert:
            - id: {PluginId}
              name: '{PluginName}'
              config:
                serverName: {BetterGiChannel.McpServerName}
                transport: stdio
                command: {Quote(Path.GetFullPath(bridgePath))}
                args: []
                failOnStartupError: false
        """ + Environment.NewLine;

    public static string Merge(string? existing, string bridgePath)
    {
        existing ??= string.Empty;
        var root = ReadPatch(existing);
        var command = FindCommand(root);
        var fullBridgePath = Path.GetFullPath(bridgePath);
        string merged;
        var newline = existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        if (command is not null)
        {
            if (string.Equals(command.Value, fullBridgePath, StringComparison.OrdinalIgnoreCase))
            {
                return existing;
            }

            if (!command.Anchor.IsEmpty || !command.Tag.IsEmpty
                || command.Style is ScalarStyle.Folded or ScalarStyle.Literal)
            {
                throw new InvalidDataException("DSH 新版条目的启动命令使用了共享或多行 YAML 值，请在客户端配置中手动更新。");
            }

            // 只替换启动命令，保留玩家设置的参数、权限环境及注释。
            merged = existing[..(int)command.Start.Index] + Quote(fullBridgePath)
                     + existing[(int)command.End.Index..];
        }
        else
        {
            var flow = root?.Style == SequenceStyle.Flow;
            var insertAt = FindInsertionPoint(existing, flow);
            if (flow)
            {
                var separator = root!.Children.Count == 0 || existing[..insertAt].TrimEnd().EndsWith(',') ? "" : ", ";
                var entry = $"{{ insert: [{{ id: {PluginId}, name: '{PluginName}', config: {{ serverName: {BetterGiChannel.McpServerName}, "
                    + $"transport: stdio, command: {Quote(fullBridgePath)}, args: [], failOnStartupError: false }} }}] }}";
                merged = existing.Insert(insertAt, separator + entry);
            }
            else
            {
                var separator = insertAt > 0 && existing[insertAt - 1] != '\n' ? newline : "";
                merged = existing.Insert(insertAt, separator + Generate(bridgePath).ReplaceLineEndings(newline));
            }
        }

        if (!IsConfigured(merged, bridgePath))
        {
            throw new InvalidDataException("合并后的 DSH 配置未能通过桥接路径校验。");
        }

        return merged;
    }

    public static bool IsConfigured(string text, string bridgePath)
    {
        var command = FindCommand(ReadPatch(text))?.Value;
        return !string.IsNullOrWhiteSpace(command) && Path.IsPathFullyQualified(command)
               && string.Equals(Path.GetFullPath(command), Path.GetFullPath(bridgePath), StringComparison.OrdinalIgnoreCase);
    }

    private static YamlSequenceNode? ReadPatch(string text)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(text));
        if (stream.Documents.Count == 0
            || (stream.Documents.Count == 1 && stream.Documents[0].RootNode is YamlScalarNode { Style: ScalarStyle.Plain, Value: "" or null }))
        {
            return null;
        }

        if (stream.Documents.Count == 1 && stream.Documents[0].RootNode is YamlSequenceNode root)
        {
            return root;
        }

        throw new InvalidDataException("DSH 的 cordis.patch.yml 必须是单文档的补丁列表。");
    }

    private static YamlScalarNode? FindCommand(YamlSequenceNode? root)
    {
        YamlScalarNode? command = null;
        foreach (var patch in root?.Children.OfType<YamlMappingNode>() ?? Enumerable.Empty<YamlMappingNode>())
        {
            if (Get(patch, "insert") is not YamlSequenceNode insert)
            {
                continue;
            }

            foreach (var entry in insert.Children.OfType<YamlMappingNode>())
            {
                var config = Get(entry, "config") as YamlMappingNode;
                var server = Scalar(config, "serverName");
                if (Scalar(entry, "id") != PluginId && server != BetterGiChannel.McpServerName)
                {
                    continue;
                }

                if (command is not null || Scalar(entry, "name") != PluginName
                    || server != BetterGiChannel.McpServerName || Scalar(config, "transport") != "stdio"
                    || Get(config, "command") is not YamlScalarNode { Value: not null } configuredCommand)
                {
                    throw new InvalidDataException("DSH 配置中有重复或不兼容的 bettergi_modular 注册，请先核对现有条目。");
                }

                if (!patch.Anchor.IsEmpty || !insert.Anchor.IsEmpty || !entry.Anchor.IsEmpty || !config!.Anchor.IsEmpty)
                {
                    throw new InvalidDataException("DSH 新版条目使用了共享 YAML 配置，请在客户端配置中手动更新。");
                }

                command = configuredCommand;
            }
        }

        return command;
    }

    private static int FindInsertionPoint(string text, bool flow)
    {
        var parser = new Parser(new StringReader(text));
        var depth = 0;
        while (parser.MoveNext())
        {
            switch (parser.Current)
            {
                case SequenceStart:
                    depth++;
                    break;
                case SequenceEnd end when --depth == 0 && flow:
                    return (int)end.Start.Index;
                case DocumentEnd { IsImplicit: false } end:
                    return (int)end.Start.Index;
            }
        }

        return text.Length;
    }

    private static YamlNode? Get(YamlMappingNode? node, string key)
        => node is not null && node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private static string? Scalar(YamlMappingNode? node, string key) => (Get(node, key) as YamlScalarNode)?.Value;

    private static string Quote(string value) => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";
}
