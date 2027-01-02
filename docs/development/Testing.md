# 单元测试规范

> 协议策略（ADR-003）：Exercita 为 **WebAPI-Only**。gRPC 已于 2026-07-12 下线，所有测试聚焦 HTTP 端点 + Domain 层。

本文件描述 `Exercita` 服务的单元测试项目结构、覆盖范围与约定。

## 测试项目结构

| 项目 | 路径 | 覆盖范围 |
|------|------|---------|
| `Exercita.Domain.Tests` | `src/Tests/Exercita.Domain.Tests/` | Domain 层 `HomeworkDomainService`（Normal 9 + PeriodicCheckIn 5 + CalculateScore + VocabularyPlan） |
| `Exercita.Service.Tests` | `src/Tests/Exercita.Service.Tests/` | Service 层端点错误码映射（Normal / PeriodicCheckIn / VocabularyPlan）、仓储批次查询（EF InMemory）、PostgreSQL 集成测试与核心业务专项（渲染器 + S3） |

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

## PostgreSQL 集成测试（需真实实例）

设置 `HOMEWORK_REFERENCE_TEST_CONNECTION`（指向可自由建库的管理连接串，PostgreSQL 15）后运行，未设置时自动跳过：

- `RetiredStorageReferencePostgresTests`：启动删除早期版本遗留的 StorageReferences 快照表（ADR-0030 第 4 步），重复启动幂等。
- `VocabularyPlanPostgresTests`：全新库补列与部分唯一索引（UX_homework_plan_id / UX_homework_operation_student）幂等创建、唯一约束生效与 NULL 豁免、旧库升级后结构与全新库一致且历史行 plan_id 为 NULL、同 planId 并发只成功一个（409）、同 operationId 并发只创建一组行、删除 homework 行后 planId 可重新布置。
- `HomeworkAssignmentPostgresTests`、`HomeworkVisibilityTests`、`HomeworkListRangeTests`、`WorksheetCleanupTests` 中标注 `[PostgresFact]` 的用例：作业迁移、并发写入、清理队列、可见性过滤与分页统计。

## 核心业务专项测试（PostgreSQL + 渲染器 + S3）

以下两条测试同时标注 `[Trait("Suite", "CoreIntegration")]`，除 PostgreSQL 外还依赖完整渲染器与 S3 兼容存储：

- `PhotoReviewTests.ValidateEveryPhotoAndRollbackBeforePublishingAsync`：需要 `HOMEWORK_REFERENCE_TEST_CONNECTION` 与 `PRACTICE_TEST_RENDERER`（指向已安装依赖的 `src/Host/renderer` 目录；`render.cjs` 需要 Node、Playwright Chromium 与 CJK 字体）。测试使用 9 张真实渲染页面完成批阅、校验、回滚与修订；照片下载由测试内处理器提供，不访问真实 S3。
- `RepracticeFlowTests.IndependentListsImmutablePaperQrReturnAndSharedReview`：还需要 `PRACTICE_TEST_S3`（带 scheme 的隔离 MinIO 端点，凭据 `minioadmin` / `minioadmin`，测试自动创建 `practice` 桶）。测试使用真实数据库、S3 桶、Chromium 渲染、QR 扫描与后台 worker，外部合作方 HTTP 响应由测试内处理器控制。

本地复现（不要指向生产）：

```bash
npm ci --omit=dev --prefix src/Host/renderer
node src/Host/renderer/node_modules/playwright-core/cli.js install --with-deps chromium --only-shell
sudo apt-get install -y --no-install-recommends fonts-noto-cjk fonts-noto-core
docker run -d --name exercita-minio -p 127.0.0.1:9000:9000 \
  -e MINIO_ROOT_USER=minioadmin -e MINIO_ROOT_PASSWORD=minioadmin \
  pgsty/minio:RELEASE.2026-08-04T00-00-00Z server /data
export HOMEWORK_REFERENCE_TEST_CONNECTION='Host=127.0.0.1;Port=5432;Database=postgres;Username=postgres;Password=YOUR_TEST_PASSWORD'
export PRACTICE_TEST_RENDERER="$PWD/src/Host/renderer"
export PRACTICE_TEST_S3=http://127.0.0.1:9000
dotnet test src/Exercita.sln --configuration Release --filter "Suite=CoreIntegration"
```

## CI 验证边界与报告完整性校验

CI 将普通测试与依赖外部设施的核心专项分开执行，任何跳过都会使流水线失败：

| 任务 | 范围 | 产出 |
|------|------|------|
| `build-and-test` | `Suite!=CoreIntegration` 的 Domain 与 Service 测试（含 PostgreSQL 回归） | `test-reports-unit`：TRX 报告与 `--list-tests` 发现列表 |
| `practice-integration` | PostgreSQL 15 服务容器、MinIO 容器（`pgsty/minio:RELEASE.2026-08-04T00-00-00Z`，`minioadmin` / `minioadmin`，测试自动创建 `practice` 桶）、已安装依赖的渲染器与 Chromium、Noto CJK 字体，运行 `Suite=CoreIntegration` | `test-reports-core-integration`：核心专项 TRX 报告 |
| `test-report-gate` | 下载全部分片报告，运行校验器自检与 `tests/ci/verify-test-reports.cjs` | 完整性校验结果 |

`tests/ci/expected-tests.json` 独立声明分片、项目、最低通过数、必需核心测试、发现文件与允许跳过清单（当前为空）。`tests/ci/record-test-run.cjs` 记录提交、工作流运行、程序集与报告的 SHA-256。校验器依赖测试框架的 `--list-tests` 发现结果而非执行报告本身，检查：

- 缺少分片，缺少、多余或重复的测试结果，发现与结果集合不一致；
- 空报告、无测试执行、计数器与明细不一致、XML 损坏或校验和被篡改；
- 任何失败或意外跳过；`requiredTests` 必须在其声明的分片通过，即使列入 `allowedSkips` 也不能代替执行；
- 报告元数据的提交或工作流运行与当前不符（旧版本或旧构建产物）。

`--list-tests` 对含委托参数的 Theory 只输出方法名，因此发现与结果按测试方法比对；TRX 中参数化用例的完整 `testName` 仍逐条校验，不会被误判为重复。新增测试会出现在发现列表并自动纳入校验：若未进入任何分片报告或发生跳过，门禁失败。

校验器反例测试（临时目录与合成报告）通过以下命令运行，CI 门禁任务每次也会执行：

```bash
node --test tests/ci/verify-test-reports.test.cjs
```

## 运行方式

```bash
cd src
dotnet test Exercita.sln --configuration Release
```

未设置 `HOMEWORK_REFERENCE_TEST_CONNECTION`、`PRACTICE_TEST_RENDERER` 或 `PRACTICE_TEST_S3` 时，对应测试会在结果中显示为跳过；CI 通过 `test-report-gate` 将这些跳过判为失败，本地运行不会自动判失败。

## 约定

- 测试类命名：`<被测类>Tests`，置于与被测类对应的命名空间子路径下。
- Mock 仓储在构造函数中统一创建，复用真实 `HomeworkDomainService` 实例。
- 断言使用 FluentAssertions。
- 不修改被测代码以适配测试；如需可测试性改进，先更新本文档再改代码。

Assignment migration and submit/delete concurrency verification: [attachment storage](../database/tables/homework_attachment.md#verification). `HomeworkAssignmentTests` also checks actual historical submissions, creator restrictions, collection replacement and cleanup retries.

`HomeworkVisibilityTests` checks direct queries and required homework joins against both EF InMemory and PostgreSQL. Details, annotations, daily submissions and process logs follow the parent homework filter. Soft-deleted homework and mistake re-practice stay outside ordinary queries. Explicit unfiltered reads still see the retained rows.

The image smoke test verifies the HTTP response on port 5009 and fails on EF Core required-navigation filter warnings or a Kestrel address override.

## 文档影响与验证

- **判断影响。** 对照需求、实际改动和测试，沿[作业接口与生命周期](../README.md)追查状态变化、数据约束和调用方展示。行为、契约、数据结构、配置或验证方式变化时，在同一变更中更新对应权威文档和相关示例，其他位置仅引用。纯重构或补测试通常只需检查引用。
- **检查导航。** 按用户操作或调用步骤查找入口。仅当导航遗漏或误导时更新相关索引或已有功能地图。跨仓未同步时指出受影响的仓库和入口。
- **独立复核。** 按文档操作，用对应版本的测试或实际运行结果核实结论。状态变化要核对操作后的查询结果，涉及持久化时用隔离数据库复查。
- **修复与复验。** 文档过期就修正。实现偏离已批准的约定时保留约定，在任务范围内修复缺陷，超出范围则报告。修复后复查引用并重跑相关验证，交付时简述判断依据、结果和未验证范围。
