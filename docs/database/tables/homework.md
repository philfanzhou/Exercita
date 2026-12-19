# homework

## Historical vocabulary references

Current authority: [ADR-0024](https://gitee.com/philfanzhou/Ruoyu.Study/blob/4181bb6431561bb4be85d3acb09f75463b44a062/docs/adr/0024-vocabulary-continuous-daily-routine.md).

VocabularyPlan rows and their plan_id/operation_id indexes remain stored for audit, but no longer enter student or teacher homework queries or counts. The creation endpoint is retired (410); by-plan-ids remains read-only. No learning tables or referenced plans are deleted. Normal and PeriodicCheckIn retain their existing contracts.

## 表名

`homework`

## 用途

作业主表，支持 Normal（一次性作业）、PeriodicCheckIn（周期性打卡）和 VocabularyPlan（背单词作业，只引用词汇学习计划 ID）三种类型。

## DDL

```sql
CREATE TABLE IF NOT EXISTS homework (
    id              UUID NOT NULL,
    student_id      VARCHAR(36) NOT NULL,
    subject         INT NOT NULL,
    title           VARCHAR(200) NULL,
    assignment_instructions TEXT NULL,
    grading_type    VARCHAR(30) NULL,
    max_score       NUMERIC(10,2) NULL,
    status          INT NOT NULL,
    deadline        TIMESTAMPTZ NULL,
    created_at      TIMESTAMPTZ NOT NULL,
    assigned_at     TIMESTAMPTZ NULL,
    updated_at      TIMESTAMPTZ NULL,
    deleted_at      TIMESTAMPTZ NULL,
    assignment_version INT NOT NULL DEFAULT 0,
    homework_type   VARCHAR(30) NOT NULL DEFAULT 'Normal',
    period_days     INT NULL,
    start_date      DATE NULL,
    teacher_id      UUID NULL,
    batch_id        UUID NULL,
    plan_id         UUID NULL,
    operation_id    UUID NULL,
    CONSTRAINT PK_homework PRIMARY KEY (id)
);
-- 注意：batch_id 列和 IX_homework_batch_id 索引必须同时存在。
-- 初始化顺序：先确保列存在（ALTER TABLE ADD COLUMN），再确保索引存在（CREATE INDEX IF NOT EXISTS）。

CREATE INDEX IF NOT EXISTS IX_homework_student_id ON homework (student_id);
CREATE INDEX IF NOT EXISTS IX_homework_student_id_subject_status ON homework (student_id, subject, status);
CREATE INDEX IF NOT EXISTS IX_homework_status ON homework (status);
CREATE INDEX IF NOT EXISTS IX_homework_created_at ON homework (created_at);
CREATE INDEX IF NOT EXISTS IX_homework_student_assigned
    ON homework (student_id, (COALESCE(assigned_at, created_at)) DESC, id DESC);
CREATE INDEX IF NOT EXISTS IX_homework_homework_type ON homework (homework_type);
CREATE INDEX IF NOT EXISTS IX_homework_teacher_id ON homework (teacher_id);
CREATE INDEX IF NOT EXISTS IX_homework_batch_id ON homework (batch_id);
CREATE UNIQUE INDEX IF NOT EXISTS UX_homework_plan_id
    ON homework (plan_id) WHERE plan_id IS NOT NULL;
CREATE UNIQUE INDEX IF NOT EXISTS UX_homework_operation_student
    ON homework (operation_id, student_id) WHERE operation_id IS NOT NULL;
```

## 字段说明

| 列名 | 类型 | 约束 | 说明 |
|------|------|------|------|
| `id` | UUID | PK | 主键 |
| `student_id` | VARCHAR(36) | NOT NULL | 学生 ID |
| `subject` | INT | NOT NULL | 学科代码（0-9）|
| `title` | VARCHAR(200) | NULL | 作业标题 |
| `assignment_instructions` | TEXT | NULL | 教师填写的任务详情及要求，Normal 与 PeriodicCheckIn 共用；新建内容最多 2000 字符 |
| `grading_type` | VARCHAR(30) | NULL | Normal 批阅方式：`Percentage` / `Points` / `CommentOnly`；PeriodicCheckIn 与 VocabularyPlan 为 NULL |
| `max_score` | NUMERIC(10,2) | NULL | `Points` 的满分，范围 0.01–10000；其他批阅方式为 NULL |
| `status` | INT | NOT NULL | 状态：0=Unspecified, 1=Pending, 2=Submitted, 3=Reviewed |
| `deadline` | TIMESTAMPTZ | NULL | 截止时间（Normal 类型使用）|
| `created_at` | TIMESTAMPTZ | NOT NULL | 创建时间 |
| `assigned_at` | TIMESTAMPTZ | NULL | Latest successful teacher assignment edit, using server UTC time; null falls back to created_at. Submissions and reviews never change it. |
| `updated_at` | TIMESTAMPTZ | NULL | 更新时间 |
| `deleted_at` | TIMESTAMPTZ | NULL | Soft deletion; normal repository queries exclude non-null rows |
| `assignment_version` | INT | NOT NULL DEFAULT 0 | Assignment edit version and concurrency token, alongside updated_at |
| `homework_type` | VARCHAR(30) | NOT NULL DEFAULT 'Normal' | 作业类型：Normal / PeriodicCheckIn / VocabularyPlan / PrintThenSubmit(reserved) |
| `period_days` | INT | NULL | 连续打卡天数（仅 PeriodicCheckIn）|
| `start_date` | DATE | NULL | 打卡开始日期（仅 PeriodicCheckIn）|
| `teacher_id` | UUID | NULL | Original creator; required for new Normal/check-in assignments and checked for editing/deletion|
| `batch_id` | UUID | NULL | Stable grouping ID for periodic and historical vocabulary assignments. New periodic assignments contain one student; historical multi-student groups and null legacy IDs remain intact. Normal uses NULL. See [assignment compatibility](../../modules/Homework/Homework.md#historical-data-and-task-batches). |
| `plan_id` | UUID | NULL | 引用的词汇学习计划 ID（仅 VocabularyPlan）。Homework 只存引用，不拥有计划参数与进度（ADR-0019）；已有库补列后历史行为 NULL |
| `operation_id` | UUID | NULL | VocabularyPlan 创建请求的幂等键，同一请求的所有行共享；已有库补列后历史行为 NULL |

## 类型多态契约

| homework_type | 子存储 | 日常粒度 |
|---------------|--------|---------|
| Normal | homework_detail | 一次性 |
| PeriodicCheckIn | homework_daily_submission | 每天一行 |
| VocabularyPlan | （无子存储，仅引用 plan_id）| 由计划决定，Homework 不保存 |
| PrintThenSubmit | (reserved) | 每天 + print_job |

## 兼容性

Startup adds nullable `assigned_at` before its expression index. It never backfills
from `updated_at`, which also includes submission/review activity. Old records,
creation timestamps and submissions remain intact. Deploy Exercita first, then
teacher/student frontends; clients missing `assignedAt` fall back to `createdAt`.
Keep the column/index on rollback; older binaries ignore them and restore the old
creation-time ordering until upgraded again.

- 历史 Normal 行：`homework_type` 默认 `'Normal'`，打卡相关列均为 NULL，不影响现有查询。
- 服务启动时把历史 Normal 的空批阅方式幂等回填为 `Points`、满分 100；新建 Normal 默认同样为 100 分制。
- 新建任务把详情及要求写入 `homework.assignment_instructions`；为兼容旧 Normal 数据，详情读取会回退到 `homework_detail.assignment_instructions`，新建 Normal 同时保留该明细镜像。
- `plan_id` / `operation_id` 经 `EnsureColumnAsync` 幂等补列（UUID NULL），全新库与已有库结构一致；已有数据保持 NULL，两个部分唯一索引对 NULL 行不生效，其他类型不受影响。回滚到旧版本时旧代码不感知新列，可直接忽略。

## 索引

| 索引名 | 列 | 用途 |
|--------|-----|------|
| `IX_homework_student_id` | `student_id` | 按学生查询 |
| `IX_homework_student_id_subject_status` | `student_id, subject, status` | 复合查询 |
| `IX_homework_status` | `status` | 按状态查询 |
| `IX_homework_created_at` | `created_at` | 按时间排序 |
| `IX_homework_student_assigned` | `student_id, COALESCE(assigned_at, created_at) DESC, id DESC` | Assignment-date filtering and stable pagination, including legacy rows |
| `IX_homework_homework_type` | `homework_type` | 按类型过滤 |
| `IX_homework_teacher_id` | `teacher_id` | 按教师查询 |
| `IX_homework_batch_id` | `batch_id` | 按批次聚合（教师列表/学生进度查询）|
| `UX_homework_plan_id` | `plan_id`（partial: `plan_id IS NOT NULL`）| 唯一：一个计划同一时间只能有一条 homework 行；删除行即释放 |
| `UX_homework_operation_student` | `operation_id, student_id`（partial: `operation_id IS NOT NULL`）| 唯一：同一操作对每名学生只创建一行（幂等并发兜底）|

Teacher attachment storage, durable cleanup, additive upgrade and rollback rules: [homework_attachment](./homework_attachment.md).

## MistakeRepractice

One homework row shares its UUID with a paper in [homework_practice](../../modules/Homework/Repractice.md#storage-and-recovery). Read that aggregate for the seven states and the return. Normal queries exclude this kind. The teacher is null for learner assignments.
