# BetterGI 模块化新版 · AI 接入契约（P0/P1）

[客户端接入、技能导入与原生工具验收](client-onboarding.md)

本文档冻结模块化新版在「本机软件控制接口 + 随包 MCP 桥接」上的标识、传输边界、版本规则与状态语义。

## 1. 独立渠道标识清单

模块化新版与官方原版（`BetterGI`）、旧开发版（`BetterGI.Dev`）同机并存，互不覆盖：

| 隔离项 | 模块化新版取值 | 代码位置 |
| --- | --- | --- |
| 渠道标识（`channel`） | `"modular"` | `BetterGiChannel.ChannelId` |
| 根命名管道 | `BetterGI.Modular.v2.user-<SID>.root` | `InstancePipeNames.ForUserSid` |
| WebView 实例互斥体 | `Local\BetterGI.Modular.WebView.<Hash>` | `WebViewInstanceStore.MutexName` |
| URL 唤醒协议 | `BetterGIModular://` | `UrlProtocolHelper.ProtocolName` |
| 安装器应用名 / 目录 | `BetterGI.Modular`（默认 `%ProgramFiles%\BetterGI.Modular`） | `Build/micasetup.json`、`Build/kachina.config.json` |
| 安装器注册表项 | `BetterGI_Modular` | `Build/micasetup.json`、`Build/kachina.config.json` |
| 用户数据目录 | `<InstallRoot>\User`（随独立安装目录天然隔离） | `Global.StartUpPath` |
| 在线更新策略 | 禁用官方原版 OTA 更新源，防止误覆盖回原版 | `UpdateService.CheckUpdateAsync` |
| 随包桥接相对路径 | `Automation\BetterGI.McpBridge.exe` | `BetterGiChannel.McpBridgeRelativePath` |
| 随包技能相对目录 | `Automation\skills` | `BetterGiChannel.SkillsRelativeDir` |
| MCP 服务标识 | `bettergi_modular` | `BetterGiChannel.McpServerName` |

## 2. 传输形态与职责边界

Windows 上可在「连接 AI」选择 DeepSeek Harness（DSH），预览或写入默认桌面配置 `%USERPROFILE%\.dsh\profiles\desktop\cordis.patch.yml`。首次写入注册 `bettergi_modular` 的本机 stdio 桥接，已有注册只更新该条目的启动路径。写入后重启 DSH 桌面应用，再从新对话使用。

1. **AI 客户端 ↔ `BetterGI.McpBridge.exe`（MCP over stdio）**
   - 桥接工程目标框架为 `net8.0`（控制台 `Exe`、`asInvoker` 普通权限、`PublishSingleFile=true`、`DebugType=embedded`），不引入 Node.js 或 `Microsoft.AspNetCore.App`（无独立 `.pdb` 文件）。开发期 `tools/build.ps1` 构建为非自包含以便快速迭代；正式分发脚本 `tools/publish-dist.ps1` 将主程序与桥接均按 `--self-contained true`（含 `IncludeNativeLibrariesForSelfExtract=true`）发布，随离线安装包自带 .NET 8 运行时。
   - 自身路径通过 `Environment.ProcessPath` 解析；部署在 `<InstallRoot>\Automation\BetterGI.McpBridge.exe` 时，其父目录即为 `<InstallRoot>`。
   - 即使 `BetterGI.exe` 未启动，桥接仍能完成 MCP 握手并向客户端准确返回状态（`running` / `installed_not_running` / `unresponsive` / `not_installed`）。
2. **`BetterGI.McpBridge.exe` ↔ `BetterGI.exe`（Windows 命名管道 IPC v2）**
   - 双方共用无 UI 依赖的 `BetterGI.Instance.Contracts` 程序集，统一帧头、JSON 信封与强类型 DTO。
   - **桥接绝不解释业务规则**：所有参数校验、配置版本比对、生效安排计算与运行管理均在 `BetterGI.exe` 进程内执行。
   - 服务端仅在 `Primary` 主实例且请求方位于**同一 Windows Session** 时响应 `agent.*` 操作。
   - 同一 Windows 用户下多份模块化新版副本共用渠道管道名 `BetterGI.Modular.v2.user-<SID>.root`，后启动进程会将激活请求转发给首个主实例（与原版单实例约定一致）。

## 3. `agent.*` 命名空间与 `apiVersion` 规则

当前 `apiVersion = 1`。演进遵循三条规则：
1. `apiVersion` 单调递增，只增不减；
2. 新增 `agent.*` 操作或在响应 DTO 中新增可选字段，**不升** `apiVersion`；
3. 修改或移除既有字段语义、改变既有操作契约时，才递增 `apiVersion`。

### 已实现操作（25 项 IPC 操作 / 28 项 MCP 工具）

按[接手验收案例](dispatch-acceptance.md)独立验证 AI 决策。玩家可在“连接 AI”复制接手指令，在已注册对应服务的新对话中检查渠道和安装目录。DSH 桌面配置不影响游戏日常插件的独立运行环境。

- 桥接在 MCP 初始化时说明渠道、接手方法与结果边界。`read_guide(topic = "index")` 只读本安装的技能入口及 14 份白名单主题，不要求本体运行，不接受文件路径。旧安装缺少工具时按实际目录降级。
- `inspect_task(groupName?)` 经 `agent.inspectTask` 只读本体配置快照、忙闲、权限、窗口与截图器。给定组名时按计划同源逻辑加载已保存组并校验资产，返回启用项目和原生路线的拾取及生存位来源。动态匹配时不猜队伍，未绑定时前台未知。它不执行验号，也不替代 `preflight_plan`。
- `agent.hello`：返回渠道标识、安装目录、用户目录、产品版本、PID、Session、管道名、启动时间、`apiVersion`、`ready`、`busy`、`agentEnabled`、`allowWrite`、`allowExecute`、`configRevision` 及支持的操作列表（MCP 工具：`get_instance`）。
- `agent.capabilities`：动态从程序集 `ISoloTask`、`ITaskTrigger` 与 `AllConfig` 配置节生成能力清单，并标注当前允许投递的白名单独立任务（`runnable=true` / `runnableTasks`，MCP 工具：`list_capabilities`）。
- `agent.getSetting` / `agent.setSetting`：分别通过 MCP 工具 `get_setting` 和 `set_setting` 提供白名单可逆设置读写（受 `AllowWrite` 控制）。
- `agent.submitRun` / `agent.getRun` / `agent.stopRun`：分别通过 MCP 工具 `submit_run`、`get_run` 和 `stop_run` 提供会话解耦的任务投递、运行状态/历史查询与精确取消；另由桥接暴露两个冷启动工具：`start_app`（仅按免 UAC 授权唤醒 BetterGI 本体并等待就绪，不拉起原神，受 `AgentEnabled` 控制、不受 `AllowExecute` 限制）和 `start_game`（就绪后再投递 `taskId="start_game"` 启动原神与截图器）。
- `agent.listPlanTemplates` / `agent.getPlan` / `agent.importPlan` / `agent.savePlan` / `agent.preflightPlan` / `agent.submitPlan` / `agent.listRuns`：分别通过 MCP 工具 `list_plan_templates`、`get_plan`、`import_plan`、`save_plan`、`preflight_plan`、`submit_plan` 和 `list_runs` 提供目标看板账号计划的目录发现、读写导入、离线预检、版本绑定投递与按 `planId` 查询运行历史（写入受 `AllowWrite` 控制，投递受 `AllowExecute` 控制）。
- `agent.verifyAccount` / `agent.switchAccount`：通过 MCP 工具 `verify_account` 和 `switch_account` 投递账号操作，均受 `AllowExecute` 控制，沿用全局任务槽位与独立运行记录。
- `agent.submitPlanBatch`：通过 `submit_plan_batch` 提交多账号串行计划，使用一个全局任务槽位，分账号持久化计划结果。
- `agent.listLocalAssets` / `agent.createScriptGroup` 对应 `list_local_assets` 和 `create_script_group`，用于发现本机资产和创建可供看板引用的配置组。创建受 `AllowWrite` 控制。
- `agent.getInventorySnapshot` / `agent.ingestInventorySnapshot` 读取或导入按 UID 隔离的库存快照。手动导入受 `AllowWrite` 控制。
- `agent.scanInventory` 对应 `scan_inventory`，受 `AllowExecute` 控制，沿用全局任务槽位。
- `agent.getGoals` / `agent.saveGoals` 读取和保存声明式养成目标。写入受 `AllowWrite` 和 `goalRevision` 控制。

## 4. `configRevision` 语义

- `agent.hello` 返回最近一次成功捕获的内存快照修订号。尚未捕获的编辑没有进入该快照。快照生成后、写盘成功前，磁盘仍可能是更早的版本。重启从最近一次成功写入 `User/config.json` 的修订号恢复。
- 变更通知只登记保存请求。显式保存、防抖和退出保存从同一次捕获取得正文和修订号。相邻快照正文相同，修订号保持原值。正文变化时修订号推进一次。同一个防抖窗口内的多次编辑可能进入同一份快照。未触发通知的编辑可通过显式保存进入快照。
- 两个工具只接受白名单键 `autoPickConfig.enabled` 和 `autoSkipConfig.enabled`。读取在 UI 线程从同一份快照返回 `key`、`value` 与 `currentRevision`。写入在 UI 线程重新捕获当前设置，用该修订号检查 `expectedRevision`，写盘成功后更新界面，并返回 `saved=true`。
- 读取遇到尚未捕获的玩家修改时会推进内存修订号，读取本身不写盘，响应省略 `saved`。将当前值再次写入时仍会确认快照已落盘，因此可保存此前尚未写盘的玩家修改，正文相同的快照沿用同一修订号。
- `unknown_setting` 表示键不在白名单内，`invalid_value` 表示传入值不是 JSON 布尔值，`invalid_revision` 表示传入版本不是有效的正 64 位整数。 `revision_conflict` 与 `save_failed` 均返回当时有效的 `value`、`currentRevision` 和 `saved=false`。写盘失败时旧值继续生效，已分配的内存修订号保留。重启仍以最后一次成功落盘的快照为准。
- UI 队列超时会取消尚未开始的请求并返回 `ui_timeout`。如果桥接已发出写入但连接超时，应重新读取设置确认结果。

## 5. 任务独立运行与持久化语义（`submit_run` / `get_run` / `stop_run`）

- **白名单与发现**：`list_capabilities` 在 `runnableTasks` 及每个 `soloTasks[*].runnable` 字段标明当前开放投递的独立任务（如 `auto_cook`、`auto_ley_line_outcrop`、`auto_domain`、`auto_boss`、`auto_fight`、`auto_wood`、`auto_fishing`、`auto_music_game`、`auto_album`、`auto_artifact_salvage`、`auto_genius_invokation`、`auto_stygian_onslaught`、`auto_combo_build`），未开放 `shell` 等任意命令执行入口。
- **配置快照与信号量原子绑定**：`submit_run` 在 UI 线程校验 `AgentAccessConfig.Enabled`、核对 `installRoot`、在**同一次捕获**中同时取得 `configRevision` 与生效配置副本（传入 `expectedRevision` 时不一致即返回 `revision_conflict` 及当前修订号），并原子抢占 `TaskControl.TaskSemaphore`。该副本随运行持有，执行器只使用它读取任务参数与前置校验，因此提交之后、任务初始化之前玩家再改设置，不会让任务采用与运行记录不一致的参数；副本缺失时运行以 `config_snapshot_missing` 失败，不会回退到实时配置。若本地界面或前序运行已占用信号量，立即返回 `task_busy`（若为 Agent 运行则附带当前活动 `run` 快照），绝不重复并发启动。
- **幂等防重发（`clientRequestId`）**：调用方可传入单行 `clientRequestId`（最长 128 字符）。若通信超时后以同一 `clientRequestId` 和相同 `taskId` 重发，即使当前任务仍在运行或后续 `configRevision` 已推进，也直接返回原 `run` 快照并标记 `deduplicated=true`；若复用同一 `clientRequestId` 提交不同 `taskId`，返回 `client_request_id_conflict`。
- **会话解耦与落盘恢复**：每次状态跃迁（`running` → `stopping` → `succeeded` / `cancelled` / `failed`）均通过临时文件原子替换写入 `<InstallRoot>\User\AgentRuns\<runId>.json`。AI 聊天或桥接进程中途退出不会中断本地执行；重连或重启 `BetterGI.exe` 后仍可通过 `get_run(runId)` 读取同一运行记录（进程异常退出留下的非终态记录会在下次启动时自动对账为 `failed` / `host_restarted`）。
- **精确取消**：`stop_run(runId)` 仅在 `runId` 匹配当前活动运行时触发取消。取消只作用于该运行自己持有的取消源（运行自身的 `CancellationTokenSource` 与它在 `CancellationContext` 中登记的那个实例），不再在发出停止时重新读取"当前全局上下文"：即使旧运行的停止请求在它收尾、后继运行已经接管之后才执行，也只会命中旧运行，不会误取消新运行。任务退出后归档为 `cancelled`（即使任务内部吞掉 `OperationCanceledException` 也不会误标为 `succeeded`）；对已结束的 `runId` 调用则幂等返回其真实终态。

## 4A 计划入口

`list_plan_templates` 返回 `accounts`、`templates` 和 `entries`。目录项包含 `driverType`、`entryRef`、`displayName`、`requiresTemplate`，支持结构化参数的入口还包含 `parameterSchema`。本体维护唯一入口目录。配置组条目使用 `script_group`、不含扩展名的配置组文件名、`requiresTemplate=false`。含启用 Shell 项目的配置组不会列入计划目录。内置项的驱动为 `one_dragon_builtin`。

| 导入名称 | `entryRef` | `requiresTemplate` |
| --- | --- | --- |
| 领取邮件 | `claim_mail` | false |
| 合成树脂 | `craft_resin` | true |
| 自动秘境 | `auto_domain` | true |
| 自动首领讨伐 | `auto_boss` | true |
| 自动幽境危战 | `auto_stygian_onslaught` | false |
| 领取每日奖励 | `claim_daily_rewards` | true |
| 领取尘歌壶奖励 | `claim_serenitea_pot_rewards` | true |
| 自动地脉花 | `auto_ley_line_outcrop` | true |

`list_plan_templates.entries[]` 以 `(driverType, entryRef)` 标识计划步骤。`list_capabilities.runnableTasks` 提供给 `submit_run` 的独立任务 `taskId`。例如，`(one_dragon_builtin, auto_domain)` 交给计划接口，独立任务 `auto_domain` 交给 `submit_run`。两个发现工具的描述分别注明用途，桥接按调用方选择的接口转发。

`import_plan` 同时支持旧名称键和新 ID 三表格式，保持源顺序、启停和重复名称的独立步骤。表间不一致影响完整还原时返回 `invalid_plan_template`，附问题键并保持原计划。导入响应附 `warnings` 字符串数组，源 `NextTaskId` 非空时包含 `template_resume_ignored`。新计划从首个启用步骤开始。

`list_runs(planId, limit)` 只读查本实例计划运行，默认 10 条，最多 50 条。返回 `runs` 数组，每项含 `runId`、`planId`、`planRevision`、`createdAt`、`state`。4A 的 `AllowExecute` 同时管旧 `submit_run` 与新 `submit_plan`，启动被拒返回 `agent_execute_denied`。`Enabled` 打开时仍可按运行号停止。总开关关闭后远程查停返回 `agent_disabled_by_user`，已有运行继续，本机看板可停。

- `get_plan(uid?, day?)` 返回单日计划和 `planRevision`。省略 UID 时返回全部已登记账号的当日概览。省略日期时使用服务器时区的 04:00 游戏日边界。UID 是 9 至 10 位 ASCII 数字字符串，上限为 `2147483647`。
- `save_plan` 保存有序步骤数组。新增步骤可省略 `stepId` 并由本体分配，修改已有步骤时应传回原 ID。本体在步骤 ID、驱动和入口一致时保留步骤设置，并保留计划的配置关联及有效起点；新增无设置的可编辑内置步骤时自动按同类/配置/模板/默认值初始化 `OfflineSettingsJson`。保存步骤时也可附带 `accountNote`。单独登记账号可使用 `registerAccount=true`、`uid` 和可选的 `accountNote`，省略 `steps` 和 `expectedPlanRevision`。线上传输的 `plan` 精简掉冗长 `offlineSettingsJson` 原始大文本，并在 `parameterSource` 返回可读摘要。新计划的预期修订号为 0，过期写入或提交返回 `plan_revision_conflict` 和当前计划及修订号。
- `preflight_plan` 在离线状态可查询静态输入、起点信息（`startStepId`、`skippedBeforeStartCount`）以及写入/启动权限。从计划标记的起点开始检查启用步骤。已有步骤设置直接采用保存的设置。旧计划中只有需要配置且无步骤设置的任务才读取绑定模板，缺失时返回 `template_required` 或 `template_not_found`。无启用项目的配置组返回 `empty_script_group`。配置组内启用的 Shell 项目返回 `unsupported_shell_project`。
- `submit_plan(uid, day?, expectedPlanRevision, clientRequestId?)` 返回运行报告。重试键与运行种类、任务标识和计划 ID 绑定。运行记录含提交时版本、分步状态及输入摘要。从非零起点启动的计划运行在全步骤成功（`succeeded`）完成后自动清空当日计划的 `OfflineNextStepId`（失败或取消则保留以便续跑）。配置组遵循组内项目启停和跳过规则，按 UID 查询已完成记录。起点之前的启用步骤记为 `skipped_before_start`，按规则未运行的步骤记为 `skipped`，部分项目跳过时记录执行次数与跳过次数。脚本异常和空配置组保留失败原因。外部优先配置组和自动重启宿主仅用于原调度入口。

本机快捷方式和旧脚本仍可用 `startOneDragon [配置名]`，它使用原一条龙的配置及执行器。要从命令行或 AI 执行看板保存的安排，请提交该账号与日期的 `submit_plan`。

- `AllowWrite` 管理外部设置写入、计划导入和计划保存。关闭时写入返回 `agent_write_denied`。本机看板直接读取和操作进程内服务。

### Step 4.5 内置步骤参数

合成树脂、自动秘境、自动首领讨伐、自动地脉花、领取每日奖励和领取尘歌壶奖励提供 `parameters`。看板编辑、计划接口和执行器共用每一步的已保存设置。

- `list_plan_templates.entries[].parameterSchema` 按字段名提供类型、取值范围和枚举值。比如 `craft_resin` 接受 `{"craftingBenchCountry":"璃月","minResinToKeep":35}`。尘歌壶的 `secretTreasureObjects` 是由日期和商品组成的字符串数组，空数组表示不购买。首领的树脂补充开关要求开启指定次数，关闭指定次数时按原生规则清空两个补充开关。
- 通过 `get_plan` 读取 `steps[].parameters`，再用 `save_plan` 提交有序步骤。每个 `parameters` 对象只需包含要改的字段。省略对象、传空对象或回存原值均保留设置。旧模板仍可回读，实际改动后只为该步骤保存快照。找不到可读取的旧设置时，计划仍可查看，步骤的结构化参数省略。
- 不支持的入口传参返回 `parameters_not_supported`，参数容器类型错误返回 `invalid_step_parameters`。未知字段返回 `unknown_step_parameter`，字段值错误返回 `invalid_step_parameter`。任一步骤检查失败时，原计划及修订号保留。首领已完成次数由运行记录维护。
- 秘境、首领、队伍和战斗策略名称在写入时按字符串保存。用于执行的有效字段及引用由深度静态预检核对。

### Step 4.5 深度静态预检

- `preflight_plan` 使用当前服务器时区的 04:00 游戏日边界，返回 `gameDay` 与实际校验星期排期的 `scheduleDay`。默认校验当前游戏日，提前编排时可传 `usePlanDay=true` 检查所选计划日。看板预检默认检查所选计划日，同时显示今日输入能否提交。检查范围为执行起点及其后已启用的步骤。
- 预检核对生效的秘境、首领、队伍匹配表达式、TXT 或 JSON 战斗策略，以及配置组引用。它检查 JS 清单声明、版本要求、入口和图片文件头，也读取路线控制文件合并后的点位及键鼠事件。地脉花当天未安排和首领累计次数已达上限时会提示运行跳过。在游戏内确认队伍是否匹配，仍依赖执行时的识别。
- `issues[]` 含 `severity`、`code`、`message`，有对应输入时还含 `stepId`、`displayName`、`parameter` 或 `assetRef`。静态错误返回 `plan_preflight_failed`，提交单计划及批次前会重新校验。出现无法加载的模板、配置组或主入口时，保留原有错误码及可用的步骤和路径信息。
- 提交时固定本次校验的游戏日和星期排期。在切号前、进入下一账号或启动下一步骤前发现游戏日变化时，终止剩余安排并返回 `game_day_changed`，即使批次设置了继续执行也会停止。已开始的步骤不强制中断。核对已完成的步骤后重新预检和提交剩余任务。
- `schedulePassed` 表示 `scheduleDay` 的静态检查是否通过。`canSubmitToday` 表示当前游戏日是否通过静态检查且外部启动已获授权。`canSubmit` 沿用两项均通过的口径。使用 `usePlanDay=true` 时，`success` 和 `issues` 反映所查排期，今日可提交状态以 `canSubmitToday` 为准。
- 窗口可用时 `window` 返回客户区尺寸和 `dpiScale`，最小化、分辨率异常等状态会给出提示。游戏关闭时窗口状态为 `not_available`，仍可检查静态输入。实际运行会再次核验游戏窗口与账号。
- 含战斗点位的路线会核对配置组生效的战斗策略。按游戏内队伍匹配时，`route_strategy_dynamic` 表示需在运行时确认。地脉花旧版花种会转换为当前名称，无法识别的生效花种会阻止提交。

### Step 4.5 本机资产与配置组

- `list_local_assets(kind, query?, offset?, limit?)` 按 `route`、`js` 或 `strategy` 查询当前安装的用户目录。搜索匹配相对引用或显示名称，结果按引用排序。每页默认 50 项，最多 100 项，有下一页时返回 `nextOffset`。
- 路线的 `assetRef` 是相对于 `User/AutoPathing` 的 JSON 路径，JS 脚本引用是 `User/JsScript` 下的项目文件夹名，战斗策略引用是相对于 `User/AutoFight` 的无扩展名路径。同名策略按原生规则优先使用 JSON。
- `create_script_group(name, projects, strategyRef?, guardian?)` 接收 1 至 100 个有序项目。每项包含 `kind`（`route` 或 `js`）、`assetRef` 和可选的 `repeatCount`（默认 1）。可选的 `strategyRef` 写入该组原生的地图追踪战斗设置。新建纯路线组可选 `guardian`，完整提供 `slot`（1–4）、`intervalSeconds`（正整数）、`hold` 和 `onStuck`（布尔值）。旧组默认不在步行脱困前尝试战技。
- 通过静态预检后，配置组才保存到 `User/ScriptGroup`，已打开的调度器同步加入新组。同名返回 `script_group_exists`。若创建请求超时，用 `list_plan_templates` 查询该组是否已保存。创建完成后可在调度器中编辑，也可用返回的 `entry` 通过独立的 `save_plan` 加入指定账号计划。

## 单账号核验与切换

- 玩家可在目标看板的「账号设置」录入游戏保存登录列表中的显示文字和已确认的 OCR 别名。MCP 可调用 `save_plan(uid, registerAccount=true, savedAccountText?, ocrAliases?)`，省略 `steps`。省略字段时保留现值，显示文字为空字符串时清除绑定，别名为空数组时清除别名。写入受 `AllowWrite` 控制。
- 显示文字和别名忽略空白、掩码星号与大小写后须在不同 UID 之间唯一。名册仅存 UID、备注、显示文字及别名。
- `verify_account(uid?, clientRequestId?)` 等待已运行的客户端进入主界面，再读取连续两次一致的 UID。省略 `uid` 时读取当前 UID，提供 `uid` 时比较期望值。运行记录的 `observedUid` 是实测值，目标不符返回 `uid_mismatch`。
- `switch_account(uid, clientRequestId?)` 共用上述主界面等待。当前及目标 UID 需已登记，目标需有保存登录显示文字。支持至少 1280×720 的 16:9 画面。切换前核验保留登录记录的单选状态，进入目标角色后继续连续两次读取 UID。
- 等待期间可以关闭已识别的普通菜单。加载和未知画面保持等待，超时返回 `main_ui_timeout`。进入切号流程后，认证界面、失焦或无法确认的画面会停止操作。
- 两个工具均返回运行编号，通过 `get_run` 查终态或 `stop_run` 停止。幂等键绑定操作与目标 UID。

## 计划切号与多账号批次

- `preflight_plan` 和 `submit_plan` 可传 `switchAccount=true`（看板中勾选「执行前可切号」）。预检确认目标账号已配置保存登录显示文字，提交时冻结身份匹配信息。切换成功后执行计划，每个启用步骤开始前仍重新核验 UID。默认使用当前账号。
- `submit_plan_batch(plans, continueOnError?, clientRequestId?)` 接受 2 至 10 个不同 UID。每项包含 `uid`、`expectedPlanRevision` 和可选的 `day`。全部计划在开跑前一起校验并冻结。当前 UID 在批次内时优先执行，其余按提交顺序执行。
- 默认遇到失败停止后续账号。`continueOnError=true` 时，仅在当前游戏主界面仍能确认一个已登记 UID 后继续。遇到认证要求、失焦、身份不符或截图器中断时停止批次。
- `get_run` 读取批次结果，`run.accounts` 含每个计划的修订号、执行顺序、实测 UID、分步状态和错误。已完成的账号保留终态，未开始的账号记为 `not_run`。看板及 `list_runs(planId)` 可查看该账号的结果，返回的运行号指向完整批次。使用 `stop_run` 按批次运行号停止。

## Step 4B 库存与声明式目标

- `get_inventory_snapshot(uid, names?, tabs?)` 读取当前有效快照，可按材料名和页签筛选。明确请求的材料没有可靠数量时返回 `unknown`，包括稀疏页签未输出的材料。响应同时提供上一份有效快照和最近一次残缺尝试（如有）。文本报告的页签种类计数只用于展示。
- `scan_inventory(uid, clientRequestId?)` 与看板「扫描背包」共用独立扫描入口。启动前请打开游戏并登录指定 UID。返回 `runId` 后使用 `get_run` 查看终态，使用 `stop_run` 取消，重试时可复用 `clientRequestId`。
- 独立扫描、账号计划及批次中的 BackpackScanner 使用受管归档。每次扫描前后均恢复主界面并复核 UID，按本次脚本项目的实际账户设置定位报告。报告在本轮刷新且时间吻合后才归档。内容哈希变化时仅对文件写入时间允许 100 毫秒偏差，报告内的扫描开始时间仍须与验号吻合。取消或没有新报告时，当前快照和最近一次尝试均保留。新报告残缺时只写入最近一次尝试。需在本机安装 BackpackScanner，安装包由玩家通过脚本仓库获取。
- `ingest_inventory_snapshot(runId, accountName?, reportPath?)` 允许手动导入本机报告。先运行 `verify_account` 或 `switch_account`，再扫描。接口核对主进程号和启动时间，仅接受本次启动最近一次成功的独立身份核验，并检查报告时间和文件写入时间。后续验号、切号、独立扫描、单账号计划或批次一经提交就使旧核验失效，即使首次验号失败或任务取消也不回退。收到 `stale_uid_verification` 后请重新验号并生成新报告。导入报告的账号归属依赖这次核验与实际手动操作，受管扫描提供扫描前后核验。
- 受管扫描按实际执行的清单记录脚本版本，无法确定版本（含手动导入）时用 `unknown`。校验统计、页签、物品唯一性和明细完整性，允许稀疏页签。BackpackScanner 1.2.0 对成功读出的零原石、零摩拉也计入发现数。快照缺少页签状态或统计时按待核验处理，同一来源的完整报告可修复。脚本执行、归属复核和有效归档均成功后才登记完成。当前库存无效时按待核验处理，上一份库存或最近尝试损坏时仍返回正常当前库存，`storageWarnings` 单独说明读取异常。
- `get_goals(uid)` 返回 `goals`（含 `goalRevision`、`reserves`、`characters`、`weapons`）、库存扫描时间及逐项三态对账。`save_goals(uid, expectedGoalRevision, reserves, characters, weapons?)` 按修订号保存。省略 `weapons` 会保留现有武器卡，提供数组则替换完整武器清单。版本冲突返回 `goal_revision_conflict`。
- 储备用 `{name,target}` 表示至少持有量。角色卡的 `trainingTarget` 用 `level`、`normalAttack`、`elementalSkill`、`elementalBurst` 保存玩家目标。武器卡用 `{id,name,targetLevel,archived,groups,needsMaterialReview?}` 保存，其中新卡的 `targetLevel` 必填。目标等级须为正整数。角色和武器卡均可先保存目标等级与空 `groups`。
- 玩家变更目标后，`needsMaterialReview=true` 表示材料需重新核算，对应的 `characterBalances` 或 `weaponBalances` 中该卡的 `materials` 为空。AI 应保留卡片的 `trainingTarget` 或 `targetLevel`，核算后保存新的 `groups` 与 `needsMaterialReview=false`。每组为 `{name,materials}`，`required` 表示从当前练度到目标还需消耗的总量，未扣库存。`target` 和 `required` 均须显式传非负 JSON 整数。材料项可附 `note`、`noteScannedAt`、`actionKind`、`linkedEntryRef` 及 `linkedStepId`。
- 看板的角色卡和武器卡可展开只读材料明细，按组显示持有、需求与缺口。目标变更后仍可查已知持有量，需求和缺口需等 AI 更新。长期储备小卡会随目标数量更新缺口。祝圣精华和祝圣油膏共用一张圣遗物经验卡，分别对账。智识之冕属于手动获取的养成材料，长期储备界面不显示这一项，旧记录及其他自定义储备仍可由 MCP 维护。
- 外部 AI 或玩家负责展开配方、统筹共享材料和安排日期。看板从现有日计划汇总按服务器游戏日计算的本周剩余安排。

### 独立任务中的账号管理和数据扫描

- 「独立任务」顶部依次为「账号管理」和「数据扫描」。账号管理提供核验当前账号与切换已登记账号。数据扫描下的「背包扫描」读取当前已核验账号或所选账号的有效库存。页面显示最近核验结果，用户手动切号后可再次核验。
- 「切换后扫描」在同一运行中先切换并核验目标 UID，再调用受管库存扫描。两个阶段共用一个 `runId`、同一任务锁和取消入口。直接扫描也保留扫描前后的 UID 核验。两种操作都可在同一处查看任务状态和最近运行。
- 新增的两个「脚本仓库」入口直接复用 BetterGI 分类浏览页。右上角通用入口打开仓库，背包扫描行尝试定位到 JavaScript 脚本里的 BackpackScanner，并提供「打开目录」。已有仓库设置窗口的「打开仓库」也使用相同的浏览启动逻辑。
- 首次缺少索引时，按当前配置渠道同步。新缓存与仓库 WebView2 配置保存在当前 Windows 用户的本地应用数据目录中，按安装路径隔离，已有安装目录仓库可继续读取。窗口显示初始化或导航失败信息，关闭后释放 WebView2。看板与现有 MCP 工具仍共用同一库存和账号执行服务。

## 设置接管第一批（主配置全量读写与修改记录）

- **覆盖范围**：覆盖主配置 `User/config.json`（`AllConfig` 全部 695 个叶子设置：663 个可写非密钥、20 个密钥、12 个只读）。设置目录在运行时从 `ConfigService.JsonOptions` 的 `JsonTypeInfo` 枚举，并合并离线生成器 `tools/generate-settings-catalog.cs` 产出的嵌入资源 `BetterGI.SettingsCatalog.json`（界面标签、所属页面与源码注释）。
- **新增 4 项 IPC 操作 / MCP 工具**（总计 35 项 MCP 工具）：
  - `agent.listSettings` / `list_settings(query?, page?, section?, offset=0, limit=50)`：按关键词（空格分词全命中）、页面或配置节前缀分页检索目录与当前值，同时返回 `notCovered` 明确说明未覆盖项。
  - `agent.getSettings` / `get_settings(keys)`：批量读取多个键的当前值与最新 `revision`，不存在的键列在 `unknown`。
  - `agent.setSettings` / `set_settings(changes, expectedRevision, dryRun=false)`：在 UI 线程校验并原子落盘后更新活动配置对象，使界面实时同步；反序列化及重序列化校验失败时整批拒绝不落盘；`dryRun=true` 仅做预演对比。
  - `agent.listSettingChanges` / `list_setting_changes(limit=20)`：只读查看修改记录（时间倒序，密钥已打码）。撤销操作仅限玩家在软件「管理中心 → AI 修改记录」页面执行。
- **旧单键工具兼容**：`get_setting` / `set_setting` 已接入同一设置引擎，支持任意主配置键与任意 JSON 值（包括枚举名称或数值、字符串、对象与数组），保持原有响应字段与 `revision_conflict` / `save_failed` 返回语义不变。
- **安全边界策略**（集中定义于 `AgentSettingsPolicy`）：
  - `readOnly`：`agentAccessConfig.*`、`configRevision` 及所有无 setter 字段，写入返回 `setting_forbidden`。
  - `secret`：Token、Secret、Password、ApiKey、SendKey、DeviceKeys、Ciphertext、Cookie、WebhookUrl、WebhookEndpoint 等非布尔/非数字字段（如 `notificationConfig.telegramBotToken`、`otherConfig.miyousheConfig.cookie`、`autoComboBuildConfig.apiKey`）。读取只返回 `{ "isSet": true|false }`，修改记录打码为 `"***"` 且不可撤销。
  - `highRisk`：`genshinStartConfig`、`hardwareAccelerationConfig`（同时 `restartRequired=true`）、`devConfig`、`childSessionConfig`、`hotKeyConfig`、`keyBindingsConfig`。允许 AI 直接修改，但标记为高风险并记录以供一键撤销。
- **错误码**：`unknown_setting`、`setting_forbidden`、`invalid_value`、`invalid_revision`、`invalid_argument`、`revision_conflict`、`save_failed`、`agent_write_denied`、`agent_disabled_by_user`、`not_ready`、`install_root_mismatch`、`ui_timeout`。
- **修改记录与撤销**：每次成功写入或撤销均追加至 `User/ManagementCenter/settings-changes.jsonl`（每行一条 JSON，含 `id`、`time`、`source`=`agent|player_undo`、`revisionBefore`、`revisionAfter`、`undoOf?`、`changes[]`）。读取时跳过损坏行并在管理中心提示。撤销时逐键比对当前值与记录里的 `after`，仅恢复未被后续编辑覆盖的可撤销项，跳过密钥项与已被覆盖项，并追加一条 `player_undo` 记录。
- **本批未覆盖**（`list_settings.notCovered`）：一条龙多套配置（`User/OneDragon`）、配置组（`User/ScriptGroup`）及组内项目设置、JS 脚本自带设置、战斗策略文件。

## Windows 启动授权

任何本地固定磁盘上满足父目录安全要求（祖先链无重解析点、所有者受信任、无非管理员删除子目录权限，且不在个人/临时/源码构建目录中）的安装版均可在「连接 AI」提供「开启免 UAC 启动」和「撤销授权」。在安装目录以管理员身份打开软件并确认开启时，软件会主动将安装根目录与受控程序文件（含生成的「BetterGI.Modular（免 UAC 启动）」快捷方式）的 NTFS 所有者归位为 `BUILTIN\Administrators` 并收紧继承写权限，再注册与当前 Windows 用户 SID 及安装路径绑定的按需提权启动任务。软件完全退出后，可用该快捷方式、随包 MCP 的 `start_app`（仅唤醒本体）或 `start_game`（唤醒后启动原神与截图器）直接启动。

启动授权只绑定当前 Windows 用户与所注册的安装位置；若换目录重装导致任务路径不一致，「连接 AI」页仍保持「撤销授权」可用，亦可使用无界面参数 `BetterGI.exe --revoke-startup-auth` 清理授权任务与匹配快捷方式。状态查询始终只读。唤醒触发前会复核祖先目录与核心可执行/配置路径权限（跳过高速缓存与日志子目录）。卸载前建议先在「连接 AI」撤销授权或通过 `--revoke-startup-auth` 清理。

在桌面/源码开发目录运行时，不能注册免 UAC 授权，可从已经打开的 BetterGI 使用 `start_game`。更换随包桥接后，已有 AI 客户端需要重连或重启才能读到新工具。

## 6. 分发包清单（`Automation/manifest.json`）

由 `tools/publish-dist.ps1` 生成，字段：

| 字段 | 用途 |
| --- | --- |
| `channel` / `appName` / `mcpServerName` / `apiVersion` | 用于确认分发包属于哪个渠道、哪个 MCP 服务 |
| `commit` / `dirty` | `dirty=true` 表示由未提交工作区构建，不能当作可复现发布件 |
| `builtAt` | 打包时间（本地时区 ISO 8601） |
| `mainExecutable` / `mainExecutableSha256` | 主程序路径与其 SHA-256 |
| `mcpBridge` / `mcpBridgeSha256` | 随包桥接路径与其 SHA-256 |
| `dispatchSkill` | 随包技能入口 |

两个 SHA-256 用于核对"手上这份 exe 是否就是清单记录的那一份"；`dirty` 与 `commit` 用于追溯源码版本。
