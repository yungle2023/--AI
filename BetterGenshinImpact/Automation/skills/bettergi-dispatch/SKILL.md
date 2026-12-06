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
   - `"installed_not_running"`：说明本机已在 `installRoot` 安装模块化新版，但软件尚未启动。用户要求启动游戏时，可调用 `start_game` 使用玩家已开启的免 UAC 启动授权。查询状态时无需启动软件。
   - `"not_installed"`：说明桥接所在目录的上级未找到完整的 `BetterGI.exe`，提示用户检查安装目录是否完整。
3. 所有配置与任务规则均由 BetterGI 本体维护。按工具返回的实例状态判断连接情况，通过设置工具读取最新配置。

若连接版本报告 `allowExecute=false`，或启动返回 `agent_execute_denied`，告知玩家新启动已关闭。已受理任务继续，外部接入启用时仍可按原 `runId` 查询或停止。收到 `agent_disabled_by_user` 后，玩家可在本机查看或停止已有运行。以当前版本公布的工具为准。若返回 `allowWrite=false` 或 `agent_write_denied`，玩家仍可在本机编辑。

## 读取和修改设置

- `get_setting` 可读取 `autoPickConfig.enabled`（自动拾取）和 `autoSkipConfig.enabled`（自动剧情）。它返回当前值和 `currentRevision`。
- 当用户要求修改时，向 `set_setting` 传入该键、JSON 布尔值 `value`，并将 `get_setting` 返回的 `currentRevision` 作为 `expectedRevision`。收到 `saved=true` 时，可以确认设置已保存。
- 收到 `revision_conflict`、`save_failed` 或通信超时时，重新读取实际值后再决定如何处理。

## 投递、查询和停止独立任务

玩家请求启动原神时调用 `start_game`。BetterGI 完全退出时，该工具使用玩家在「连接 AI」开启的免 UAC 启动授权，等待当前安装的主实例就绪后再投递运行。收到 `startup_not_authorized` 时，提示玩家在正式安装版开启授权或手动启动 BetterGI。用返回的 `runId` 查询是否已打开游戏并启动截图器。

1. **查看可运行任务**：先通过 `list_capabilities` 查看 `runnableTasks`（或 `soloTasks` 中 `runnable: true` 的条目），并确认 `get_instance` 返回 `ready: true` 且 `busy: false`。
2. **异步启动任务（`submit_run`）**：传入 `taskId`，建议同时传入最近读取到的 `configRevision` 作为 `expectedRevision`，以及唯一 `clientRequestId`（便于超时重试防重复启动）。成功后立即收到 `run.runId` 与 `state: "running"`。
3. **跟踪状态与结果（`get_run`）**：任务在 BetterGI 本地独立执行，关闭当前对话不会中断它。需要查看进度或最终结果时调用 `get_run(runId)`，终态为 `succeeded`、`cancelled` 或 `failed`（失败时检查 `run.errorCode` 与 `run.message`，如 `game_not_running`、`invalid_task_config`）。
4. **停止任务（`stop_run`）**：当用户要求停止某次运行时调用 `stop_run(runId)`，确认状态进入 `stopping` / `cancelled`。

## 编排和执行账号计划

1. 用 `list_plan_templates` 查询已登记 UID、模板与本体入口目录。手工编排使用目录中的 `driverType` 和 `entryRef`。邮件和本地配置组支持无模板编排，领取尘歌壶奖励要求模板。
2. 用 `get_plan` 读取计划及 `planRevision`。用 `import_plan` 单向导入模板，或用 `save_plan` 保存整份有序列表。首次保存带 `expectedPlanRevision=0`，后续带读回的修订号，并保留已有步骤 ID。参数来源可读，步骤参数覆盖暂未接通。
3. 用 `preflight_plan` 检查资产和权限。按玩家要求用 `submit_plan` 提交指定版本，然后用 `get_run` 和 `stop_run` 按运行号查询或停止。换会话后用 `list_runs(planId)` 找回记录。
4. 检查每一步的状态和详情。当详情写着「领取结果未核验」时，报告流程完成，保留游戏内收益待核对。启动受游戏主界面连续两帧 UID 核验约束。预检可离线完成。
