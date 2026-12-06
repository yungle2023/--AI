using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace BetterGenshinImpact.Service.Agent;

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
    private const string Description = "BetterGI.Modular 本机启动授权";
    private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const int GenericWriteOrAll = 0x50000000;
    private const FileSystemRights ChangeRights = FileSystemRights.Write | FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    private static string ProgramFiles => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static string InstallDirectory => Path.Combine(ProgramFiles, BetterGiChannel.AppDisplayName);
    private static string ExecutablePath => Path.Combine(InstallDirectory, BetterGiChannel.MainExecutableName);
    private static string ShortcutPath => Path.Combine(InstallDirectory, "BetterGI.Modular（免 UAC 启动）.lnk");
    private static string SchedulerExecutable => Path.Combine(Environment.SystemDirectory, "schtasks.exe");

    internal static bool IsFormalInstall(string path) =>
        !string.IsNullOrWhiteSpace(ProgramFiles) &&
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), InstallDirectory,
            StringComparison.OrdinalIgnoreCase);

    internal static (bool Authorized, bool ShortcutReady) GetStatus()
    {
        using var scheduler = new SchedulerConnection();
        var authorized = scheduler.HasMatchingTask();
        return (authorized, authorized && IsMatchingShortcut(scheduler.ShortcutArguments));
    }

    internal static void Enable()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) ||
            !IsFormalInstall(AppContext.BaseDirectory) ||
            !string.Equals(Environment.ProcessPath, ExecutablePath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("请从 Program Files 中的 BetterGI.Modular 正式安装位置开启授权。");
        }

        VerifyProtectedInstallation();
        using var scheduler = new SchedulerConnection();
        var taskAlreadyExists = scheduler.HasMatchingTask();
        if (!taskAlreadyExists)
        {
            scheduler.Register();
        }

        try
        {
            SaveShortcut(scheduler.ShortcutArguments);
        }
        catch
        {
            if (!taskAlreadyExists)
            {
                scheduler.Delete();
            }

            throw;
        }
    }

    internal static bool TryLaunch(string installRoot, CancellationToken cancellationToken)
    {
        if (!IsFormalInstall(installRoot) || !File.Exists(ExecutablePath)) return false;

        using var scheduler = new SchedulerConnection();
        return scheduler.TryRun(cancellationToken);
    }

    internal static void Disable()
    {
        using var scheduler = new SchedulerConnection();
        if (scheduler.HasMatchingTask())
        {
            scheduler.Delete();
        }

        // The task is revoked even if a stale shortcut remains.
        if (IsMatchingShortcut(scheduler.ShortcutArguments))
        {
            File.Delete(ShortcutPath);
        }
    }

    private static void VerifyProtectedInstallation(CancellationToken cancellationToken = default)
    {
        VerifyEntry(new DirectoryInfo(ProgramFiles));
        VerifyDirectory(new DirectoryInfo(InstallDirectory), cancellationToken);
    }

    private static void VerifyDirectory(DirectoryInfo directory, CancellationToken cancellationToken)
    {
        VerifyEntry(directory);
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is DirectoryInfo child)
                VerifyDirectory(child, cancellationToken);
            else
                VerifyEntry(entry);
        }
    }

    private static void VerifyEntry(FileSystemInfo entry)
    {
        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("安装位置包含重解析链接，请通过正式安装程序安装后再授权。");

        FileSystemSecurity security = entry is DirectoryInfo directory
            ? directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
            : ((FileInfo)entry).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var owner = (SecurityIdentifier)security.GetOwner(typeof(SecurityIdentifier))!;
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>();
        if (!IsTrusted(owner) || rules.Any(rule => rule.AccessControlType == AccessControlType.Allow &&
            (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
            (((int)rule.FileSystemRights & GenericWriteOrAll) != 0 || (rule.FileSystemRights & ChangeRights) != 0) &&
            !IsTrusted((SecurityIdentifier)rule.IdentityReference)))
        {
            throw new InvalidOperationException("当前安装目录允许普通程序改写。请使用正式安装程序安装到受保护的目录后再授权。");
        }
    }

    private static bool IsTrusted(SecurityIdentifier identity) =>
        identity.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
        identity.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
        identity.Value == TrustedInstallerSid;

    private static void SaveShortcut(string arguments)
    {
        var shell = NewComObject("WScript.Shell");
        object? link = null;
        try
        {
            link = ((dynamic)shell).CreateShortcut(ShortcutPath);
            dynamic shortcut = link;
            if (File.Exists(ShortcutPath) && !IsMatchingShortcut(link, arguments))
            {
                throw new InvalidOperationException("安装目录已有同名快捷方式，请先重命名该快捷方式。");
            }
            shortcut.TargetPath = SchedulerExecutable;
            shortcut.Arguments = arguments;
            shortcut.WorkingDirectory = Environment.SystemDirectory;
            shortcut.IconLocation = ExecutablePath + ",0";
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

    private static bool IsMatchingShortcut(string arguments)
    {
        if (!File.Exists(ShortcutPath)) return false;
        var shell = NewComObject("WScript.Shell");
        object? link = null;
        try
        {
            link = ((dynamic)shell).CreateShortcut(ShortcutPath);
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

        internal bool HasMatchingTask()
        {
            var task = FindMatchingTask();
            Release(task);
            return task is not null;
        }

        private object? FindMatchingTask()
        {
            object? task;
            try
            {
                task = ((dynamic)_root).GetTask(TaskName);
            }
            catch (COMException ex) when (ex.HResult == FileNotFound)
            {
                return null;
            }

            object? taskDefinition = null;
            object? taskAction = null;
            try
            {
                dynamic registered = task!;
                taskDefinition = registered.Definition;
                dynamic definition = taskDefinition;
                if ((string)definition.RegistrationInfo.Description != Description || (int)definition.Actions.Count != 1 ||
                    (int)definition.Triggers.Count != 0 || (int)definition.Principal.RunLevel != HighestRunLevel ||
                    (int)definition.Principal.LogonType != InteractiveToken ||
                    !MatchesPrincipal((string)definition.Principal.UserId))
                {
                    throw new InvalidOperationException("Windows 已有同名的启动任务，请检查其来源。");
                }
                taskAction = definition.Actions.Item(1);
                dynamic action = taskAction;
                if ((int)action.Type != ExecuteAction ||
                    !string.Equals((string)action.Path, ExecutablePath, StringComparison.OrdinalIgnoreCase) ||
                    !string.IsNullOrEmpty((string)action.Arguments) ||
                    !string.Equals((string)action.WorkingDirectory, InstallDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("已有的启动授权与当前程序不一致。");
                }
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

        internal bool TryRun(CancellationToken cancellationToken)
        {
            var task = FindMatchingTask();
            if (task is null) return false;

            object? running = null;
            try
            {
                dynamic registered = task;
                if (!(bool)registered.Enabled) return false;
                // Verify the trusted install again before triggering a previously registered elevation.
                VerifyProtectedInstallation(cancellationToken);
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

        internal void Register()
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
                exec.Path = ExecutablePath;
                exec.Arguments = "";
                exec.WorkingDirectory = InstallDirectory;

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

        internal void Delete() => ((dynamic)_root).DeleteTask(TaskName, 0);

        public void Dispose()
        {
            Release(_root);
            Release(_scheduler);
        }
    }
}
