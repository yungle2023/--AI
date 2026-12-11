using System;
using System.Collections.Generic;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoLeyLineOutcrop;
using BetterGenshinImpact.Helpers;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterGenshinImpact.Core.Config;

[Serializable]
public partial class OneDragonFlowConfig : ObservableObject
{
    // 配置名
    [ObservableProperty]
    private string _name = string.Empty;

    // 下次执行的任务 Id（为空表示从头开始）
    [ObservableProperty]
    private string _nextTaskId = string.Empty;

    /// <summary>
    /// 所有任务的开关状态（键为任务 Id）
    /// </summary>
    public Dictionary<string, bool> TaskEnabledList { get; set; } = new();

    /// <summary>
    /// 任务执行顺序（任务 Id 列表），用于显式恢复 TaskList 顺序
    /// </summary>
    public List<string> TaskOrder { get; set; } = new();

    /// <summary>
    /// 任务定义（Id → 任务名），用于支持同名任务重复添加
    /// </summary>
    public Dictionary<string, string> TaskDefinitions { get; set; } = new();
    // 合成树脂的国家
    [ObservableProperty]
    private string _craftingBenchCountry = "枫丹";

    // 冒险者协会的国家
    [ObservableProperty]
    private string _adventurersGuildCountry = "枫丹";

    // 自动战斗配置的队伍名称
    [ObservableProperty]
    private string _partyName = string.Empty;

    // 自动战斗配置的策略名称
    [ObservableProperty]
    private string _domainName = string.Empty;

    [ObservableProperty]
    private bool _weeklyDomainEnabled = false;

    #region 自动首领讨伐配置

    [ObservableProperty]
    private string _autoBossName = string.Empty;

    [ObservableProperty]
    private string _autoBossStrategyName = "根据队伍自动选择";

    internal static string NormalizeBossStrategyRef(string value) => value.Replace('/', '\\');

    [ObservableProperty]
    private string _autoBossTeamName = string.Empty;

    [ObservableProperty]
    private bool _autoBossSpecifyRunCount = false;

    [ObservableProperty]
    private int _autoBossRunCount = 1;

    [ObservableProperty]
    private int _autoBossTotalRunCountLimit = 0;

    [ObservableProperty]
    private int _autoBossCompletedRunCount = 0;

    [ObservableProperty]
    private bool _autoBossUseTransientResin = false;

    [ObservableProperty]
    private bool _autoBossUseFragileResin = false;

    [ObservableProperty]
    private int _autoBossReviveRetryCount = 3;

    [ObservableProperty]
    private bool _autoBossReturnToStatueAfterEachRound = false;

    [ObservableProperty]
    private bool _autoBossRewardRecognitionEnabled = false;
    
    [ObservableProperty]
    private int _autoBossTimeout = 240;

    internal bool IsBossRunLimitReached => AutoBossSpecifyRunCount && AutoBossTotalRunCountLimit > 0 &&
        AutoBossCompletedRunCount >= AutoBossTotalRunCountLimit;

    partial void OnAutoBossSpecifyRunCountChanged(bool value)
    {
        if (value)
        {
            return;
        }

        AutoBossUseTransientResin = false;
        AutoBossUseFragileResin = false;
    }

    partial void OnAutoBossRunCountChanged(int value)
    {
        if (value < 1)
        {
            AutoBossRunCount = 1;
        }
    }

    partial void OnAutoBossTotalRunCountLimitChanged(int value)
    {
        if (value < 0)
        {
            AutoBossTotalRunCountLimit = 0;
        }
    }

    partial void OnAutoBossCompletedRunCountChanged(int value)
    {
        if (value < 0)
        {
            AutoBossCompletedRunCount = 0;
        }
    }

    partial void OnAutoBossReviveRetryCountChanged(int value)
    {
        if (value < 0)
        {
            AutoBossReviveRetryCount = 0;
        }
    }

    #endregion
    
    // 领取每日奖励的好感队伍名称
    [ObservableProperty]
    private string _dailyRewardPartyName = string.Empty;
    
    // 合成浓缩后保留原粹树脂的数量
    [ObservableProperty]
    private int _minResinToKeep = 0;
    
    // 普通周日或限时奖励选项
    [ObservableProperty]
    private string _sundayEverySelectedValue = "0";

    // 每周秘境的全局限时奖励选项，单日留空时使用
    [ObservableProperty]
    private string _sundayWeeklySelectedValue = "0";
    
    // 尘歌壶传送方式，1. 地图传送 2. 尘歌壶道具
    [ObservableProperty]
    private string _sereniteaPotTpType = "地图传送";
    
    // 尘歌壶洞天购买商品
    [ObservableProperty]
    private List<string> _secretTreasureObjects = new();

    // 地脉花一条龙模式（跳过部分准备流程）
    [ObservableProperty]
    private bool _leyLineOneDragonMode = false;

    // 地脉花运行日期设置
    [ObservableProperty]
    private bool _leyLineRunMonday = true;

    [ObservableProperty]
    private bool _leyLineRunTuesday = true;

    [ObservableProperty]
    private bool _leyLineRunWednesday = true;

    [ObservableProperty]
    private bool _leyLineRunThursday = true;

    [ObservableProperty]
    private bool _leyLineRunFriday = true;

    [ObservableProperty]
    private bool _leyLineRunSaturday = true;

    [ObservableProperty]
    private bool _leyLineRunSunday = true;

    // 地脉花每日类型与国家配置（为空则使用独立任务配置）
    [ObservableProperty]
    private string _leyLineMondayType = string.Empty;

    [ObservableProperty]
    private string _leyLineMondayCountry = string.Empty;

    [ObservableProperty]
    private string _leyLineTuesdayType = string.Empty;

    [ObservableProperty]
    private string _leyLineTuesdayCountry = string.Empty;

    [ObservableProperty]
    private string _leyLineWednesdayType = string.Empty;

    [ObservableProperty]
    private string _leyLineWednesdayCountry = string.Empty;

    [ObservableProperty]
    private string _leyLineThursdayType = string.Empty;

    [ObservableProperty]
    private string _leyLineThursdayCountry = string.Empty;

    [ObservableProperty]
    private string _leyLineFridayType = string.Empty;

    [ObservableProperty]
    private string _leyLineFridayCountry = string.Empty;

    [ObservableProperty]
    private string _leyLineSaturdayType = string.Empty;

    [ObservableProperty]
    private string _leyLineSaturdayCountry = string.Empty;

    [ObservableProperty]
    private string _leyLineSundayType = string.Empty;

    [ObservableProperty]
    private string _leyLineSundayCountry = string.Empty;

    // 地脉花刷取次数（0 表示使用独立任务配置）
    [ObservableProperty]
    private int _leyLineRunCount = 0;

    // 地脉花树脂耗尽模式
    [ObservableProperty]
    private bool _leyLineResinExhaustionMode = false;

    // 地脉花刷取次数取小值（仅耗尽模式生效）
    [ObservableProperty]
    private bool _leyLineOpenModeCountMin = false;

    #region 每周秘境配置

    //周一
    [ObservableProperty]
    private string _mondayPartyName = string.Empty;
    
    [ObservableProperty]
    private string _mondayDomainName = string.Empty;

    [ObservableProperty]
    private string _mondaySelectedValue = "0";
    
    
    //周二
    [ObservableProperty]
    private string _tuesdayPartyName = string.Empty;
    
    [ObservableProperty]
    private string _tuesdayDomainName = string.Empty;

    [ObservableProperty]
    private string _tuesdaySelectedValue = "0";
    
    //周三
    [ObservableProperty]
    private string _wednesdayPartyName = string.Empty;
    
    [ObservableProperty]
    private string _wednesdayDomainName = string.Empty;

    [ObservableProperty]
    private string _wednesdaySelectedValue = "0";
    
    //周四
    [ObservableProperty]
    private string _thursdayPartyName = string.Empty;
    
    [ObservableProperty]
    private string _thursdayDomainName = string.Empty;

    [ObservableProperty]
    private string _thursdaySelectedValue = "0";
    
    //周五
    [ObservableProperty]
    private string _fridayPartyName = string.Empty;
    
    [ObservableProperty]
    private string _fridayDomainName = string.Empty;

    [ObservableProperty]
    private string _fridaySelectedValue = "0";
    
    //周六
    [ObservableProperty]
    private string _saturdayPartyName = string.Empty;
    
    [ObservableProperty]
    private string _saturdayDomainName = string.Empty;

    [ObservableProperty]
    private string _saturdaySelectedValue = "0";
    
    //周日
    [ObservableProperty]
    private string _sundayPartyName = string.Empty;

    [ObservableProperty]
    private string _sundayDomainName = string.Empty;

    [ObservableProperty]
    private string _sundaySelectedValue = "0";

    // 完成后操作
    [ObservableProperty]
    private string _completionAction = string.Empty;
    
    // 通过当天（4点起始）是哪一天来返回配置
    public (string partyName, string domainName, string sundaySelectedValue) GetDomainConfig()
    {
        var (party, domain, reward, _, _, _) = GetDomainSchedule(
            WeeklyDomainEnabled ? ServerTimeHelper.GetServerTimeNow().AddHours(-4).DayOfWeek : default);
        return (party, domain, reward);
    }

    internal (string Party, string Domain, string Reward, string PartyField, string DomainField, string RewardField)
        GetDomainSchedule(DayOfWeek day)
    {
        if (!WeeklyDomainEnabled)
            return (PartyName, DomainName, SundayEverySelectedValue, "partyName", "domainName", "sundayEverySelectedValue");

        var (party, domain, reward) = day switch
        {
            DayOfWeek.Monday => (MondayPartyName, MondayDomainName, MondaySelectedValue),
            DayOfWeek.Tuesday => (TuesdayPartyName, TuesdayDomainName, TuesdaySelectedValue),
            DayOfWeek.Wednesday => (WednesdayPartyName, WednesdayDomainName, WednesdaySelectedValue),
            DayOfWeek.Thursday => (ThursdayPartyName, ThursdayDomainName, ThursdaySelectedValue),
            DayOfWeek.Friday => (FridayPartyName, FridayDomainName, FridaySelectedValue),
            DayOfWeek.Saturday => (SaturdayPartyName, SaturdayDomainName, SaturdaySelectedValue),
            DayOfWeek.Sunday => (SundayPartyName, SundayDomainName, SundaySelectedValue),
            _ => (string.Empty, string.Empty, string.Empty)
        };
        var prefix = day.ToString().ToLowerInvariant();
        var defaultParty = string.IsNullOrWhiteSpace(party);
        var defaultDomain = string.IsNullOrWhiteSpace(domain);
        var defaultReward = string.IsNullOrWhiteSpace(reward) || reward == "0";
        return (defaultParty ? PartyName : party, defaultDomain ? DomainName : domain,
            defaultReward ? SundayWeeklySelectedValue : reward, defaultParty ? "partyName" : prefix + "PartyName",
            defaultDomain ? "domainName" : prefix + "DomainName", defaultReward ? "sundayWeeklySelectedValue" : prefix + "SelectedValue");
    }

    public bool ShouldRunLeyLineToday()
    {
        return !HasLeyLineSchedule || ShouldRunLeyLineOn(ServerTimeHelper.GetServerTimeNow().AddHours(-4).DayOfWeek);
    }

    private bool HasLeyLineSchedule => LeyLineRunMonday || LeyLineRunTuesday || LeyLineRunWednesday ||
        LeyLineRunThursday || LeyLineRunFriday || LeyLineRunSaturday || LeyLineRunSunday;

    internal bool ShouldRunLeyLineOn(DayOfWeek dayOfWeek)
    {
        if (!HasLeyLineSchedule) return true;
        return dayOfWeek switch
        {
            DayOfWeek.Monday => LeyLineRunMonday,
            DayOfWeek.Tuesday => LeyLineRunTuesday,
            DayOfWeek.Wednesday => LeyLineRunWednesday,
            DayOfWeek.Thursday => LeyLineRunThursday,
            DayOfWeek.Friday => LeyLineRunFriday,
            DayOfWeek.Saturday => LeyLineRunSaturday,
            DayOfWeek.Sunday => LeyLineRunSunday,
            _ => true
        };
    }

    public (string type, string country) GetLeyLineConfigForToday(AutoLeyLineOutcropConfig fallback) =>
        GetLeyLineConfig(ServerTimeHelper.GetServerTimeNow().AddHours(-4).DayOfWeek, fallback);

    internal (string type, string country) GetLeyLineConfig(DayOfWeek dayOfWeek, AutoLeyLineOutcropConfig fallback)
    {
        var (type, country) = dayOfWeek switch
        {
            DayOfWeek.Monday => (LeyLineMondayType, LeyLineMondayCountry),
            DayOfWeek.Tuesday => (LeyLineTuesdayType, LeyLineTuesdayCountry),
            DayOfWeek.Wednesday => (LeyLineWednesdayType, LeyLineWednesdayCountry),
            DayOfWeek.Thursday => (LeyLineThursdayType, LeyLineThursdayCountry),
            DayOfWeek.Friday => (LeyLineFridayType, LeyLineFridayCountry),
            DayOfWeek.Saturday => (LeyLineSaturdayType, LeyLineSaturdayCountry),
            DayOfWeek.Sunday => (LeyLineSundayType, LeyLineSundayCountry),
            _ => (string.Empty, string.Empty)
        };

        if (string.IsNullOrWhiteSpace(type))
        {
            type = fallback.LeyLineOutcropType;
        }

        if (string.IsNullOrWhiteSpace(country))
        {
            country = fallback.Country;
        }

        return (AutoLeyLineOutcropConfig.ResolveType(type), country);
    }

    #endregion
}
