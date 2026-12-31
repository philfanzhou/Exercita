# Exercita 文档

Exercita 负责作业布置、学生提交、教师评审和周期性打卡。

## 入口

| 入口 | 用途 |
|------|------|
| [领域语言](../CONTEXT.md) | Homework 上下文术语 |
| [overview/](./overview/README.md) | 服务总览与历史 ADR |
| [Homework 能力](./modules/Homework/Homework.md) | 作业与周期性打卡功能入口 |
| [作业清单查询](./modules/Homework/ListQuery.md) | 布置时间范围、状态计数、稳定分页及兼容规则 |
| [一次性作业生命周期](./modules/Homework/NormalHomeworkLifecycle.md) | Normal 提交、批阅、教师查询与图片引用约束 |
| [周期性打卡提交](./modules/Homework/PeriodicCheckInSubmission.md) | 每日打卡校验顺序、图片路径规则与覆盖行为 |
| [homework](./database/tables/homework.md) | 作业主数据 |
| [homework_attachment](./database/tables/homework_attachment.md) | Teacher images/links, cleanup queue and rollout |
| [homework_detail](./database/tables/homework_detail.md) | 普通作业提交明细 |
| [homework_annotation](./database/tables/homework_annotation.md) | 原图当前批注文档 |
| [homework_daily_submission](./database/tables/homework_daily_submission.md) | 周期性打卡每日提交 |
| [development/](./development/README.md) | 部署、错误处理和测试入口 |

## Paper-based mistake re-practice

[Commands, state, configuration and verification](modules/Homework/Repractice.md)

- [Submission marking and mistake admission](modules/Homework/Marking.md)
- [Review dispatch](modules/review-signals.md)
