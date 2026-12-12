using System;
using System.IO;
using System.Text.RegularExpressions;
using BetterGenshinImpact.Core.Config;

namespace BetterGenshinImpact.Service.Agent;

/// <summary>
/// BackpackScanner 文本报告路径约定（与脚本 <c>recordPaths</c> 对齐）。
/// 「账户名称」只决定 <c>record/&lt;账户名&gt;/</c> 子目录，绝不是 UID。
/// </summary>
internal static class BackpackScannerReportPaths
{
    internal const string ScriptFolderName = "BackpackScanner";
    internal const string DefaultAccountName = "默认账户";
    internal const string ResultFileName = "扫描结果.txt";

    private static readonly Regex ReservedDevice = new(
        @"^(?:CON|PRN|AUX|NUL|COM[1-9\u00B9\u00B2\u00B3]|LPT[1-9\u00B9\u00B2\u00B3])(?:\.|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>与脚本 recordPaths 相同的账户目录名清洗。</summary>
    internal static string SanitizeAccountFolderName(string? account)
    {
        var name = (account ?? "").Trim();
        var cleaned = new char[name.Length];
        var n = 0;
        foreach (var ch in name)
        {
            if (ch is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || ch < 32)
                continue;
            cleaned[n++] = ch;
        }
        name = new string(cleaned, 0, n).Trim('.', ' ');
        name = name[..Math.Min(name.Length, 40)].TrimEnd('.', ' ');
        if (ReservedDevice.IsMatch(name)) name = "";
        return name;
    }

    internal static string ResolveResultPath(string scriptRoot, string? accountName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scriptRoot);
        var folder = SanitizeAccountFolderName(accountName ?? DefaultAccountName);
        var recordRoot = string.IsNullOrEmpty(folder)
            ? Path.Combine(scriptRoot, ScriptFolderName, "record")
            : Path.Combine(scriptRoot, ScriptFolderName, "record", folder);
        return Path.Combine(recordRoot, ResultFileName);
    }

    internal static string ResolveResultPathFromGlobal(string? accountName) =>
        ResolveResultPath(Global.ScriptPath(), accountName);
}
