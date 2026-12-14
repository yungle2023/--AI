# 连接本机 AI 客户端

进入 BetterGI 模块化新版的「连接 AI」，选择使用的客户端。先检查是否已有 `bettergi_modular`。服务使用本机 Windows 的 stdio，命令是页面给出的 `Automation\BetterGI.McpBridge.exe` 完整路径，参数为空。只收 HTTP 地址的云端、远端网关或隔离的 Linux 环境不能直接启动这个程序。

选择客户端只改变页面选项。点击「一键写入客户端」才会更新文件，已有文件首次写入前保留同名 `.bak`。手动接入时只合并对应服务。不要把整个文件替换为示例。完成后刷新或重启客户端，检查服务是否启用，并在使用的会话里授权相应工具。

## 客户端与入口

| 应用 | 页面提供 | 使用要点 |
| --- | --- | --- |
| 豆包电脑端 | STDIO 表单 | 在本地电脑工作会话检查自定义连接器。按[桌面端实操记录](https://zhimayuandi.com/blog/doubao-custom-mcp-connectors/)核对入口，具体版本待实测。命令框粘贴原始路径，不加 JSON 转义。 |
| [腾讯 WorkBuddy](https://www.workbuddy.cn/docs/workbuddy/From-Beginner-to-Expert-Guide/Function-Description/Connector) | JSON 或命令路径 | 先检查自定义连接器是否支持本地 MCP。只收单项时使用服务名和命令字段。未假定与 CodeBuddy 共用文件。 |
| [DeepSeek Harness](https://github.com/deepseek-ai/deepseek-harness/blob/master/docs/subsystems/mcp.md) | 写入桌面端补丁 | 检查 desktop 配置，重启后用新对话。游戏日常插件单独管理。使用 DeepSeek 模型的其他客户端按实际宿主接入。 |
| [OpenClaw（小龙虾）](https://docs.openclaw.ai/tools/mcp) | PowerShell 注册与探测 | 适用于有 mcp 子命令的 Windows 本机网关。探测成功后还要核对当前智能体的工具权限。 |
| [Claude Desktop](https://py.sdk.modelcontextprotocol.io/get-started/real-host/) | 写入桌面端 JSON | 核对当前用户的 Claude 配置目录，完全退出后重新打开。 |
| [Claude Code](https://code.claude.com/docs/en/mcp) | PowerShell 用户级注册 | 在使用 Claude Code 的 Windows 账户下运行，用 `/mcp` 查看服务。 |
| [OpenAI Codex](https://developers.openai.com/codex/mcp/) | 写入用户级 TOML | 桌面端和 CLI 核对实际使用的 CODEX_HOME，默认目录为 ~/.codex。检查项目是否另有同名项。 |
| [Google Antigravity](https://antigravity.google/docs/ide/mcp) | 两个可写入口 | 管理页指向 ~/.gemini/config 时选全局。仅在仍使用 ~/.gemini/antigravity 时选旧版。保留原选项 ID，不自动迁移。 |
| [Hermes Agent](https://hermes-agent.nousresearch.com/docs/user-guide/features/mcp) | YAML 子项 | 核对当前 profile 的 config.yaml。优先提示 HERMES_HOME，已有 mcp_servers 时避免重复创建。 |
| Cursor | 写入用户级 JSON | 保留 ~/.cursor/mcp.json 入口。 |
| 其他本地客户端 | 通用 JSON | 需支持 mcpServers 或单独填写 STDIO 命令。 |

## 技能与版本

「导出技能 ZIP」生成一个 [bettergi-dispatch 入口](../../../BetterGenshinImpact/Automation/client-skill/bettergi-dispatch/SKILL.md)，不包含用户配置或完整操作手册。支持技能导入的客户端可以导入 ZIP，或将解压后的同名文件夹放到客户端实际使用的 skills 目录。请保留自定义技能，避免同名重复安装。参见 [OpenClaw](https://docs.openclaw.ai/tools/skills)、[Antigravity](https://antigravity.google/docs/skills/) 和 [Hermes](https://hermes-agent.nousresearch.com/docs/user-guide/features/skills) 的技能目录说明。

客户端仍须启用本地 MCP。入口通过 `read_guide` 按需读取当前版本的[完整指引](../../../BetterGenshinImpact/Automation/skills/bettergi-dispatch/SKILL.md)。更新主题内容后刷新会话即可。没有技能导入功能时也能用接手指令。旧版缺少 read_guide 时先核对连接目录，再更新或刷新工具。Skill 属于操作指引，不能替代本体授权和预检。

## 分三步验收

1. **配置**。核对命令路径、运行用户与客户端开关。命令指向正确只证明配置存在。
2. **本机自检**。测试会临时启动随包桥接，检查实例、实时能力和 read_guide 返回的入口内容。它不访问客户端的会话。
3. **原生工具**。复制接手指令到已启用该连接器的新会话。应看到来自该服务的 get_instance、read_guide(index)、read_guide(routes) 原生调用。渠道为 modular，安装目录匹配。配置组启用独立行走配置时，生存位留空不能假定继承全局。只有文字回答、命令行输出或独立桥接进程不能通过此项。验收不启动游戏，不更改设置，不提交任务。

若第 2 步通过而第 3 步失败，检查客户端连接器是否已保存、是否选入本次会话、工具权限与缓存。若工具可用但 AI 没有主动查指南，另查技能导入、触发和会话指令。分别记录结果，避免把一种客户端的表现推断到其他客户端。
