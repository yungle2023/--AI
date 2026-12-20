using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace BetterGenshinImpact.Service.Agent;

/// <summary>
/// AI 设置接管的集中策略。审查改动时只看这个文件即可。
/// </summary>
internal static class AgentSettingsPolicy
{
    internal const string Writable = "writable";
    internal const string ReadOnly = "readOnly";
    internal const string Secret = "secret";

    /// <summary>AI 不能修改的键前缀，防止 AI 改自己的权限。</summary>
    private static readonly string[] ReadOnlyPrefixes = ["agentAccessConfig."];

    // 迁移入口只供加载历史文件使用。写入它们会改动另一个设置，甚至在下次启动时才生效。
    private static readonly string[] ReadOnlyKeys =
        ["configRevision", "tpConfig.stepIntervalMilliseconds", "autoPickConfig.whiteListEnabled"];

    /// <summary>允许 AI 直接修改，但标记为高风险并写入修改记录。</summary>
    private static readonly string[] HighRiskSections =
    [
        "genshinStartConfig", "hardwareAccelerationConfig", "devConfig",
        "childSessionConfig", "hotKeyConfig", "keyBindingsConfig"
    ];

    private static readonly string[] RestartSections = ["hardwareAccelerationConfig"];

    private static readonly Regex SecretName = new(
        "(Token|Secret|Password|ApiKey|SendKey|DeviceKeys|Ciphertext|Cookie|WebhookUrl|WebhookEndpoint)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> SecretKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "otherConfig.miyousheConfig.cookie", "logParseConfig.cookieDictionary", "autoComboBuildConfig.apiKey"
    };

    internal static string Classify(string key, string clrName, Type valueType, bool canSet)
    {
        if (!canSet
            || ReadOnlyKeys.Contains(key, StringComparer.OrdinalIgnoreCase)
            || ReadOnlyPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return ReadOnly;
        }

        var scalarFlag = valueType == typeof(bool) || IsNumber(valueType);
        if (SecretKeys.Contains(key) || (!scalarFlag && SecretName.IsMatch(clrName)))
        {
            return Secret;
        }

        return Writable;
    }

    internal static bool IsHighRisk(string key) =>
        HighRiskSections.Any(section => MatchesSection(key, section));

    internal static bool RestartRequired(string key) =>
        RestartSections.Any(section => MatchesSection(key, section));

    private static bool MatchesSection(string key, string section) =>
        key.Equals(section, StringComparison.OrdinalIgnoreCase)
        || (key.Length > section.Length && key[section.Length] == '.'
            && key.StartsWith(section, StringComparison.OrdinalIgnoreCase));

    private static bool IsNumber(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte)
               || type == typeof(float) || type == typeof(double) || type == typeof(decimal)
               || type == typeof(uint) || type == typeof(ulong) || type == typeof(ushort);
    }
}
