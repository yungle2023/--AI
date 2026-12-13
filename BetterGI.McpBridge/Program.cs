using System;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using BetterGenshinImpact.Service.Agent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace BetterGI.McpBridge;

internal static class Program
{
    [SupportedOSPlatform("windows")]
    public static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("BetterGI.McpBridge 仅支持在 Windows 上运行。");
            return 1;
        }

        // 支持命令行快速自检（供安装后「测试连接」及构建脚本验证，不影响默认 MCP stdio 模式）
        if (args.Length > 0 && string.Equals(args[0], "--probe-json", StringComparison.Ordinal))
        {
            var probeClient = new AgentPipeClient();
            var status = await probeClient.ProbeStatusAsync().ConfigureAwait(false);
            Console.Out.WriteLine(Newtonsoft.Json.JsonConvert.SerializeObject(
                status,
                InstanceJsonSettings.IndentedCamelCase));
            return 0;
        }

        var builder = Host.CreateApplicationBuilder(args);

        // stdio 模式下标准输出专用于 JSON-RPC 帧，所有宿主日志必须走 stderr 或关闭控制台输出
        builder.Logging.ClearProviders();

        builder.Services.AddSingleton(_ => new AgentPipeClient());
        builder.Services
            .AddMcpServer(options =>
            {
                options.ServerInstructions = "本服务仅控制 BetterGI 模块化新版 bettergi_modular。查询用法可直接 read_guide(topic)，无需启动。"
                    + "操作前用 get_instance 核对 channel=modular 和安装目录，按需 inspect_task。不要混用原版 bgi_*、旧开发版或外部脚本。"
                    + "规划、保存和执行分开。已提交先按 runId 查 get_run，流程结束不能证明收益到账。";
                options.ServerInfo = new()
                {
                    Name = BetterGiChannel.McpServerName,
                    Version = typeof(Program).Assembly.GetName().Version!.ToString(3)
                };
            })
            .WithStdioServerTransport()
            .WithTools<BridgeMcpTools>();

        using var host = builder.Build();
        await host.RunAsync().ConfigureAwait(false);
        return 0;
    }
}
