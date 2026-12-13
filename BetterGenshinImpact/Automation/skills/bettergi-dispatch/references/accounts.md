# 账号识别与多号任务

用 `list_plan_templates` 读取登记账号。“大号”“当前号”须有明确绑定，不从历史顺序、角色或库存目录猜 UID。查目标和库存使用已确认的完整 UID，分享报告时尽量使用别名。

`verify_account` 会尝试恢复主界面。玩家在七圣召唤、战斗或其他不可离开场景时不要发起。`switch_account` 需要看板保存的游戏登录列表显示文字。两者按运行号查看 `observedUid`，失败或不匹配时停止后续写入。

单账号仅在玩家要求切换时打开 `switchAccount`。多号用 `submit_plan_batch`，每项保留自己的日期和版本。主程序负责逐号核验，避免 AI 在开始前来回试切。部分失败先查 `accounts`，不要重跑整批。

按玩家要求在执行单账号计划前切号时，给 `preflight_plan` 和 `submit_plan` 传入 `switchAccount=true`。运行多号时，先读取各计划版本，再调用 `submit_plan_batch`，为每个账号提供 `uid`、`expectedPlanRevision` 和所选 `day`。通过 `get_run` 核对批次及 `accounts` 中每个账号的结果。
