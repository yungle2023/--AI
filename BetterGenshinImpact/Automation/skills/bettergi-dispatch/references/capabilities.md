# 选择工具

按本次工具目录和 `list_capabilities` 返回的实际能力选择。主程序离线时仅桥接本地查询可用，`start_app` 和 `start_game` 还需要本机启动授权。

| 需求 | 优先入口 | 边界 |
|---|---|---|
| 方法、版本、能力 | `read_guide`、`get_instance`、`list_capabilities` | 有服务登记仍需检查主程序状态 |
| 检查执行环境 | `inspect_task`，指定 `groupName` 可查已保存组 | 不读实时画面、队伍、UID 或掉落，不替代计划预检 |
| 查或修改设置 | `get_setting`、`set_setting` | 只开放自动拾取、自动剧情开关。计划步骤另查 `parameterSchema` |
| 独立任务 | `submit_run`，仅用可运行任务标识 | 不带 UID，不传自创参数 |
| 模板和计划 | `list_plan_templates`、`get_plan`、`import_plan`、`save_plan`、`preflight_plan` | 导入会保存。预检不会执行 |
| 执行计划 | `submit_plan`、`submit_plan_batch` | 从实际起点执行后续启用步骤，不能临时点跑其中一项 |
| 验号和切换 | `verify_account`、`switch_account` | 会操作游戏，查看存档不必验号 |
| 本地资产 | `list_local_assets`、`create_script_group` | 可创建新组。已有组在界面编辑。无一键联网下载工具 |
| 库存与目标 | `get_inventory_snapshot`、`get_goals`、`save_goals`、`scan_inventory`、`ingest_inventory_snapshot` | 查询历史与发起扫描分开，目标不触发刷取 |
| 查询与停止 | `get_run`、`list_runs`、`stop_run` | 只停止已确认的运行号。无通用强制续跑或关闭窗口工具 |

`read_guide` 属于桥接本地能力。体检和新建组的 `guardian` 参数需核对客户端工具定义，不能只看软件版本号。

## 投递、查询和停止独立任务

玩家仅需唤醒软件查看设置或编排计划时，可调用 `start_app`（不拉起原神、不占用运行槽位，且即使 `allowExecute=false` 也可用）。玩家请求启动原神时调用 `start_game`：BetterGI 完全退出时会通过免 UAC 启动授权唤醒当前安装的主实例后再投递「启动原神与截图器」并立即返回 `runId`。若紧接着需要执行 `submit_plan` 或 `submit_run`，**先用 `get_run(runId)` 确认 `start_game` 成功并释放运行槽位**；账号计划在步骤前核验计划 UID。独立任务按各自的界面前提执行，submit_run 不接收目标 UID。收到 `startup_not_authorized` 时，提示玩家在受保护安装目录的「连接 AI」页开启授权或手动启动 BetterGI。

1. **查看可运行任务**：先通过 `list_capabilities` 查看 `runnableTasks`（或 `soloTasks` 中 `runnable: true` 的条目），并确认 `get_instance` 返回 `ready: true` 且 `busy: false`。
2. **异步启动任务（`submit_run`）**：传入 `taskId`，建议同时传入最近读取到的 `configRevision` 作为 `expectedRevision`，以及唯一 `clientRequestId`（便于超时重试防重复启动）。成功后立即收到 `run.runId` 与 `state: "running"`。
3. **跟踪状态与结果（`get_run`）**：任务在 BetterGI 本地独立执行，关闭当前对话不会中断它。需要查看进度或最终结果时调用 `get_run(runId)`，终态为 `succeeded`、`cancelled` 或 `failed`（失败时检查 `run.errorCode` 与 `run.message`，如 `game_not_running`、`invalid_task_config`）。
4. **停止任务（`stop_run`）**：当用户要求停止某次运行时调用 `stop_run(runId)`，确认状态进入 `stopping` / `cancelled`。
