# 周期性打卡提交

内部接口 `POST /api/student/homework/{id}/daily-submit` 只供 User Portal BFF 在内网调用，BFF 负责学生授权和图片转正（见 [ADR-0005](https://gitee.com/philfanzhou/Ruoyu.Study/blob/4181bb6431561bb4be85d3acb09f75463b44a062/docs/adr/0005-homework-image-promotion-and-reference-ownership.md) 与 [User Portal 每日打卡提交](https://gitee.com/philfanzhou/Ruoyu.Study/blob/4181bb6431561bb4be85d3acb09f75463b44a062/src/user_portal/docs/modules/Homework/DailyCheckInSubmission.md)）。

## 请求与响应

请求体（字段名 camelCase，`DailySubmitRequest`）：

```json
{
  "studentId": "uuid",
  "subDate": "2026-07-15",
  "imagePaths": ["uploads/homework/{homeworkId}/{studentId}/0123456789abcdef0123456789abcdef.jpg"],
  "timezoneOffsetMinutes": 480
}
```

- `studentId` 由 BFF 注入已校验的学生 ID；`subDate` 为 `yyyy-MM-dd`。
- `timezoneOffsetMinutes` 是从 UTC 换算到用户本地时间需要加的分钟数（东时区为正，UTC+8 传 `480`）；缺省时按 `0` 处理。
- 不支持补交，也没有备注字段。

成功响应（200）返回当天的提交行：

```json
{
  "success": true,
  "data": {
    "id": "uuid",
    "homeworkId": "uuid",
    "studentId": "uuid",
    "subDate": "2026-07-15",
    "imagePaths": ["uploads/homework/{homeworkId}/{studentId}/0123456789abcdef0123456789abcdef.jpg"],
    "status": "submitted",
    "submittedAt": "2026-07-15T08:30:00Z",
    "createdAt": "2026-07-15T08:30:00Z"
  }
}
```

失败响应为 `{ "success": false, "message": "...", "errorCode": "HOMEWORK_*" }`，状态码见下文。

## 校验顺序

1. 请求层：`imagePaths` 为 1–9 项（空或缺失返回 `HOMEWORK_IMAGE_OR_COMMENT_REQUIRED`，超过 9 项返回 `HOMEWORK_INVALID_IMAGE_COUNT`）；`timezoneOffsetMinutes` 在 -720 到 840 之间（`HOMEWORK_INVALID_TIMEZONE`）。
2. 作业存在（`HOMEWORK_NOT_FOUND`，404）、类型为 PeriodicCheckIn（`HOMEWORK_NOT_PERIODIC`）、属于请求学生（`HOMEWORK_NOT_OWNER`，403）。
3. `subDate` 在任务窗口内（`HOMEWORK_OUT_OF_RANGE`），且等于用户时区的今天（`HOMEWORK_NOT_TODAY`）。
4. 每个路径都必须精确匹配 `uploads/homework/{homeworkId}/{studentId}/` 加 32 位十六进制字符和 `.jpg`，比较忽略大小写；暂存路径、其他学生或其他作业的路径、嵌套路径和其他后缀都返回 `HOMEWORK_INVALID_IMAGE_PATH`（400）。

以上校验都在读取或写入当天提交行之前完成，任何失败都不改动数据。

## 写入行为

- 当天首次提交新增一行 `homework_daily_submission`，并把作业状态从 `Pending` 更新为 `Submitted`。
- Repeating the same ordered promoted paths for a submitted day returns the existing row and preserves its submission time.
- A changed list or order replaces `image_paths` and updates `submitted_at` on the row identified by `homework_id, student_id, sub_date`. The same path checks apply. The service does not delete replaced files.
- The [image migration](ImageStorage.md) replaces legacy staging references with permanent keys before the calendar serves them.

Daily saves serialize per task and student. Only other days' current submitted
images block reuse. Replacing today's list preserves matching receipts in the
selected order. Unchanged content retains the original submission time.
See [upload identity](ImageStorage.md#upload-identity).
