using System.ComponentModel;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Service.Agent;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace BetterGI.McpBridge;

public sealed partial class BridgeMcpTools
{
    [McpServerTool(Name = "list_settings", ReadOnly = true)]
    [Description("搜索或分页浏览 BetterGI 主配置（User/config.json）的全部设置目录及当前值。修改设置的标准流程：先用 list_settings 搜索确认键名、类型和可选值，再用 get_settings 读取当前值与 revision，最后用 set_settings 提交。密钥类设置只返回 {isSet}，不返回明文；notCovered 字段列出当前未纳入本工具的独立配置文件。")]
    public Task<string> ListSettingsAsync(
        [Description("可选。按空格分隔的关键词，同时匹配键名、界面标签、说明和页面名（不区分大小写，全部命中）。")] string? query = null,
        [Description("可选。按页面名筛选，例如 实时触发、独立任务。")] string? page = null,
        [Description("可选。按配置节前缀筛选，例如 autoPickConfig. 或 autoDomainConfig.。")] string? section = null,
        [Description("可选。分页起始偏移，默认 0。")] int offset = 0,
        [Description("可选。每页条数（1～200），默认 50。")] int limit = 50,
        CancellationToken ct = default)
        => SendPlanAsync(AgentOperations.ListSettings, new { query, page, section, offset, limit }, ct);

    [McpServerTool(Name = "get_settings", ReadOnly = true)]
    [Description("一次读取多个主配置设置键的当前值和当前 revision。密钥类设置只返回 {isSet: true|false}，不返回明文。")]
    public Task<string> GetSettingsAsync(
        [Description("要读取的设置键列表（至少 1 项），键名来自 list_settings。")] string[] keys,
        CancellationToken ct = default)
        => SendPlanAsync(AgentOperations.GetSettings, new { keys }, ct);

    [McpServerTool(Name = "set_settings")]
    [Description("批量修改 BetterGI 主配置设置。全部校验通过才原子落盘并同步界面；须传入 get_settings 或 list_settings 返回的 revision。支持 dryRun=true 先预演对比而不落盘。AI 自身权限（agentAccessConfig.*）和只读项禁止修改；密钥类可写入但记录中会打码；高风险项（启动、硬件加速、热键、按键绑定、开发选项、子会话）允许直接修改，但会记入修改记录供玩家在软件「连接 AI → AI 设置修改记录」一键撤销。")]
    public Task<string> SetSettingsAsync(
        [Description("键到新值的 JSON 对象，例如 {\"autoPickConfig.pickKey\": \"G\", \"autoPickConfig.enabled\": true}。枚举支持传名称或数值。")] JsonElement changes,
        [Description("读取设置时拿到的当前 revision，防止覆盖玩家并发修改。")] long expectedRevision,
        [Description("可选。true 预演设置与联动变化，检查 changes 的 before/after 和 indirect。预演不落盘、不改界面、不记修改记录。默认 false。")] bool dryRun = false,
        CancellationToken ct = default)
        => SendPlanAsync(AgentOperations.SetSettings, new JObject
        {
            ["changes"] = ReadJsonToken(changes),
            ["expectedRevision"] = expectedRevision,
            ["dryRun"] = dryRun
        }, ct);

    [McpServerTool(Name = "list_setting_changes", ReadOnly = true)]
    [Description("只读查询 AI 修改主配置的历史记录（时间倒序，密钥已打码）。撤销操作仅限玩家在软件「连接 AI → AI 设置修改记录」界面执行。")]
    public Task<string> ListSettingChangesAsync(
        [Description("可选。返回最近条数（1～200），默认 20。")] int limit = 20,
        CancellationToken ct = default)
        => SendPlanAsync(AgentOperations.ListSettingChanges, new { limit }, ct);
}
