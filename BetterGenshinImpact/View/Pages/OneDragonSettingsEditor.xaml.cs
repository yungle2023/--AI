using System.Linq;
using System.Windows;
using System.Windows.Controls;
using BetterGenshinImpact.Core.Config;

namespace BetterGenshinImpact.View.Pages;

public partial class OneDragonSettingsEditor : UserControl
{
    public static string[] SereniteaPotSchedule { get; } =
        ["每天重复", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六", "星期日"];
    public static string[] CraftingBenchCountries { get; } = ["枫丹", "稻妻", "璃月", "蒙德"];
    public static string[] AdventurersGuildCountries { get; } = ["挪德卡莱", "枫丹", "稻妻", "璃月", "蒙德"];
    public static string[] RewardChoices { get; } = ["", "1", "2", "3"];
    public static string[] PotTravelTypes { get; } = ["地图传送", "尘歌壶道具"];

    public static readonly DependencyProperty SectionProperty = DependencyProperty.Register(
        nameof(Section), typeof(string), typeof(OneDragonSettingsEditor),
        new PropertyMetadata(null, (control, _) => ((OneDragonSettingsEditor)control).ShowSection()));

    public static readonly DependencyProperty SelectedConfigProperty = DependencyProperty.Register(
        nameof(SelectedConfig), typeof(OneDragonFlowConfig), typeof(OneDragonSettingsEditor),
        new PropertyMetadata(null, (control, _) => ((OneDragonSettingsEditor)control).ClosePopups()));

    public string? Section
    {
        get => (string?)GetValue(SectionProperty);
        set => SetValue(SectionProperty, value);
    }

    public OneDragonFlowConfig? SelectedConfig
    {
        get => (OneDragonFlowConfig?)GetValue(SelectedConfigProperty);
        set => SetValue(SelectedConfigProperty, value);
    }

    private readonly (CheckBox Box, string Item)[] _shop;

    public OneDragonSettingsEditor()
    {
        InitializeComponent();
        AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler(CommitPreviewText));
        _shop =
        [
            (ClothCheckBox, "布匹"), (MomentResinCheckBox, "须臾树脂"),
            (SereniteapotExpBookCheckBox, "大英雄的经验"), (SereniteapotExpBookSmallCheckBox, "流浪者的经验"),
            (MagicmineralprecisionCheckBox, "精锻用魔矿"), (MOlaCheckBox, "摩拉"),
            (ExpBottleBigCheckBox, "祝圣精华"), (ExpBottleSmallCheckBox, "祝圣油膏")
        ];
        ShowSection();
    }

    private void ShowSection()
    {
        if (CraftSection is null) return;
        CraftSection.Visibility = SectionVisibility("craft_resin");
        DomainSection.Visibility = SectionVisibility("auto_domain");
        BossSection.Visibility = SectionVisibility("auto_boss");
        LeyLineSection.Visibility = SectionVisibility("auto_ley_line_outcrop");
        DailySection.Visibility = SectionVisibility("claim_daily_rewards");
        PotSection.Visibility = SectionVisibility("claim_serenitea_pot_rewards");
        CompletionSection.Visibility = SectionVisibility("completion");
        ClosePopups();
    }

    private Visibility SectionVisibility(string entry) =>
        Section is null || Section == entry ? Visibility.Visible : Visibility.Collapsed;

    private void CommitPreviewText(object sender, TextChangedEventArgs args)
    {
        if (Section is not null && args.OriginalSource is TextBox text && text.IsKeyboardFocusWithin)
            text.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
    }

    private void ClosePopups()
    {
        PotButton?.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, false);
        ToggleButton?.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, false);
    }

    private void SereniteaPotTpType_Clicked(object sender, RoutedEventArgs e)
    {
        if (SelectedConfig is not { } config) return;
        if (ReferenceEquals(sender, PotButton))
        {
            SereniteaPotComboBox.SelectedItem = config.SecretTreasureObjects.FirstOrDefault() ?? SereniteaPotSchedule[0];
            foreach (var (box, item) in _shop)
                box.IsChecked = config.SecretTreasureObjects.Contains(item);
            return;
        }

        if (ReferenceEquals(sender, PopupConfirmButton))
        {
            var items = _shop.Where(x => x.Box.IsChecked == true).Select(x => x.Item);
            var schedule = SereniteaPotComboBox.SelectedItem as string ?? SereniteaPotSchedule[0];
            config.SecretTreasureObjects = items.Prepend(schedule).ToList();
        }
        PotButton.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, false);
    }
}
