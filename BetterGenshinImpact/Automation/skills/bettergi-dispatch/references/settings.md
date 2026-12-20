# 哪份设置生效

先定位本次入口，再选择参数。沿用次序为本次明确要求、该账号已确认且适用的配置、同入口已验证方案、当前默认值。默认值不能扩大账号、消费和执行范围。

| 入口 | 核查点 |
|---|---|
| 独立任务 | 使用软件中该任务已保存的设置。确认目标、次数、策略和有效期 |
| 看板计划 | `get_plan` 看保存版本、启用状态、步骤参数与执行起点。用 `list_plan_templates` 查参数定义。已有运行保留提交时的设置 |
| 调度器地图追踪 | `inspect_task(groupName)`。`source=group` 时按组内值。生存位留空也不继承全局。`runtime_conditions` 需现场识别队伍后才能确定角色 |
| 拾取 | `globalAutoPick` 是全局开关。`addsAutoPick` 表示原生路线项目是否主动添加拾取触发器。它无法证明每个点都能捡到 |
| JS | 检查实际脚本版本、项目参数和是否使用账号私有数据。组名相同无法证明参数相同。跨脚本按消耗种类和数量核对，不照搬数字编码 |

设置保存后回读。玩家同时编辑时先重读合并，不覆盖他人改动。缺少工具时给出最短界面路径。

## 读取和修改主配置设置（`User/config.json`）

修改主配置遵循三步流程：

1. **搜索目录**：调用 `list_settings(query?, page?, section?, offset?, limit?)` 查找准确键名、类型、枚举可选值、默认值、策略标记（`writable` / `readOnly` / `secret`）与高风险/重启提示。
2. **读取当前值与修订号**：调用 `get_settings(keys)` 一次读取目标键的当前值和最新 `revision`（单键旧工具 `get_setting` 仍兼容保留，支持任意主配置键）。
3. **批量写入**：调用 `set_settings(changes, expectedRevision, dryRun?)`。全部校验通过才原子落盘并同步界面；不确定改动影响时先传 `dryRun=true` 预演对比。预演与提交都会返回受互斥规则影响的联动项，互斥值同时置为冲突态时整批拒绝。单键旧工具 `set_setting` 也已接入同一引擎，支持任意 JSON 值。

安全与权限规则：

- **禁止修改**：`agentAccessConfig.*`（AI 自身权限开关）、`configRevision` 及旧迁移只读字段均为只读，AI 写入会返回 `setting_forbidden`，必须引导玩家在软件「连接 AI」界面手动修改。
- **密钥只写不读**：Token、Webhook、密码、Cookie、ApiKey 等 `secret` 字段读取时只返回 `{ "isSet": true|false }`，不返回明文；写入后修改记录中也会打码为 `"***"` 且不可通过记录撤销。
- **高风险项与撤销**：游戏启动、硬件加速、热键、按键绑定、开发选项、子会话标记为 `highRisk=true`（硬件加速同时 `restartRequired=true`）。允许直接修改，但会写入 `User/settings-changes.jsonl`，玩家可在「连接 AI → AI 设置修改记录」查看或一键撤销；修改后应提醒玩家可在此处查看或撤销（需重启项同时提醒重启）。
- **只读查记录**：`list_setting_changes(limit?)` 可查看已打码的修改历史；撤销动作只允许玩家在软件界面操作。
- **并发冲突**：收到 `revision_conflict`、`save_failed` 或通信超时时，重新读取实际值与修订号后再决定如何处理。

## 一条龙与账号计划生效参数只读预览

- `inspect_one_dragon()` 无参列出本机多套一条龙配置目录；传 `templateName` 只读预览该模板的起点、步骤顺序、启停、参数及结束动作；传 `uid`（可选 `day`、`usePlanDay`）预览账号计划下次提交时实际采用的排期、步骤参数来源与预检问题。不会导入、保存或启动任务。

以下独立配置文件当前**未纳入** `list_settings` / `set_settings` 通用写接口（详见 `list_settings` 返回的 `notCovered`）：
- 一条龙多套配置（`User/OneDragon`，只读预览请用 `inspect_one_dragon`）
- 配置组（`User/ScriptGroup`）及组内项目设置（新建/检查可先用 `create_script_group` / `inspect_task`）
- JS 脚本自带设置
- 战斗策略文件（查找可用 `list_local_assets`）

遇到上述未覆盖项的修改请求时，不要猜测键名，直接说明范围并给出最短界面路径。
