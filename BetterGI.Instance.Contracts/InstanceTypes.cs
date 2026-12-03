using System;
using System.Runtime.Versioning;
using System.Security.Principal;
using BetterGenshinImpact.Service.Agent;

namespace BetterGenshinImpact.Service.Instance;

public enum BetterGiInstanceType
{
    Primary,
    ChildSession,
    WebView
}

public sealed class InstanceEndpoint
{
    public BetterGiInstanceType InstanceType { get; init; }

    public int ProcessId { get; init; }

    public int WindowsSessionId { get; init; }

    public DateTimeOffset StartedAt { get; init; }

    /// <summary>
    /// 网页版实例的实例名，其他实例为 null。只用于识别和展示，同名互斥由实例名互斥体保证
    /// </summary>
    public string? InstanceName { get; init; }
}

public static class InstancePipeNames
{
    [SupportedOSPlatform("windows")]
    public static string ForCurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var userSid = identity.User
                      ?? throw new InvalidOperationException("无法取得当前 Windows 用户 SID。");
        return ForUserSid(userSid.Value);
    }

    public static string ForUserSid(string userSid)
    {
        if (string.IsNullOrWhiteSpace(userSid))
        {
            throw new ArgumentException("Windows 用户 SID 不能为空。", nameof(userSid));
        }

        return $"{BetterGiChannel.PipePrefix}{userSid}.root";
    }
}
