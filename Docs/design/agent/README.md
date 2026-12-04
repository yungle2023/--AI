# BetterGI 模块化新版 · AI 接入契约（P0/P1）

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
   - 桥接工程目标框架为 `net8.0`（控制台 `Exe`、`asInvoker` 普通权限、`SelfContained=false`、`PublishSingleFile=true`、`DebugType=embedded`），与主程序共用本机已有的 `.NET 8 Desktop Runtime`，不引入 Node.js 或 `Microsoft.AspNetCore.App`（单文件产物实测约 6.2 MB，无独立 `.pdb` 文件）。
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

### 已实现操作
- `agent.hello`：返回渠道标识、安装目录、用户目录、产品版本、PID、Session、管道名、启动时间、`apiVersion`、`ready`、`busy`、`configRevision` 及支持的操作列表（MCP 工具：`get_instance`）。
- `agent.capabilities`：动态从程序集 `ISoloTask`、`ITaskTrigger` 与 `AllConfig` 配置节生成能力清单，并标注当前允许投递的白名单独立任务（`runnable=true` / `runnableTasks`，MCP 工具：`list_capabilities`）。
- `agent.getSetting` / `agent.setSetting`：分别通过 MCP 工具 `get_setting` 和 `set_setting` 提供白名单可逆设置读写。
- `agent.submitRun` / `agent.getRun` / `agent.stopRun`：分别通过 MCP 工具 `submit_run`、`get_run` 和 `stop_run` 提供会话解耦的任务投递、运行状态/历史查询与精确取消。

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
