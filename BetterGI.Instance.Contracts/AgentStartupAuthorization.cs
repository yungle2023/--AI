using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace BetterGenshinImpact.Service.Agent;

internal enum StartupAuthorizationState
{
    UnsupportedLocation,
    NotAuthorized,
    AuthorizedAndReady,
    ShortcutMissing,
    MismatchedTask
}

internal sealed record StartupAuthorizationInspection(
    StartupAuthorizationState State,
    bool CanEnable,
    bool CanRevoke,
    string StatusMessage,
    string? RegisteredExecutablePath = null);

[SupportedOSPlatform("windows")]
internal static class AgentStartupAuthorization
{
    private const int ExecuteAction = 0;
    private const int CreateTask = 2;
    private const int DontAddPrincipalAce = 0x10;
    private const int InteractiveToken = 3;
    private const int HighestRunLevel = 1;
    private const int RunInSession = 0x4;
    private const int FileNotFound = unchecked((int)0x80070002);
    private const int PathNotFound = unchecked((int)0x80070003);
    private const string Description = "BetterGI.Modular 本机启动授权";
    private const string ShortcutFileName = "BetterGI.Modular（免 UAC 启动）.lnk";
    private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const int GenericAll = 0x10000000;
    private const int GenericWriteOrAll = 0x50000000;
    private const FileSystemRights ChangeRights = FileSystemRights.Write | FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
    private const FileSystemRights DangerousAncestorRights = FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    private static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier UsersSid = new(WellKnownSidType.BuiltinUsersSid, null);

    private static readonly string[] HighFrequencyDataDirectories =
    [
        "log",
        "WebView2Data",
        Path.Combine("User", "AgentRuns"),
        Path.Combine("User", "Cache"),
        Path.Combine("User", "Temp")
    ];

    private static string ProgramFiles => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static string SchedulerExecutable => Path.Combine(Environment.SystemDirectory, "schtasks.exe");

    private static string NormalizeDirectory(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static string ShortcutPathFor(string installRoot) =>
        Path.Combine(NormalizeDirectory(installRoot), ShortcutFileName);

    private static string ExecutablePathFor(string installRoot) =>
        Path.Combine(NormalizeDirectory(installRoot), BetterGiChannel.MainExecutableName);

    internal static bool IsFormalInstall(string path) =>
        !string.IsNullOrWhiteSpace(path) && CanAuthorizeInstallRoot(path, out _);

    internal static bool ShouldKeepFolderProtected(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var full = NormalizeDirectory(path);
        if (!string.IsNullOrWhiteSpace(ProgramFiles) && IsSameOrDescendantPath(full, ProgramFiles))
            return true;
        if (CanAuthorizeInstallRoot(full, out _))
            return true;
        try
        {
            using var scheduler = new SchedulerConnection();
            var task = scheduler.InspectTask(full);
            return task.Exists && task.MatchesCurrentInstall;
        }
        catch
        {
            return false;
        }
    }

    internal static StartupAuthorizationInspection Inspect(string installRoot)
    {
        if (string.IsNullOrWhiteSpace(installRoot))
        {
            return new(StartupAuthorizationState.UnsupportedLocation, false, false, "无效的安装目录。");
        }

        var normalizedRoot = NormalizeDirectory(installRoot);
        var candidateAllowed = CanAuthorizeInstallRoot(normalizedRoot, out var disallowReason);

        using var scheduler = new SchedulerConnection();
        var task = scheduler.InspectTask(normalizedRoot);

        if (!task.Exists)
        {
            return candidateAllowed
                ? new(StartupAuthorizationState.NotAuthorized, true, false,
                    $"尚未授权。可在「{normalizedRoot}」开启免 UAC 启动。")
                : new(StartupAuthorizationState.UnsupportedLocation, false, false, disallowReason!);
        }

        if (!task.MatchesCurrentInstall)
        {
            var registered = string.IsNullOrWhiteSpace(task.RegisteredExecutablePath)
                ? "未知路径"
                : task.RegisteredExecutablePath;
            var message = candidateAllowed
                ? $"检测到旧的启动授权指向「{registered}」与当前目录不一致。可点击「撤销授权」清理，或直接点击「开启免 UAC 启动」重新绑定到当前目录。"
                : $"检测到已有启动授权指向「{registered}」，当前运行位置不支持直接启用授权（{disallowReason}），但可点击「撤销授权」清理旧任务。";
            return new(StartupAuthorizationState.MismatchedTask, candidateAllowed, true, message, task.RegisteredExecutablePath);
        }

        if (!candidateAllowed)
        {
            return new(StartupAuthorizationState.MismatchedTask, false, true,
                $"已有启动授权已匹配当前路径，但当前安装位置不满足安全条件（{disallowReason}）。建议撤销授权并迁移到受保护目录。",
                task.RegisteredExecutablePath);
        }

        var shortcutReady = IsMatchingShortcut(ShortcutPathFor(normalizedRoot), scheduler.ShortcutArguments);
        return shortcutReady
            ? new(StartupAuthorizationState.AuthorizedAndReady, false, true,
                "已授权。BetterGI 完全退出后，AI 可直接唤醒本软件，也可使用安装目录内的专用快捷方式。",
                task.RegisteredExecutablePath)
            : new(StartupAuthorizationState.ShortcutMissing, true, true,
                "已注册启动授权，但专用快捷方式缺失。可重新生成或撤销授权。",
                task.RegisteredExecutablePath);
    }

    internal static (bool Authorized, bool ShortcutReady) GetStatus(string? installRoot = null)
    {
        var inspection = Inspect(installRoot ?? AppContext.BaseDirectory);
        return (inspection.CanRevoke, inspection.State == StartupAuthorizationState.AuthorizedAndReady);
    }

    internal static void Enable(string? installRoot = null)
    {
        var targetRoot = NormalizeDirectory(installRoot ?? AppContext.BaseDirectory);
        var targetExe = ExecutablePathFor(targetRoot);

        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) ||
            !string.Equals(NormalizeDirectory(AppContext.BaseDirectory), targetRoot, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Environment.ProcessPath, targetExe, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("请以管理员身份从当前安装目录的 BetterGI.exe 开启授权。");
        }

        if (!CanAuthorizeInstallRoot(targetRoot, out var disallowReason))
        {
            throw new InvalidOperationException(disallowReason);
        }

        var installDir = new DirectoryInfo(targetRoot);
        VerifyAncestorChain(installDir);
        HardenInstallationDirectory(installDir);

        using var scheduler = new SchedulerConnection();
        var existing = scheduler.InspectTask(targetRoot);
        var createdFreshTask = !existing.Exists;
        if (existing.Exists && !existing.MatchesCurrentInstall)
        {
            scheduler.Delete();
            createdFreshTask = true;
        }

        if (createdFreshTask)
        {
            scheduler.Register(targetRoot, targetExe);
        }

        try
        {
            var shortcutPath = ShortcutPathFor(targetRoot);
            SaveShortcut(shortcutPath, targetExe, scheduler.ShortcutArguments);
            EnsureTrustedEntryOwnershipAndInheritance(new FileInfo(shortcutPath));
            VerifyProtectedInstallation(targetRoot);
        }
        catch
        {
            if (createdFreshTask)
            {
                try { scheduler.Delete(); }
                catch { }
            }

            throw;
        }
    }

    internal static bool TryLaunch(string installRoot, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(installRoot)) return false;
        var normalizedRoot = NormalizeDirectory(installRoot);
        if (!CanAuthorizeInstallRoot(normalizedRoot, out _)) return false;

        using var scheduler = new SchedulerConnection();
        return scheduler.TryRun(normalizedRoot, cancellationToken);
    }

    internal static void Disable(string? installRoot = null)
    {
        using var scheduler = new SchedulerConnection();
        var current = string.IsNullOrWhiteSpace(installRoot) ? AppContext.BaseDirectory : installRoot;
        var inspection = scheduler.InspectTask(NormalizeDirectory(current));
        if (inspection.Exists)
        {
            scheduler.Delete();
        }

        // 即使计划任务已清理或目标曾迁移，也同步移除当前目录与旧注册目录内的匹配快捷方式。
        DeleteMatchingShortcutIfExists(current, scheduler.ShortcutArguments);
        if (!string.IsNullOrWhiteSpace(inspection.RegisteredWorkingDirectory) &&
            !string.Equals(NormalizeDirectory(inspection.RegisteredWorkingDirectory), NormalizeDirectory(current),
                StringComparison.OrdinalIgnoreCase))
        {
            DeleteMatchingShortcutIfExists(inspection.RegisteredWorkingDirectory, scheduler.ShortcutArguments);
        }
    }

    private static void DeleteMatchingShortcutIfExists(string directory, string shortcutArguments)
    {
        try
        {
            var shortcutPath = ShortcutPathFor(directory);
            if (IsMatchingShortcut(shortcutPath, shortcutArguments))
            {
                File.Delete(shortcutPath);
            }
        }
        catch
        {
        }
    }

    internal static bool CanAuthorizeInstallRoot(string installRoot, out string? disallowReason)
    {
        if (!ValidateCandidateInstallDirectory(installRoot, forbiddenRoots: null, requireBinaries: true, out disallowReason))
        {
            return false;
        }

        try
        {
            VerifyAncestorChain(new DirectoryInfo(NormalizeDirectory(installRoot)));
            disallowReason = null;
            return true;
        }
        catch (InvalidOperationException ex)
        {
            disallowReason = ex.Message;
            return false;
        }
    }

    internal static bool ValidateCandidateInstallDirectory(
        string installRoot,
        string[]? forbiddenRoots,
        bool requireBinaries,
        out string? disallowReason)
    {
        if (string.IsNullOrWhiteSpace(installRoot))
        {
            disallowReason = "安装路径为空。";
            return false;
        }

        string normalized;
        try
        {
            if (!Path.IsPathFullyQualified(installRoot))
            {
                disallowReason = "免 UAC 启动授权要求完整的绝对安装路径。";
                return false;
            }
            normalized = NormalizeDirectory(installRoot);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            disallowReason = $"安装路径无效：{ex.Message}";
            return false;
        }

        var root = Path.GetPathRoot(normalized);
        if (string.IsNullOrWhiteSpace(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
        {
            disallowReason = "不能在网络共享路径开启免 UAC 启动授权。";
            return false;
        }

        var dirInfo = new DirectoryInfo(normalized);
        if (dirInfo.Parent is null)
        {
            disallowReason = "不能直接安装在磁盘根目录开启免 UAC 启动授权。";
            return false;
        }

        try
        {
            if (new DriveInfo(root).DriveType != DriveType.Fixed)
            {
                disallowReason = "仅支持在本地固定磁盘上开启免 UAC 启动授权。";
                return false;
            }
        }
        catch (ArgumentException)
        {
            disallowReason = "无法识别安装路径所在的本地磁盘。";
            return false;
        }

        var blockedPaths = forbiddenRoots ?? BuildDefaultForbiddenRoots();
        foreach (var blocked in blockedPaths)
        {
            if (!string.IsNullOrWhiteSpace(blocked) && IsSameOrDescendantPath(normalized, blocked))
            {
                disallowReason = $"不能在用户个人或临时目录（{NormalizeDirectory(blocked)}）内开启免 UAC 启动授权，请安装到 Program Files 或独立受保护目录。";
                return false;
            }
        }

        if (LooksLikeBuildOrSourceTree(dirInfo))
        {
            disallowReason = "检测到当前位于源码、构建产物或工作区目录，请在正式安装目录开启授权。";
            return false;
        }

        if (requireBinaries)
        {
            var mainExe = ExecutablePathFor(normalized);
            var bridgeExe = Path.Combine(normalized, BetterGiChannel.McpBridgeRelativePath);
            if (!File.Exists(mainExe) || !File.Exists(bridgeExe))
            {
                disallowReason = "安装目录缺少 BetterGI.exe 或随包 MCP 桥接程序，请通过安装程序完整安装。";
                return false;
            }
        }

        disallowReason = null;
        return true;
    }

    private static string[] BuildDefaultForbiddenRoots()
    {
        return new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Path.GetTempPath()
            }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool IsSameOrDescendantPath(string candidate, string ancestor)
    {
        var normCandidate = NormalizeDirectory(candidate);
        var normAncestor = NormalizeDirectory(ancestor);
        if (string.Equals(normCandidate, normAncestor, StringComparison.OrdinalIgnoreCase))
            return true;
        var prefix = normAncestor.EndsWith(Path.DirectorySeparatorChar)
            ? normAncestor
            : normAncestor + Path.DirectorySeparatorChar;
        return normCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeBuildOrSourceTree(DirectoryInfo dir)
    {
        var full = dir.FullName;
        var segments = full.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segments.Any(s => string.Equals(s, "bin", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(s, "obj", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(s, ".local", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        for (var cursor = dir; cursor is not null; cursor = cursor.Parent)
        {
            if (Directory.Exists(Path.Combine(cursor.FullName, ".git")) ||
                File.Exists(Path.Combine(cursor.FullName, "BetterGenshinImpact.csproj")) ||
                File.Exists(Path.Combine(cursor.FullName, "BetterGenshinImpact.sln")))
            {
                return true;
            }
        }

        return false;
    }

    private static void VerifyAncestorChain(DirectoryInfo installDir)
    {
        for (var parent = installDir.Parent; parent is not null; parent = parent.Parent)
        {
            if (!parent.Exists)
                throw new InvalidOperationException($"父目录不存在：{parent.FullName}");
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"父目录「{parent.FullName}」包含重解析链接，请更换受保护安装路径。");

            var security = parent.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            var owner = (SecurityIdentifier)security.GetOwner(typeof(SecurityIdentifier))!;
            if (!IsTrusted(owner))
            {
                throw new InvalidOperationException(
                    $"父目录「{parent.FullName}」的所有者不是管理员或系统账户，普通程序可能替换安装目录。请安装到 Program Files 或在磁盘根目录安装。");
            }

            var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>();
            if (rules.Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                (((int)rule.FileSystemRights & GenericAll) != 0 || (rule.FileSystemRights & DangerousAncestorRights) != 0) &&
                !IsTrusted((SecurityIdentifier)rule.IdentityReference)))
            {
                throw new InvalidOperationException(
                    $"父目录「{parent.FullName}」允许非管理员账户修改或删除子目录。请使用 Program Files 或仅管理员可写的父目录。");
            }
        }
    }

    private static void HardenInstallationDirectory(DirectoryInfo installDir)
    {
        EnsureNoReparsePointsRecursive(installDir);

        var rootSecurity = installDir.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        rootSecurity.SetOwner(AdministratorsSid);
        rootSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (FileSystemAccessRule existing in rootSecurity.GetAccessRules(true, false, typeof(SecurityIdentifier)))
        {
            rootSecurity.RemoveAccessRule(existing);
        }

        const InheritanceFlags allChildren = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        rootSecurity.AddAccessRule(new FileSystemAccessRule(SystemSid, FileSystemRights.FullControl, allChildren, PropagationFlags.None, AccessControlType.Allow));
        rootSecurity.AddAccessRule(new FileSystemAccessRule(AdministratorsSid, FileSystemRights.FullControl, allChildren, PropagationFlags.None, AccessControlType.Allow));
        rootSecurity.AddAccessRule(new FileSystemAccessRule(UsersSid, FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, allChildren, PropagationFlags.None, AccessControlType.Allow));
        installDir.SetAccessControl(rootSecurity);

        NormalizeSubtreeSecurity(installDir);
    }

    private static void EnsureNoReparsePointsRecursive(DirectoryInfo directory)
    {
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"安装目录「{directory.FullName}」包含重解析链接，拒绝开启免 UAC 授权。");

        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            try
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException($"安装条目「{entry.FullName}」包含重解析链接，拒绝开启免 UAC 授权。");
                if (entry is DirectoryInfo child)
                    EnsureNoReparsePointsRecursive(child);
            }
            catch (Exception ex) when (IsTransientMissing(ex, entry.FullName))
            {
            }
        }
    }

    private static void NormalizeSubtreeSecurity(DirectoryInfo directory)
    {
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            try
            {
                EnsureTrustedEntryOwnershipAndInheritance(entry);
                if (entry is DirectoryInfo child)
                {
                    NormalizeSubtreeSecurity(child);
                }
            }
            catch (Exception ex) when (IsTransientMissing(ex, entry.FullName))
            {
            }
        }
    }

    private static void EnsureTrustedEntryOwnershipAndInheritance(FileSystemInfo entry)
    {
        FileSystemSecurity security;
        try
        {
            security = entry is DirectoryInfo dir
                ? dir.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
                : ((FileInfo)entry).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        }
        catch (Exception ex) when (IsTransientMissing(ex, entry.FullName))
        {
            return;
        }

        var owner = (SecurityIdentifier)security.GetOwner(typeof(SecurityIdentifier))!;
        var explicitRules = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()
            .ToArray();

        var needsUpdate = !IsTrusted(owner) || security.AreAccessRulesProtected || explicitRules.Length > 0;
        if (!needsUpdate) return;

        security.SetOwner(AdministratorsSid);
        security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
        foreach (var rule in explicitRules)
        {
            security.RemoveAccessRule(rule);
        }

        try
        {
            if (entry is DirectoryInfo directoryInfo)
                directoryInfo.SetAccessControl((DirectorySecurity)security);
            else
                ((FileInfo)entry).SetAccessControl((FileSecurity)security);
        }
        catch (Exception ex) when (IsTransientMissing(ex, entry.FullName))
        {
        }
    }

    private static bool IsTransientMissing(Exception ex, string path) =>
        ex is FileNotFoundException or DirectoryNotFoundException
        && !File.Exists(path)
        && !Directory.Exists(path);

    internal static bool IsTaskNotFoundException(Exception ex) =>
        ex is FileNotFoundException or DirectoryNotFoundException
        || ex.HResult is FileNotFound or PathNotFound;

    private static void VerifyProtectedInstallation(string installRoot, CancellationToken cancellationToken = default)
    {
        var installDir = new DirectoryInfo(NormalizeDirectory(installRoot));
        VerifyAncestorChain(installDir);
        VerifyProtectedEntry(installDir);

        foreach (var entry in installDir.EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is FileInfo file)
            {
                VerifyProtectedEntry(file);
                continue;
            }

            if (entry is not DirectoryInfo child) continue;
            if (IsHighFrequencyDataRoot(installDir.FullName, child.FullName))
            {
                VerifyProtectedEntry(child);
            }
            else if (string.Equals(child.Name, "User", StringComparison.OrdinalIgnoreCase))
            {
                VerifyProtectedUserDirectory(installDir.FullName, child, cancellationToken);
            }
            else
            {
                VerifyDirectoryTree(child, cancellationToken);
            }
        }
    }

    private static void VerifyProtectedUserDirectory(string installRoot, DirectoryInfo userDir, CancellationToken cancellationToken)
    {
        VerifyProtectedEntry(userDir);
        foreach (var entry in userDir.EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is FileInfo file)
            {
                if (string.Equals(file.Name, "config.json", StringComparison.OrdinalIgnoreCase))
                    VerifyProtectedEntry(file);
                else if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException($"安装位置包含重解析链接：{file.FullName}");
                continue;
            }

            if (entry is not DirectoryInfo subDir) continue;
            if (IsHighFrequencyDataRoot(installRoot, subDir.FullName))
            {
                VerifyProtectedEntry(subDir);
            }
            else if (string.Equals(subDir.Name, "ScriptGroup", StringComparison.OrdinalIgnoreCase))
            {
                VerifyDirectoryTree(subDir, cancellationToken);
            }
            else
            {
                VerifyProtectedEntry(subDir);
            }
        }
    }

    private static bool IsHighFrequencyDataRoot(string installRoot, string fullPath)
    {
        var relative = Path.GetRelativePath(installRoot, fullPath);
        return HighFrequencyDataDirectories.Any(d => string.Equals(relative, d, StringComparison.OrdinalIgnoreCase));
    }

    private static void VerifyDirectoryTree(DirectoryInfo directory, CancellationToken cancellationToken)
    {
        VerifyProtectedEntry(directory);
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is DirectoryInfo child)
                VerifyDirectoryTree(child, cancellationToken);
            else
                VerifyProtectedEntry(entry);
        }
    }

    private static void VerifyProtectedEntry(FileSystemInfo entry)
    {
        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"安装位置包含重解析链接：{entry.FullName}，请重新安装后再授权。");

        FileSystemSecurity security = entry is DirectoryInfo directory
            ? directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
            : ((FileInfo)entry).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var owner = (SecurityIdentifier)security.GetOwner(typeof(SecurityIdentifier))!;
        if (!IsTrusted(owner))
        {
            throw new InvalidOperationException($"受保护条目「{entry.FullName}」所有者未归属管理员，请重新在「连接 AI」页点击开启免 UAC 启动以加固权限。");
        }

        if (HasUntrustedWriteRules(security))
            throw new InvalidOperationException($"当前安装目录条目「{entry.FullName}」允许普通程序改写。请重新开启授权以收紧目录权限或使用受保护目录。");
    }

    private static bool HasUntrustedWriteRules(FileSystemSecurity security) =>
        new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl is null ||
        security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
            .Any(rule => rule.AccessControlType == AccessControlType.Allow &&
            (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
            (((int)rule.FileSystemRights & GenericWriteOrAll) != 0 || (rule.FileSystemRights & ChangeRights) != 0) &&
            !IsTrusted((SecurityIdentifier)rule.IdentityReference));

    internal static DirectoryInfo CreateDirectoryPreservingProtectedOwnership(string directoryPath)
    {
        var normalized = NormalizeDirectory(directoryPath);
        var current = new DirectoryInfo(normalized);
        if (current.Exists) return current;

        var pending = new Stack<DirectoryInfo>();
        for (var cursor = current; cursor is not null && !cursor.Exists; cursor = cursor.Parent)
        {
            pending.Push(cursor);
        }

        while (pending.Count > 0)
        {
            var next = pending.Pop();
            next.Create();
            next.Refresh();
            PreserveProtectedParentOwnership(next);
        }

        current.Refresh();
        return current;
    }

    internal static void PreserveProtectedParentOwnership(FileSystemInfo entry)
    {
        var parent = entry is DirectoryInfo dir ? dir.Parent : ((FileInfo)entry).Directory;
        if (parent is null || (parent.Attributes & FileAttributes.ReparsePoint) != 0) return;
        var parentSecurity = parent.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        if (parentSecurity.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner ||
            !IsTrusted(owner) || HasUntrustedWriteRules(parentSecurity)) return;

        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"不能发布包含重解析点的受保护条目：{entry.FullName}");
        if (entry is DirectoryInfo directory)
        {
            var security = directory.GetAccessControl(AccessControlSections.Owner);
            if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier current || !IsTrusted(current))
            {
                security.SetOwner(AdministratorsSid);
                directory.SetAccessControl(security);
            }
        }
        else
        {
            var file = (FileInfo)entry;
            var security = file.GetAccessControl(AccessControlSections.Owner);
            if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier current || !IsTrusted(current))
            {
                security.SetOwner(AdministratorsSid);
                file.SetAccessControl(security);
            }
        }
        VerifyProtectedEntry(entry);
    }

    private static bool IsTrusted(SecurityIdentifier identity) =>
        identity.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
        identity.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
        identity.Value == TrustedInstallerSid;

    private static void SaveShortcut(string shortcutPath, string executablePath, string arguments)
    {
        var shell = NewComObject("WScript.Shell");
        object? link = null;
        try
        {
            link = ((dynamic)shell).CreateShortcut(shortcutPath);
            dynamic shortcut = link;
            if (File.Exists(shortcutPath) && !IsMatchingShortcut(link, arguments))
            {
                throw new InvalidOperationException("安装目录已有同名快捷方式，请先重命名该快捷方式。");
            }
            shortcut.TargetPath = SchedulerExecutable;
            shortcut.Arguments = arguments;
            shortcut.WorkingDirectory = Environment.SystemDirectory;
            shortcut.IconLocation = executablePath + ",0";
            shortcut.Description = Description;
            shortcut.WindowStyle = 7;
            shortcut.Save();
        }
        finally
        {
            Release(link);
            Release(shell);
        }
    }

    private static bool IsMatchingShortcut(string shortcutPath, string arguments)
    {
        if (!File.Exists(shortcutPath)) return false;
        var shell = NewComObject("WScript.Shell");
        object? link = null;
        try
        {
            link = ((dynamic)shell).CreateShortcut(shortcutPath);
            return IsMatchingShortcut(link, arguments);
        }
        finally
        {
            Release(link);
            Release(shell);
        }
    }

    private static bool IsMatchingShortcut(object link, string arguments)
    {
        dynamic shortcut = link;
        return string.Equals((string)shortcut.TargetPath, SchedulerExecutable, StringComparison.OrdinalIgnoreCase) &&
            (string)shortcut.Arguments == arguments;
    }

    private static object NewComObject(string progId) =>
        Activator.CreateInstance(Type.GetTypeFromProgID(progId)
            ?? throw new InvalidOperationException("Windows 启动授权组件不可用。"))
        ?? throw new InvalidOperationException("无法连接 Windows 启动授权组件。");

    private static void Release(object? item)
    {
        if (item is not null && Marshal.IsComObject(item))
            Marshal.FinalReleaseComObject(item);
    }

    private readonly record struct RegisteredTaskInspection(
        bool Exists,
        bool MatchesCurrentInstall,
        string? RegisteredExecutablePath,
        string? RegisteredWorkingDirectory);

    private sealed class SchedulerConnection : IDisposable
    {
        private readonly string _sid;
        private readonly object _scheduler;
        private readonly object _root;
        private string TaskName => $"{BetterGiChannel.AppDisplayName}-AuthorizedLaunch-{_sid}";
        internal string ShortcutArguments => $"/Run /TN \"\\{TaskName}\"";

        internal SchedulerConnection()
        {
            using var identity = WindowsIdentity.GetCurrent();
            _sid = identity.User?.Value ?? throw new InvalidOperationException("无法识别当前 Windows 用户。");
            _scheduler = NewComObject("Schedule.Service");
            try
            {
                dynamic scheduler = _scheduler;
                scheduler.Connect();
                _root = scheduler.GetFolder(@"\");
            }
            catch
            {
                Release(_scheduler);
                throw;
            }
        }

        internal RegisteredTaskInspection InspectTask(string normalizedInstallRoot)
        {
            var task = FindTaskObject(normalizedInstallRoot, out var inspection);
            Release(task);
            return inspection;
        }

        private object? FindTaskObject(string normalizedInstallRoot, out RegisteredTaskInspection inspection)
        {
            object? task;
            try
            {
                task = ((dynamic)_root).GetTask(TaskName);
            }
            catch (Exception ex) when (IsTaskNotFoundException(ex))
            {
                inspection = new(false, false, null, null);
                return null;
            }

            object? taskDefinition = null;
            object? taskAction = null;
            try
            {
                dynamic registered = task!;
                taskDefinition = registered.Definition;
                dynamic definition = taskDefinition;
                var headerMatches = (string)definition.RegistrationInfo.Description == Description &&
                    (int)definition.Actions.Count == 1 &&
                    (int)definition.Triggers.Count == 0 &&
                    (int)definition.Principal.RunLevel == HighestRunLevel &&
                    (int)definition.Principal.LogonType == InteractiveToken &&
                    MatchesPrincipal((string)definition.Principal.UserId);

                if ((int)definition.Actions.Count < 1)
                {
                    inspection = new(true, false, null, null);
                    return task;
                }

                taskAction = definition.Actions.Item(1);
                dynamic action = taskAction;
                var actionPath = (string?)action.Path;
                var workingDir = (string?)action.WorkingDirectory;
                var actionArgs = (string?)action.Arguments;
                var expectedExe = ExecutablePathFor(normalizedInstallRoot);

                var matches = headerMatches &&
                    (int)action.Type == ExecuteAction &&
                    string.Equals(actionPath, expectedExe, StringComparison.OrdinalIgnoreCase) &&
                    string.IsNullOrEmpty(actionArgs) &&
                    !string.IsNullOrWhiteSpace(workingDir) &&
                    string.Equals(NormalizeDirectory(workingDir), normalizedInstallRoot, StringComparison.OrdinalIgnoreCase);

                inspection = new(true, matches, actionPath, workingDir);
                return task;
            }
            catch
            {
                Release(task);
                throw;
            }
            finally
            {
                Release(taskAction);
                Release(taskDefinition);
            }
        }

        internal bool TryRun(string normalizedInstallRoot, CancellationToken cancellationToken)
        {
            var task = FindTaskObject(normalizedInstallRoot, out var inspection);
            if (task is null) return false;

            object? running = null;
            try
            {
                if (!inspection.MatchesCurrentInstall)
                {
                    throw new InvalidOperationException($"已有的启动授权指向「{inspection.RegisteredExecutablePath ?? "未知路径"}」，与当前安装目录不一致。");
                }

                dynamic registered = task;
                if (!(bool)registered.Enabled) return false;
                VerifyProtectedInstallation(normalizedInstallRoot, cancellationToken);
                using var process = Process.GetCurrentProcess();
                cancellationToken.ThrowIfCancellationRequested();
                running = registered.RunEx(null, RunInSession, process.SessionId, null);
                if (running is null)
                    throw new InvalidOperationException("Windows 未能启动授权任务。");
                return true;
            }
            finally
            {
                Release(running);
                Release(task);
            }
        }

        private bool MatchesPrincipal(string userId)
        {
            if (string.Equals(userId, _sid, StringComparison.OrdinalIgnoreCase)) return true;
            if (string.IsNullOrWhiteSpace(userId) || userId.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
                return false;
            return ((SecurityIdentifier)new NTAccount(userId).Translate(typeof(SecurityIdentifier))).Value == _sid;
        }

        internal void Register(string installRoot, string executablePath)
        {
            object? definition = null;
            object? action = null;
            object? registered = null;
            try
            {
                definition = ((dynamic)_scheduler).NewTask(0);
                dynamic task = definition;
                task.RegistrationInfo.Description = Description;
                task.Principal.UserId = _sid;
                task.Principal.LogonType = InteractiveToken;
                task.Principal.RunLevel = HighestRunLevel;
                task.Settings.AllowDemandStart = true;
                task.Settings.DisallowStartIfOnBatteries = false;
                task.Settings.StopIfGoingOnBatteries = false;
                task.Settings.ExecutionTimeLimit = "PT0S";
                action = task.Actions.Create(ExecuteAction);
                dynamic exec = action;
                exec.Path = executablePath;
                exec.Arguments = "";
                exec.WorkingDirectory = installRoot;

                var securityDescriptor = $"O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFX;;;{_sid})";
                registered = ((dynamic)_root).RegisterTaskDefinition(TaskName, task, CreateTask | DontAddPrincipalAce,
                    _sid, null, InteractiveToken, securityDescriptor);
            }
            finally
            {
                Release(registered);
                Release(action);
                Release(definition);
            }
        }

        internal void Delete()
        {
            try
            {
                ((dynamic)_root).DeleteTask(TaskName, 0);
            }
            catch (Exception ex) when (IsTaskNotFoundException(ex))
            {
            }
        }

        public void Dispose()
        {
            Release(_root);
            Release(_scheduler);
        }
    }
}
