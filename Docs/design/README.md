# 设计文档 / ADR

本目录存放设计文档与架构决策记录（Architecture Decision Record）。

每份 ADR 建议记录：背景、备选方案、决策结果，以及取舍原因。

## 模块化新版当前决议

- [Step 4A 与上游 Pulonia 的关系](agent/plan-pulonia-boundary.md)记录当前计划归属、步骤标识与运行输入的边界。

## 上游设计与其他架构记录

- [Pulonia 任务系统设计总览与开发计划](automation-system.md) · 上游 0.67.0 设计参考，实施暂缓
- [BetterGI 多实例命名管道协议](multi-instance-ipc.md)
- [BetterGI 输入层 InputHub 设计](input-hub.md)
- [遮罩窗口（MaskWindow）统一设计](mask-window.md)
- [配置持久化链路（AllConfig 保存）优化](config-persistence.md)
- [实时触发器生命周期与启停设计](realtime-trigger.md)
- [TaskTriggerDispatcher 依赖注入改造设计](task-trigger-dispatcher-di.md)
- [游戏文本多语言（GameText）改造设计](game-text-i18n.md)
