# 作业清单查询

## Vocabulary is excluded before counting

Current authority: [ADR-0024](https://gitee.com/philfanzhou/Ruoyu.Study/blob/4181bb6431561bb4be85d3acb09f75463b44a062/docs/adr/0024-vocabulary-continuous-daily-routine.md).

Both student lists and teacher task summaries exclude legacy VocabularyPlan rows before status counts, aggregation and pagination. An explicit VocabularyPlan filter returns an empty list. Historical rows remain in environments not explicitly consolidated. Both creation and by-plan-ids lookup return 410 HOMEWORK_VOCABULARY_RETIRED without database access; retired creation/idempotency/lookup implementations are removed. Generic domain creation also rejects the retired type before persistence. Frontend homework lists support only Normal and PeriodicCheckIn, with no vocabulary enrichment or navigation. This replaces any previous statement that all three task types enter the same list.

`GET /api/homework` 查询一个学生的作业，由 Portal 在请求边界验证学生归属。数据主责仍在 Exercita；详情、提交和批阅契约保持独立。

## 请求

| 参数 | 说明 |
|---|---|
| `studentId` | 由 BFF 验证并注入的学生 ID |
| `createdFrom` | 布置时间下界，包含；带 UTC offset 的本地零点，例如 `2026-10-04T00:00:00+08:00` |
| `createdBefore` | 布置时间上界，不包含；结束日期的次日本地零点，例如 `2026-10-18T00:00:00+08:00` |
| `status` | 可选；0/不传表示全部，1 待提交，2 已提交，3 已批阅 |
| `subject` | 既有可选兼容参数，正数时过滤；学生作业页面不发送、不提供该筛选 |
| `page` | 默认 1，小于等于 0 按 1 处理 |
| `size` | 服务端默认 10，小于等于 0 按 10，最大 100；学生页面显式传 20 |

Both boundaries are required together at local midnight, spanning 1–90 calendar
days. The upper bound cannot exceed tomorrow's midnight in its offset. Offsets may
differ across daylight saving changes. Compare `COALESCE(assigned_at, created_at)`
in UTC using `>= createdFrom AND < createdBefore`; parameter names remain compatible.

兼容未升级的调用方：两个边界都省略时，服务端使用最近 14 个 UTC 自然日（含当天），仍有界。只提供一个边界、非零点、反向、未来或超长范围返回 400 `HOMEWORK_INVALID_DATE_RANGE`；无法绑定的日期字符串由 HTTP 层返回 400。分页偏移超过 Int32 返回 400 `HOMEWORK_INVALID_PAGINATION`。

## 过滤、计数与分页

Filter by student, assignment time and optional subject before counting statuses
and paginating. Stable order is `COALESCE(assigned_at, created_at) DESC, id DESC`.
Teacher edits bring Normal and PeriodicCheckIn into the current assignment-date
range. Submission/review `updated_at` changes do not. Legacy rows retain their
original range; VocabularyPlan is excluded before counts and paging.

响应维持 `success/data` 信封；`data.items`、`data.pageMeta` 保持既有结构，增加 `data.statusCounts`：键 `0` 表示时间范围内全部状态的总数，键 `1/2/3` 对应待提交/已提交/已批阅，缺失键视为 0。状态计数不受选择的状态或当前页影响，`pageMeta.totalCount/totalPages` 则按当前状态过滤后的结果计算。

The additive assignment timestamp and index are documented in
[homework storage](../../database/tables/homework.md). Detail authorization and
submission lifecycle stay unchanged. User Portal still rebuilds verified student
parameters and forwards encoded dates; client selection grants no access.

## Teacher task cards

`GET /api/admin/homework/teacher/tasks` scopes tasks to the requested student and optional subject and type. The Portal verifies the teacher, student and assigned subject. Normal tasks count by status before applying the status filter. Periodic check-ins group by batch ID or legacy configuration before paging. The list sorts by latest assignment time descending, then representative ID ascending. Only the current page needs submission image paths.

- Submitted and reviewed Normal tasks with a detail row include `submissionSummary` with `imageCount` (distinct paths), `submissionComments`, `submittedAt`, `gradeValue` (including legacy score fallback), `reviewComments` and `reviewedAt`. The list omits the full image array and annotation documents.
- A single matching periodic task with a UUID student ID includes `submittedDays`, the count of distinct submitted dates for that student. Zero is valid. For ambiguous historical groups, use the existing student progress endpoint.
- Both fields are additive and nullable. Consumers can fall back to individual reads when a field is unavailable. Detail and write authorization remain unchanged.

## 验证与部署

在 `src` 运行 `dotnet build Exercita.sln --configuration Release` 和 `dotnet test Exercita.sln --configuration Release`。`HomeworkListRangeTests` 覆盖默认范围、DST offset、无效范围、半开边界、跨学科/类型、状态计数及稳定分页。

设置 `HOMEWORK_REFERENCE_TEST_CONNECTION` 为自有 PostgreSQL 15 的管理连接后，测试会在唯一命名的临时数据库中执行真实 Npgsql 查询并清理；不指向共享或生产数据库。未配置时 PostgreSQL 专项显式跳过。

先部署 Exercita，再部署发送边界的新学生前端。旧前端查询获得有界默认范围；新前端在旧服务返回缺少状态计数时隐藏计数。真实部署联调与物理手机验证需另行执行，不由单元测试或受控浏览器替代。
