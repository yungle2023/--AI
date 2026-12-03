namespace BetterGenshinImpact.Service.Agent;

/// <summary>
/// 模块化新版固定渠道常量与随包布局约定。
/// </summary>
public static class BetterGiChannel
{
    public const string ChannelId = "modular";
    public const string AppDisplayName = "BetterGI.Modular";
    public const string InstallerKeyName = "BetterGI_Modular";
    public const string PipePrefix = "BetterGI.Modular.v2.user-";
    public const string WebViewMutexPrefix = @"Local\BetterGI.Modular.WebView.";
    public const string UrlProtocolScheme = "BetterGIModular";
    public const string McpServerName = "bettergi_modular";
    public const string MainExecutableName = "BetterGI.exe";
    public const string AutomationFolderName = "Automation";
    public const string McpBridgeExecutableName = "BetterGI.McpBridge.exe";
    public const string McpBridgeRelativePath = @"Automation\BetterGI.McpBridge.exe";
    public const string SkillsRelativeDir = @"Automation\skills";
    public const int AgentApiVersion = 1;
}
