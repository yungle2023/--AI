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

## 读取和修改设置

- `get_setting` 可读取 `autoPickConfig.enabled`（自动拾取）和 `autoSkipConfig.enabled`（自动剧情）。它返回当前值和 `currentRevision`。
- 当用户要求修改时，向 `set_setting` 传入该键、JSON 布尔值 `value`，并将 `get_setting` 返回的 `currentRevision` 作为 `expectedRevision`。收到 `saved=true` 时，可以确认设置已保存。
- 收到 `revision_conflict`、`save_failed` 或通信超时时，重新读取实际值后再决定如何处理。
