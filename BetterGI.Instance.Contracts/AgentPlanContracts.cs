using System;

namespace BetterGenshinImpact.Service.Agent;

public sealed record AgentPlanEntry(string DriverType, string EntryRef, string DisplayName, bool RequiresTemplate);
public sealed record AgentPlanStep(string StepId, string DriverType, string EntryRef, string DisplayName,
    bool Enabled, string ParameterSource = "", string? OfflineSettingsJson = null);
public sealed record AgentAccountPlan(string Uid, string Day, long PlanRevision, string? TemplateName,
    DateTimeOffset UpdatedAt, string UpdatedBy, AgentPlanStep[] Steps)
{
    public string? OfflineConfigurationId { get; init; }
    public string? OfflineNextStepId { get; init; }
    public int SchemaVersion => 1;
    public string PlanId => $"{Uid}/{Day}";
}
public sealed record AgentPlanCatalog(string[] Accounts, string[] Templates, AgentPlanEntry[] Entries);
public sealed record AgentImportResult(AgentAccountPlan Plan, string[] Warnings);
public sealed record AgentPlanBatchEntry(string Uid, string? Day, long ExpectedPlanRevision);
public sealed record AgentInputAsset(string Kind, string AssetRef, string Sha256);
public sealed record AgentRunStepSnapshot(string StepId, int Order, string DriverType, string EntryRef,
    string DisplayName, bool Enabled, string State, string ParameterSource, DateTimeOffset? StartedAt = null,
    DateTimeOffset? EndedAt = null, string? ErrorCode = null, string? Detail = null);

public sealed record AgentAccountRunSnapshot(string Uid, string Day, long PlanRevision, AgentInputAsset[] Assets,
    AgentRunStepSnapshot[] Steps, string State = "pending", int? ExecutionOrder = null, string? ObservedUid = null,
    DateTimeOffset? StartedAt = null, DateTimeOffset? EndedAt = null, string? ErrorCode = null, string? Message = null)
{
    public string PlanId => $"{Uid}/{Day}";
}
