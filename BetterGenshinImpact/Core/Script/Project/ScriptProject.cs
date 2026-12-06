using BetterGenshinImpact.Core.Config;
using Microsoft.ClearScript;
using Microsoft.ClearScript.V8;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using BetterGenshinImpact.Core.Script.Dependence;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.View;
using Microsoft.ClearScript.JavaScript;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Core.Script.Project;

public class ScriptProject
{
    public string ProjectPath { get; set; }
    public string ManifestFile { get; set; }

    public Manifest Manifest { get; set; }

    public string FolderName { get; set; }

    private readonly string? _planMainCode;

    internal ScriptProject(string folderName, string projectPath, string manifestJson, string mainCode)
    {
        FolderName = folderName;
        ProjectPath = projectPath;
        ManifestFile = Path.Combine(ProjectPath, "manifest.json");
        Manifest = Manifest.FromJson(manifestJson);
        _planMainCode = mainCode;
    }

    public ScriptProject(string folderName)
    {
        FolderName = folderName;
        ProjectPath = Path.Combine(Global.ScriptPath(), folderName);
        if (!Directory.Exists(ProjectPath))
        {
            throw new DirectoryNotFoundException("脚本文件夹不存在:" + ProjectPath);
        }

        ManifestFile = Path.GetFullPath(Path.Combine(ProjectPath, "manifest.json"));
        if (!File.Exists(ManifestFile))
        {
            throw new FileNotFoundException("manifest.json文件不存在，请确认此脚本是JS脚本类型。" + ManifestFile);
        }

        Manifest = Manifest.FromJson(File.ReadAllText(ManifestFile));
        Manifest.Validate(ProjectPath);
    }

    public ScrollViewer? LoadSettingUi(dynamic context)
    {
        var settingItems = Manifest.LoadSettingItems(ProjectPath);
        if (settingItems.Count == 0)
        {
            return null;
        }

        var stackPanel = new StackPanel
        {
            Margin = new Thickness(0, 0, 20, 0) // 给右侧滚动条留出位置
        };
        foreach (var item in settingItems)
        {
            var controls = item.ToControl(context);
            foreach (var control in controls)
            {
                stackPanel.Children.Add(control);
            }
        }

        var scrollViewer = new ScrollViewer
        {
            Content = stackPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 350 // 设置最大高度
        };

        return scrollViewer;
    }

    private IScriptEngine BuildScriptEngine(PathingPartyConfig? partyConfig)
    {
        V8ScriptEngine engine = new V8ScriptEngine(V8ScriptEngineFlags.UseCaseInsensitiveMemberBinding | V8ScriptEngineFlags.EnableTaskPromiseConversion);

        // packages 依赖和资源重载
        var loader = new PackageDocumentLoader(ProjectPath);
        engine.DocumentSettings.Loader = loader;

        // 添加 packages 到搜索路径
        var libraries = new HashSet<string>(Manifest.Library ?? Array.Empty<string>())
        {
            ".",
            "./packages"
        };

        var libraryList = libraries.ToList();

        EngineExtend.InitHost(engine, ProjectPath, libraryList.ToArray(), partyConfig);
        return engine;
    }

    public async Task ExecuteAsync(dynamic? context = null, PathingPartyConfig? partyConfig = null,
        CancellationToken ct = default)
    {
        // 默认值
        GlobalMethod.SetGameMetrics(1920, 1080);
        // 加载代码
        var code = await LoadCode(ct);
        var engine = BuildScriptEngine(partyConfig);

        try
        {
            using var interruptOnCancel = ct.Register(() =>
            {
                try { engine.Interrupt(); }
                catch (Exception ex) { TaskControl.Logger.LogDebug(ex, "中断计划脚本失败"); }
            });
            ct.ThrowIfCancellationRequested();
            var loader = (PackageDocumentLoader)engine.DocumentSettings.Loader;
            if (context != null) engine.AddHostObject("settings", context);
            bool useModule = Manifest.Library.Length != 0 ||
                             code.Contains("import ", StringComparison.Ordinal) ||
                             code.Contains("export ", StringComparison.Ordinal);

            if (useModule)
            {
                // 清除Document缓存
                DocumentLoader.Default.DiscardCachedDocuments();

                string mainScriptPath = Path.Combine(ProjectPath, Manifest.Main);
                string runtimeCode = loader.RewriteScriptCode(code, mainScriptPath);
                
                var documentInfo = new DocumentInfo(new Uri(mainScriptPath)) { Category = ModuleCategory.Standard };
                var evaluation = engine.Evaluate(documentInfo, runtimeCode);
                if (evaluation is Task task) await task.WaitAsync(ct);
            }
            else
            {
                var evaluation = engine.Evaluate(code);
                if (evaluation is Task task) await task.WaitAsync(ct);
            }
        }
        catch (Exception e)
        {
            Debug.WriteLine(e);
            throw;
        }
        finally
        {
            // 终止代码执行
            try
            {
                engine.Interrupt();
            }
            catch (Exception e)
            {
                TaskControl.Logger.LogError(e, "中断脚本执行异常：" + e.Message);
            }

            engine.Dispose();
        }
    }

    public async Task<string> LoadCode(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var code = _planMainCode ?? await File.ReadAllTextAsync(Path.Combine(ProjectPath, Manifest.Main), ct);
        if (string.IsNullOrEmpty(code))
        {
            throw new FileNotFoundException("main js is empty.");
        }

        return code;
    }
}