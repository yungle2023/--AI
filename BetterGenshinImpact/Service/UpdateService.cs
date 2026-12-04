using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Model;
using BetterGenshinImpact.Service.Interface;
using BetterGenshinImpact.View.Windows;

namespace BetterGenshinImpact.Service;

/// <summary>
/// 模块化新版独立渠道更新服务：隔离上游官方源在线更新，防止覆盖回原版。
/// </summary>
public class UpdateService : IUpdateService
{
    public AllConfig Config { get; set; }

    public UpdateService(IConfigService configService)
    {
        Config = configService.Get();
    }

    public async Task CheckUpdateAsync(UpdateOption option)
    {
        if (option.Trigger == UpdateTrigger.Manual)
        {
            await ThemedMessageBox.InformationAsync(
                "当前运行的是 BetterGI 模块化新版独立渠道，已禁用官方在线更新以避免覆盖本地模块化版本。请通过模块化新版安装包升级。");
        }
    }
}
