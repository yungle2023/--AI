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
   - 桥接工程目标框架为 `net8.0`（控制台 `Exe`、`asInvoker` 普通权限、`SelfContained=false`、`PublishSingleFile=true`），与主程序共用本机已有的 `.NET 8 Desktop Runtime`，不引入 Node.js 或 `Microsoft.AspNetCore.App`。
   - 自身路径通过 `Environment.ProcessPath` 解析；部署在 `<InstallRoot>\Automation\BetterGI.McpBridge.exe` 时，其父目录即为 `<InstallRoot>`。
   - 即使 `BetterGI.exe` 未启动，桥接仍能完成 MCP 握手并向客户端准确返回三态结果（`running` / `installed_not_running` / `not_installed`）。
2. **`BetterGI.McpBridge.exe` ↔ `BetterGI.exe`（Windows 命名管道 IPC v2）**
   - 双方共用无 UI 依赖的 `BetterGI.Instance.Contracts` 程序集，统一帧头、JSON 信封与强类型 DTO。
   - **桥接绝不解释业务规则**：所有参数校验、配置版本比对、生效安排计算与运行管理均在 `BetterGI.exe` 进程内执行。
   - 服务端仅在 `Primary` 主实例且请求方位于**同一 Windows Session** 时响应 `agent.*` 操作。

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
