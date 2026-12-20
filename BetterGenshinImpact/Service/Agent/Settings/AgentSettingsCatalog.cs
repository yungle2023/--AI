using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using BetterGenshinImpact.Core.Config;

namespace BetterGenshinImpact.Service.Agent;

internal sealed record AgentSettingChange(SettingLeaf Leaf, JsonNode? Value, Action<AllConfig> Apply);

internal sealed record AgentSettingDiff(SettingLeaf Leaf, JsonNode? Before, JsonNode? After, bool Indirect);

internal sealed record AgentSettingsSaveResult(
    string? ErrorCode, long Revision, IReadOnlyList<AgentSettingDiff> Changes, string? Detail = null);

internal sealed record SettingStep(string JsonName, string ClrName, Type PropertyType, Func<object, object?> Get, Action<object, object?>? Set);

/// <summary>一个可读写的设置叶子字段。</summary>
internal sealed class SettingLeaf
{
    public required string Key { get; init; }
    public required string[] JsonPath { get; init; }
    public required SettingStep[] Steps { get; init; }
    public required Type ValueType { get; init; }
    public required string Type { get; init; }
    public required string Policy { get; init; }
    public required bool HighRisk { get; init; }
    public required bool RestartRequired { get; init; }
    public string Label { get; init; } = "";
    public string Page { get; init; } = "";
    public string Description { get; init; } = "";
    public JsonNode? Default { get; init; }
    public (string Name, long Value)[]? EnumValues { get; init; }
    public bool UsesStringEnum { get; init; }

    public bool IsSecret => Policy == AgentSettingsPolicy.Secret;
    public bool CanWrite => Policy != AgentSettingsPolicy.ReadOnly;

    /// <summary>沿路径取到包含该字段的父对象；若中间容器为 null 且可实例化，则自动创建并挂回。</summary>
    public object? ResolveParent(AllConfig config, bool createMissing = false)
    {
        object? current = config;
        for (var i = 0; i < Steps.Length - 1; i++)
        {
            if (current is null)
            {
                return null;
            }

            var next = Steps[i].Get(current);
            if (next is null && createMissing && Steps[i].Set is not null)
            {
                next = Activator.CreateInstance(Steps[i].PropertyType);
                Steps[i].Set!(current, next);
            }

            current = next;
        }

        return current;
    }
}

/// <summary>
/// 从 <see cref="ConfigService.JsonOptions"/> 的类型信息枚举 AllConfig 的全部叶子设置，
/// 并合并构建期生成的 settings-catalog.json 中的标签、页面和说明。
/// </summary>
internal sealed class AgentSettingsCatalog
{
    private static readonly Lazy<AgentSettingsCatalog> Shared = new(() => new AgentSettingsCatalog());

    internal static AgentSettingsCatalog Instance => Shared.Value;

    private readonly Dictionary<string, SettingLeaf> _byKey = new(StringComparer.OrdinalIgnoreCase);

    internal IReadOnlyList<SettingLeaf> Leaves { get; }

    private AgentSettingsCatalog()
    {
        var texts = CatalogTexts.Load();
        JsonObject? defaults = null;
        try
        {
            defaults = System.Text.Json.JsonSerializer.SerializeToNode(new AllConfig(), ConfigService.JsonOptions)?.AsObject();
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine($"默认设置读取失败：{e.Message}");
        }

        var leaves = new List<SettingLeaf>();
        Walk(ConfigService.JsonOptions.GetTypeInfo(typeof(AllConfig)), [], leaves, texts, defaults, 0);
        Leaves = leaves;
        foreach (var leaf in leaves)
        {
            _byKey.TryAdd(leaf.Key, leaf);
        }
    }

    internal SettingLeaf? Find(string key) => _byKey.GetValueOrDefault(key);

    private static void Walk(JsonTypeInfo info, List<SettingStep> prefix, List<SettingLeaf> leaves,
        CatalogTexts texts, JsonObject? defaults, int depth)
    {
        if (depth > 6)
        {
            return;
        }

        foreach (var property in info.Properties)
        {
            if (property.Get is null)
            {
                continue;
            }

            var member = property.AttributeProvider as MemberInfo;
            var clrName = member?.Name ?? property.Name;
            var type = property.PropertyType;
            var steps = new List<SettingStep>(prefix) { new(property.Name, clrName, type, property.Get, property.Set) };
            var childInfo = ConfigService.JsonOptions.GetTypeInfo(type);
            if (IsContainer(type, childInfo))
            {
                Walk(childInfo, steps, leaves, texts, defaults, depth + 1);
                continue;
            }

            var jsonPath = steps.Select(step => step.JsonName).ToArray();
            var key = string.Join('.', jsonPath);
            var canSet = property.Set is not null && steps.Take(steps.Count - 1).All(step => step.Get is not null);
            var clrPath = string.Join('.', steps.Select(step => step.ClrName));
            var declaring = member?.DeclaringType?.FullName;
            var (label, page, description) = texts.Lookup(clrPath, declaring is null ? null : $"{declaring}.{clrName}");
            var policy = AgentSettingsPolicy.Classify(key, clrName, type, canSet);
            var enumType = Nullable.GetUnderlyingType(type) ?? type;
            (string Name, long Value)[]? enumValues = null;
            if (enumType.IsEnum)
            {
                enumValues = Enum.GetNames(enumType)
                    .Select(name => (name, Convert.ToInt64(Enum.Parse(enumType, name))))
                    .ToArray();
            }

            var defaultNode = ReadDefault(defaults, jsonPath);
            var usesStringEnum = enumType.IsEnum && (
                (defaultNode is JsonValue dv && dv.GetValueKind() == JsonValueKind.String)
                || member?.GetCustomAttribute<System.Text.Json.Serialization.JsonConverterAttribute>()?.ConverterType?.Name.Contains("StringEnum", StringComparison.OrdinalIgnoreCase) == true);

            leaves.Add(new SettingLeaf
            {
                Key = key,
                JsonPath = jsonPath,
                Steps = steps.ToArray(),
                ValueType = type,
                Type = TypeName(type),
                Policy = policy,
                HighRisk = AgentSettingsPolicy.IsHighRisk(key),
                RestartRequired = AgentSettingsPolicy.RestartRequired(key),
                Label = label,
                Page = page,
                Description = description,
                Default = defaultNode,
                EnumValues = enumValues,
                UsesStringEnum = usesStringEnum
            });
        }
    }

    private static JsonNode? ReadDefault(JsonObject? defaults, string[] path)
    {
        JsonNode? node = defaults;
        foreach (var segment in path)
        {
            node = (node as JsonObject)?[segment];
            if (node is null)
            {
                return null;
            }
        }

        return node.DeepClone();
    }

    private static bool IsContainer(Type type, JsonTypeInfo info) =>
        info.Kind == JsonObjectKind() && type.Assembly == typeof(AllConfig).Assembly && !type.IsEnum
        && !typeof(IEnumerable).IsAssignableFrom(type);

    private static JsonTypeInfoKind JsonObjectKind() => JsonTypeInfoKind.Object;

    private static string TypeName(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(bool)) return "bool";
        if (type.IsEnum) return "enum";
        if (type == typeof(string)) return "string";
        if (type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte)
            || type == typeof(uint) || type == typeof(ulong) || type == typeof(ushort)) return "int";
        if (type == typeof(float) || type == typeof(double) || type == typeof(decimal)) return "number";
        if (typeof(IDictionary).IsAssignableFrom(type)) return "object";
        if (typeof(IEnumerable).IsAssignableFrom(type)) return "array";
        return "object";
    }

    private sealed class CatalogTexts
    {
        private readonly Dictionary<string, (string Page, string Label, string Description)> _ui = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _docs = new(StringComparer.Ordinal);

        internal static CatalogTexts Load()
        {
            var texts = new CatalogTexts();
            try
            {
                using var stream = typeof(AgentSettingsCatalog).Assembly.GetManifestResourceStream("BetterGI.SettingsCatalog.json");
                if (stream is null)
                {
                    return texts;
                }

                var root = JsonNode.Parse(stream)?.AsObject();
                foreach (var (key, node) in root?["ui"]?.AsObject() ?? [])
                {
                    texts._ui[key] = (node?["page"]?.GetValue<string>() ?? "", node?["label"]?.GetValue<string>() ?? "",
                        node?["description"]?.GetValue<string>() ?? "");
                }

                foreach (var (key, node) in root?["docs"]?.AsObject() ?? [])
                {
                    texts._docs[key] = node?["summary"]?.GetValue<string>() ?? "";
                }
            }
            catch (Exception e)
            {
                System.Diagnostics.Debug.WriteLine($"设置说明读取失败：{e.Message}");
            }

            return texts;
        }

        internal (string Label, string Page, string Description) Lookup(string clrPath, string? docKey)
        {
            var label = "";
            var page = "";
            var description = "";
            if (_ui.TryGetValue(clrPath, out var ui))
            {
                (page, label, description) = ui;
            }

            if (docKey is not null && _docs.TryGetValue(docKey, out var summary))
            {
                if (string.IsNullOrEmpty(description))
                {
                    description = summary;
                }
            }

            return (label, page, description);
        }
    }
}
