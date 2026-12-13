using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.Service.Instance;
using BetterGenshinImpact.ViewModel.Pages;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Agent;

public sealed class AgentPlanTests : IDisposable
{
    private const string Uid = "2147483647";
    private const string Today = "2026-12-05";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"bettergi-plan-{Guid.NewGuid():N}");
    private readonly TestClock _clock = new();
    private readonly PlanService _plans;

    public AgentPlanTests() => _plans = new(_clock, Path.Combine(_root, "User"));

    [Theory]
    [InlineData("2147483648", "uid_unsupported")]
    [InlineData("3000000000", "uid_unsupported")]
    [InlineData("012345678", "invalid_uid")]
    [InlineData("２１４７４８３６４７", "invalid_uid")]
    public void InvalidUidCannotCreateAccountOrPlan(string uid, string code)
    {
        Assert.Equal(code, Assert.Throws<PlanException>(() => _plans.Register(uid)).Code);
        Assert.Equal(code, Assert.Throws<PlanException>(() => _plans.Save(uid, Today, 0, [Mail()], "user")).Code);
        Assert.Empty(_plans.Catalog().Accounts);
    }

    [Fact]
    public void BoardShowsReadOnlyMaterialBalancesAndEditsOnlyCommonReserveCards()
    {
        _plans.Register(Uid);
        var goals = new GoalService(_plans.UserRoot);
        var group = new MaterialGoalGroup("材料", [new("摩拉", 110), new("祝圣油膏", 2), new("未知材料", 1), new("智识之冕", 1)]);
        goals.Save(Uid, 0, [new("摩拉", 200), new("祝圣精华", 7), new("已有自定义物资", 3), new("智识之冕", 1)],
            [new CharacterGoal("one", "角色", null, false, [group])]);
        new InventorySnapshotIngestor(_plans.UserRoot).IngestReportText(Uid,
            "时间：2026-12-12 08:00:00  耗时：1s\n【抽卡资源&摩拉】2/6 种\n  原石 ×1\n  摩拉 ×100\n" +
            "【狗粮经验】1/2 种\n  祝圣精华 ×4\n  祝圣油膏 ×0");
        using var slot = new SemaphoreSlim(1);
        var runs = new AgentRunService(() => _root, taskSemaphore: slot, executor: (_, _) => Task.CompletedTask);
        var board = new TargetBoardViewModel(_plans, runs, config: null);
        board.OnNavigatedTo();
        try
        {
            var account = Assert.Single(board.GoalAccounts);
            var character = Assert.Single(account.Characters.Active);
            var material = Assert.Single(character.MaterialGroups);
            Assert.Equal(new GoalMaterialProgress("摩拉", "100", "110", "10", false), material.Materials[0]);
            Assert.Equal(new GoalMaterialProgress("祝圣油膏", "0", "2", "2", false), material.Materials[1]);
            Assert.Equal(new GoalMaterialProgress("未知材料", "待核验", "1", "待核验", false), material.Materials[2]);
            Assert.True(material.Materials[3].Manual);
            Assert.DoesNotContain(account.Reserves, card => card.Name == "智识之冕");
            var artifactStock = Assert.Single(account.Reserves, card => card.Name == "圣遗物经验");
            Assert.Equal(("4", "7", "3"), (artifactStock.Items[0].Held, artifactStock.Items[0].Target, artifactStock.Items[0].Gap));
            Assert.Equal(("0", "—", "—"), (artifactStock.Items[1].Held, artifactStock.Items[1].Target, artifactStock.Items[1].Gap));

            board.EditReservesCommand.Execute(Uid);
            Assert.Equal(["摩拉", "大英雄的经验", "精锻用魔矿", "圣遗物经验"],
                board.ReserveDraft.Select(card => card.Name));
            var mora = Assert.Single(board.ReserveDraft[0].Items);
            Assert.Equal(("100", "200", "100"), (mora.Held, mora.Amount, mora.Gap));
            var changes = new List<string?>();
            mora.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
            mora.Amount = "250";
            Assert.Equal("150", mora.Gap);
            Assert.Contains(nameof(GoalReserveDraft.Gap), changes);
            mora.Amount = "40";
            Assert.Equal("0", mora.Gap);
            mora.Amount = "";
            Assert.Equal("—", mora.Gap);
            var ore = Assert.Single(board.ReserveDraft.Single(card => card.Name == "精锻用魔矿").Items);
            ore.Amount = "42";
            Assert.Equal(("待核验", "待核验"), (ore.Held, ore.Gap));
            var bottles = board.ReserveDraft.Single(card => card.Name == "圣遗物经验").Items;
            Assert.Equal(["祝圣精华", "祝圣油膏"], bottles.Select(item => item.Name));
            bottles[1].Amount = "5";
            Assert.Equal("5", bottles[1].Gap);
            board.SaveGoalEditCommand.Execute(null);

            var saved = goals.GetSaved(Uid);
            Assert.DoesNotContain(saved.Reserves, reserve => reserve.Name == "摩拉");
            Assert.Contains(new ReserveGoal("精锻用魔矿", 42), saved.Reserves);
            Assert.Contains(new ReserveGoal("已有自定义物资", 3), saved.Reserves);
            Assert.Contains(new ReserveGoal("智识之冕", 1), saved.Reserves);
            Assert.Contains(new ReserveGoal("祝圣精华", 7), saved.Reserves);
            Assert.Contains(new ReserveGoal("祝圣油膏", 5), saved.Reserves);
            Assert.Equal(group.Materials, Assert.Single(saved.Characters).Groups[0].Materials);

            board.EditGoalCommand.Execute(character);
            board.TargetLevel = "90";
            board.SaveGoalEditCommand.Execute(null);
            var pending = Assert.Single(Assert.Single(board.GoalAccounts).Characters.Active).MaterialGroups[0].Materials[0];
            Assert.Equal(new GoalMaterialProgress("摩拉", "100", "待核算", "待核算", false), pending);
        }
        finally { board.OnNavigatedFrom(); }
    }

    [Fact]
    public void MissingGoalGroupsOnlyDisableTheDamagedAccount()
    {
        const string other = "206677049";
        _plans.Register(Uid);
        _plans.Register(other);
        var goals = new GoalService(_plans.UserRoot);
        goals.Save(other, 0, [new("摩拉", 100)], []);
        File.WriteAllText(Path.Combine(_plans.UserRoot, "Goals", Uid + ".json"),
            $$"""{"uid":"{{Uid}}","goalRevision":1,"reserves":[],"characters":[{"id":"c","name":"角色"}]}""");
        using var slot = new SemaphoreSlim(1);
        var runs = new AgentRunService(() => _root, taskSemaphore: slot, executor: (_, _) => Task.CompletedTask);
        var board = new TargetBoardViewModel(_plans, runs, config: null);
        board.OnNavigatedTo();
        try
        {
            Assert.Equal(-1, board.GoalAccounts.Single(a => a.Uid == Uid).Revision);
            Assert.Equal(1, board.GoalAccounts.Single(a => a.Uid == other).Revision);
        }
        finally { board.OnNavigatedFrom(); }
    }

    [Fact]
    public void BoardAccountOrderPersistsAndGoalFilterKeepsEditsWithTheSelectedUid()
    {
        const string first = "188806053";
        const string second = "206677049";
        _plans.Register(first, "主号");
        _plans.Register(second, "小号");
        using var slot = new SemaphoreSlim(1);
        var runs = new AgentRunService(() => _root, taskSemaphore: slot, executor: (_, _) => Task.CompletedTask);
        var board = new TargetBoardViewModel(_plans, runs, config: null);
        board.OnNavigatedTo();
        try
        {
            Assert.Equal([first, second], board.GoalAccounts.Select(account => account.Uid));
            board.MoveAccountEarlierCommand.Execute(board.Overview[1]);
            Assert.Equal([second, first], board.Overview.Select(account => account.Uid));
            Assert.Equal([second, first], board.GoalAccounts.Select(account => account.Uid));
            var reopened = new PlanService(_clock, _plans.UserRoot);
            Assert.Equal([second, first], reopened.AccountRoster().Select(account => account.Uid));

            board.GoalFilter = second;
            Assert.Equal(second, Assert.Single(board.GoalAccounts).Uid);
            Assert.Equal(2, board.WeekAccounts.Length);
            board.NewGoalCommand.Execute(second);
            board.TrainingName = "角色";
            board.TargetLevel = "90";
            board.TargetElementalSkill = "8";
            board.SaveGoalEditCommand.Execute(null);

            var goals = new GoalService(reopened.UserRoot);
            Assert.Empty(goals.Get(first).Goals.Characters);
            var saved = Assert.Single(goals.Get(second).Goals.Characters);
            Assert.Equal(new CharacterTrainingTarget(90, null, 8, null), saved.TrainingTarget);
            Assert.True(saved.NeedsMaterialReview);
            Assert.Empty(saved.Groups);

            board.NewWeaponGoalCommand.Execute(second);
            Assert.True(board.EditingTrainingGoal);
            Assert.False(board.EditingCharacterGoal);
            Assert.Equal("武器名称", board.TrainingNameLabel);
            board.TrainingName = "西风剑";
            board.TargetLevel = "80";
            board.SaveGoalEditCommand.Execute(null);
            var account = Assert.Single(board.GoalAccounts);
            Assert.Single(account.Characters.Active);
            var weaponRow = Assert.Single(account.Weapons.Active);
            Assert.Equal("目标等级 80", weaponRow.Progress);
            Assert.Equal("待 AI 更新材料", weaponRow.Summary);
            Assert.Empty(goals.GetSaved(first).Weapons);
            var withWeapon = goals.GetSaved(second);
            var weapon = Assert.Single(withWeapon.Weapons);
            Assert.True(weapon.NeedsMaterialReview);
            Assert.Equal(80, weapon.TargetLevel);

            var groups = new[] { new MaterialGoalGroup("武器经验", [new("精锻用魔矿", 20)]) };
            goals.Save(second, withWeapon.GoalRevision, withWeapon.Reserves, withWeapon.Characters,
                [weapon with { Groups = groups, NeedsMaterialReview = false }]);
            new InventorySnapshotIngestor(reopened.UserRoot).IngestReportText(second,
                "时间：2026-12-12 08:00:00  耗时：1s\n【锻造矿】1/3 种\n  精锻用魔矿 ×7");
            board.EditGoalCommand.Execute(weaponRow);
            Assert.Equal("80", board.TargetLevel);
            board.SaveGoalEditCommand.Execute(null);
            weaponRow = Assert.Single(Assert.Single(board.GoalAccounts).Weapons.Active);
            var stock = Assert.Single(Assert.Single(weaponRow.MaterialGroups).Materials);
            Assert.Equal(new GoalMaterialProgress("精锻用魔矿", "7", "20", "13", false), stock);

            board.EditGoalCommand.Execute(weaponRow);
            board.TargetLevel = "90";
            board.SaveGoalEditCommand.Execute(null);
            weaponRow = Assert.Single(Assert.Single(board.GoalAccounts).Weapons.Active);
            Assert.Empty(Assert.Single(goals.Get(second).WeaponBalances).Materials);
            Assert.Equal(new GoalMaterialProgress("精锻用魔矿", "7", "待核算", "待核算", false),
                Assert.Single(Assert.Single(weaponRow.MaterialGroups).Materials));
            board.ToggleGoalArchiveCommand.Execute(weaponRow);
            var archived = Assert.Single(Assert.Single(board.GoalAccounts).Archived);
            Assert.True(archived.Archived);
            Assert.False(Assert.Single(goals.GetSaved(second).Characters).Archived);
            board.ToggleGoalArchiveCommand.Execute(Assert.Single(Assert.Single(board.GoalAccounts).Characters.Active));
            var combined = Assert.Single(board.GoalAccounts);
            Assert.Equal("已归档（2）", combined.ArchivedHeader);
            Assert.Equal(["角色 · 角色", "西风剑 · 武器"], combined.Archived.Select(card => card.DisplayName));
            board.ToggleGoalArchiveCommand.Execute(archived);
            var archivedCharacter = Assert.Single(Assert.Single(board.GoalAccounts).Archived);
            Assert.Equal(GoalKind.Character, archivedCharacter.Kind);
            board.ToggleGoalArchiveCommand.Execute(archivedCharacter);
            Assert.True(Assert.Single(board.GoalAccounts).HasNoArchived);
            Assert.Equal(90, Assert.Single(new GoalService(reopened.UserRoot).GetSaved(second).Weapons).TargetLevel);
        }
        finally { board.OnNavigatedFrom(); }
    }

    [Fact]
    public void OfflinePreviewStoresImportedNativeSettingsForEachStepAndKeepsLivePlansSeparate()
    {
        var previewUser = Path.Combine(_root, "Offline");
        var preview = new PlanService(_clock, previewUser);
        var template = Path.Combine(previewUser, "OneDragon", "daily.json");
        Directory.CreateDirectory(Path.GetDirectoryName(template)!);
        File.WriteAllText(template, """
            {"MinResinToKeep":20,"TaskDefinitions":{"first":"合成树脂","second":"合成树脂"},
             "TaskEnabledList":{"first":true,"second":false},"TaskOrder":["second","first"]}
            """);
        var imported = preview.Import(Uid, Today, "daily", 0).Plan;
        var editor = OfflineBoardSettings.Load(imported.Steps[1].OfflineSettingsJson);
        editor.OneDragon.MinResinToKeep = 40;
        var changed = imported.Steps[1] with { OfflineSettingsJson = editor.Serialize() };
        var saved = preview.Save(Uid, Today, 1, [changed, imported.Steps[0]], "user");
        Assert.Equal(2, saved.PlanRevision);
        Assert.Contains("20", File.ReadAllText(template));
        var reopened = new PlanService(_clock, previewUser).Get(Uid, Today)!;
        Assert.Equal(40, OfflineBoardSettings.Load(reopened.Steps[0].OfflineSettingsJson).OneDragon.MinResinToKeep);
        Assert.Equal(20, OfflineBoardSettings.Load(reopened.Steps[1].OfflineSettingsJson).OneDragon.MinResinToKeep);
        Assert.False(reopened.Steps[1].Enabled);
        Assert.Null(_plans.Get(Uid, Today));
        Assert.Null(preview.Get(Uid, "2026-12-06"));
    }

    [Fact]
    public void OfflineNamedConfigurationPreservesOrderSwitchesAndSettingsAcrossDates()
    {
        var folder = Path.Combine(_root, "OfflineConfigurations");
        var preview = new PlanService(_clock, folder);
        var craftSettings = new OfflineBoardSettings();
        craftSettings.OneDragon.MinResinToKeep = 40;
        var craft = new AgentPlanStep("craft", "one_dragon_builtin", "craft_resin", "合成树脂", true,
            OfflineSettingsJson: craftSettings.Serialize());
        var mail = new AgentPlanStep("mail", "one_dragon_builtin", "claim_mail", "领取邮件", false);
        var defaults = preview.GetOfflineConfigurations(Uid, [mail]);
        Assert.Equal("默认配置", defaults.Single().Name);
        var named = preview.SaveOfflineConfiguration(Uid, null, "周常", [craft, mail]);
        var renamed = preview.SaveOfflineConfiguration(Uid, named.Id, "周末", null);
        Assert.Equal(named.Id, renamed.Id);
        Assert.Throws<PlanException>(() => preview.SaveOfflineConfiguration(Uid, null, " 周末 ", []));

        var reopened = new PlanService(_clock, folder);
        var configuration = reopened.GetOfflineConfigurations(Uid, []).Single(x => x.Id == named.Id);
        Assert.Equal("周末", configuration.Name);
        var datePlan = reopened.Save(Uid, Today, 0, configuration.Steps, "user", offlineConfigurationId: configuration.Id);
        Assert.Equal(new[] { "craft", "mail" }, datePlan.Steps.Select(step => step.StepId));
        Assert.False(datePlan.Steps[1].Enabled);
        Assert.Equal(40, OfflineBoardSettings.Load(datePlan.Steps[0].OfflineSettingsJson).OneDragon.MinResinToKeep);
        Assert.Null(reopened.Get(Uid, "2026-12-06"));
        Assert.DoesNotContain(reopened.GetOfflineConfigurations("100000002", []), x => x.Id == named.Id);

        reopened.DeleteOfflineConfiguration(Uid, named.Id);
        Assert.DoesNotContain(reopened.GetOfflineConfigurations(Uid, []), x => x.Id == named.Id);
        Assert.Equal(datePlan.Steps, reopened.Get(Uid, Today)!.Steps);
    }

    [Fact]
    public void OfflineStartFollowsStepIdentityAndIsClearedWhenDisabled()
    {
        var folder = Path.Combine(_root, "OfflineStart");
        var plans = new PlanService(_clock, folder);
        AgentPlanStep[] steps =
        [
            new("a", "one_dragon_builtin", "claim_mail", "首次邮件", true),
            new("b", "one_dragon_builtin", "claim_mail", "下次起点", true),
            new("c", "one_dragon_builtin", "claim_mail", "停用", false),
            new("d", "one_dragon_builtin", "claim_mail", "结束", true)
        ];
        plans.Save(Uid, Today, 0, steps, "user", offlineNextStepId: "b");
        var reopened = new PlanService(_clock, folder).Get(Uid, Today)!;
        Assert.Equal("b", reopened.OfflineNextStepId);
        Assert.Equal(new[] { "b", "d" }, PlanService.OfflineExecutionPreview(reopened.Steps, reopened.OfflineNextStepId).Select(step => step.StepId));
        steps[1] = steps[1] with { Enabled = false };
        var changed = plans.Save(Uid, Today, reopened.PlanRevision, steps, "user", offlineNextStepId: "b");
        Assert.Null(changed.OfflineNextStepId);
        Assert.Equal(new[] { "a", "d" }, PlanService.OfflineExecutionPreview(changed.Steps, changed.OfflineNextStepId).Select(step => step.StepId));
    }

    [Fact]
    public void DefaultDayChangesAtFourServerTime()
    {
        _clock.Now = new(2026, 12, 5, 3, 59, 0, TimeSpan.FromHours(-5));
        Assert.Equal("2026-12-04", _plans.Day(null));
        _clock.Now = _clock.Now.AddMinutes(1);
        Assert.Equal(Today, _plans.Day(null));
        Assert.Equal("2026-12-10", _plans.Day("2026-12-10"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(", \"TaskDefinitions\": null, \"TaskOrder\": null")]
    [InlineData(", \"TaskDefinitions\": {}, \"TaskOrder\": []")]
    public void LegacyTemplateUsesSourcePropertyOrder(string extra)
    {
        Asset("OneDragon/legacy.json", """
            { "TaskEnabledList": { "领取邮件": true, "自动秘境": false }
            """ + extra + "}");
        var result = _plans.Import(Uid, Today, "legacy", 0);
        Assert.Equal(["claim_mail", "auto_domain"], result.Plan.Steps.Select(s => s.EntryRef));
        Assert.False(result.Plan.Steps[1].Enabled);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void ImportRetainsIndependentDuplicateNamesAndRejectsInvalidOrderAtomically()
    {
        const string template = """
          { "TaskDefinitions": { "a": "领取邮件", "b": "领取邮件" },
            "TaskEnabledList": { "a": true, "b": false },
            "TaskOrder": ["b", "a"], "NextTaskId": "b" }
          """;
        var file = Asset("OneDragon/daily.json", template);
        var imported = _plans.Import(Uid, Today, "daily", 0);
        Assert.Equal(["template_resume_ignored"], imported.Warnings);
        Assert.Equal(1, imported.Plan.PlanRevision);
        Assert.False(imported.Plan.Steps[0].Enabled);
        Assert.True(imported.Plan.Steps[1].Enabled);
        Assert.Equal(2, imported.Plan.Steps.Select(s => s.StepId).Distinct().Count());
        Assert.Equal(1, _plans.Import(Uid, Today, "daily", 1).Plan.PlanRevision);
        Assert.Equal(template, File.ReadAllText(file));

        File.WriteAllText(file, template.Replace("\"b\", \"a\"", "\"b\", \"b\""));
        Assert.Equal("invalid_plan_template", Assert.Throws<PlanException>(() => _plans.Import(Uid, Today, "daily", 1)).Code);
        Assert.Equal(imported.Plan.Steps, _plans.Get(Uid, Today)!.Steps);
        Assert.Equal(1, _plans.Get(Uid, Today)!.PlanRevision);
    }

    [Fact]
    public async Task IpcAndLocalUseSamePlanAndPreserveConflictsAndParameters()
    {
        var uid = Uid;
        var day = Today;
        using var semaphore = new SemaphoreSlim(1);
        var runs = TestRuns(semaphore, (_, _) => Task.CompletedTask);
        var session = Process.GetCurrentProcess().SessionId;
        var handler = new AgentRequestHandler(new InstanceContext(BetterGiInstanceType.Primary, "plan", session),
            () => true, () => 1, getInstallRoot: () => _root, runService: runs, plans: _plans);
        Task<InstanceIpcEnvelope> Send(string op, object data)
        {
            var request = JObject.FromObject(data, InstanceIpcProtocol.Serializer);
            request["installRoot"] = _root;
            return handler.HandleAsync(session, InstanceIpcEnvelope.Request(op, request));
        }

        Asset("ScriptGroup/test.json", """{"Projects": [{"Type":"KeyMouse", "Name":"route.json", "Status":"Enabled", "RunNum":1}]}""");
        Asset("KeyMouseScript/route.json", "{}");
        var script = new AgentPlanStep("script", "script_group", "test", "测试组", true);
        var settings = new OfflineBoardSettings();
        settings.OneDragon.MinResinToKeep = 40;
        var craft = new AgentPlanStep("craft", PlanService.Builtin, "craft_resin", "合成树脂", true,
            OfflineSettingsJson: settings.Serialize());
        var local = _plans.Save(uid, day, 0, [craft, script], "user",
            offlineConfigurationId: "configuration", offlineNextStepId: craft.StepId);
        AgentAccountPlan? notification = null;
        _plans.Saved += plan => notification = plan;
        var changed = await Send(AgentOperations.SavePlan, new { uid, day, expectedPlanRevision = 1, steps = new[] { script, craft }, accountNote = "大号" });
        Assert.True(changed.Success);
        Assert.Equal(2, notification!.PlanRevision);
        Assert.Equal("script", notification.Steps[0].StepId);
        Assert.Equal(craft.OfflineSettingsJson, notification.Steps[1].OfflineSettingsJson);
        Assert.Equal("configuration", notification.OfflineConfigurationId);
        Assert.Equal(craft.StepId, notification.OfflineNextStepId);
        Assert.Equal("大号", _plans.AccountRoster().Single().Note);
        Assert.Equal(1, local.PlanRevision);
        Assert.Equal("plan_revision_conflict", Assert.Throws<PlanException>(() => _plans.Save(uid, day, 1, local.Steps, "user")).Code);
        Assert.Equal("plan_revision_conflict", Assert.Throws<PlanException>(() => _plans.Submit(runs, uid, day, 1, null, new(), 1)).Code);

        var unsupported = JObject.FromObject(Mail(), InstanceIpcProtocol.Serializer);
        unsupported["Parameters"] = JValue.CreateNull();
        var invalid = await Send(AgentOperations.SavePlan, new { uid, day, expectedPlanRevision = 2, steps = new[] { unsupported } });
        Assert.Equal("parameters_not_supported", invalid.ErrorCode);
        var final = _plans.Save(uid, day, 2, [script with { Enabled = false }, Mail()], "user");
        var read = await Send(AgentOperations.GetPlan, new { uid, day });
        Assert.Equal(3, (long)read.Data!["planRevision"]!);
        Assert.False((bool)read.Data["plan"]!["steps"]![0]!["enabled"]!);
        Assert.Equal(final.PlanRevision, _plans.Save(uid, day, 3, final.Steps, "user").PlanRevision);
    }

    [Fact]
    public async Task LegacyTemplateParametersRoundTripWithoutPinningUntilChanged()
    {
        var template = Asset("OneDragon/legacy.json", """{"CraftingBenchCountry":"枫丹","MinResinToKeep":-1}""");
        var step = new AgentPlanStep("craft", PlanService.Builtin, "craft_resin", "合成树脂", true);
        _plans.Save(Uid, Today, 0, [step], "user", template: "legacy");
        using var semaphore = new SemaphoreSlim(1);
        var runs = TestRuns(semaphore, (_, _) => Task.CompletedTask);
        var session = Process.GetCurrentProcess().SessionId;
        var handler = new AgentRequestHandler(new InstanceContext(BetterGiInstanceType.Primary, "plan", session),
            () => true, () => 1, getInstallRoot: () => _root, runService: runs, plans: _plans);
        Task<InstanceIpcEnvelope> Send(string operation, object args)
        {
            var data = JObject.FromObject(args, InstanceIpcProtocol.Serializer);
            data["installRoot"] = _root;
            return handler.HandleAsync(session, InstanceIpcEnvelope.Request(operation, data));
        }

        var read = await Send(AgentOperations.GetPlan, new { uid = Uid, day = Today });
        var steps = (JArray)read.Data!["plan"]!["steps"]!;
        var parameters = (JObject)steps[0]!["parameters"]!;
        Assert.Equal(-1, (int)parameters["minResinToKeep"]!);
        var unchanged = await Send(AgentOperations.SavePlan, new { uid = Uid, day = Today, expectedPlanRevision = 1, steps });
        Assert.Equal(1, (long)unchanged.Data!["planRevision"]!);
        Assert.Null(_plans.Get(Uid, Today)!.Steps[0].OfflineSettingsJson);
        Assert.Equal(-1, _plans.Preflight(Uid, Today).Template!.MinResinToKeep);

        parameters["craftingBenchCountry"] = "璃月";
        var saved = await Send(AgentOperations.SavePlan, new { uid = Uid, day = Today, expectedPlanRevision = 1, steps });
        Assert.Equal(2, (long)saved.Data!["planRevision"]!);
        Assert.Equal("""{"CraftingBenchCountry":"枫丹","MinResinToKeep":-1}""", File.ReadAllText(template));
        File.Delete(template);
        var frozen = _plans.Preflight(Uid, Today);
        Assert.Null(frozen.Template);
        Assert.Equal("璃月", frozen.StepSettings[step.StepId].OneDragon.CraftingBenchCountry);
        Assert.Equal(-1, frozen.StepSettings[step.StepId].OneDragon.MinResinToKeep);
    }

    [Fact]
    public void DeepPreflightUsesTheCurrentGameDayAndSkipsUnusedSteps()
    {
        _clock.Now = new DateTimeOffset(2026, 12, 8, 3, 59, 0, TimeSpan.FromHours(8));
        var settings = new OfflineBoardSettings();
        settings.OneDragon.WeeklyDomainEnabled = true;
        settings.OneDragon.MondayDomainName = BetterGenshinImpact.GameTask.AutoDomain.AutoDomainTask.TrainingGuideOption;
        settings.OneDragon.MondayPartyName = "[";
        settings.OneDragon.AutoBossName = "不存在的首领";
        settings.OneDragon.AutoBossStrategyName = "missing-boss";
        settings.OneDragon.LeyLineRunMonday = false;
        settings.OneDragon.DailyRewardPartyName = "[";
        settings.OneDragon.CraftingBenchCountry = "无效地区";
        var entries = new[] { "claim_daily_rewards", "auto_domain", "auto_boss", "auto_ley_line_outcrop", "craft_resin" };
        var steps = entries.Select(entry => new AgentPlanStep(entry, PlanService.Builtin, entry, entry, true,
            OfflineSettingsJson: settings.Serialize())).ToArray();
        steps[^1] = steps[^1] with { Enabled = false };
        _plans.Save(Uid, Today, 0, steps, "user", offlineNextStepId: "auto_domain");
        var config = new AllConfig { AutoFightConfig = { StrategyName = "missing-domain" } };

        var monday = _plans.Inspect(Uid, Today, config);
        Assert.Equal("2026-12-07", monday.GameDay);
        Assert.False(monday.CanSubmit);
        Assert.Contains(monday.Issues, issue => issue.Code == "plan_day_differs" && issue.Severity == "warning");
        Assert.Contains(monday.Issues, issue => issue.Code == "invalid_party_pattern" &&
            issue.StepId == "auto_domain" && issue.Parameter == "mondayPartyName");
        Assert.Contains(monday.Issues, issue => issue.Code == "unknown_boss" && issue.StepId == "auto_boss");
        Assert.Contains(monday.Issues, issue => issue.Code == "invalid_fight_strategy" &&
            issue.StepId == "auto_boss" && issue.Parameter == "autoBossStrategyName");
        Assert.Contains(monday.Issues, issue => issue.Code == "ley_line_not_scheduled" && issue.Severity == "warning");
        Assert.DoesNotContain(monday.Issues, issue => issue.Code == "domain_required" ||
            issue.StepId is "claim_daily_rewards" or "craft_resin");

        _clock.Now = _clock.Now.AddMinutes(1);
        var tuesday = _plans.Inspect(Uid, Today, config);
        Assert.Equal("2026-12-08", tuesday.GameDay);
        Assert.Equal("2026-12-08", tuesday.ScheduleDay);
        Assert.Contains(tuesday.Issues, issue => issue.Code == "domain_required" && issue.Parameter == "domainName");
        Assert.DoesNotContain(tuesday.Issues, issue => issue.Code is "invalid_party_pattern" or "ley_line_not_scheduled");
    }

    [Fact]
    public void PreflightUsePlanDayValidatesTargetDayScheduleAndSeparatesTodayReadiness()
    {
        // Saturday 2026-12-12 planning ahead for Monday 2026-12-14
        _clock.Now = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.FromHours(8));
        Asset("AutoFight/valid.txt", "娜维娅 e");
        var settings = new OfflineBoardSettings();
        settings.OneDragon.WeeklyDomainEnabled = true;
        settings.OneDragon.MondayDomainName = "仲夏庭园";
        _plans.Save(Uid, "2026-12-14", 0, [new("domain", PlanService.Builtin, "auto_domain", "秘境", true,
            OfflineSettingsJson: settings.Serialize())], "user");
        var config = new AllConfig { AutoFightConfig = { StrategyName = "valid" } };

        var defaultCheck = _plans.Inspect(Uid, "2026-12-14", config);
        Assert.Equal("2026-12-12", defaultCheck.GameDay);
        Assert.Equal("2026-12-12", defaultCheck.ScheduleDay);
        Assert.True(defaultCheck.HasErrors);
        Assert.False(defaultCheck.CanSubmitToday);
        Assert.False(defaultCheck.CanSubmit);
        Assert.Contains(defaultCheck.Issues, issue => issue.Code == "domain_required");

        var futureCheck = _plans.Inspect(Uid, "2026-12-14", config, usePlanDay: true);
        Assert.Equal("2026-12-12", futureCheck.GameDay);
        Assert.Equal("2026-12-14", futureCheck.ScheduleDay);
        Assert.False(futureCheck.HasErrors);
        Assert.False(futureCheck.CanSubmitToday);
        Assert.False(futureCheck.CanSubmit);
        Assert.Contains(futureCheck.Issues, issue => issue.Code == "plan_day_differs" && issue.Severity == "warning");

        settings.OneDragon.DomainName = "仲夏庭园";
        settings.OneDragon.MondayPartyName = "[";
        _plans.Save(Uid, "2026-12-14", 1, [new("domain", PlanService.Builtin, "auto_domain", "秘境", true,
            OfflineSettingsJson: settings.Serialize())], "user");
        var brokenMonday = _plans.Inspect(Uid, "2026-12-14", config, usePlanDay: true);
        Assert.True(brokenMonday.HasErrors);
        Assert.True(brokenMonday.CanSubmitToday);
        Assert.False(brokenMonday.CanSubmit);
        Assert.Contains(brokenMonday.Issues, issue => issue.Code == "invalid_party_pattern" && issue.Parameter == "mondayPartyName");
    }

    [Fact]
    public void PreflightUsesTheEffectiveLeyLineTypeWithoutMutatingGlobalSettings()
    {
        var settings = new OfflineBoardSettings();
        var config = new AllConfig();
        config.AutoLeyLineOutcropConfig.LeyLineOutcropType = "黄花（摩拉）";
        config.AutoFightConfig.StrategyName = "ley";
        Asset("AutoFight/ley.txt", "娜维娅 e");
        _plans.Save(Uid, Today, 0, [new("ley", PlanService.Builtin, "auto_ley_line_outcrop", "地脉花", true,
            OfflineSettingsJson: settings.Serialize())], "user");
        Assert.True(_plans.Inspect(Uid, Today, config).CanSubmit);
        Assert.Equal("藏金之花", settings.OneDragon.GetLeyLineConfig(DayOfWeek.Saturday, config.AutoLeyLineOutcropConfig).type);
        Assert.Equal("黄花（摩拉）", config.AutoLeyLineOutcropConfig.LeyLineOutcropType);

        config.AutoLeyLineOutcropConfig.LeyLineOutcropType = "";
        Assert.True(_plans.Inspect(Uid, Today, config).CanSubmit);
        Assert.Equal("启示之花", settings.OneDragon.GetLeyLineConfig(DayOfWeek.Saturday, config.AutoLeyLineOutcropConfig).type);
        config.AutoLeyLineOutcropConfig.LeyLineOutcropType = "无效花种";
        Assert.Contains(_plans.Inspect(Uid, Today, config).Issues, issue => issue.Code == "invalid_ley_line_type");
    }

    [Fact]
    public void FightWaypointsRequireAnAvailableAutomaticStrategy()
    {
        var route = Asset("AutoPathing/route.json", """{"positions":[{"x":1,"y":2}]}""");
        Asset("ScriptGroup/route.json", """{"Projects":[{"Type":"Pathing","Name":"route.json","Status":"Enabled"}]}""");
        _plans.Save(Uid, Today, 0, [new("route", PlanService.Group, "route", "路线", true)], "user");
        Assert.True(_plans.Inspect(Uid, Today, new()).CanSubmit);

        File.WriteAllText(route, """{"positions":[{"x":1,"y":2,"action":"fight"}]}""");
        Assert.Contains(_plans.Inspect(Uid, Today, new()).Issues,
            issue => issue.Code == "invalid_fight_strategy" && issue.AssetRef == "route.json");
        Assert.Throws<PlanException>(() => _plans.CreateScriptGroup("无战斗策略", [new("route", "route.json", 1)], null));
        Asset("AutoFight/available.txt", "娜维娅 e");
        Assert.True(_plans.Inspect(Uid, Today, new()).CanSubmit);
        Assert.Equal("有战斗策略", _plans.CreateScriptGroup("有战斗策略", [new("route", "route.json", 1)], null).Entry.EntryRef);
    }

    [Fact]
    public void DeepPreflightResolvesNativeTargetsAndLocalStrategies()
    {
        var domainStrategy = Asset("AutoFight/favorites/domain.txt", "娜维娅 e");
        Asset("AutoFight/favorites/boss.json", """{"info":{"name":"boss"},"actions":[{"name":"attack"}]}""");
        var settings = new OfflineBoardSettings();
        settings.OneDragon.DomainName = "仲夏庭园";
        settings.OneDragon.AutoBossName = "急冻树";
        settings.OneDragon.AutoBossStrategyName = "favorites/boss";
        var json = settings.Serialize();
        _plans.Save(Uid, Today, 0, [
            new("domain", PlanService.Builtin, "auto_domain", "秘境", true, OfflineSettingsJson: json),
            new("boss", PlanService.Builtin, "auto_boss", "首领", true, OfflineSettingsJson: json)
        ], "user");
        var config = new AllConfig { AutoFightConfig = { StrategyName = @"favorites\domain" } };
        var preview = _plans.Inspect(Uid, Today, config);
        Assert.True(preview.CanSubmit, string.Join(Environment.NewLine, preview.Issues.Select(issue => issue.Describe())));
        Assert.Empty(preview.Issues);
        var board = new TargetBoardViewModel(_plans, runs: null, config: null);
        board.OpenOfflinePreview();
        Assert.Equal(@"favorites\boss", board.Steps.Single(row => row.Value.StepId == "boss").SelectedConfig!.AutoBossStrategyName);
        File.WriteAllText(domainStrategy, "没有角色也没有指令");
        Assert.Contains(_plans.Inspect(Uid, Today, config).Issues, issue =>
            issue.Code == "invalid_fight_strategy" && issue.StepId == "domain");
    }

    [Fact]
    public void DeepPreflightRejectsBrokenProjectsAndSubmitRechecksRepairedAssets()
    {
        Asset("ScriptGroup/deep.json", """
            {"Projects":[
                {"Type":"Javascript","FolderName":"inspect","Status":"Enabled","RunNum":1},
                {"Type":"Pathing","FolderName":"routes","Name":"sample.json","Status":"Enabled","RunNum":1},
                {"Type":"KeyMouse","Name":"sample.json","Status":"Enabled","RunNum":1}
            ]}
            """);
        var manifest = Asset("JsScript/inspect/manifest.json", """{"name":"Inspect","version":"1.0.0","main":"main.js","bgi_version":"999.0.0"}""");
        Asset("JsScript/inspect/main.js", "void 0;");
        var image = Asset("JsScript/inspect/assets/broken.png", "text written in place of an image");
        Asset("AutoPathing/routes/sample.json", """{"positions":[]}""");
        var macro = Asset("KeyMouseScript/sample.json", """{"macroEvents":[]}""");
        _plans.Save(Uid, Today, 0, [new("group", PlanService.Group, "deep", "脚本组", true)], "user");

        var preview = _plans.Inspect(Uid, Today, new());
        Assert.False(preview.CanSubmit);
        Assert.Equal(["script_requires_newer_version", "invalid_script_image", "empty_pathing_route", "empty_key_mouse_script"],
            preview.Issues.Where(issue => issue.Severity == "error").Select(issue => issue.Code));
        Assert.Contains(preview.Issues, issue => issue.AssetRef == "JsScript/inspect/assets/broken.png");
        using var semaphore = new SemaphoreSlim(1);
        var runs = TestRuns(semaphore, (_, _) => throw new InvalidOperationException("本测试只检查提交前校验"));
        Assert.Equal("plan_preflight_failed", Assert.Throws<PlanException>(() => _plans.Submit(runs, Uid, Today, 1, null, new(), 1)).Code);
        Assert.Equal(1, semaphore.CurrentCount);
        Assert.Empty(runs.ListRuns($"{Uid}/{Today}", 1));

        File.WriteAllText(manifest, """{"name":"Inspect","version":"1.0.0","main":"main.js"}""");
        File.WriteAllBytes(image, [137, 80, 78, 71, 13, 10, 26, 10]);
        var control = Asset("AutoPathing/routes/control.json5", """{"ref":"shared.json5"}""");
        Asset("AutoPathing/routes/shared.json5", """{"global_cover":{"positions":[{"x":1,"y":2}]}}""");
        File.WriteAllText(macro, """{"macroEvents":[{"type":1,"time":0}]}""");
        Assert.True(_plans.Inspect(Uid, Today, new()).CanSubmit);

        var savedTimestamp = File.GetLastWriteTimeUtc(control);
        File.WriteAllText(control, """{"ref":"control.json5"}""");
        File.SetLastWriteTimeUtc(control, savedTimestamp);
        Assert.Contains(_plans.Inspect(Uid, Today, new()).Issues, issue =>
            issue.Code == "invalid_plan_asset" && issue.Message.Contains("循环引用"));
        File.WriteAllText(control, """{"ref":"shared.json5"}""");
        File.WriteAllText(image, "replaced after preflight");
        Assert.Equal("plan_preflight_failed", Assert.Throws<PlanException>(() => _plans.Submit(runs, Uid, Today, 1, null, new(), 1)).Code);
        File.Delete(Path.Combine(Path.GetDirectoryName(manifest)!, "main.js"));
        var missing = Assert.Throws<PlanException>(() => _plans.Inspect(Uid, Today, new()));
        Assert.Equal("invalid_plan_asset", missing.Code);
        Assert.Equal("JsScript/inspect/main.js", JObject.FromObject(missing.Details!, InstanceIpcProtocol.Serializer)["assetRef"]?.Value<string>());
    }

    [Fact]
    public void WindowPreflightReportsKnownDimensionsAndAllowsOfflineChecks()
    {
        Assert.Null(PlanService.CheckPlanWindow(new("not_available"), switchAccount: false));
        Assert.Null(PlanService.CheckPlanWindow(new("available", 2560, 1440, 1.5f), switchAccount: true));
        Assert.Equal("game_window_minimized", PlanService.CheckPlanWindow(new("minimized"), switchAccount: false)!.Code);
        Assert.Equal("game_window_resolution", PlanService.CheckPlanWindow(new("available", 1920, 1200, 1.25f), switchAccount: false)!.Code);
        Assert.Equal("game_window_low_resolution", PlanService.CheckPlanWindow(new("available", 1280, 720, 1.5f), switchAccount: true)!.Code);
        Assert.Equal("game_window_resolution", PlanService.CheckPlanWindow(new("available", 960, 540, 1f), switchAccount: true)!.Code);
    }

    [Fact]
    public void PreflightCapturesRawBytesAndRejectsUnsupportedInputs()
    {
        const string groupJson = """
          {"Projects": [{"Type":"Javascript", "FolderName":"扫描", "Status":"Enabled", "RunNum":1}]}
          """;
        Asset("OneDragon/day.json", """{"TaskEnabledList":{"采集":true},"MinResinToKeep":20}""");
        Asset("ScriptGroup/采集.json", groupJson);
        Asset("JsScript/扫描/manifest.json", """{"name":"扫描","version":"1","main":"./src/custom.js"}""");
        var js = Asset("JsScript/扫描/src/custom.js", "// a", bom: true);
        var imported = _plans.Import(Uid, Today, "day", 0);
        var original = _plans.Preflight(Uid, Today);
        // Imported step is a script group only — unused OneDragon template must not be frozen (4A-R6).
        Assert.Equal(3, original.Assets.Length);
        Assert.Null(original.Template);
        Assert.DoesNotContain(original.Assets, a => a.Kind == "template");
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(js))), original.Assets.Single(a => a.Kind == "js_main").Sha256);
        Asset("OneDragon/day.json", """{"TaskEnabledList":{"采集":false},"MinResinToKeep":40}""");
        File.AppendAllText(js, "\r\n");
        var updated = _plans.Preflight(Uid, Today);
        Assert.Null(updated.Template);
        Assert.Equal(imported.Plan.PlanRevision, updated.Plan.PlanRevision);
        Assert.NotEqual(original.Assets.Single(a => a.Kind == "js_main").Sha256, updated.Assets.Single(a => a.Kind == "js_main").Sha256);

        Asset("ScriptGroup/采集.json", """{"Projects":[{"Type":"Shell","Status":"Enabled","RunNum":1}]}""");
        Assert.Equal("unsupported_shell_project", Assert.Throws<PlanException>(() => _plans.Preflight(Uid, Today)).Code);
        Asset("ScriptGroup/采集.json", """{"Projects":[]}""");
        Assert.Equal("empty_script_group", Assert.Throws<PlanException>(() => _plans.Preflight(Uid, Today)).Code);
    }

    [Fact]
    public void PlanWithoutTemplateOnlyChecksEnabledSteps()
    {
        var pot = new AgentPlanStep("pot", "one_dragon_builtin", "claim_serenitea_pot_rewards", "尘歌壶", true);
        _plans.Save(Uid, Today, 0, [], "user");
        Assert.Equal("no_enabled_steps", Assert.Throws<PlanException>(() => _plans.Preflight(Uid, Today)).Code);
        _plans.Save(Uid, Today, 1, [Mail(), pot], "user");
        Assert.Equal("template_required", Assert.Throws<PlanException>(() => _plans.Preflight(Uid, Today)).Code);
        _plans.Save(Uid, Today, 2, [Mail(), pot with { Enabled = false }], "user");
        Assert.Empty(_plans.Preflight(Uid, Today).Assets);
    }

    [Fact]
    public async Task PlanSharesSoloSemaphoreAndPersistsFailedSkippedAndCancelledSteps()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var semaphore = new SemaphoreSlim(1, 1);
        var runs = TestRuns(semaphore, async (s, ct) =>
        {
            Assert.Equal(0, semaphore.CurrentCount);
            if (s.StepId == "fail") throw new InvalidOperationException("界面异常");
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        });
        var steps = new[] { Mail("fail"), Mail("skip") with { Enabled = false }, Mail("wait"), Mail("later") };
        _plans.Save(Uid, Today, 0, steps, "user");
        var submit = _plans.Submit(runs, Uid, Today, 1, "shared", new(), 1);
        Assert.True(submit.Success);
        var runId = submit.Snapshot!.RunId;
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("client_request_id_conflict", runs.SubmitRun("auto_cook", 1, null, "shared").ErrorCode);
        Assert.Equal("task_busy", runs.SubmitRun("auto_cook", 1, null, null).ErrorCode);
        Assert.Equal("client_request_id_conflict", _plans.Submit(runs, Uid, "2026-12-06", 0, "shared", new(), 1).ErrorCode);
        Assert.Equal(runId, _plans.Submit(runs, Uid, Today, 0, "shared", new(), 1).Snapshot!.RunId);
        var stopped = await runs.StopRunAsync(runId);
        Assert.Equal("cancelled", stopped!.State);
        Assert.Equal(["failed", "skipped_disabled", "cancelled", "not_run"], stopped.Steps!.Select(s => s.State));
        Assert.Equal(1, semaphore.CurrentCount);
        var restarted = TestRuns(semaphore, (_, _) => Task.CompletedTask);
        Assert.Equal(stopped.Steps, restarted.ListRuns($"{Uid}/{Today}", 1).Single().Steps);
        Assert.Empty(restarted.ListRuns($"{Uid}/2026-12-06", 1));
    }

    [Fact]
    public async Task InitialUidMismatchPreventsStepsAndHostRestartFinishesPending()
    {
        using var semaphore = new SemaphoreSlim(1);
        var calls = 0;
        var verifier = new MainUiGameUidVerifier(() => 123456789);
        var runs = TestRuns(semaphore, (_, _) => { calls++; return Task.CompletedTask; }, verifier);
        _plans.Save(Uid, Today, 0, [Mail()], "user");
        var run = _plans.Submit(runs, Uid, Today, 1, null, new(), 1).Snapshot!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (runs.HasActiveRun) await Task.Delay(20, timeout.Token);
        Assert.Equal(0, calls);
        Assert.Equal("uid_mismatch", runs.GetRun(run.RunId)!.ErrorCode);
        var identity = AccountIdentityState.Latest(runs.ListKnownRuns());
        Assert.Equal(run.RunId, identity?.RunId);
        Assert.Null(AccountIdentityState.VerifiedUid(identity));

        const string stranded = "stranded";
        var running = run.Steps![0] with { State = "running" };
        Asset($"AgentRuns/{stranded}.json", JsonConvert.SerializeObject(run with
        {
            RunId = stranded,
            Steps = [running, running with { StepId = "next", State = "pending" }]
        }));
        var afterRestart = TestRuns(semaphore, (_, _) => Task.CompletedTask).GetRun(stranded)!;
        Assert.Equal("host_restarted", afterRestart.ErrorCode);
        Assert.Equal(["interrupted", "not_run"], afterRestart.Steps!.Select(s => s.State));
        Assert.Equal("host_restarted", TestRuns(semaphore, (_, _) => Task.CompletedTask).GetRun(stranded)!.ErrorCode);
    }

    [Fact]
    public async Task FailedStepContinuesOnlyAfterUidRecheck()
    {
        using var semaphore = new SemaphoreSlim(1);
        var verifier = new RecordingVerifier();
        var runs = TestRuns(semaphore, (step, _) =>
        {
            if (step.StepId == "first") throw new InvalidOperationException("界面未识别");
            Assert.Equal(2, verifier.Verifications);
            return Task.CompletedTask;
        }, verifier);
        _plans.Save(Uid, Today, 0, [Mail("first"), Mail("second")], "user");
        var run = _plans.Submit(runs, Uid, Today, 1, null, new(), 1).Snapshot!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (runs.HasActiveRun) await Task.Delay(20, timeout.Token);
        var completed = runs.GetRun(run.RunId)!;
        Assert.Equal("plan_step_failed", completed.ErrorCode);
        Assert.Equal(["failed", "succeeded"], completed.Steps!.Select(s => s.State));
        Assert.Equal("邮件检查流程已完成，领取结果未核验", completed.Steps![1].Detail);
    }

    private sealed class RecordingVerifier : IGameUidVerifier
    {
        public int Verifications { get; private set; }
        public Task VerifyAsync(string uid, CancellationToken ct)
        {
            Assert.Equal(Uid, uid);
            Verifications++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task UidVerifierResetsAfterEmptyReadAndAcceptsIntMaxValue()
    {
        int[] values = [int.MaxValue, 0, int.MaxValue, int.MaxValue];
        var seen = 0;
        var verifier = new MainUiGameUidVerifier(() => values[seen++]);
        await verifier.VerifyAsync(Uid, CancellationToken.None);
        Assert.Equal(4, seen);
    }


    [Fact]
    public void ParameterSourceUsesTaskConfigWordingNotOneDragonBridge()
    {
        Assert.Equal("任务配置：daily。", PlanService.Source(PlanService.Builtin, "auto_domain", "daily"));
        Assert.Equal("任务配置：待选择。", PlanService.Source(PlanService.Builtin, "auto_domain", null));
        Assert.Equal("原生任务及其独立配置", PlanService.Source(PlanService.Builtin, "claim_mail", "daily"));
        Assert.DoesNotContain("一条龙", PlanService.Source(PlanService.Builtin, "auto_domain", "daily"));
        Assert.DoesNotContain("沿用", PlanService.Source(PlanService.Builtin, "auto_domain", "daily"));
    }

    [Fact]
    public void SavePlanCanBindTemplateNameWithoutImportOverwrite()
    {
        Directory.CreateDirectory(Path.Combine(_root, "User", "OneDragon"));
        File.WriteAllText(Path.Combine(_root, "User", "OneDragon", "daily.json"),
            """{"TaskEnabledList":{"a":true},"TaskOrder":["a"],"TaskDefinitions":{"a":"领取邮件"}}""");
        var pot = new AgentPlanStep("pot", "one_dragon_builtin", "claim_serenitea_pot_rewards", "领取尘歌壶奖励", true);
        var saved = _plans.Save(Uid, Today, 0, [Mail(), pot], "user", template: "daily");
        Assert.Equal("daily", saved.TemplateName);
        Assert.Equal(2, saved.Steps.Length);
        Assert.Equal("daily", _plans.Preflight(Uid, Today).Plan.TemplateName);

        var cleared = _plans.Save(Uid, Today, saved.PlanRevision, [Mail()], "user", template: "");
        Assert.Null(cleared.TemplateName);
        Assert.Empty(_plans.Preflight(Uid, Today).Assets);
    }

    [Fact]
    public void FreezeSkipsMissingTemplateWhenNoEnabledStepNeedsIt()
    {
        _plans.Save(Uid, Today, 0, [Mail()], "user", template: "missing-template");
        Assert.Empty(_plans.Preflight(Uid, Today).Assets);
    }

    [Fact]
    public void InvalidPlanJsonBecomesPlanExceptionInsteadOfCrash()
    {
        Directory.CreateDirectory(Path.Combine(_root, "User", "Plans", Uid));
        File.WriteAllText(Path.Combine(_root, "User", "Plans", Uid, $"{Today}.json"), "null");
        var ex = Assert.Throws<PlanException>(() => _plans.Get(Uid, Today));
        Assert.Equal("invalid_plan_file", ex.Code);
    }

    [Fact]
    public async Task InnerTaskCanceledExceptionMarksStepFailedNotPlanCancelled()
    {
        using var semaphore = new SemaphoreSlim(1, 1);
        var runs = TestRuns(semaphore, (_, _) => throw new TaskCanceledException("inner timeout"));
        _plans.Save(Uid, Today, 0, [Mail()], "user");
        var run = _plans.Submit(runs, Uid, Today, 1, null, new(), 1).Snapshot!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (runs.HasActiveRun) await Task.Delay(20, timeout.Token);
        var completed = runs.GetRun(run.RunId)!;
        Assert.Equal("failed", completed.State);
        Assert.Equal("plan_step_failed", completed.ErrorCode);
        Assert.Equal(["failed"], completed.Steps!.Select(s => s.State));
        Assert.Equal("step_cancelled", completed.Steps![0].ErrorCode);
    }

    [Fact]
    public async Task PlanGroupLoadsFrozenManifestAndEntryAndRecordsProjectFailure()
    {
        using var semaphore = new SemaphoreSlim(1, 1);
        var gameReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SeedMinimalScriptGroup("demo");
        _plans.Save(Uid, Today, 0, [new AgentPlanStep("g1", "script_group", "demo", "demo", true)], "user");

        var runs = new AgentRunService(
            getInstallRoot: () => _root,
            taskSemaphore: semaphore,
            executor: (_, _) => Task.CompletedTask,
            uidVerifier: new TestVerifier(),
            planProjectExecutor: async (project, ct) =>
            {
                await gameReady.Task.WaitAsync(ct);
                Assert.Equal("demo", project.Project!.Manifest.Name);
                Assert.Equal("// demo", await project.Project.LoadCode(ct));
                throw new InvalidOperationException("project boom");
            });

        var submit = _plans.Submit(runs, Uid, Today, 1, null, new(), 1);
        Assert.True(submit.Success, submit.ErrorMessage);
        Asset("JsScript/demo/manifest.json", "{}");
        Asset("JsScript/demo/main.js", "// changed after submit");
        gameReady.SetResult();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (runs.HasActiveRun) await Task.Delay(20, timeout.Token);
        var completed = runs.GetRun(submit.Snapshot!.RunId)!;
        Assert.Equal("failed", completed.State);
        Assert.Equal("plan_step_failed", completed.ErrorCode);
        Assert.Equal("failed", completed.Steps!.Single().State);
        Assert.Equal("project boom", completed.Steps!.Single().Detail);
    }

    [Fact]
    public async Task PlanGroupExecutorHonoursStopRunCancellation()
    {
        using var semaphore = new SemaphoreSlim(1, 1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SeedMinimalScriptGroup("demo");
        _plans.Save(Uid, Today, 0, [new AgentPlanStep("g1", "script_group", "demo", "demo", true)], "user");

        var runs = new AgentRunService(
            getInstallRoot: () => _root,
            taskSemaphore: semaphore,
            executor: (_, _) => Task.CompletedTask,
            uidVerifier: new TestVerifier(),
            planProjectExecutor: async (project, ct) =>
            {
                Assert.NotNull(project.Project);
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            });

        var submit = _plans.Submit(runs, Uid, Today, 1, null, new(), 1);
        Assert.True(submit.Success, submit.ErrorMessage);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopped = await runs.StopRunAsync(submit.Snapshot!.RunId);
        Assert.Equal("cancelled", stopped!.State);
    }

    [Fact]
    public void PlanScriptGroupRunnerRejectsEnabledShellProjects()
    {
        var projects = new[]
        {
            new Core.Script.Group.ScriptGroupProject("shell", "", "Shell") { Status = "Enabled", RunNum = 1 }
        };
        var ex = Assert.Throws<AgentTaskFailureException>(() =>
            PlanScriptGroupRunner.RequireEnabledProjects(projects, "demo"));
        Assert.Equal("unsupported_shell_project", ex.ErrorCode);
    }

    [Fact]
    public void BossProgressKeepsConcurrentOrderAndDoesNotOverwriteChangedSettings()
    {
        var settings = new OfflineBoardSettings();
        settings.OneDragon.AutoBossTotalRunCountLimit = 4;
        var initial = settings.Serialize();
        var boss = new AgentPlanStep("boss", PlanService.Builtin, "auto_boss", "首领讨伐", true,
            OfflineSettingsJson: initial);
        var plan = _plans.Save(Uid, Today, 0, [boss, Mail()], "user");
        _plans.Save(Uid, Today, 1, [Mail(), boss], "user");
        settings.OneDragon.AutoBossCompletedRunCount = 1;
        Assert.True(_plans.TrySaveBossProgress(plan, boss.StepId, initial, settings.Serialize()));
        Assert.False(_plans.TrySaveBossProgress(plan, boss.StepId, initial, initial));
        var saved = _plans.Get(Uid, Today)!;
        Assert.Equal("mail", saved.Steps[0].StepId);
        Assert.Equal(3, saved.PlanRevision);
        Assert.Equal(1, OfflineBoardSettings.Load(saved.Steps[1].OfflineSettingsJson).OneDragon.AutoBossCompletedRunCount);
    }

    [Fact]
    public void CompletionSkipUsesOnlyRecordsForThatUid()
    {
        var group = Core.Script.Group.ScriptGroup.FromJson("""
            {"Name":"demo","Projects":[{"Name":"route","Type":"Pathing"}]}
            """);
        var rule = group.Config.PathingConfig.TaskCompletionSkipRuleConfig;
        rule.Enable = true;
        rule.SkipPolicy = "SameNameSkipPolicy";
        rule.BoundaryTime = -1;
        rule.LastRunGapSeconds = 600;
        var records = new List<GameTask.LogParse.DailyExecutionRecord>
        {
            new() { ExecutionRecords =
            [
                new() { AccountUid = Uid, Type = "Pathing", ProjectName = "route", IsSuccessful = true, EndTime = DateTime.Now }
            ] }
        };
        var project = group.Projects.Single();
        Assert.True(GameTask.LogParse.ExecutionRecordStorage.IsSkipTask(project, out _, records, Uid));
        Assert.False(GameTask.LogParse.ExecutionRecordStorage.IsSkipTask(project, out _, records, "100000001"));
        Assert.False(GameTask.LogParse.ExecutionRecordStorage.IsSkipTask(project, out _, records));
    }

    [Fact]
    public void AccountRosterStripsLegacyCredentialsWithoutLosingNotes()
    {
        var path = Asset("Plans/accounts.json", """
            {"2147483647":{"note":"main","password":"synthetic-secret","login":"synthetic-login"},"100000001":"alt"}
            """);
        Assert.Equal(["alt", "main"], _plans.AccountRoster().Select(account => account.Note));
        var sanitized = File.ReadAllText(path);
        Assert.DoesNotContain("synthetic-secret", sanitized);
        Assert.DoesNotContain("synthetic-login", sanitized);
        Assert.DoesNotContain("password", sanitized);
    }

    [Fact]
    public void AddingDomainStepUsesBoundTemplateThroughSaveAndPreflight()
    {
        var template = Asset("OneDragon/daily.json", """{"DomainName":"测试秘境","PartyName":"测试队伍"}""");
        _plans.Save(Uid, Today, 0, [Mail()], "user", template: "daily");
        var viewModel = new TargetBoardViewModel(_plans, runs: null, config: null);
        viewModel.OpenOfflinePreview();
        viewModel.AddEntries(viewModel.Entries.Where(entry => entry.EntryRef is "auto_domain").ToArray());
        var steps = viewModel.Steps.Select(row => row.Value).ToArray();
        var newStep = Assert.Single(steps, step => step.EntryRef == "auto_domain");
        File.WriteAllText(template, "{}");

        viewModel.SaveCommand.Execute(null);
        Assert.False(viewModel.Dirty);
        var saved = _plans.Get(Uid, Today)!;
        var input = _plans.Preflight(Uid, Today);
        Assert.Equal(saved.PlanRevision, input.Plan.PlanRevision);
        Assert.Equal("测试秘境", input.StepSettings[newStep.StepId].OneDragon.DomainName);
        Assert.Equal("测试队伍", input.StepSettings[newStep.StepId].OneDragon.PartyName);
        Assert.Null(input.Template);
    }

    [Fact]
    public void AddingSameTaskCopiesItsEditedSettingsWithoutSharingThem()
    {
        var settings = new OfflineBoardSettings();
        settings.OneDragon.MinResinToKeep = 20;
        var craft = new AgentPlanStep("craft", PlanService.Builtin, "craft_resin", "合成树脂", true,
            OfflineSettingsJson: settings.Serialize());
        _plans.Save(Uid, Today, 0, [craft], "user");
        var viewModel = new TargetBoardViewModel(_plans, runs: null, config: null);
        viewModel.OpenOfflinePreview();
        viewModel.Steps[0].SelectedConfig!.MinResinToKeep = 40;
        viewModel.AddEntries(viewModel.Entries.Where(entry => entry.EntryRef is "craft_resin").ToArray());
        Assert.Equal(40, viewModel.Steps[1].SelectedConfig!.MinResinToKeep);
        viewModel.Steps[1].SelectedConfig!.MinResinToKeep = 60;
        Assert.Equal(40, viewModel.Steps[0].SelectedConfig!.MinResinToKeep);
    }

    [Fact]
    public void AddingTasksWithMissingBoundTemplateDoesNotPartiallyChangePlan()
    {
        _plans.Save(Uid, Today, 0, [Mail()], "user", template: "removed");
        var viewModel = new TargetBoardViewModel(_plans, runs: null, config: null);
        viewModel.OpenOfflinePreview();
        viewModel.AddEntries(viewModel.Entries.Where(entry => entry.EntryRef is "claim_mail" or "auto_domain").ToArray());

        Assert.Single(viewModel.Steps);
        Assert.False(viewModel.Dirty);
        Assert.Contains("template_not_found", viewModel.Status);
    }

    [Fact]
    public void PreflightFreezesDifferentSettingsPerStepWithoutReadingOldTemplate()
    {
        var settings = new OfflineBoardSettings();
        settings.OneDragon.MinResinToKeep = 20;
        var first = new AgentPlanStep("a", PlanService.Builtin, "craft_resin", "合成树脂", true,
            OfflineSettingsJson: settings.Serialize());
        settings.OneDragon.MinResinToKeep = 40;
        var second = first with { StepId = "b", OfflineSettingsJson = settings.Serialize() };
        _plans.Save(Uid, Today, 0, [first, second], "user", template: "removed");
        var input = _plans.Preflight(Uid, Today);
        Assert.Null(input.Template);
        Assert.Equal(20, input.StepSettings["a"].OneDragon.MinResinToKeep);
        Assert.Equal(40, input.StepSettings["b"].OneDragon.MinResinToKeep);
        Assert.Equal(2, input.Assets.Count(asset => asset.Kind == "step_settings"));
    }

    [Fact]
    public async Task LivePlanStartsAtSavedStepAndDoesNotPreflightEarlierSteps()
    {
        using var semaphore = new SemaphoreSlim(1);
        var entered = new List<string>();
        var runs = TestRuns(semaphore, (step, _) => { entered.Add(step.StepId); return Task.CompletedTask; });
        var before = new AgentPlanStep("before", PlanService.Group, "missing", "旧任务", true);
        _plans.Save(Uid, Today, 0, [before, Mail()], "user", offlineNextStepId: "mail");
        var plan = _plans.Get(Uid, Today)!;
        Assert.Equal("mail", plan.OfflineNextStepId);
        var submitted = _plans.Submit(runs, Uid, Today, plan.PlanRevision, null, new(), 1);
        Assert.True(submitted.Success);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (runs.HasActiveRun) await Task.Delay(20, timeout.Token);
        Assert.Equal(["mail"], entered);
        Assert.Equal(["skipped_before_start", "succeeded"], runs.GetRun(submitted.Snapshot!.RunId)!.Steps!.Select(step => step.State));
    }

    [Fact]
    public void CatalogExcludesGroupsWithEnabledShellAndBusySkipsPreflight()
    {
        Asset("ScriptGroup/blocked.json", """
            {"Projects":[{"Type":"Shell","Status":"Enabled","RunNum":1}]}
            """);
        Asset("ScriptGroup/allowed.json", """
            {"Projects":[{"Type":"Shell","Status":"Disabled","RunNum":1}]}
            """);
        Assert.Equal(["allowed"], _plans.Catalog().Entries.Where(entry => entry.DriverType == PlanService.Group).Select(entry => entry.EntryRef));
        using var semaphore = new SemaphoreSlim(0, 1);
        var runs = TestRuns(semaphore, (_, _) => Task.CompletedTask);
        Assert.Equal("task_busy", _plans.Submit(runs, Uid, Today, 0, null, new(), 1).ErrorCode);
        semaphore.Release();
        Assert.Equal("plan_not_found", Assert.Throws<PlanException>(() => _plans.Submit(runs, Uid, Today, 0, null, new(), 1)).Code);
        Assert.Equal(1, semaphore.CurrentCount);
    }

    [Fact]
    public async Task PlanGroupSkipsIneligibleProjectsAndChecksWelkinOncePerEligibleProject()
    {
        var played = new List<string>();
        var checks = 0;
        var blocked = new Core.Script.Group.ScriptGroupProject("blocked", "", "KeyMouse") { RunNum = 2 };
        var allowed = new Core.Script.Group.ScriptGroupProject("allowed", "", "KeyMouse") { RunNum = 3 };
        var runner = new PlanScriptGroupRunner(
            (project, _) => { played.Add(project.Name); return Task.CompletedTask; },
            project => project.Name == "blocked",
            _ => { checks++; return Task.CompletedTask; },
            delayBetweenProjects: false);

        var result = await runner.RunAsync([blocked, allowed], "demo", CancellationToken.None);
        Assert.Equal(["allowed", "allowed", "allowed"], played);
        Assert.Equal(1, checks);
        Assert.Equal(new PlanScriptGroupResult(3, 2), result);
    }

    [Fact]
    public async Task McpSavePlanSynthesizesStepSettingsAndSanitizesWireJson()
    {
        using var semaphore = new SemaphoreSlim(1);
        var runs = TestRuns(semaphore, (_, _) => Task.CompletedTask);
        var session = Process.GetCurrentProcess().SessionId;
        var handler = new AgentRequestHandler(new InstanceContext(BetterGiInstanceType.Primary, "plan-r4", session),
            () => true, () => 1, getInstallRoot: () => _root, runService: runs, plans: _plans);

        var req = JObject.FromObject(new
        {
            uid = Uid,
            day = Today,
            expectedPlanRevision = 0,
            steps = new[]
            {
                new { stepId = "craft1", driverType = PlanService.Builtin, entryRef = "craft_resin", displayName = "合成树脂", enabled = true },
                new { stepId = "daily1", driverType = PlanService.Builtin, entryRef = "claim_daily_rewards", displayName = "每日奖励", enabled = true }
            },
            installRoot = _root
        }, InstanceIpcProtocol.Serializer);

        var saved = await handler.HandleAsync(session, InstanceIpcEnvelope.Request(AgentOperations.SavePlan, req));
        Assert.True(saved.Success, saved.ErrorMessage);
        Assert.Null(saved.Data!["plan"]!["steps"]![0]!["offlineSettingsJson"]?.Value<string>());
        Assert.Contains("计划保存的任务设置", (string?)saved.Data["plan"]!["steps"]![0]!["parameterSource"]);

        var stored = _plans.Get(Uid, Today)!;
        Assert.NotNull(stored.Steps[0].OfflineSettingsJson);
        Assert.NotNull(stored.Steps[1].OfflineSettingsJson);
        var preflight = _plans.Preflight(Uid, Today);
        Assert.Equal(2, preflight.StepSettings.Count);
        Assert.Null(preflight.Template);

        var read = await handler.HandleAsync(session, InstanceIpcEnvelope.Request(AgentOperations.GetPlan,
            new JObject { ["uid"] = Uid, ["day"] = Today, ["installRoot"] = _root }));
        Assert.True(read.Success);
        Assert.Null(read.Data!["plan"]!["steps"]![0]!["offlineSettingsJson"]?.Value<string>());
    }

    [Fact]
    public async Task OfflineNextStepIdClearsOnSucceededRunAndPreservesOnFailure()
    {
        using var semaphore = new SemaphoreSlim(1);
        var shouldFail = false;
        var runs = TestRuns(semaphore, (step, _) =>
        {
            if (shouldFail && step.StepId == "second") throw new InvalidOperationException("boom");
            return Task.CompletedTask;
        });

        _plans.Save(Uid, Today, 0, [Mail("first"), Mail("second")], "user", offlineNextStepId: "second");
        string? stateWhenStartCleared = null;
        _plans.Saved += plan =>
        {
            if (plan.UpdatedBy == "run" && plan.OfflineNextStepId is null)
                stateWhenStartCleared = runs.ListRuns(plan.PlanId, 1).Single().State;
        };
        var runOk = _plans.Submit(runs, Uid, Today, 1, null, new(), 1);
        Assert.True(runOk.Success);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            while (runs.HasActiveRun) await Task.Delay(20, timeout.Token);
        }

        var afterSuccess = _plans.Get(Uid, Today)!;
        Assert.Null(afterSuccess.OfflineNextStepId);
        Assert.Equal(2, afterSuccess.PlanRevision);
        Assert.Equal("run", afterSuccess.UpdatedBy);
        Assert.Equal("succeeded", stateWhenStartCleared);

        shouldFail = true;
        _plans.Save(Uid, Today, afterSuccess.PlanRevision, [Mail("first"), Mail("second")], "user", offlineNextStepId: "second");
        var runFail = _plans.Submit(runs, Uid, Today, 3, null, new(), 1);
        Assert.True(runFail.Success);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            while (runs.HasActiveRun) await Task.Delay(20, timeout.Token);
        }

        var afterFail = _plans.Get(Uid, Today)!;
        Assert.Equal("second", afterFail.OfflineNextStepId);
    }

    [Fact]
    public void BuildPlanLeyLineParamDoesNotMutateBaselineConfig()
    {
        ServerTimeHelper.Initialize(_clock);
        var baseline = new BetterGenshinImpact.GameTask.AutoLeyLineOutcrop.AutoLeyLineOutcropConfig
        {
            Count = 2,
            Country = "璃月",
            LeyLineOutcropType = "藏金之花"
        };
        var first = new Core.Config.OneDragonFlowConfig { LeyLineRunCount = 5 };
        var second = new Core.Config.OneDragonFlowConfig { LeyLineRunCount = 0 };

        var firstConfig = AgentRunService.BuildPlanLeyLineConfig(first, baseline, DayOfWeek.Monday);
        var secondConfig = AgentRunService.BuildPlanLeyLineConfig(second, baseline, DayOfWeek.Monday);

        Assert.Equal(5, firstConfig.Count);
        Assert.Equal(2, baseline.Count);
        Assert.Equal(2, secondConfig.Count);
    }

    [Fact]
    public void TargetBoardViewModelExposesStatusErrorFlagsAndDismissCommand()
    {
        var viewModel = new BetterGenshinImpact.ViewModel.Pages.TargetBoardViewModel(_plans, runs: null, config: null);
        Assert.False(viewModel.HasStatus);
        Assert.False(viewModel.HasAddAccountError);

        viewModel.BeginAddAccountCommand.Execute(null);
        viewModel.NewUid = "123";
        viewModel.ConfirmAddAccountCommand.Execute(null);

        Assert.True(viewModel.HasAddAccountError);
        Assert.True(viewModel.HasStatus);
        Assert.Contains("invalid_uid", viewModel.AddAccountError);

        viewModel.DismissStatusCommand.Execute(null);
        Assert.False(viewModel.HasStatus);
        Assert.False(viewModel.HasExternalConflict);

        viewModel.BeginAddAccountCommand.Execute(null);
        Assert.False(viewModel.HasAddAccountError);
    }

    private void SeedMinimalScriptGroup(string name)
    {
        Asset($"ScriptGroup/{name}.json",
            $$"""{"Projects":[{"Type":"Javascript","FolderName":"{{name}}","Status":"Enabled","RunNum":1}]}""");
        Asset($"JsScript/{name}/manifest.json", $$"""{"name":"{{name}}","version":"1","main":"main.js"}""");
        Asset($"JsScript/{name}/main.js", "// demo");
    }

    [Fact]
    public async Task PlanSwitchIsOptionalAndWrongObservedUidBlocksEveryStep()
    {
        _plans.Register(Uid, savedAccountText: "T***1");
        _plans.Save(Uid, Today, 0, [Mail()], "user");
        using var semaphore = new SemaphoreSlim(1);
        var switchCount = 0;
        var stepCount = 0;
        var runs = new AgentRunService(getInstallRoot: () => _root, taskSemaphore: semaphore,
            executor: (_, _) => Task.CompletedTask, uidVerifier: new TestVerifier(),
            planStepExecutor: (_, _) => { stepCount++; return Task.CompletedTask; },
            accountExecutor: (_, target, _) =>
            {
                Assert.Equal(Uid, target!.Uid);
                switchCount++;
                return Task.FromResult(123456789);
            });

        var currentOnly = _plans.Submit(runs, Uid, Today, 1, "current", new(), 1);
        var verified = await WaitForPlanEnd(runs, currentOnly);
        Assert.Equal("succeeded", verified.State);
        Assert.Equal(Uid, verified.ObservedUid);
        Assert.Equal(0, switchCount);

        var switched = _plans.Submit(runs, Uid, Today, 1, "switch", new(), 1, switchAccount: true);
        var result = await WaitForPlanEnd(runs, switched);
        Assert.Equal("failed", result.State);
        Assert.Equal("uid_mismatch", result.ErrorCode);
        Assert.Equal("123456789", result.ObservedUid);
        Assert.Equal("not_run", Assert.Single(result.Steps!).State);
        Assert.Equal(1, switchCount);
        Assert.Equal(1, stepCount);
    }

    [Theory]
    [InlineData(false, false, "succeeded", "succeeded")]
    [InlineData(true, false, "batch_stopped", "not_run")]
    [InlineData(true, true, "batch_account_failed", "succeeded")]
    public async Task BatchFreezesAllPlansAndRecordsAccountsInOnlineFirstExecutionOrder(
        bool failFirst, bool continueOnError, string outcome, string laterState)
    {
        const string otherUid = "123456789";
        _plans.Register(Uid, savedAccountText: "T***1");
        _plans.Register(otherUid, savedAccountText: "T***2");
        _plans.Save(Uid, Today, 0, [Mail("online")], "user");
        _plans.Save(otherUid, Today, 0, [Mail("later")], "user");
        using var semaphore = new SemaphoreSlim(1);
        var current = int.Parse(Uid);
        var executed = new List<string>();
        var runs = new AgentRunService(getInstallRoot: () => _root, taskSemaphore: semaphore,
            executor: (_, _) => Task.CompletedTask, uidVerifier: new TestVerifier(() => current.ToString()),
            planStepExecutor: (step, _) =>
            {
                executed.Add(step.StepId);
                if (step.StepId == "online" && failFirst) throw new InvalidOperationException("test failure");
                return Task.CompletedTask;
            },
            accountExecutor: (_, target, _) => Task.FromResult(target is null ? current : current = int.Parse(target.Uid)));
        AgentPlanBatchEntry[] entries = [new(otherUid, Today, 1), new(Uid, Today, 1)];
        var stale = Assert.Throws<PlanException>(() => _plans.SubmitBatch(runs,
            [entries[0] with { ExpectedPlanRevision = 2 }, entries[1]], continueOnError, "stale", new(), 1));
        Assert.Equal("plan_revision_conflict", stale.Code);
        Assert.Empty(executed);
        Assert.False(runs.HasActiveRun);

        var submitted = _plans.SubmitBatch(runs, entries, continueOnError, "batch", new(), 1);
        var result = await WaitForPlanEnd(runs, submitted);
        Assert.Equal(outcome, result.ErrorCode ?? result.State);
        Assert.Equal(failFirst ? "failed" : "succeeded", result.Accounts![1].State);
        Assert.Equal(Uid, result.Accounts[1].ObservedUid);
        Assert.Equal(1, result.Accounts[1].ExecutionOrder);
        Assert.Equal(laterState, result.Accounts[0].State);
        Assert.Equal(laterState == "not_run" ? ["online"] : new[] { "online", "later" }, executed);
        Assert.Equal(laterState, runs.ListRuns($"{otherUid}/{Today}", 1).Single().State);
        Assert.Equal(result.RunId, _plans.SubmitBatch(runs, entries, continueOnError, "batch", new(), 1).Snapshot!.RunId);
        Assert.Equal(failFirst ? null : otherUid, AccountIdentityState.VerifiedUid(result));
        Assert.Equal("client_request_id_conflict",
            _plans.SubmitBatch(runs, entries, !continueOnError, "batch", new(), 1).ErrorCode);
    }

    [Fact]
    public async Task CancellingBatchDuringSwitchLeavesLaterAccountPendingWorkUnexecuted()
    {
        const string otherUid = "123456789";
        _plans.Register(Uid, savedAccountText: "T***1");
        _plans.Register(otherUid, savedAccountText: "T***2");
        _plans.Save(Uid, Today, 0, [Mail("online")], "user");
        _plans.Save(otherUid, Today, 0, [Mail("later")], "user");
        using var semaphore = new SemaphoreSlim(1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var switching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executed = new List<string>();
        var runs = new AgentRunService(getInstallRoot: () => _root, taskSemaphore: semaphore,
            executor: (_, _) => Task.CompletedTask, uidVerifier: new TestVerifier(),
            planStepExecutor: (step, _) => { executed.Add(step.StepId); return Task.CompletedTask; },
            accountExecutor: async (_, target, ct) =>
            {
                if (target is null || target.Uid == Uid) return int.Parse(Uid);
                switching.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return int.Parse(otherUid);
            });
        var submitted = _plans.SubmitBatch(runs, [new(Uid, Today, 1), new(otherUid, Today, 1)],
            true, null, new(), 1);
        await switching.Task.WaitAsync(timeout.Token);
        var result = await runs.StopRunAsync(submitted.Snapshot!.RunId, timeout.Token);

        Assert.Equal("cancelled", result!.State);
        Assert.Equal(["succeeded", "cancelled"], result.Accounts!.Select(item => item.State));
        Assert.Equal("not_run", Assert.Single(result.Accounts![1].Steps).State);
        Assert.Equal(["online"], executed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServerResetStopsBeforeNextStepOrNextAccount(bool batch)
    {
        const string other = "123456789";
        _clock.Now = new DateTimeOffset(2026, 12, 6, 3, 59, 0, TimeSpan.FromHours(8));
        _plans.Register(Uid, savedAccountText: "T***1");
        _plans.Register(other, savedAccountText: "T***2");
        _plans.Save(Uid, Today, 0, batch ? [Mail("first")] : [Mail("first"), Mail("second")], "user");
        _plans.Save(other, Today, 0, [Mail("other")], "user");
        using var semaphore = new SemaphoreSlim(1);
        var seen = new List<string>();
        var runs = new AgentRunService(getInstallRoot: () => _root, taskSemaphore: semaphore,
            executor: (_, _) => Task.CompletedTask, uidVerifier: new TestVerifier(),
            planStepExecutor: (step, _) =>
            {
                seen.Add(step.StepId);
                _clock.Now = _clock.Now.AddMinutes(2);
                return Task.CompletedTask;
            },
            accountExecutor: (_, target, _) => Task.FromResult(int.Parse(target?.Uid ?? Uid)));
        var submitted = batch
            ? _plans.SubmitBatch(runs, [new(other, Today, 1), new(Uid, Today, 1)], true, null, new(), 1)
            : _plans.Submit(runs, Uid, Today, 1, null, new(), 1);
        var result = await WaitForPlanEnd(runs, submitted);
        Assert.Equal("game_day_changed", result.ErrorCode);
        Assert.Equal(["first"], seen);
        Assert.Equal("not_run", batch ? result.Accounts![0].State : result.Steps![1].State);
    }

    private static async Task<AgentRunSnapshot> WaitForPlanEnd(AgentRunService runs, AgentSubmitRunOutcome outcome)
    {
        Assert.True(outcome.Success, outcome.ErrorMessage);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (runs.HasActiveRun) await Task.Delay(20, timeout.Token);
        return runs.GetRun(outcome.Snapshot!.RunId)!;
    }

    private AgentRunService TestRuns(SemaphoreSlim semaphore, Func<AgentPlanStep,CancellationToken,Task> execute,
        IGameUidVerifier? verifier = null) =>
        new(getInstallRoot: () => _root, taskSemaphore: semaphore, executor: (_, _) => Task.CompletedTask,
            uidVerifier: verifier ?? new TestVerifier(), planStepExecutor: execute);

    private static AgentPlanStep Mail(string id = "mail") => new(id, "one_dragon_builtin", "claim_mail", "领取邮件", true);

    private string Asset(string relative, string text, bool bom = false)
    {
        var path = Path.Combine(_root, "User", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(bom));
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class TestClock : IServerTimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 5, 4, 0, 0, TimeSpan.FromHours(8));
        public DateTimeOffset GetServerTimeNow() => Now;
        public TimeSpan GetServerTimeOffset() => Now.Offset;
    }

    private sealed class TestVerifier(Func<string>? expected = null) : IGameUidVerifier
    {
        public Task VerifyAsync(string uid, CancellationToken ct)
        {
            Assert.Equal(expected?.Invoke() ?? Uid, uid);
            return Task.CompletedTask;
        }
    }
}
