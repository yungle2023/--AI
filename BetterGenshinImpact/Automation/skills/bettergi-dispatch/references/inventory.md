# 库存、养成与缺口

先确认查询的 UID、材料和扫描时间。只查指定材料。标出有效、历史、缺页、未知等情况。只有有效覆盖才计算缺口。食物页等识别残缺时保留旧库存并注明时间，除非明确要求，不自动重扫。

同一 UID 的多个目标共用库存，一份库存只扣一次。计划采集量、拾取交互和背包变化分别记载。比较增量要核对同号、同材料、前后两个有效快照，并考虑期间合成和消费。

库存优先读取 `get_inventory_snapshot(uid, names?, tabs?)`，只查询本轮所需材料。库存待核验且玩家要求刷新时，可用 `scan_inventory(uid, clientRequestId?)` 扫描已登录的指定账号，经前后验号自动归档。用 `get_run` 核对完成后再读库存，用 `stop_run` 按运行号取消。看板扫描和含 BackpackScanner 的计划也可自动归档。手动导入时，先完成成功的 `verify_account` 或 `switch_account`，随后扫描，再使用该 runId 调 `ingest_inventory_snapshot`。`accountName` 只定位脚本报告目录。手动导入依赖玩家保持当前账号。主程序重启，或提交新的验号、切号、扫描、单账号计划或批次后，旧验号编号失效，即使新任务失败或取消也需重新核验。若出现 `stale_uid_verification`，应重新验号并生成新报告。遇到 `storageWarnings` 时说明受影响的文件。没有有效快照时，使用 `attempt` 与 `previous` 仅供说明。

养成目标先使用 `get_goals(uid)` 读取 `goalRevision`、`characters` 中的 `trainingTarget` 和 `weapons` 中的 `targetLevel`。`needsMaterialReview=true` 表示材料需重新核算。确认当前练度，再按目标和可信资料展开配方，`required` 传还需消耗的总量，长期储备的 `target` 传期望的保有量。按 UID 统筹角色、武器和储备的共享用量。用 `save_goals` 带 `expectedGoalRevision` 保存，保留玩家设定的等级，在更新 `groups` 后将 `needsMaterialReview` 设为 `false`。更新武器时提交完整 `weapons` 清单，只更新其他目标时可省略 `weapons`。版本冲突后重新读取再合并。可把合成估算写进 `note`，并将所用库存扫描时间写入 `noteScannedAt`。

角色确实需要智识之冕时，可在养成明细设为 `actionKind: "manual"`，在缺少时提示玩家自行获取。新增长期储备或编排自动获取任务时略过智识之冕。祝圣精华和祝圣油膏仍分别提交各自的储备目标。
