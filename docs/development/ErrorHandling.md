# 错误处理规范

> 协议策略（ADR-003）：Exercita 为 **WebAPI-Only**。gRPC 已于 2026-07-12 下线，所有错误处理统一走 HTTP 状态码 + problem-details 风格。

## HTTP 错误处理

HTTP 端点（NormalHttpEndpoints / PeriodicCheckInEndpoints / 所有未来功能）遵循
[Homework](../modules/Homework/Homework.md) 定义的细粒度错误码表：

| HTTP | errorCode | 触发场景 |
|------|-----------|---------|
| `400 Bad Request` | `HOMEWORK_STUDENT_IDS_REQUIRED` | 创建时 student_id(s) 为空 |
| `400 Bad Request` | `HOMEWORK_INVALID_PAGINATION` | Homework, teacher task, periodic task or image-reference list offset exceeds Int32.MaxValue |
| `400 Bad Request` | `HOMEWORK_INVALID_SUBJECT` | subject 越界（<0 或 >9）|
| `400 Bad Request` | `HOMEWORK_INVALID_GRADE` | grade 越界（<0 或 >12）|
| `400 Bad Request` | `HOMEWORK_IMAGE_OR_COMMENT_REQUIRED` | 提交时 image+备注同时为空 |
| `400 Bad Request` | `HOMEWORK_INVALID_PERIOD_DAYS` | periodDays <= 0 |
| `400 Bad Request` | `HOMEWORK_INVALID_WINDOW_DAYS` | windowDays < periodDays |
| `400 Bad Request` | `HOMEWORK_NOT_PERIODIC` | DailySubmit 作业类型不是 PeriodicCheckIn |
| `400 Bad Request` | `HOMEWORK_INVALID_DATE` | DailySubmit 日期格式错误 |
| `400 Bad Request` | `HOMEWORK_INVALID_IMAGE_PATH` | Submit / DailySubmit 图片路径不在本作业本学生的专属前缀内 |
| `400 Bad Request` | `HOMEWORK_VALIDATION_ERROR` | 其他参数校验失败（DomainService 抛 HomeworkValidationException 兜底）|
| `403 Forbidden` | `HOMEWORK_NOT_OWNER` | 非本人操作自己的作业 |
| `403 Forbidden` | `HOMEWORK_FORBIDDEN` | 学生不能 review / 教师不能 submit 他人 |
| `404 Not Found` | `HOMEWORK_NOT_FOUND` | 作业不存在 |
| `404 Not Found` | `HOMEWORK_DETAIL_NOT_FOUND` | 作业无 detail |
| `409 Conflict` | `HOMEWORK_REVIEW_RESET_REQUIRED` | Changing Reviewed grading requires confirmation of the current review |
| `409 Conflict` | `HOMEWORK_CONFLICT` | The assignment version or confirmed timestamp is stale, or a concurrent write won |
| `409 Conflict` | `HOMEWORK_ALREADY_REVIEWED` | 已批阅的作业重复提交 |
| `500 Internal Server Error` | — | 未处理的异常：没有统一的错误信封，由 ASP.NET Core 返回默认的 500 响应 |

> 统一响应信封 helper：`HomeworkHttpResponse`（`Ok` / `BadRequest` / `Forbidden` / `NotFound` /
> `Conflict`），由 NormalHttpEndpoints 的端点使用；PeriodicCheckInEndpoints 以相同结构的信封直接返回。

错误响应采用 problem-details 风格：

```json
{
  "success": false,
  "errorCode": "HOMEWORK_NOT_FOUND",
  "message": "作业不存在或已被删除"
}
```

## 错误信息规范

1. 错误信息使用中文，因为调用方（BFF 控制器）需要将信息展示给终端用户
2. 错误信息应简洁明确，不包含技术细节
3. 同一类错误在各服务中使用相同的措辞

## 参数验证

参数验证应在 HTTP 端点方法入口处进行，尽早返回错误。DomainService 内部继续做业务规则校验（如图片数量上限、状态机转换合法性等），抛 `HomeworkValidationException` 由端点捕获并映射为 `HOMEWORK_VALIDATION_ERROR`。

## 日志规范

- 使用结构化日志占位符，不要使用字符串插值
- 异常对象必须传入：使用 `LogError(ex, ...)` 而非 `LogError(ex.Message, ...)`
- 预期内的 NotFound 使用 Warning 级别
- 不记录密码、Token、手机号等敏感信息
