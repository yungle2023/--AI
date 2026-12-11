using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BetterGenshinImpact.GameTask.Common;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Core.Script.Utils;

public class JsonMerger
{
    private const string ControlFileName = "control.json5";
    private sealed record CacheItem(DateTime LastWriteTimeUtc, JObject Control);

    // 用于存储多个文件的缓存
    private static readonly Dictionary<string, CacheItem> _cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object _cacheLock = new();

    /// <summary>
    /// 从缓存读取 JObject，如果文件有更新则重新读取解析
    /// </summary>
    /// <param name="path">文件或目录路径</param>
    /// <returns>JObject</returns>
    public static JObject? GetCtrJObject(string path) => GetCtrJObject(path, refresh: false);

    private static JObject? GetCtrJObject(string path, bool refresh)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var filePath = Path.GetFullPath(path);
        while (true)
        {
            if (Directory.Exists(filePath)) filePath = Path.Combine(filePath, ControlFileName);
            if (!visited.Add(filePath))
                throw new InvalidDataException($"路线控制文件存在循环引用：{Path.GetFileName(filePath)}");
            if (!File.Exists(filePath)) return null;

            var control = ReadControlFile(filePath, refresh);
            var reference = (string?)control["ref"];
            if (string.IsNullOrEmpty(reference)) return control;
            filePath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(filePath)!, reference));
        }
    }

    public static JObject? GetRefFile(JObject control, string filePath)
    {
        var reference = (string?)control["ref"];
        return string.IsNullOrEmpty(reference) ? control :
            GetCtrJObject(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(filePath))!, reference));
    }

    private static JObject ReadControlFile(string filePath, bool refresh)
    {
        lock (_cacheLock)
        {
            var modified = File.GetLastWriteTimeUtc(filePath);
            if (!refresh && _cache.TryGetValue(filePath, out var cached) && cached.LastWriteTimeUtc == modified)
                return cached.Control;
            var control = JObject.Parse(File.ReadAllText(filePath));
            _cache[filePath] = new CacheItem(modified, control);
            return control;
        }
    }

    public static string getMergePathingJson(string? pathingPath) => getMergePathingJson(pathingPath, strict: false);

    internal static string getMergePathingJson(string? pathingPath, bool strict)
    {
        if (pathingPath is null) return string.Empty;
        var json = File.ReadAllText(pathingPath);
        try
        {
            var controlPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(pathingPath))!, ControlFileName);
            if (!File.Exists(controlPath)) return json;

            var control = GetCtrJObject(controlPath, refresh: strict);
            if (control is null)
            {
                if (strict) throw new InvalidDataException("路线控制文件引用的文件不存在。");
                return json;
            }
            return MergeJson(control, JObject.Parse(json), Path.GetFileNameWithoutExtension(pathingPath));
        }
        catch (Exception ex) when (!strict)
        {
            TaskControl.Logger.LogError($"加载追踪控制文件或合并异常，请检查{pathingPath} 所在目录：{ex.Message}");
            return json;
        }
    }
    public static string MergeJson( string controlJson,string originalJson, string name)
    {

        return MergeJson(JObject.Parse(controlJson),JObject.Parse(originalJson),name);
    }

    
    
    
    public static string MergeJson( JObject control,JObject original, string name)
    {
        // 1. 应用全局覆盖规则
        JToken globalCover = control["global_cover"];
        if (globalCover != null && globalCover.Type == JTokenType.Object)
        {
            MergeObject((JObject)globalCover, original, new List<string>());
        }

        // 2. 查找匹配名称的覆盖规则
        JArray jsonList = control["json_list"] as JArray;
        if (jsonList != null)
        {
            foreach (JToken item in jsonList)
            {
                if (item["name"]?.ToString() == name)
                {
                    JToken cover = item["cover"];
                    if (cover != null && cover.Type == JTokenType.Object)
                    {
                        MergeObject((JObject)cover, original, new List<string>());
                    }
                    break;
                }
            }
        }

        return original.ToString();
    }
    private static void MergeObject(JObject control, JObject target, List<string> processedKeys)
    {
        HashSet<string> skipKeys = new HashSet<string>();

        // 处理特殊控制指令
        ProcessSpecialInstructions(control, target, skipKeys);

        // 处理普通属性
        foreach (var prop in control.Properties().ToList())
        {
            string key = prop.Name;
            
            // 跳过已处理键和控制指令
            if (skipKeys.Contains(key)) continue;
            
            JToken controlValue = prop.Value;
            JToken targetValue = target[key];

            // 处理对象类型
            if (controlValue.Type == JTokenType.Object)
            {
                
                if (targetValue == null || targetValue.Type != JTokenType.Object)
                {
                    target[key] = controlValue.DeepClone();
                }
                else
                {
                    MergeObject((JObject)controlValue, (JObject)targetValue, new List<string>());
                }
                continue;
            }

            // 处理数组类型
            if (controlValue.Type == JTokenType.Array)
            {
                target[key] = controlValue.DeepClone();
                continue;
            }

            // 处理其他类型
            target[key] = controlValue.DeepClone();
        }
    }
    private static void ProcessSpecialInstructions(JObject control, JObject target, HashSet<string> skipKeys)
    {
        // 处理_obj_cover指令（对象覆盖）
        JToken objOver = control["_obj_cover"];
        if (objOver != null && objOver.Type == JTokenType.Array)
        {
            foreach (JToken item in (JArray)objOver)
            {
                string propName = item.ToString();
                if (control[propName] != null)
                {
                    target[propName] = control[propName].DeepClone();
                    skipKeys.Add(propName);
                }
            }
            skipKeys.Add("_obj_cover");
        }

        // 处理_arr_add指令（数组合并）
        JToken arrAdd = control["_arr_add"];
        if (arrAdd != null && arrAdd.Type == JTokenType.Array)
        {
            foreach (JToken item in (JArray)arrAdd)
            {
                string propName = item.ToString();
                JToken controlArray = control[propName];
                
                if (controlArray != null && controlArray.Type == JTokenType.Array)
                {
                    JToken targetArray = target[propName];
                    if (targetArray != null && targetArray.Type == JTokenType.Array)
                    {
                        target[propName] = MergeArrays((JArray)controlArray, (JArray)targetArray);
                    }
                    else
                    {
                        target[propName] = controlArray.DeepClone();
                    }
                    skipKeys.Add(propName);
                }
            }
            skipKeys.Add("_arr_add");
        }
    }

    private static JArray MergeArrays(JArray source, JArray target)
    {
        // 合并数组并去重
        List<JToken> result = new List<JToken>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // 添加目标数组元素
        foreach (var item in target)
        {
            string json = item.ToString(Newtonsoft.Json.Formatting.None);
            if (seen.Add(json))
            {
                result.Add(item);
            }
        }

        // 添加源数组元素
        foreach (var item in source)
        {
            string json = item.ToString(Newtonsoft.Json.Formatting.None);
            if (seen.Add(json))
            {
                result.Add(item);
            }
        }

        return new JArray(result);
    }
    /*
    // 属性覆盖（递归合并）
    private static void ApplyPropertyCover(JObject target, JObject source)
    {
        foreach (var prop in source.Properties())
        {
            var propName = prop.Name;
            var sourceValue = prop.Value;

            // 目标不存在该属性，直接添加
            if (!target.ContainsKey(propName))
            {
                target.Add(propName, sourceValue.DeepClone());
                continue;
            }

            var targetValue = target[propName];

            // 递归处理对象类型
            if (sourceValue is JObject sourceObj && targetValue is JObject targetObj)
            {
                ApplyPropertyCover(targetObj, sourceObj);
            }
            else // 基础类型或数组直接替换
            {
                target[propName] = sourceValue.DeepClone();
            }
        }
    }

    // 对象覆盖（整体替换）
    private static void ApplyObjectCover(JObject target, JObject source)
    {
        foreach (var prop in source.Properties())
        {
            var propName = prop.Name;
            target[propName] = prop.Value.DeepClone();
        }
    }*/
}
