using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace BetterGenshinImpact.Core.Script;

internal static class ScriptRepositoryData
{
    internal static string ProfileRoot(string installRoot, string localAppData)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot)).ToUpperInvariant();
        var instance = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..20];
        return Path.Combine(localAppData, "BetterGI.Modular", "ScriptRepository", instance);
    }

    internal static string CacheRoot(string installRoot, string localAppData)
    {
        var legacy = Path.Combine(installRoot, "Repos");
        return Directory.Exists(legacy) ? legacy : Path.Combine(ProfileRoot(installRoot, localAppData), "Repos");
    }
}
