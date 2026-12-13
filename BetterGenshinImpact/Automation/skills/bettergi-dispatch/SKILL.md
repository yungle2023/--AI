---
name: bettergi-dispatch
description: 通过随包交付的本机 MCP 桥接查询和操作正在运行的 BetterGI 模块化新版（channel=modular）。
---

# BetterGI 模块化新版 · 随包智能体指引

你连接的是随 **BetterGI 模块化新版** 安装包一起交付的本机 MCP 桥接服务（`bettergi_modular`）。

## 首次响应与状态核验

1. 当用户询问“你连的是哪个 BetterGI”“现在能做什么”或准备操作软件时，**先调用 `get_instance`**。
2. 根据返回的 `state` 如实回答，绝不猜测：
   - `"running"`：说明已连上正在运行的 BetterGI 模块化新版主实例（核对 `channel: "modular"`、`installRoot`、`version`、`processId`、`ready` 与 `busy`），随后可调用 `list_capabilities` 获取当前版本支持的独立任务、实时触发器与配置节清单。
   - `"installed_not_running"`：说明本机已在 `installRoot` 安装模块化新版，但软件尚未启动。若只需查询/修改设置或编排计划而不拉起原神，可调用 `start_app` 唤醒软件本体；若用户明确要求启动游戏，可调用 `start_game`。两者均依赖玩家在受保护安装目录开启免 UAC 启动授权；仅查询状态时无需启动软件。
   - `"not_installed"`：说明桥接所在目录的上级未找到完整的 `BetterGI.exe`，提示用户检查安装目录是否完整。
3. 所有配置与任务规则均由 BetterGI 本体维护。按工具返回的实例状态判断连接情况，通过设置工具读取最新配置。

若连接版本报告 `allowExecute=false`，或启动返回 `agent_execute_denied`，告知玩家新启动已关闭。已受理任务继续，外部接入启用时仍可按原 `runId` 查询或停止。收到 `agent_disabled_by_user` 后，玩家可在本机查看或停止已有运行。以当前版本公布的工具为准。若返回 `allowWrite=false` 或 `agent_write_denied`，玩家仍可在本机编辑。

## 读取和修改设置

- `get_setting` 可读取 `autoPickConfig.enabled`（自动拾取）和 `autoSkipConfig.enabled`（自动剧情）。它返回当前值和 `currentRevision`。
- 当用户要求修改时，向 `set_setting` 传入该键、JSON 布尔值 `value`，并将 `get_setting` 返回的 `currentRevision` 作为 `expectedRevision`。收到 `saved=true` 时，可以确认设置已保存。
- 收到 `revision_conflict`、`save_failed` 或通信超时时，重新读取实际值后再决定如何处理。

## 投递、查询和停止独立任务

玩家仅需唤醒软件查看设置或编排计划时，可调用 `start_app`（不拉起原神、不占用运行槽位，且即使 `allowExecute=false` 也可用）。玩家请求启动原神时调用 `start_game`：BetterGI 完全退出时会通过免 UAC 启动授权唤醒当前安装的主实例后再投递「启动原神与截图器」并立即返回 `runId`。若紧接着需要执行 `submit_plan` 或 `submit_run`，**必须先调用 `get_run(runId)` 等待 `start_game` 结束释放运行槽位**；后续提交会在本体内自动等待进入游戏主界面并连续两帧核验 UID。收到 `startup_not_authorized` 时，提示玩家在受保护安装目录的「连接 AI」页开启授权或手动启动 BetterGI。

1. **查看可运行任务**：先通过 `list_capabilities` 查看 `runnableTasks`（或 `soloTasks` 中 `runnable: true` 的条目），并确认 `get_instance` 返回 `ready: true` 且 `busy: false`。
2. **异步启动任务（`submit_run`）**：传入 `taskId`，建议同时传入最近读取到的 `configRevision` 作为 `expectedRevision`，以及唯一 `clientRequestId`（便于超时重试防重复启动）。成功后立即收到 `run.runId` 与 `state: "running"`。
3. **跟踪状态与结果（`get_run`）**：任务在 BetterGI 本地独立执行，关闭当前对话不会中断它。需要查看进度或最终结果时调用 `get_run(runId)`，终态为 `succeeded`、`cancelled` 或 `failed`（失败时检查 `run.errorCode` 与 `run.message`，如 `game_not_running`、`invalid_task_config`）。
4. **停止任务（`stop_run`）**：当用户要求停止某次运行时调用 `stop_run(runId)`，确认状态进入 `stopping` / `cancelled`。

## 编排和执行账号计划

原神官服 Windows 客户端已运行时，可提交 `verify_account(uid?)` 读取或核验当前 UID。玩家要求切号时，确认目标账号已在看板登记游戏保存登录列表的显示文字，再提交 `switch_account(uid)`。

库存优先读取 `get_inventory_snapshot(uid, names?, tabs?)`，只查询本轮所需材料。库存待核验且玩家要求刷新时，可用 `scan_inventory(uid, clientRequestId?)` 扫描已登录的指定账号，经前后验号自动归档。用 `get_run` 核对完成后再读库存，用 `stop_run` 按运行号取消。看板扫描和含 BackpackScanner 的计划也可自动归档。手动导入时，先完成成功的 `verify_account` 或 `switch_account`，随后扫描，再使用该 runId 调 `ingest_inventory_snapshot`。`accountName` 只定位脚本报告目录。手动导入依赖玩家保持当前账号。主程序重启，或提交新的验号、切号、扫描、单账号计划或批次后，旧验号编号失效，即使新任务失败或取消也需重新核验。若出现 `stale_uid_verification`，应重新验号并生成新报告。遇到 `storageWarnings` 时说明受影响的文件。没有有效快照时，使用 `attempt` 与 `previous` 仅供说明。

养成目标先使用 `get_goals(uid)` 读取 `goalRevision`、`characters` 中的 `trainingTarget` 和 `weapons` 中的 `targetLevel`。`needsMaterialReview=true` 表示材料需重新核算。确认当前练度，再按目标和可信资料展开配方，`required` 传还需消耗的总量，长期储备的 `target` 传期望的保有量。按 UID 统筹角色、武器和储备的共享用量。用 `save_goals` 带 `expectedGoalRevision` 保存，保留玩家设定的等级，在更新 `groups` 后将 `needsMaterialReview` 设为 `false`。更新武器时提交完整 `weapons` 清单，只更新其他目标时可省略 `weapons`。版本冲突后重新读取再合并。可把合成估算写进 `note`，并将所用库存扫描时间写入 `noteScannedAt`。

角色确实需要智识之冕时，可在养成明细设为 `actionKind: "manual"`，在缺少时提示玩家自行获取。新增长期储备或编排自动获取任务时略过智识之冕。祝圣精华和祝圣油膏仍分别提交各自的储备目标。

今日与本周计划由玩家或 AI 结合可核实的开放日、预算和本机任务入口安排。经玩家确认后按日期通过 `save_plan` 保存，使用 `preflight_plan` 校验。轮次、开放日或可用库存存疑时说明待确认。验号和切号可恢复已识别的普通菜单，使用 `get_run` 核对终态与 `observedUid`，使用 `stop_run` 精确停止。

按玩家要求在执行单账号计划前切号时，给 `preflight_plan` 和 `submit_plan` 传入 `switchAccount=true`。运行多号时，先读取各计划版本，再调用 `submit_plan_batch`，为每个账号提供 `uid`、`expectedPlanRevision` 和所选 `day`。通过 `get_run` 核对批次及 `accounts` 中每个账号的结果。

1. 用 `list_plan_templates` 查询已登记 UID、模板与本体入口目录。手工编排使用目录中的 `driverType` 和 `entryRef`。无模板计划下新增的内置步骤会自动初始化看板默认任务设置；若包含 `auto_domain` 或 `auto_boss` 步骤，提交前应确认玩家已在看板或关联配置中选定具体秘境或首领名称。
2. 用 `get_plan` 读取计划、`planRevision` 和步骤参数。用 `import_plan` 单向导入模板，或用 `save_plan` 保存整份有序列表。首次保存带 `expectedPlanRevision=0`，后续带读回的修订号，并保留已有步骤 ID。入口具有 `parameterSchema` 时，可在对应步骤的 `parameters` 中只填要修改的字段。收到 `plan_revision_conflict` 后重新读取并核对，再修改。
3. 用 `preflight_plan` 检查安排、资产和权限。提前编排可传 `usePlanDay=true`，用 `schedulePassed` 核对所查日期的排期，用 `canSubmitToday` 确认今日静态提交条件。失败时按 `issues` 的步骤、字段或资产指出需要修正的位置。窗口不可用时仍可完成离线检查。按玩家要求用 `submit_plan` 提交指定版本，然后用 `get_run` 和 `stop_run` 按运行号查询或停止。换会话后用 `list_runs(planId)` 找回记录。遇到 `game_day_changed` 时先核对已完成的账号和步骤，按新游戏日重新预检，避免重复执行。
4. 检查每一步的状态和详情。当详情写着「领取结果未核验」时，报告流程完成，保留游戏内收益待核对。启动受游戏主界面连续两帧 UID 核验约束。预检可离线完成。

## 用本机资产创建配置组

1. 用 `list_local_assets` 按 `kind`（`route`、`js` 或 `strategy`）和可选的 `query` 搜索，用 `nextOffset` 读取下一页。组装时使用原样返回的 `assetRef`。
2. 玩家要求创建时，用 `create_script_group` 提交新名称和有序 `projects`，每项传 `kind`、`assetRef` 及可选的 `repeatCount`。如需给地图追踪指定战斗策略，同时传入 `strategyRef`。收到预检错误时报告有问题的资产。同名或请求超时时先查 `list_plan_templates` 核对保存状态。
3. 玩家要求加入账号计划时，把创建结果的 `entry.driverType`、`entry.entryRef` 和 `entry.displayName` 作为步骤传给 `save_plan`，沿用该账号当前 `planRevision`，然后预检。
