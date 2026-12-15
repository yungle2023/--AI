using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace BetterGenshinImpact.Service.Agent;

internal sealed record CharacterTemplate(string Id, string Name, string NameEn, string? Element,
    int? Stars, string Category, string? Region, int Entry, string Portrait, string Sha256);

/// <summary>图鉴不含账号状态。更新工具按本机角色表的 ID 配对观测枢图源。</summary>
internal static class CharacterCatalog
{
    internal const string Traveler = "20000000";
    internal static readonly IReadOnlyList<CharacterTemplate> All = Load();
    private static readonly Dictionary<string, CharacterTemplate> ById = All.ToDictionary(c => c.Id);
    private static readonly Dictionary<string, CharacterTemplate> ByName = All.ToDictionary(c => c.Name);

    private static CharacterTemplate[] Load()
    {
        using var stream = typeof(CharacterCatalog).Assembly.GetManifestResourceStream("BetterGI.CharacterCatalog.json")
            ?? throw new InvalidDataException("公共角色库缺失。");
        using var reader = new StreamReader(stream);
        return JsonConvert.DeserializeObject<CharacterTemplate[]>(reader.ReadToEnd()) ??
            throw new InvalidDataException("公共角色库不可用。");
    }

    internal static CharacterTemplate? Find(string? id) => id == null ? null : ById.GetValueOrDefault(id);

    // 昵称、近似发音和宽泛战斗别名不用于账号数据匹配。
    internal static string? IdFor(string name) => name == "旅行者" ? Traveler : ByName.GetValueOrDefault(name)?.Id;

    internal static bool Matches(string name, string? id) => id == null || IdFor(name) == id;
}

internal sealed class CatalogPortraits(string userRoot)
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 1024 * 1024
    };
    private readonly string _folder = Path.Combine(userRoot, "ManagementCenter", "CatalogCache");

    private string PathFor(CharacterTemplate item) => Path.Combine(_folder, item.Id + ".img");

    private static bool Verified(CharacterTemplate item, byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)) == item.Sha256;

    internal byte[]? Read(CharacterTemplate item)
    {
        try
        {
            var file = new FileInfo(PathFor(item));
            if (!file.Exists || file.Length is <= 0 or > 1048576) return null;
            var bytes = File.ReadAllBytes(file.FullName);
            return Verified(item, bytes) ? bytes : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal async Task<int> SyncAsync()
    {
        Directory.CreateDirectory(_folder);
        var available = 0;
        await Parallel.ForEachAsync(CharacterCatalog.All, new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (item, ct) =>
        {
            var path = PathFor(item);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                if (Read(item) == null)
                {
                    var uri = new Uri(item.Portrait);
                    if (uri.Scheme != "https" || uri.Host is not ("uploadstatic.mihoyo.com" or "act-upload.mihoyo.com")) return;
                    using var response = await Client.GetAsync(uri, ct);
                    if (!response.IsSuccessStatusCode) return;
                    var bytes = await response.Content.ReadAsByteArrayAsync(ct);
                    if (!Verified(item, bytes)) return;
                    await File.WriteAllBytesAsync(temp, bytes, ct);
                    File.Move(temp, path, true);
                }
                Interlocked.Increment(ref available);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException)
            {
                Serilog.Log.Debug(ex, "图鉴头像未更新 {Id}", item.Id);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { Serilog.Log.Debug(ex, "未能清除头像临时文件"); }
            }
        });
        return available;
    }
}
