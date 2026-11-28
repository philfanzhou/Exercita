# ADR-002：周期性打卡收为 Homework 的周期性扩展（不建新服务）

## 状态

已接受（Accepted） — 2026-07-10

## 背景

用户原始需求：教师给学生指派"N天打卡任务"，学生每天上传图片完成，俗称"打卡"；未来还会出现数学作业一次多图、以及"打印 PDF→作答→回传"场景。现有如下约束 / 资产：

- Exercita 的前身 `ruoyu.homework` 已有 Normal 一次性作业链路（homework + homework_detail + Submit/Review、OSS 图片路径落 homework_detail.image_paths、homework_process_log 状态机）。
- `student` 服务是图片上传主责（S3OssService → SeaweedFS `uploads/` 桶 / 预设 URL / 缩略图 + image_fingerprint 去重）。
- 打卡相关旧表（`check_in` / `check_in_item`）在迁移 `20260608150000_RemoveCheckInTables.cs` 中已被删除。
- 师生关系**没有**正经关系表；教师通过 teacher_portal BFF 的 `TeacherPortalStudentContext` 读管辖学生列表。
- `homework_type` 多态是未来的需求，子 item 结构随类型不同。

## 决策

**"打卡"不再作为独立实体存在，而是 homework 的周期性扩展类型。** 在 Exercita 服务内新增 `homework_type` discriminator + `homework_daily_submission` 日历子表，复用 Normal 类型现有 detail 路径不破坏老作业。

### 核心选择（逐条经用户确认）

| # | 决策 | 选项 | 结论 |
|---|------|------|------|
| D1 | 每日提交的数据粒度 | A 每天一条 / B detail 加日期维 / **C 混合** | **C**：homework_detail 保留 Normal 做汇总；`homework_daily_submission` 新增 PeriodicCheckIn 专用日历表 |
| D2 | 中断是否任务失败 / 评分 | 硬失败 / **窗口累计+评分拉低** / 固定周计划 | **窗口累计+评分拉低**：中断不把 homework.status 推失败，但 completion_rate 自然拉低 final_score |
| D3 | 师生关系 | 新建关系表 / 反推 student_user_mapping / **复用现有 TeacherPortalStudentContext** | **复用现有**：homework 行挂 teacher_id，管辖学生通过 TeacherPortalStudentContext 读 |
| D4 | 打印 PDF 工作流 | 服务端持有模板 / 独立打印服务 / **预留文档说明** | **预留**：客户端下载 PDF + window.print()，服务端 schema 仅标注 reserved、不建表 |

## 数据模型

### homework 扩展列（最小侵入）

```sql
ALTER TABLE homework ADD COLUMN
  homework_type     VARCHAR(30) NOT NULL DEFAULT 'Normal',
  period_mode       VARCHAR(30) NULL,        -- 'consecutive_days' | 'window_grace'
  period_days       INT NULL,                -- 要求打卡天数, 如 10
  window_days       INT NULL,                -- 窗口长度 (>= period_days, 容忍中断)
  start_date        DATE NULL,
  scoring_model     VARCHAR(30) NOT NULL DEFAULT 'completion_rate',
  teacher_id        UUID NULL;
```

### homework_daily_submission 新表（PeriodicCheckIn 专属）

```sql
CREATE TABLE homework_daily_submission (
  id            UUID PRIMARY KEY DEFAULT gen_random_uuid(),
  homework_id   UUID NOT NULL REFERENCES homework(id) ON DELETE CASCADE,
  student_id    UUID NOT NULL,
  sub_date      DATE NOT NULL,
  image_paths   JSONB NOT NULL DEFAULT '[]',
  status        VARCHAR(20) NOT NULL DEFAULT 'submitted',
  score         REAL NULL,
  penalty       REAL NOT NULL DEFAULT 0,
  submitted_at  TIMESTAMPTZ NULL,
  reviewed_by   UUID NULL,
  reviewed_at   TIMESTAMPTZ NULL,
  created_at    TIMESTAMPTZ NOT NULL DEFAULT now(),
  UNIQUE(homework_id, student_id, sub_date)
);
CREATE INDEX idx_hds_calendar
  ON homework_daily_submission(homework_id, student_id, sub_date);
```

### 多态关联契约

| homework_type     | 主存储              | 日常粒度 |
|-------------------|---------------------|----------|
| Normal            | homework_detail     | 一次性   |
| PeriodicCheckIn   | homework_daily_submission | 每天一行 |
| PrintThenSubmit   | (reserved)          | 每天 + print_job |

## 评分模型

**scoring_model = completion_rate**（默认）：

```
final_score = (actual_days / period_days) × 60
            + avg(daily_score) × 30
            - SUM(penalty)
            + (actual_days == period_days AND all_on_time ? +5 : 0)
```

penalty 规则（可调）：
- 窗口内缺勤一天 → penalty += 1.0
- 超期提交 → penalty += 0.5, status = 'late'
- 全勤 → bonus +5

教师 Review 环节可手动覆盖 final_score。

## API 契约（教师侧 + 学生侧 + 查询）

```
POST /api/admin/homework/periodic
  body: { studentIds[], title, subject,
          homework_type, period_mode, period_days, window_days,
          start_date, scoring_model }

GET  /api/student/homework/{id}/calendar
  → { required_days, window_start, window_end,
      submissions:[{ date, status, image_count, score, penalty }] }

POST /api/student/homework/{id}/daily-submit
  body: { date, image_paths[] }       // 幂等: 同天重复提交覆盖

GET  /api/admin/homework/{id}/students-progress
  → [{ student_id, actual_days, completion_rate,
       final_score, status, last_submitted_on }]

POST /api/admin/homework/{id}/review/{studentId}
  body: { daily_scores:[{date, score, comment}], overall_comment }

（现有 Normal 作业端点保持不动，包括 SubmitHomework / ReviewHomework RPC）
```

## 教师指派机制

不建新师生关系表。依赖现有链路：
1. 教师登录 → teacher_portal BFF 提供 `teacher_id`。
2. `GET /api/teacher/students`（来自 TeacherPortalStudentContext 现状，需补 BFF 端点若缺）。
3. 教师选 `student_ids[]` → POST `/api/admin/homework/periodic`。
4. 后端为每条 student 落一行 homework（每行带 student_id + teacher_id）。

**前置任务**：验证 teacher_portal BFF 是否存在未鉴权的 `/teacher/students` 端点；若不存在，先补一两天工作量。

## 打印工作流预留（D4）

schema / API 当前不实施打印相关表与端点。仅文档契约如下：
- `homework_type = PrintThenSubmit` 时，`homework` 行*未来*加 `print_template_ref` varchar。
- 文档说明（不实施）："打印"由客户端 BFF 调 Doctheca（原 doclibrary，已迁出为外部仓库，ADR-0012）PDF 导出 + `window.print()` 完成；服务端不接打印机、不接管 PDF 合成。
- 未来若需服务端合成 PDF、签名、动态水印，将新建独立 ADR + 独立表 `homework_print_submission`。

## 图片路径存储规范（复用现有 student OSS 链路）

按天落桶：`uploads/homework_daily/{homework_id}/{student_id}/{date}/`。前端用 picture 现有 `StageImage` + presigned URL 流程（同 mistake / question 复用）。

## 后果

### 正向
- PeriodicCheckIn Normal 两条链路不互相影响，回归风险低。
- OSS 路径复用 student 服务，不再建上传服务。
- 多态契约让 PrintThenSubmit / 数学单次多图等未来类型只加 schema 行，不加新表（或仅加一个 print_submission）。

### 风险与缓解

| 风险 | 缓解 |
|------|------|
| homework_type='Normal' 历史行带 NULL 新列 | NULL 不影响现有查询；scoring_model 默认 completion_rate 走 Old path |
| PeriodicCheckIn + Normal 双写 client 侧易混淆 | API 端点拆分（periodic / 普通）+ BFF 聚合前按 homework_type 分支 |
| 师生关系未正式关系化 → 无法回答"这个学生的所有老师是谁" | 当前需求仅"老师布置学生"单向，足够；若未来反向查询需求出现，再建 teacher_student 关系表（本次不建） |
| 每日提交 UNIQUE 约束时间窗口实际检查 | 应用层检查 + DB UNIQUE 双层；sub_date 以学生本地时区 vs server 时区决策前先用 UTC 写、前端转本地展示 |
| 评分模型上线后变更 | scoring_model 字段 + 配置表解耦；首次实现仅 completion_rate 一种 |

## 工作量估计

- homework schema + daily_submission 表: 1 天
- Normal 保留 + PeriodicCheckIn 并行 CRUD API: 1.5 周
- 评分引擎 + 幂等 daily-submit: 3 天
- 学生/教师双端 UI + 日历视图: 1.5 周
- 与 student 图片上传链路联调: 3 天
- 回归 + 历史 Normal 作业兼容: 3 天

总计约 4 周（单 dev）。

## 参考

- homework 现有 schema：`docs/database/tables/homework.md` / `homework_detail.md`
- OSS 上传：`student/docs/.../image-upload.md`（StageImage / presigned / 路径规范）
- 师生读法现状：teacher_portal `TeacherPortalStudentContext`（应用层而非 DB 层）
- 打卡旧表已删迁移：`CheckInTables_Remove_20260608`
