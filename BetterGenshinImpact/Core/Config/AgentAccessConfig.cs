using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterGenshinImpact.Core.Config;

/// <summary>
/// 外部 AI 智能体本机接入配置。
/// </summary>
[Serializable]
public partial class AgentAccessConfig : ObservableObject
{
    /// <summary>
    /// 是否允许本机外部 AI 客户端通过随包桥接访问当前软件实例。
    /// </summary>
    [ObservableProperty]
    private bool _enabled = true;

    [ObservableProperty] private bool _allowWrite = true;
    [ObservableProperty] private bool _allowExecute = true;

    /// <summary>
    /// 玩家在「连接 AI」页面上次选中的客户端标识。
    /// </summary>
    [ObservableProperty]
    private string _selectedClientId = "claude_desktop";
}
