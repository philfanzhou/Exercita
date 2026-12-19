# 单元测试规范

> 协议策略（ADR-003）：Exercita 为 **WebAPI-Only**。gRPC 已于 2026-07-12 下线，所有测试聚焦 HTTP 端点 + Domain 层。

本文件描述 `Exercita` 服务的单元测试项目结构、覆盖范围与约定。

## 测试项目结构

| 项目 | 路径 | 覆盖范围 |
|------|------|---------|
| `Exercita.Domain.Tests` | `src/Tests/Exercita.Domain.Tests/` | Domain 层 `HomeworkDomainService`（Normal 9 + PeriodicCheckIn 5 + CalculateScore + VocabularyPlan） |
| `Exercita.Service.Tests` | `src/Tests/Exercita.Service.Tests/` | Service 层端点错误码映射（Normal / PeriodicCheckIn / VocabularyPlan）、仓储批次查询（EF InMemory）与可选 PostgreSQL 集成测试 |

## 测试框架与依赖

- xUnit 2.5.3
- Moq 4.20.70
- FluentAssertions 6.12.0
- coverlet.collector 6.0.0
- Microsoft.NET.Test.Sdk 17.8.0

## Service.Tests 覆盖范围

### NormalHttpEndpointsTests

通过反射调用 `NormalHttpEndpoints` 的 private static 端点方法，验证 [Homework](../modules/Homework/Homework.md) 定义的细粒度错误码映射：

| 测试场景 | 期望 errorCode |
|---------|---------------|
| `CreateAsync_EmptyStudentId` | `HOMEWORK_STUDENT_IDS_REQUIRED` |
| `CreateAsync_InvalidSubject` | `HOMEWORK_INVALID_SUBJECT` |
| `CreateAsync_EmptyImagesAndComments_SucceedsForNormalType` | `success=true`（Normal 类型不强制 images/comments）|
| `SubmitAsync_EmptyImagesAndComments` | `HOMEWORK_IMAGE_OR_COMMENT_REQUIRED` |
| `GetAsync_HomeworkNotFound` | `HOMEWORK_NOT_FOUND` |
| `DeleteAsync_HomeworkNotFound` | `HOMEWORK_NOT_FOUND` |
| `UpdateAsync_HomeworkNotFound` | `HOMEWORK_NOT_FOUND` |
| `ReviewAsync_HomeworkNotFound` | `HOMEWORK_NOT_FOUND` |
| `LogProcessAsync_HomeworkNotFound` | `HOMEWORK_NOT_FOUND` |
| `CreateAsync_ValidRequest` | `success=true`（M2 响应信封验证）|

## Domain.Tests 覆盖范围

### HomeworkDomainServiceTests + HomeworkDomainServiceAdditionalTests

覆盖 `HomeworkDomainService` 的 Normal 7 个方法：
- CreateHomework / GetHomework / GetHomeworkList / UpdateHomework / DeleteHomework
- SubmitHomework / ReviewHomework

### PeriodicCheckInDomainServiceTests

覆盖周期打卡的创建、提交和查询：
- CreatePeriodicTaskAsync / DailySubmitAsync / GetCalendarAsync
- GetStudentProgressAsync / GetStudentCalendarForTeacherAsync

### VocabularyPlanDomainServiceTests

覆盖 VocabularyPlan 布置语义与类型守卫：
- 创建（共享 BatchId、subject=3、planId 引用、请求内去重与冲突）
- operationId 幂等重放（同载荷返回原 ids / 载荷不同 HOMEWORK_OPERATION_CONFLICT）
- 同 planId 重复布置 HOMEWORK_PLAN_ALREADY_ASSIGNED、by-plan-ids 查询边界（空、>100）
- 守卫：提交/批阅/批注返回 HOMEWORK_NOT_NORMAL，日历/每日提交/学生进度返回 HOMEWORK_NOT_PERIODIC，且不写数据
- 删除沿用 Pending-only 规则

## PostgreSQL 集成测试（可选，需真实实例）

设置 `HOMEWORK_REFERENCE_TEST_CONNECTION`（指向可自由建库的管理连接串，PostgreSQL 15）后运行，未设置时自动跳过：

- `RetiredStorageReferencePostgresTests`：启动删除早期版本遗留的 StorageReferences 快照表（ADR-0030 第 4 步），重复启动幂等。
- `VocabularyPlanPostgresTests`：全新库补列与部分唯一索引（UX_homework_plan_id / UX_homework_operation_student）幂等创建、唯一约束生效与 NULL 豁免、旧库升级后结构与全新库一致且历史行 plan_id 为 NULL、同 planId 并发只成功一个（409）、同 operationId 并发只创建一组行、删除 homework 行后 planId 可重新布置。

## 运行方式

```bash
cd src
dotnet test Exercita.sln --configuration Release
```

## 约定

- 测试类命名：`<被测类>Tests`，置于与被测类对应的命名空间子路径下。
- Mock 仓储在构造函数中统一创建，复用真实 `HomeworkDomainService` 实例。
- 断言使用 FluentAssertions。
- 不修改被测代码以适配测试；如需可测试性改进，先更新本文档再改代码。

Assignment migration and submit/delete concurrency verification: [attachment storage](../database/tables/homework_attachment.md#verification). `HomeworkAssignmentTests` also checks actual historical submissions, creator restrictions, collection replacement and cleanup retries.

`HomeworkVisibilityTests` checks direct queries and required homework joins against both EF InMemory and PostgreSQL. Details, annotations, daily submissions and process logs follow the parent homework filter. Soft-deleted homework and mistake re-practice stay outside ordinary queries. Explicit unfiltered reads still see the retained rows.

The image smoke test verifies the HTTP response on port 5009 and fails on EF Core required-navigation filter warnings or a Kestrel address override.
