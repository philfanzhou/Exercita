# homework_daily_submission

## 表名

`homework_daily_submission`

## 用途

PeriodicCheckIn 类型的日历子表，每天一条记录，存储学生每日打卡提交。

## DDL

```sql
CREATE TABLE IF NOT EXISTS homework_daily_submission (
    id            UUID NOT NULL,
    homework_id   UUID NOT NULL,
    student_id    UUID NOT NULL,
    sub_date      DATE NOT NULL,
    image_paths   JSONB NOT NULL DEFAULT '[]',
    status        VARCHAR(20) NOT NULL DEFAULT 'absent',
    submitted_at  TIMESTAMPTZ NULL,
    created_at    TIMESTAMPTZ NOT NULL DEFAULT now(),
    CONSTRAINT PK_homework_daily_submission PRIMARY KEY (id),
    CONSTRAINT FK_homework_daily_submission_homework
        FOREIGN KEY (homework_id) REFERENCES homework(id) ON DELETE CASCADE,
    CONSTRAINT UQ_hds_homework_student_date
        UNIQUE (homework_id, student_id, sub_date)
);

CREATE INDEX IF NOT EXISTS idx_hds_calendar
    ON homework_daily_submission (homework_id, student_id, sub_date);
```

## 字段说明

| 列名 | 类型 | 约束 | 说明 |
|------|------|------|------|
| `id` | UUID | PK | 主键 |
| `homework_id` | UUID | NOT NULL, FK → homework(id) CASCADE | 关联作业 ID |
| `student_id` | UUID | NOT NULL | 学生 ID |
| `sub_date` | DATE | NOT NULL | 提交日期（UTC 日期） |
| `image_paths` | JSONB | NOT NULL DEFAULT '[]' | 图片路径 JSON 数组；新写入必须为 `uploads/homework/{homework_id}/{student_id}/{partId}.jpg`，历史行可能保留 `uploads/staging/{partId}/upload.jpg`（见[周期性打卡提交](../../modules/Homework/PeriodicCheckInSubmission.md)） |
| `status` | VARCHAR(20) | NOT NULL DEFAULT 'absent' | 提交状态：submitted / absent |
| `submitted_at` | TIMESTAMPTZ | NULL | 提交时间戳 |
| `created_at` | TIMESTAMPTZ | NOT NULL DEFAULT now() | 创建时间 |

## 约束

- **UNIQUE(homework_id, student_id, sub_date)**：保证每天每个学生在同一作业下只有一条记录（幂等 upsert 依据）。

## 索引

| 索引名 | 列 | 用途 |
|--------|-----|------|
| `idx_hds_calendar` | `homework_id, student_id, sub_date` | 日历视图聚合查询 |


