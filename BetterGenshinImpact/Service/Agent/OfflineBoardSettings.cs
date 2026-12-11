using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoArtifactSalvage;
using BetterGenshinImpact.GameTask.AutoDomain;
using Newtonsoft.Json;

namespace BetterGenshinImpact.Service.Agent;

/// <summary>Editable values of the native one-dragon controls for one step in the offline board.</summary>
public sealed class OfflineBoardSettings
{
    public OneDragonFlowConfig OneDragon { get; init; } = new();
    public AutoDomainConfig AutoDomainConfig { get; init; } = new();
    public AutoArtifactSalvageConfig AutoArtifactSalvageConfig { get; init; } = new();

    internal static bool HasEditor(string entry) => entry is "craft_resin" or "auto_domain" or "auto_boss" or
        "auto_ley_line_outcrop" or "claim_daily_rewards" or "claim_serenitea_pot_rewards";

    internal static OfflineBoardSettings Load(string? json) => json is null ? new() : Parse(json);

    internal static OfflineBoardSettings FromDefaults(OneDragonFlowConfig? template, AllConfig? defaults) =>
        new()
        {
            OneDragon = template ?? new(),
            AutoDomainConfig = defaults?.AutoDomainConfig ?? new(),
            AutoArtifactSalvageConfig = defaults?.AutoArtifactSalvageConfig ?? new()
        };

    internal static OfflineBoardSettings Parse(string json)
    {
        var settings = JsonConvert.DeserializeObject<OfflineBoardSettings>(json);
        if (settings?.OneDragon is null || settings.AutoDomainConfig is null || settings.AutoArtifactSalvageConfig is null)
            throw new PlanException("invalid_step_settings", "步骤设置文件为空或缺少必要设置。");
        return settings;
    }

    internal string Serialize() => JsonConvert.SerializeObject(this);

    internal string? Summary(string entry) => entry switch
    {
        "craft_resin" => $"{OneDragon.CraftingBenchCountry} · 合成后保留 {OneDragon.MinResinToKeep} 点原粹树脂",
        "auto_domain" => OneDragon.WeeklyDomainEnabled ? "按星期设置秘境" : $"{(string.IsNullOrWhiteSpace(OneDragon.DomainName) ? "未选择秘境" : OneDragon.DomainName)} · 每日秘境",
        "auto_boss" => $"{(string.IsNullOrWhiteSpace(OneDragon.AutoBossName) ? "未选择首领" : OneDragon.AutoBossName)} · " +
            (OneDragon.AutoBossSpecifyRunCount ? $"计划 {OneDragon.AutoBossRunCount} 轮" : "按树脂余量"),
        "auto_ley_line_outcrop" => OneDragon.LeyLineRunCount > 0 ? $"计划 {OneDragon.LeyLineRunCount} 次" : "沿用原生次数",
        "claim_daily_rewards" => OneDragon.AdventurersGuildCountry,
        "claim_serenitea_pot_rewards" => OneDragon.SereniteaPotTpType,
        _ => null
    };
}
