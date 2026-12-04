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

### P1 已实现操作
- `agent.hello`：返回渠道标识、安装目录、用户目录、产品版本、PID、Session、管道名、启动时间、`apiVersion`、`ready`、`busy`、`configRevision` 及支持的操作列表。
- `agent.capabilities`：动态从程序集 `ISoloTask`、`ITaskTrigger` 与 `AllConfig` 配置节生成能力清单（不手写硬编码列表）。

### 后续阶段预留操作
- `agent.getSetting` / `agent.setSetting`（携带持久化 `expectedRevision` 做并发 CAS 校验）
- `agent.submitRun` / `agent.getRun` / `agent.stopRun`

## 4. `configRevision` 语义

- `agent.hello` 返回最近一次成功捕获的内存快照修订号。尚未捕获的编辑没有进入该快照。快照生成后、写盘成功前，磁盘仍可能是更早的版本。重启从最近一次成功写入 `User/config.json` 的修订号恢复。
- 变更通知只登记保存请求。显式保存、防抖和退出保存从同一次捕获取得正文和修订号。相邻快照正文相同，修订号保持原值。正文变化时修订号推进一次。同一个防抖窗口内的多次编辑可能进入同一份快照。未触发通知的编辑可通过显式保存进入快照。
- 后续 `agent.getSetting` 应从同一份配置快照返回设置值和版本。实现 `agent.setSetting` 时，应在软件内与玩家编辑共用的同步路径上捕获当前设置、核对 `expectedRevision`、应用并保存修改。状态查询中的版本只描述最近捕获的快照，设置写入时仍须核对当前内容。

## 5. 分发包清单（`Automation/manifest.json`）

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
