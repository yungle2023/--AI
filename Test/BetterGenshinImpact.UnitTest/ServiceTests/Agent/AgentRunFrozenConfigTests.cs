using System.Diagnostics;
using System.IO;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.Service.Instance;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Agent;

/// <summary>
/// 提交任务时"运行记录里的 configRevision"必须与"任务实际使用的参数"出自同一次捕获。
/// 与 <see cref="BetterGenshinImpact.UnitTest.ServiceTests.Config.ConfigServiceSaveTests"/> 串行执行：
/// 本组用例会改写进程级的 <see cref="Global.StartUpPath"/> 与 <c>ConfigService.Config</c>。
/// </summary>
[Collection("ConfigServiceSerial")]
public sealed class AgentRunFrozenConfigTests : IAsyncLifetime
{
    private readonly string _originalStartUpPath = Global.StartUpPath;
    private string _tempRoot = string.Empty;
    private ConfigService _configService = null!;
    private AllConfig _config = null!;

    public Task InitializeAsync()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"bgi-agent-freeze-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        Global.StartUpPath = _tempRoot;

        ConfigService.ResetStaticConfigForTesting();
        _configService = new ConfigService();
        _config = _configService.Get();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _configService.ShutdownForTestingAsync(resetStaticConfig: true);
        Global.StartUpPath = _originalStartUpPath;

        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task PlanBridgeUsesSameStoreAndRespectsIndependentPermissions()
    {
        var old = JsonConvert.DeserializeObject<AgentAccessConfig>("{}")!;
        Assert.True(old.AllowWrite);
        Assert.True(old.AllowExecute);
        var explicitFalse = JsonConvert.DeserializeObject<AgentAccessConfig>("""{"allowWrite":false,"allowExecute":false}""")!;
        Assert.False(explicitFalse.AllowWrite);
        Assert.False(explicitFalse.AllowExecute);

        const string uid = "123456789";
        const string day = "2026-12-05";
        var plans = new PlanService(new ServerTimeProvider(TimeProvider.System), Path.Combine(_tempRoot, "User"));
        using var semaphore = new SemaphoreSlim(1);
        var runs = new AgentRunService(getInstallRoot: () => _tempRoot, taskSemaphore: semaphore,
            executor: (_, _) => Task.CompletedTask, uidVerifier: new AcceptUid(),
            planStepExecutor: (_, ct) => Task.Delay(Timeout.Infinite, ct),
            inventoryScanExecutor: (_, _, ct) => Task.Delay(Timeout.Infinite, ct));

        var pipe = $"BetterGI.Modular.v2.plan-{Guid.NewGuid():N}.root";
        var session = Process.GetCurrentProcess().SessionId;
        var handler = new AgentRequestHandler(new InstanceContext(BetterGiInstanceType.Primary, pipe, session),
            () => true, _configService.ReadCurrentRevision,
            isTaskBusy: () => semaphore.CurrentCount == 0 || runs.HasActiveRun,
            isAgentEnabled: () => _config.AgentAccessConfig.Enabled,
            getInstallRoot: () => _tempRoot, configService: _configService, runService: runs, plans: plans);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var server = AgentIpcAndBridgeTests.RunModularPipeLoopAsync(pipe, handler, session, cts.Token);
        using var bridge = AgentRunServiceTests.StartBridgeProcess(AgentIpcAndBridgeTests.RequirePublishedBridge(), _tempRoot, pipe);
        var rpcId = 1;
        Task<JObject> Call(string name, object args) => AgentRunServiceTests.CallMcpToolAsync(bridge, ++rpcId, name, args, cts.Token);

        try
        {
            await AgentRunServiceTests.InitializeMcpAsync(bridge, cts.Token);
            var entries = await Call("list_plan_templates", new { });
            Assert.Contains(entries["entries"]!, x => (string?)x["entryRef"] == "claim_mail");
            var rejected = await Call("save_plan", new { uid, day, expectedPlanRevision = 0, steps = new[]
                { new { driverType = "one_dragon_builtin", entryRef = "claim_mail", displayName = "邮箱", enabled = true, parameters = (object?)null } } });
            Assert.Equal("parameters_not_supported", (string?)rejected["errorCode"]);

            var saved = await Call("save_plan", new { uid, day, expectedPlanRevision = 0, steps = new[]
                { new { driverType = "one_dragon_builtin", entryRef = "claim_mail", displayName = "邮箱", enabled = true } } });
            Assert.True((bool)saved["success"]!);
            var draft = new { uid, expectedRevision = 0, draft = new { source = "test", sourceUid = uid,
                characters = new[] { new { name = "甲", level = 80 } } } };
            var characterCatalog = await Call("get_character_catalog", new { query = "希诺宁" });
            Assert.Equal("10000103", (string?)characterCatalog["templates"]![0]!["characterId"]);
            Assert.Null(characterCatalog["uid"]);
            Assert.Contains(uid, (await Call("get_character_archive", new { }))["uids"]!.Values<string>());
            var staged = await Call("stage_character_import", draft);
            Assert.True((bool?)staged["requiresPlayerReview"], staged.ToString());
            var waiting = await Call("get_character_archive", new { uid });
            Assert.Equal(1, (int?)waiting["pendingCount"]);
            Assert.Equal(0, (int?)waiting["total"]);
            new CharacterArchive(plans).Confirm(uid, 1, "", new HashSet<(string, string)>());
            var verified = await Call("get_character_archive", new { uid });
            Assert.Equal("甲", (string?)verified["characters"]![0]!["name"]);
            Assert.Equal(2, (int?)verified["revision"]);
            var current = plans.Get(uid, day)!;
            Assert.Equal(1, current.PlanRevision);
            Assert.Equal("邮箱", current.Steps[0].DisplayName);

            string Asset(string relative, string contents)
            {
                var path = Path.Combine(_tempRoot, "User", relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, contents);
                return path;
            }

            Asset("AutoPathing/矿区/甲.json", """{"positions":[{"x":1,"y":2}]}""");
            Asset("AutoPathing/矿区/乙.json", """{"positions":[]}""");
            Asset("JsScript/inspect/manifest.json", """{"name":"本机检查脚本","version":"1.0.0","main":"main.js"}""");
            Asset("JsScript/inspect/main.js", "void 0;");
            Asset("AutoFight/收藏/策略.txt", "娜维娅 e");
            var strategyFile = Asset("AutoFight/收藏/策略.json", """{"info":{"name":"local"},"actions":[{"name":"first"}]}""");
            var firstPage = await Call("list_local_assets", new { kind = "route", query = "矿区", limit = 1 });
            Assert.Equal("矿区/乙.json", (string?)Assert.Single((JArray)firstPage["items"]!)["assetRef"]);
            Assert.Equal(1, (int?)firstPage["nextOffset"]);
            var secondPage = await Call("list_local_assets", new { kind = "route", query = "矿区", offset = 1, limit = 1 });
            Assert.Equal("矿区/甲.json", (string?)Assert.Single((JArray)secondPage["items"]!)["assetRef"]);
            Assert.Null(secondPage["nextOffset"]);
            var strategy = await Call("list_local_assets", new { kind = "strategy" });
            var strategyItem = Assert.Single((JArray)strategy["items"]!);
            Assert.Equal("收藏/策略", (string?)strategyItem["assetRef"]);
            Assert.Equal("json", (string?)strategyItem["format"]);
            var scripts = await Call("list_local_assets", new { kind = "js", query = "本机检查" });
            Assert.Equal("inspect", (string?)Assert.Single((JArray)scripts["items"]!)["assetRef"]);

            var projects = new[]
            {
                new { kind = "route", assetRef = "矿区/甲.json", repeatCount = 2 },
                new { kind = "js", assetRef = "inspect", repeatCount = 1 }
            };
            var create = new { name = "组装测试", projects, strategyRef = "收藏/策略" };
            _config.AgentAccessConfig.AllowExecute = false;
            var group = await Call("create_script_group", create);
            _config.AgentAccessConfig.AllowExecute = true;
            Assert.True((bool)group["success"]!, group.ToString());
            Assert.Equal("script_group", (string?)group["entry"]!["driverType"]);
            Assert.Equal("组装测试", (string?)group["entry"]!["entryRef"]);
            var groupFile = Path.Combine(_tempRoot, "User", "ScriptGroup", "组装测试.json");
            var original = File.ReadAllText(groupFile);
            _config.AgentAccessConfig.AllowWrite = false;
            _config.AgentAccessConfig.AllowExecute = false;
            var inspection = await Call("inspect_task", new { groupName = "组装测试" });
            Assert.True((bool?)inspection["success"], inspection.ToString());
            Assert.False((bool?)inspection["allowWrite"]);
            Assert.False((bool?)inspection["allowExecute"]);
            Assert.Equal(1, (int?)inspection["group"]!["routeCount"]);
            Assert.Equal(2, (int?)inspection["group"]!["enabledCount"]);
            Assert.Equal("group", (string?)inspection["group"]!["pathing"]!["source"]);
            Assert.Contains(inspection["issues"]!, i => (string?)i["code"] == "group_guardian_unset");
            Assert.Equal(original, File.ReadAllText(groupFile));
            Assert.Equal("invalid_asset_ref", (string?)(await Call("inspect_task", new { groupName = "../escape" }))["errorCode"]);
            _config.AgentAccessConfig.AllowWrite = true;
            _config.AgentAccessConfig.AllowExecute = true;
            var guard = new { slot = 3, intervalSeconds = 12, hold = true, onStuck = true };
            var guarded = new { name = "行走防护", projects = new[] { projects[0] }, guardian = guard };
            Assert.Equal("invalid_guardian", (string?)(await Call("create_script_group", guarded with { guardian = guard with { slot = 5 } }))["errorCode"]);
            Assert.Equal("invalid_guardian", (string?)(await Call("create_script_group", guarded with { guardian = guard with { intervalSeconds = 0 } }))["errorCode"]);
            Assert.Equal("invalid_guardian", (string?)(await Call("create_script_group", guarded with { projects = projects }))["errorCode"]);
            var created = await Call("create_script_group", guarded);
            Assert.True((bool?)created["success"], created.ToString());
            var guardedResult = await Call("inspect_task", new { groupName = guarded.name });
            var walking = guardedResult["group"]!["pathing"]!;
            Assert.Equal("3", (string?)walking["guardianSlot"]);
            Assert.True((bool?)walking["guardianHold"]);
            Assert.True((bool?)walking["guardianOnStuck"]);
            Assert.Equal("12", (string?)walking["guardianInterval"]);
            var native = BetterGenshinImpact.Core.Script.Group.ScriptGroup.FromJson(original);
            native.Config.PathingConfig.Enabled = false;
            native.Config.PathingConfig.GuardianAvatarIndex = "4";
            File.WriteAllText(groupFile, native.ToJson());
            var dynamicGroup = await Call("inspect_task", new { groupName = "组装测试" });
            Assert.Equal("runtime_conditions", (string?)dynamicGroup["group"]!["pathing"]!["source"]);
            Assert.Null((string?)dynamicGroup["group"]!["pathing"]!["guardianSlot"]);
            File.WriteAllText(groupFile, original);
            Assert.Equal(["Pathing", "Javascript"], native.Projects.Select(p => p.Type));
            Assert.Equal([2, 1], native.Projects.Select(p => p.RunNum));
            Assert.Equal(Path.Combine("收藏", "策略"), native.Config.PathingConfig.AutoFightConfig.StrategyName);
            Assert.Equal("script_group_exists", (string?)(await Call("create_script_group", create))["errorCode"]);
            Assert.Equal(original, File.ReadAllText(groupFile));
            Assert.Equal(1, plans.Get(uid, day)!.PlanRevision);

            var broken = await Call("create_script_group", new { name = "坏路线", projects = new[] { projects[0] with { assetRef = "矿区/乙.json" } } });
            Assert.Equal("plan_preflight_failed", (string?)broken["errorCode"]);
            Assert.Equal("empty_pathing_route", (string?)broken["issues"]![0]!["code"]);
            Assert.False(File.Exists(Path.Combine(_tempRoot, "User", "ScriptGroup", "坏路线.json")));
            var traversal = await Call("create_script_group", new { name = "越界", projects = new[] { projects[0] with { assetRef = "../outside.json" } } });
            Assert.Equal("invalid_asset_ref", (string?)traversal["errorCode"]);
            Assert.Equal("invalid_group_project", (string?)(await Call("create_script_group", new
                { name = "命令", projects = new[] { projects[0] with { kind = "Shell" } } }))["errorCode"]);

            var catalog = await Call("list_plan_templates", new { });
            var groupEntry = Assert.Single(catalog["entries"]!, entry => (string?)entry["entryRef"] == "组装测试");
            const string otherUid = "100000001";
            var groupPlan = await Call("save_plan", new { uid = otherUid, day, expectedPlanRevision = 0,
                steps = new[] { new { driverType = (string)groupEntry["driverType"]!, entryRef = (string)groupEntry["entryRef"]!,
                    displayName = (string)groupEntry["displayName"]!, enabled = true } } });
            Assert.True((bool)groupPlan["success"]!);
            var groupCheck = await Call("preflight_plan", new { uid = otherUid, day });
            Assert.True((bool)groupCheck["canSubmit"]!, groupCheck.ToString());
            File.WriteAllText(strategyFile, "{}");
            var staleStrategy = await Call("preflight_plan", new { uid = otherUid, day });
            Assert.Equal("plan_preflight_failed", (string?)staleStrategy["errorCode"]);
            Assert.Equal("invalid_fight_strategy", (string?)staleStrategy["issues"]![0]!["code"]);

            _config.AgentAccessConfig.AllowWrite = false;
            Assert.Equal("agent_write_denied", (string?)(await Call("create_script_group", create))["errorCode"]);
            Assert.Equal("agent_write_denied", (string?)(await Call("stage_character_import", draft))["errorCode"]);
            Assert.True((bool)(await Call("list_local_assets", new { kind = "route" }))["success"]!);
            Assert.Equal("agent_write_denied", (string?)(await Call("save_plan", new { uid, registerAccount = true }))["errorCode"]);
            Assert.Equal("agent_write_denied", (string?)(await Call("import_plan", new { uid, templateName = "x", expectedPlanRevision = 1 }))["errorCode"]);
            Assert.Equal("agent_write_denied", (string?)(await Call("set_setting",
                new { key = "autoPickConfig.enabled", value = true, expectedRevision = 1 }))["errorCode"]);

            var preflight = await Call("preflight_plan", new { uid, day });
            Assert.False((bool)preflight["allowWrite"]!);
            Assert.True((bool)preflight["allowExecute"]!);
            Assert.True((bool)preflight["canSubmit"]!);
            Assert.Equal(plans.Day(null), (string?)preflight["gameDay"]);
            Assert.Equal(plans.Day(null), (string?)preflight["scheduleDay"]);
            Assert.NotNull(preflight["window"]!["state"]);
            Assert.DoesNotContain(preflight["issues"]!, issue => (string?)issue["severity"] == "error");

            var futureDay = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(3)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var futureSteps = new[] { new { driverType = PlanService.Builtin, entryRef = "claim_mail", displayName = "领取邮件", enabled = true } };
            _config.AgentAccessConfig.AllowWrite = true;
            var goals = new { uid, expectedGoalRevision = 0, reserves = new[] { new { name = "摩拉", target = 100L } },
                characters = Array.Empty<object>() };
            Assert.True((bool)(await Call("save_goals", goals))["success"]!);
            var loadedGoals = await Call("get_goals", new { uid });
            Assert.Equal(1L, (long?)loadedGoals["goals"]!["goalRevision"]);
            Assert.Equal("unknown", (string?)loadedGoals["reserveBalances"]![0]!["state"]);
            Assert.Equal("goal_revision_conflict", (string?)(await Call("save_goals", goals))["errorCode"]);
            foreach (var badReserve in new object[] { new { name = "摩拉" }, new { name = "摩拉", target = "100" } })
                Assert.Equal("invalid_goals", (string?)(await Call("save_goals",
                    new { uid, expectedGoalRevision = 1, reserves = new[] { badReserve }, characters = Array.Empty<object>() }))["errorCode"]);
            var badCharacters = new[] { new { id = "card", name = "角色", groups = new[]
                { new { name = "突破", materials = new[] { new { name = "材料" } } } } } };
            Assert.Equal("invalid_goals", (string?)(await Call("save_goals",
                new { uid, expectedGoalRevision = 1, reserves = Array.Empty<object>(), characters = badCharacters }))["errorCode"]);
            Assert.Equal(1L, (long?)(await Call("get_goals", new { uid }))["goals"]!["goalRevision"]);
            var intent = new[] { new { id = "training-card", name = "角色", trainingTarget = new { level = 90, elementalBurst = 8 },
                groups = Array.Empty<object>() } };
            var invalidWeapon = new[] { new { id = "weapon-card", name = "武器", targetLevel = "80", groups = Array.Empty<object>() } };
            Assert.Equal("invalid_goals", (string?)(await Call("save_goals", new
                { uid, expectedGoalRevision = 1, reserves = goals.reserves, characters = intent, weapons = invalidWeapon }))["errorCode"]);
            var weapon = new { id = "weapon-card", name = "武器", targetLevel = 80, groups = Array.Empty<object>() };
            Assert.True((bool)(await Call("save_goals", new
                { uid, expectedGoalRevision = 1, reserves = goals.reserves, characters = intent, weapons = new[] { weapon } }))["success"]!);
            var training = await Call("get_goals", new { uid });
            var pending = training["goals"]!["characters"]![0]!;
            Assert.Equal(90, (int?)pending["trainingTarget"]!["level"]);
            Assert.True((bool?)pending["needsMaterialReview"]);
            Assert.True((bool?)training["goals"]!["weapons"]![0]!["needsMaterialReview"]);
            Assert.Empty(training["weaponBalances"]![0]!["materials"]!);
            Assert.Null(training["inventory"]);
            Assert.True((bool)(await Call("save_goals", new
                { uid, expectedGoalRevision = 2, reserves = goals.reserves, characters = intent }))["success"]!);
            Assert.Equal(80, (int?)(await Call("get_goals", new { uid }))["goals"]!["weapons"]![0]!["targetLevel"]);
            Assert.True((bool)(await Call("save_goals", new
                { uid, expectedGoalRevision = 3, reserves = goals.reserves, characters = intent, weapons = Array.Empty<object>() }))["success"]!);
            Assert.Empty((await Call("get_goals", new { uid }))["goals"]!["weapons"]!);
            var inventory = await Call("get_inventory_snapshot", new { uid, names = new[] { "摩拉" } });
            Assert.False((bool)inventory["found"]!);
            Assert.Equal("unknown", (string?)inventory["items"]![0]!["state"]);
            Assert.True((bool)(await Call("save_plan", new { uid, day = futureDay, expectedPlanRevision = 0, steps = futureSteps }))["success"]!);
            _config.AgentAccessConfig.AllowWrite = false;
            Assert.Equal("agent_write_denied", (string?)(await Call("save_goals", goals with { expectedGoalRevision = 1 }))["errorCode"]);
            Assert.True((bool)(await Call("get_goals", new { uid }))["success"]!);
            var futurePreflight = await Call("preflight_plan", new { uid, day = futureDay, usePlanDay = true });
            Assert.True((bool)futurePreflight["success"]!, futurePreflight.ToString());
            Assert.Equal(plans.Day(null), (string?)futurePreflight["gameDay"]);
            Assert.Equal(futureDay, (string?)futurePreflight["scheduleDay"]);
            Assert.True((bool)futurePreflight["canSubmit"]!);
            Assert.True((bool)futurePreflight["schedulePassed"]!);
            Assert.True((bool)futurePreflight["canSubmitToday"]!);
            Assert.Contains(futurePreflight["issues"]!, issue => (string?)issue["code"] == "plan_day_differs");
            var scanRequest = new { uid, clientRequestId = "inventory-scan-1" };
            _config.AgentAccessConfig.AllowExecute = false;
            Assert.Equal("agent_execute_denied", (string?)(await Call("scan_inventory", scanRequest))["errorCode"]);
            _config.AgentAccessConfig.AllowExecute = true;
            var scan = await Call("scan_inventory", scanRequest);
            Assert.True((bool)scan["success"]!);
            Assert.Equal("inventory_scan", (string?)scan["run"]!["runKind"]);
            var scanId = (string)scan["run"]!["runId"]!;
            Assert.Equal(scanId, (string?)(await Call("scan_inventory", scanRequest))["run"]!["runId"]);
            Assert.Equal("client_request_id_conflict", (string?)(await Call("scan_inventory",
                scanRequest with { uid = "100000001" }))["errorCode"]);
            Assert.Equal(uid, (string?)(await Call("get_run", new { runId = scanId }))["run"]!["uid"]);
            Assert.Equal("cancelled", (string?)(await Call("stop_run", new { runId = scanId }))["run"]!["state"]);
            var submitted = await Call("submit_plan", new { uid, day, expectedPlanRevision = 1 });
            Assert.True((bool)submitted["success"]!);
            var runId = (string)submitted["run"]!["runId"]!;
            _config.AgentAccessConfig.AllowExecute = false;
            var deniedPreflight = await Call("preflight_plan", new { uid, day = futureDay, usePlanDay = true });
            Assert.True((bool)deniedPreflight["schedulePassed"]!);
            Assert.False((bool)deniedPreflight["canSubmitToday"]!);
            var startApp = await Call("start_app", new { });
            Assert.True((bool)startApp["success"]!);
            Assert.Equal(AgentConnectionStates.Running, (string?)startApp["state"]);
            Assert.Equal("agent_execute_denied", (string?)(await Call("submit_run", new { taskId = "auto_cook" }))["errorCode"]);
            Assert.Equal("agent_execute_denied", (string?)(await Call("submit_plan", new { uid, day, expectedPlanRevision = 1 }))["errorCode"]);
            var recent = await Call("list_runs", new { planId = $"{uid}/{day}", limit = 1 });
            Assert.Equal(runId, (string?)recent["runs"]![0]!["runId"]);
            Assert.Equal("cancelled", (string?)(await Call("stop_run", new { runId }))["run"]!["state"]);

            var local = plans.Submit(runs, uid, day, 1, null, new AllConfig(), 1);
            Assert.True(local.Success);
            runId = local.Snapshot!.RunId;
            _config.AgentAccessConfig.Enabled = false;
            Assert.Equal("agent_disabled_by_user", (string?)(await Call("stop_run", new { runId }))["errorCode"]);
            Assert.Equal("agent_disabled_by_user", (string?)(await Call("list_runs", new { planId = $"{uid}/{day}" }))["errorCode"]);
            Assert.Equal("running", runs.GetRun(runId)!.State);
            Assert.Equal("cancelled", (await runs.StopRunAsync(runId))!.State);
        }
        finally
        {
            await runs.OnHostStoppingAsync();
            if (!bridge.HasExited) bridge.Kill();
            cts.Cancel();
            try { await server; }
            catch (OperationCanceledException) { }
        }
    }

    private sealed class AcceptUid : IGameUidVerifier
    {
        public Task VerifyAsync(string uid, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task PlanBridgeParametersMatchBoardAndFrozenInputs()
    {
        const string uid = "123456789";
        const string day = "2026-12-11";
        var plans = new PlanService(new ServerTimeProvider(TimeProvider.System), Path.Combine(_tempRoot, "User"));
        using var semaphore = new SemaphoreSlim(1);
        var runs = new AgentRunService(getInstallRoot: () => _tempRoot, taskSemaphore: semaphore, executor: (_, _) => Task.CompletedTask);
        var pipe = $"BetterGI.Modular.v2.parameters-{Guid.NewGuid():N}.root";
        var session = Process.GetCurrentProcess().SessionId;
        var handler = new AgentRequestHandler(new InstanceContext(BetterGiInstanceType.Primary, pipe, session),
            () => true, _configService.ReadCurrentRevision, getInstallRoot: () => _tempRoot,
            configService: _configService, runService: runs, plans: plans);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var server = AgentIpcAndBridgeTests.RunModularPipeLoopAsync(pipe, handler, session, cts.Token);
        using var bridge = AgentRunServiceTests.StartBridgeProcess(AgentIpcAndBridgeTests.RequirePublishedBridge(), _tempRoot, pipe);
        var rpcId = 1;
        Task<JObject> Call(string name, object args) => AgentRunServiceTests.CallMcpToolAsync(bridge, ++rpcId, name, args, cts.Token);

        var patches = new Dictionary<string, JObject>
        {
            ["craft_resin"] = JObject.Parse("""{"craftingBenchCountry":"璃月","minResinToKeep":35}"""),
            ["auto_domain"] = JObject.Parse("""{"domainName":"测试秘境","mondayDomainName":"周一秘境","weeklyDomainEnabled":true,"originalResinUseCount":60,"maxArtifactStar":"3"}"""),
            ["auto_boss"] = JObject.Parse("""{"autoBossName":"测试首领","autoBossSpecifyRunCount":true,"autoBossRunCount":4,"autoBossUseTransientResin":true,"autoBossStrategyName":"收藏/策略"}"""),
            ["auto_ley_line_outcrop"] = JObject.Parse("""{"leyLineRunCount":5,"leyLineRunMonday":true,"leyLineMondayType":"藏金之花"}"""),
            ["claim_daily_rewards"] = JObject.Parse("""{"adventurersGuildCountry":"挪德卡莱","dailyRewardPartyName":"好感队"}"""),
            ["claim_serenitea_pot_rewards"] = JObject.Parse("""{"sereniteaPotTpType":"尘歌壶道具","secretTreasureObjects":["星期一","摩拉"]}""")
        };
        var initial = new OfflineBoardSettings();
        initial.OneDragon.AutoBossCompletedRunCount = 2;
        initial.AutoDomainConfig.CondensedResinUseCount = 3;
        var steps = patches.Keys.Select(entry => new AgentPlanStep(entry, PlanService.Builtin, entry, entry, true,
            OfflineSettingsJson: initial.Serialize())).ToArray();
        plans.Save(uid, day, 0, steps, "user");

        try
        {
            await AgentRunServiceTests.InitializeMcpAsync(bridge, cts.Token);
            var catalog = await Call("list_plan_templates", new { });
            var entries = catalog["entries"]!.ToDictionary(entry => (string)entry["entryRef"]!);
            Assert.Equal(patches.Count, entries.Values.Count(entry => entry["parameterSchema"] is not null));
            Assert.Null(entries["claim_mail"]["parameterSchema"]);
            foreach (var (entry, patch) in patches)
                Assert.All(patch.Properties(), value => Assert.NotNull(entries[entry]["parameterSchema"]![value.Name]));

            var read = await Call("get_plan", new { uid, day });
            var requested = (JArray)read["plan"]!["steps"]!.DeepClone();
            foreach (var step in requested)
                step["parameters"] = patches[(string)step["stepId"]!].DeepClone();
            Assert.True((bool)(await Call("save_plan", new { uid, day, expectedPlanRevision = 1, steps = requested }))["success"]!);

            var saved = await Call("get_plan", new { uid, day });
            Assert.Equal(2, (long)saved["planRevision"]!);
            var returned = (JArray)saved["plan"]!["steps"]!;
            var frozen = plans.Preflight(uid, day);
            Assert.Equal(2, frozen.Plan.PlanRevision);
            foreach (var step in returned)
            {
                var id = (string)step["stepId"]!;
                var parameters = (JObject)step["parameters"]!;
                Assert.Null(step["offlineSettingsJson"]);
                Assert.Equal(PlanStepParameters.Read(id, frozen.StepSettings[id]), parameters);
                Assert.All(patches[id].Properties(), value =>
                {
                    var expected = value.Name == "autoBossStrategyName" ? new JValue(@"收藏\策略") : value.Value;
                    Assert.Equal(expected, parameters[value.Name]);
                });
            }
            var board = new BetterGenshinImpact.ViewModel.Pages.TargetBoardViewModel(plans, runs: null, config: null);
            board.OpenOfflinePreview();
            board.SelectedDate = DateTime.ParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(35, board.Steps.Single(row => row.Value.StepId == "craft_resin").SelectedConfig!.MinResinToKeep);
            Assert.Equal(2, frozen.StepSettings["auto_boss"].OneDragon.AutoBossCompletedRunCount);
            Assert.Equal(3, frozen.StepSettings["auto_domain"].AutoDomainConfig.CondensedResinUseCount);
            Assert.Null(returned[2]!["parameters"]!["autoBossCompletedRunCount"]);

            var unchanged = await Call("save_plan", new { uid, day, expectedPlanRevision = 2, steps = returned });
            Assert.Equal(2, (long)unchanged["planRevision"]!);
            var stale = await Call("save_plan", new { uid, day, expectedPlanRevision = 1, steps = returned });
            Assert.Equal("plan_revision_conflict", (string?)stale["errorCode"]);
            var current = stale["currentPlan"]!["steps"]!;
            Assert.Equal(returned, current);

            var invalid = (JArray)returned.DeepClone();
            invalid[0]!["parameters"]!["minResinToKeep"] = 99;
            invalid[2]!["parameters"]!["autoBossCompletedRunCount"] = 0;
            Assert.Equal("unknown_step_parameter",
                (string?)(await Call("save_plan", new { uid, day, expectedPlanRevision = 2, steps = invalid }))["errorCode"]);
            ((JObject)invalid[2]!["parameters"]!).Remove("autoBossCompletedRunCount");
            invalid[2]!["parameters"]!["autoBossSpecifyRunCount"] = false;
            Assert.Equal("invalid_step_parameter",
                (string?)(await Call("save_plan", new { uid, day, expectedPlanRevision = 2, steps = invalid }))["errorCode"]);
            invalid[2]!["parameters"] = new JArray();
            Assert.Equal("invalid_step_parameters",
                (string?)(await Call("save_plan", new { uid, day, expectedPlanRevision = 2, steps = invalid }))["errorCode"]);
            Assert.Equal(2, plans.Get(uid, day)!.PlanRevision);
            Assert.Equal(35, plans.Preflight(uid, day).StepSettings["craft_resin"].OneDragon.MinResinToKeep);

            const string newDay = "2026-12-12";
            var craft = new { driverType = PlanService.Builtin, entryRef = "craft_resin", displayName = "合成树脂", enabled = true };
            var newSteps = new JArray(JObject.FromObject(craft), JObject.FromObject(craft));
            newSteps[0]!["parameters"] = new JObject { ["minResinToKeep"] = 75 };
            var newPlan = await Call("save_plan", new { uid, day = newDay, expectedPlanRevision = 0, steps = newSteps });
            Assert.True((bool)newPlan["success"]!);
            var craftSteps = newPlan["plan"]!["steps"]!;
            Assert.Equal(75, (int)craftSteps[0]!["parameters"]!["minResinToKeep"]!);
            Assert.Equal(0, (int)craftSteps[1]!["parameters"]!["minResinToKeep"]!);

            const string partyName = "2026-12-11T14:45:00+08:00";
            ((JObject)returned[4]!)["parameters"] = new JObject { ["dailyRewardPartyName"] = partyName };
            var dateLikeName = await Call("save_plan", new { uid, day, expectedPlanRevision = 2, steps = returned });
            Assert.True((bool)dateLikeName["success"]!);
            Assert.Equal(partyName, plans.Preflight(uid, day).StepSettings["claim_daily_rewards"].OneDragon.DailyRewardPartyName);

            var badSteps = new JArray(returned[4]!.DeepClone());
            badSteps[0]!["parameters"] = new JObject { ["dailyRewardPartyName"] = "[" };
            Assert.True((bool)(await Call("save_plan", new { uid, day, expectedPlanRevision = 3, steps = badSteps }))["success"]!);
            var preflight = await Call("preflight_plan", new { uid, day });
            Assert.Equal("plan_preflight_failed", (string?)preflight["errorCode"]);
            Assert.False((bool)preflight["canSubmit"]!);
            var issue = Assert.Single(preflight["issues"]!, item => (string?)item["severity"] == "error");
            Assert.Equal("claim_daily_rewards", (string?)issue["stepId"]);
            Assert.Equal("dailyRewardPartyName", (string?)issue["parameter"]);
            var blocked = await Call("submit_plan", new { uid, day, expectedPlanRevision = 4 });
            Assert.Equal("plan_preflight_failed", (string?)blocked["errorCode"]);
            Assert.Equal("invalid_party_pattern", (string?)blocked["issues"]![0]!["code"]);
            Assert.Empty(runs.ListRuns($"{uid}/{day}", 1));
        }
        finally
        {
            if (!bridge.HasExited) bridge.Kill();
            cts.Cancel();
            try { await server; }
            catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task BatchBridgePreservesRevisionChecksAndReturnsPerAccountResults()
    {
        const string firstUid = "123456789", onlineUid = "123456790", day = "2026-12-05";
        var plans = new PlanService(new ServerTimeProvider(TimeProvider.System), Path.Combine(_tempRoot, "User"));
        plans.Register(firstUid, savedAccountText: "Side***1");
        plans.Register(onlineUid, savedAccountText: "Side***2");
        foreach (var uid in new[] { firstUid, onlineUid })
            plans.Save(uid, day, 0, [new("mail", PlanService.Builtin, "claim_mail", "邮件", true)], "user");
        using var semaphore = new SemaphoreSlim(1);
        var runs = new AgentRunService(getInstallRoot: () => _tempRoot, taskSemaphore: semaphore,
            executor: (_, _) => Task.CompletedTask, uidVerifier: new AcceptUid(),
            planStepExecutor: (_, _) => Task.CompletedTask,
            accountExecutor: (_, target, _) => Task.FromResult(int.Parse(target?.Uid ?? onlineUid)));
        var session = Process.GetCurrentProcess().SessionId;
        var pipe = $"BetterGI.Modular.v2.batch-{Guid.NewGuid():N}.root";
        var handler = new AgentRequestHandler(new InstanceContext(BetterGiInstanceType.Primary, pipe, session),
            () => true, _configService.ReadCurrentRevision, getInstallRoot: () => _tempRoot, configService: _configService,
            runService: runs, plans: plans);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var server = AgentIpcAndBridgeTests.RunModularPipeLoopAsync(pipe, handler, session, cts.Token);
        using var bridge = AgentRunServiceTests.StartBridgeProcess(AgentIpcAndBridgeTests.RequirePublishedBridge(), _tempRoot, pipe);
        var rpcId = 1;
        Task<JObject> Call(string name, object args) => AgentRunServiceTests.CallMcpToolAsync(bridge, ++rpcId, name, args, cts.Token);
        object Batch(long onlineRevision) => new
        {
            plans = new[] { new { uid = firstUid, day, expectedPlanRevision = 1L },
                new { uid = onlineUid, day, expectedPlanRevision = onlineRevision } },
            clientRequestId = "batch-wire"
        };
        try
        {
            await AgentRunServiceTests.InitializeMcpAsync(bridge, cts.Token);
            _config.AgentAccessConfig.AllowExecute = false;
            Assert.Equal("agent_execute_denied", (string?)(await Call("submit_plan_batch", Batch(1)))["errorCode"]);
            _config.AgentAccessConfig.AllowExecute = true;
            Assert.Equal("plan_revision_conflict", (string?)(await Call("submit_plan_batch", Batch(2)))["errorCode"]);
            Assert.False(runs.HasActiveRun);
            var result = await Call("submit_plan_batch", Batch(1));
            Assert.True((bool)result["success"]!);
            var runId = (string)result["run"]!["runId"]!;
            await WaitForTerminalAsync(runs, runId);
            var getRun = await Call("get_run", new { runId });
            var accounts = Assert.IsType<JArray>(getRun["run"]!["accounts"]);
            Assert.Equal("succeeded", (string?)getRun["run"]!["state"]);
            Assert.Equal(firstUid, (string?)accounts[0]!["observedUid"]);
            Assert.Equal(2, (int?)accounts[0]!["executionOrder"]);
            Assert.Equal(onlineUid, (string?)accounts[1]!["observedUid"]);
            Assert.Equal(1, (int?)accounts[1]!["executionOrder"]);
            var history = await Call("list_runs", new { planId = $"{onlineUid}/{day}" });
            Assert.Equal(runId, (string?)history["runs"]![0]!["runId"]);
            Assert.Equal("account_plan_batch", (string?)history["runs"]![0]!["runKind"]);
        }
        finally
        {
            await runs.OnHostStoppingAsync();
            if (!bridge.HasExited) bridge.Kill();
            cts.Cancel();
            try { await server; }
            catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public void CaptureFrozenConfig_ShouldReturnCopyMatchingTheSameRevision()
    {
        _config.AutoArtifactSalvageConfig.MaxArtifactStar = "4";

        var (frozen, revision) = _configService.CaptureFrozenConfig();
        Assert.Equal(revision, frozen.ConfigRevision);
        Assert.Equal(revision, _configService.ReadCurrentRevision());

        // 活动配置被继续修改时，已冻结的副本保持提交时的取值
        _config.AutoArtifactSalvageConfig.MaxArtifactStar = "1";
        Assert.Equal("4", frozen.AutoArtifactSalvageConfig.MaxArtifactStar);
        Assert.Equal(revision, frozen.ConfigRevision);
    }

    [Fact]
    public async Task SubmitThroughHandler_ShouldRecordAndUseParametersFromTheSameCapture()
    {
        _config.AutoArtifactSalvageConfig.MaxArtifactStar = "4";

        var sessionId = Process.GetCurrentProcess().SessionId;
        using var semaphore = new SemaphoreSlim(1, 1);
        var observedTcs = new TaskCompletionSource<(AllConfig? Config, long Revision)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var runService = new AgentRunService(
            getInstallRoot: () => _tempRoot,
            taskSemaphore: semaphore,
            executor: (ctx, _) =>
            {
                observedTcs.TrySetResult((ctx.FrozenConfig, ctx.ConfigRevision));
                return Task.CompletedTask;
            });

        var handler = new AgentRequestHandler(
            new InstanceContext(BetterGiInstanceType.Primary, "BetterGI.Modular.Test.Freeze", sessionId),
            isApplicationReady: () => true,
            getConfigRevision: () => _config.ConfigRevision,
            isTaskBusy: () => semaphore.CurrentCount == 0 || runService.HasActiveRun,
            isAgentEnabled: () => true,
            getInstallRoot: () => _tempRoot,
            getVersion: () => "0.67.0",
            configService: _configService,
            runService: runService);

        var expectedRevision = _configService.ReadCurrentRevision();
        var response = await handler.HandleAsync(
            sessionId,
            InstanceIpcEnvelope.Request(AgentOperations.SubmitRun, new
            {
                taskId = "auto_artifact_salvage",
                expectedRevision,
                installRoot = _tempRoot
            }));
        Assert.True(response.Success);
        var submitted = response.Data!.ToObject<AgentRunSnapshot>(InstanceIpcProtocol.Serializer)!;
        Assert.Equal(expectedRevision, submitted.ConfigRevision);

        // 提交之后、任务初始化之前改设置：任务采用的参数仍须与记录里的修订号一致
        _config.AutoArtifactSalvageConfig.MaxArtifactStar = "1";

        var observed = await observedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(observed.Config);
        Assert.Equal("4", observed.Config!.AutoArtifactSalvageConfig.MaxArtifactStar);
        Assert.Equal(expectedRevision, observed.Config.ConfigRevision);
        Assert.Equal(submitted.ConfigRevision, observed.Revision);

        var terminal = await WaitForTerminalAsync(runService, submitted.RunId);
        Assert.Equal(AgentRunStates.Succeeded, terminal.State);
    }

    private static async Task<AgentRunSnapshot> WaitForTerminalAsync(AgentRunService service, string runId)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(5))
        {
            var snapshot = service.GetRun(runId);
            if (snapshot is not null && AgentRunStates.IsTerminal(snapshot.State))
            {
                return snapshot;
            }

            await Task.Delay(15);
        }

        throw new TimeoutException($"等待运行 {runId} 进入终态超时，当前状态：{service.GetRun(runId)?.State}");
    }

    [Fact]
    public async Task SavedAccountOperationsRespectPermissionsAndKeepTheirOwnRunIdentity()
    {
        const string uid = "123456789";
        const string otherUid = "123456790";
        var plans = new PlanService(new ServerTimeProvider(TimeProvider.System), Path.Combine(_tempRoot, "User"));
        using var semaphore = new SemaphoreSlim(1);
        var runs = new AgentRunService(getInstallRoot: () => _tempRoot, taskSemaphore: semaphore,
            executor: (_, _) => Task.CompletedTask,
            accountExecutor: (_, target, ct) => target is null
                ? Task.FromResult(123456790)
                : Task.FromResult(target.Labels.Contains("ac1") ? 123456789 : 123456790));
        var session = Process.GetCurrentProcess().SessionId;
        var handler = new AgentRequestHandler(new InstanceContext(BetterGiInstanceType.Primary, "identity", session),
            () => true, _configService.ReadCurrentRevision,
            getInstallRoot: () => _tempRoot, configService: _configService, runService: runs, plans: plans);

        Task<InstanceIpcEnvelope> Send(string operation, object data)
        {
            var payload = JObject.FromObject(data);
            payload["installRoot"] = _tempRoot;
            return handler.HandleAsync(session, InstanceIpcEnvelope.Request(operation, payload));
        }

        _config.AgentAccessConfig.AllowExecute = false;
        Assert.Equal("agent_execute_denied", (await Send(AgentOperations.VerifyAccount, new { })).ErrorCode);
        Assert.Equal("agent_execute_denied", (await Send(AgentOperations.SwitchAccount, new { uid })).ErrorCode);
        _config.AgentAccessConfig.AllowExecute = true;

        Assert.Equal("saved_account_label_required", (await Send(AgentOperations.SwitchAccount, new { uid })).ErrorCode);
        Assert.True((await Send(AgentOperations.SavePlan, new { uid, registerAccount = true,
            accountNote = "测试", savedAccountText = "A***1", ocrAliases = new[] { "AC＊1" } })).Success);
        Assert.Equal("saved_account_label_conflict", (await Send(AgentOperations.SavePlan, new
            { uid = otherUid, registerAccount = true, savedAccountText = "a c ** 1" })).ErrorCode);
        Assert.Null(plans.GetAccount(otherUid));
        plans.Save(uid, "2026-12-05", 0, [new("mail", PlanService.Builtin, "claim_mail", "领取邮件", true)],
            "user", accountNote: "更新备注");
        Assert.Equal("A***1", plans.GetAccount(uid)!.SavedAccountText);
        Assert.Equal(new[] { "AC＊1" }, plans.GetAccount(uid)!.OcrAliases);

        var submittedVerify = await Send(AgentOperations.VerifyAccount, new { uid, clientRequestId = "verify-identity" });
        Assert.True(submittedVerify.Success);
        var verify = await WaitForTerminalAsync(runs, (string)submittedVerify.Data!["run"]!["runId"]!);
        Assert.Equal(AgentRunStates.Failed, verify.State);
        Assert.Equal("uid_mismatch", verify.ErrorCode);
        Assert.Equal(otherUid, verify.ObservedUid);
        Assert.Equal("client_request_id_conflict", (await Send(AgentOperations.VerifyAccount,
            new { uid = otherUid, clientRequestId = "verify-identity" })).ErrorCode);

        var submittedSwitch = await Send(AgentOperations.SwitchAccount, new { uid, clientRequestId = "switch-identity" });
        Assert.True(submittedSwitch.Success);
        var switched = await WaitForTerminalAsync(runs, (string)submittedSwitch.Data!["run"]!["runId"]!);
        Assert.Equal(AgentRunStates.Succeeded, switched.State);
        Assert.Equal("account_identity", switched.RunKind);
        Assert.Equal(uid, switched.ObservedUid);
        plans.Register(uid, savedAccountText: "");
        var repeated = await Send(AgentOperations.SwitchAccount, new { uid, clientRequestId = "switch-identity" });
        Assert.True(repeated.Success);
        Assert.Equal(switched.RunId, (string?)repeated.Data!["run"]!["runId"]);
        Assert.True((bool)repeated.Data["run"]!["deduplicated"]!);
    }
}
