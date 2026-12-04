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
   - `"installed_not_running"`：说明本机已在 `installRoot` 安装模块化新版，但软件尚未启动。明确告知用户安装目录并提示先启动 `BetterGI.exe`。
   - `"not_installed"`：说明桥接所在目录的上级未找到完整的 `BetterGI.exe`，提示用户检查安装目录是否完整。
3. 所有配置与任务规则均由 BetterGI 本体维护。按工具返回的实例状态判断连接情况，通过设置工具读取最新配置。

## 读取和修改设置

- `get_setting` 可读取 `autoPickConfig.enabled`（自动拾取）和 `autoSkipConfig.enabled`（自动剧情）。它返回当前值和 `currentRevision`。
- 当用户要求修改时，向 `set_setting` 传入该键、JSON 布尔值 `value`，并将 `get_setting` 返回的 `currentRevision` 作为 `expectedRevision`。收到 `saved=true` 时，可以确认设置已保存。
- 收到 `revision_conflict`、`save_failed` 或通信超时时，重新读取实际值后再决定如何处理。

## 投递、查询和停止独立任务

1. **查看可运行任务**：先通过 `list_capabilities` 查看 `runnableTasks`（或 `soloTasks` 中 `runnable: true` 的条目），并确认 `get_instance` 返回 `ready: true` 且 `busy: false`。
2. **异步启动任务（`submit_run`）**：传入 `taskId`，建议同时传入最近读取到的 `configRevision` 作为 `expectedRevision`，以及唯一 `clientRequestId`（便于超时重试防重复启动）。成功后立即收到 `run.runId` 与 `state: "running"`。
3. **跟踪状态与结果（`get_run`）**：任务在 BetterGI 本地独立执行，关闭当前对话不会中断它。需要查看进度或最终结果时调用 `get_run(runId)`，终态为 `succeeded`、`cancelled` 或 `failed`（失败时检查 `run.errorCode` 与 `run.message`，如 `game_not_running`、`invalid_task_config`）。
4. **停止任务（`stop_run`）**：当用户要求停止某次运行时调用 `stop_run(runId)`，确认状态进入 `stopping` / `cancelled`。
