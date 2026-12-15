# 一次性作业生命周期

Normal assignment creators alone may edit or delete their own assignments; any submission prevents deletion. Managed-student teachers continue to share read, review, annotation and history access. See [assignment rules](./Homework.md#assignment-attachments-editing-and-deletion).

- Normal 在 `Pending`、`Submitted` 和 `Reviewed` 状态都允许提交图片；首次提交将 `Pending` 更新为 `Submitted`，后续提交追加图片并保持当前状态和已有批阅结果。
- 每次提交最多包含 9 张新图片，单个作业累计最多 30 张；正式路径必须匹配 `uploads/homework/{homeworkId}/{studentId}/`。未提供新备注时保留原提交备注。
- 提交后持久化 `submission_comments` 和 `submitted_at`。
- Normal grading defaults to `Points / 100`. Percentage accepts 0–100, Points accepts zero through the configured maximum, and CommentOnly accepts no numeric result. Grades and maxima allow up to two decimal places. Students see the current scheme before submission. See [editing rules](./Homework.md#assignment-attachments-editing-and-deletion).
- Normal entries in the teacher task list return the same `gradingType` and `maxScore` as detail. Only `Points` has a maximum. Legacy Normal rows without a scheme default to points and check-ins have neither field populated.
- 任何经 Teacher Portal BFF 校验为当前 Student 管辖教师的 Teacher 均可在 `Submitted` 或 `Reviewed` 状态批阅。首次批阅把状态更新为 `Reviewed`；再次批阅覆盖当前 `grade_value`、`review_comments`、实际批阅教师 `reviewed_by` 和 `reviewed_at`，状态保持 `Reviewed`，并追加包含修改教师和数值变化的流程日志。任务创建教师不限制批阅权限。
- 教师布置 Normal 或 PeriodicCheckIn 时都可填写最多 2000 字符的详情及要求。新任务以 `homework.assignment_instructions` 为共同字段；Normal 同时写入 `homework_detail.assignment_instructions` 兼容历史读取。学生提交备注、教师评语分别使用 `submission_comments`、`review_comments`。
- `/api/admin/homework/teacher/tasks?studentId=...` 提供教师端统一任务列表。Teacher Portal BFF 必须先通过 Student 服务校验当前教师管辖该 Student，再传入 canonical studentId；Exercita 据此返回不同创建教师为该 Student 指派的任务。返回的 `teacherId` 仅表示原创建者，不用于计算 `canManage`。每项的 `thumbnailImagePath` 只在任务已有学生上传图片时返回：Normal 取 `homework_detail.image_paths` 首张，PeriodicCheckIn 取最早有图的 Daily Submission 首张；无图时为 `null`。响应 `data.statusCounts` 在 `subject`/`homeworkType` 过滤后、`status` 过滤前按状态统计 Normal 行：键 `1/2/3` 对应待提交/已提交/已批阅，缺失键视为 0；PeriodicCheckIn 批次无稳定批次状态、永不匹配状态过滤，因此不计入，`statusCounts[s]` 与带 `status=s` 查询的 `pageMeta.totalCount` 一致，调用方（如教师端“作业”角标）可免发仅计数的第二跳查询。
The Teacher BFF checks managed-student access for every operation. For assignment editing and deletion, both the BFF and Exercita additionally verify the creator.
- 任一管辖该 Student 的教师可在 `Submitted` 或 `Reviewed` 状态为学生原图保存批注，`updated_by` 记录实际编辑教师。原始 `image_paths` 不被替换；每张原图只保存一份当前完整 Annotation Document JSON，不生成永久批改图片，也不累计 Revision 或保存次数。
- 批注写入使用不带计数含义的 `baseEditToken` 做乐观并发校验。每个 mark 的 `id` 和 `batchId` 保留，因此教师重新进入后仍可选择、移动、缩放或删除以前保存的元素；保存会更新当前 JSON。
- 详情只返回当前 JSON 和 `editToken`，不返回批阅次数、历史版本列表、渲染图片路径或整版回退入口。
- 服务启动时把旧当前 Revision JSON 迁入批注主表，再自动删除 Revision 表和次数列。Exercita 的图片引用接口只保留学生原图；旧 `reviews/` 派生图由 Admin Portal 启动清理。

学生图片转正与引用主责见 [ADR-0005](https://gitee.com/philfanzhou/Ruoyu.Study/blob/4181bb6431561bb4be85d3acb09f75463b44a062/docs/adr/0005-homework-image-promotion-and-reference-ownership.md)，当前批注 JSON 决定见 [ADR-0007](https://gitee.com/philfanzhou/Ruoyu.Study/blob/4181bb6431561bb4be85d3acb09f75463b44a062/docs/adr/0007-homework-annotation-current-document.md)。
