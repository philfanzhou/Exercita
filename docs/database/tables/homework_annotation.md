# homework_annotation

每张一次性作业原图最多对应一条当前批注记录。`source_image_path` 必须来自 `homework_detail.image_paths`，原图引用不可被批改流程覆盖。

| 列 | 类型 | 说明 |
|---|---|---|
| `id` | UUID PK | 批注 ID |
| `homework_id` | UUID FK | 一次性作业 ID，级联删除 |
| `source_image_path` | TEXT | 学生原图路径；与 homework_id 唯一 |
| `document_json` | JSONB | 当前完整批注文档；mark 使用归一化坐标并带稳定 `id`、`batchId` |
| `edit_token` | UUID | 乐观并发令牌；每次成功保存随机更新，不表达次数 |
| `updated_by` | UUID NULL | 最近保存教师 |
| `created_at` / `updated_at` | TIMESTAMPTZ | 创建与更新时间 |

学生原图仍由 `homework_detail.image_paths` 主责。服务不保存 Revision 列表、保存次数或批改渲染图路径。

### Photo review evidence

The optional v1 document property `reviewEvidence` contains one item per reviewed answer, with ref, judgement, normalized answer and target coordinates, optional targetKind, targetText, reason, correction, hint and the editable batchId. Relative omissions retain anchor and relation, or targets for grouped locations. The provider records resolvedTargets and layoutFlags, including expanded for accepted minor coordinate drift. Unclear entries have no batch. This is part of the existing document and may be returned to its readers. Include only educational content suitable for those readers. The viewer draws marks only. Ordinary editor saves cannot introduce evidence. They retain server-issued entries for identical mark groups and invalidate edited, removed or unbound entries. A new verified review replaces the document. No schema migration or historical backfill is required.

Skill 1.4.0 adds optional reviewMeta with schemaVersion, skillVersion, origin, evidenceState, sourceHash, sourceWidth, sourceHeight and noAnswersReason. A visual editor cannot inject metadata and invalidates it on save. Kept pages retain the current document, ID, timestamps, reviewer and edit token. An answer patch preserves unchanged evidence and mark batches exactly. Ordinary edits and missing historical evidence may require a fresh page preview. Summary-only updates leave all page rows untouched.

Skill 1.6.0 optionally stores [coverage-1](../../modules/Homework/NormalHomeworkLifecycle.md#spatial-coverage-and-targeted-recovery-skill-160) in reviewMeta.coverage in the existing JSONB document. Region slots and recovered refs refer to current evidence, including grouped consequences. Treat absent coverage as unknown. Document completeness and coverage are independent. Page edits invalidate the previous coverage. No new table, column or backfill.

New machine evidence carries evidenceId, revision, quality and reviewRunId. Revision distinguishes material verdict changes from layout-only edits. Use review_task for current dispute state, the JSONB evidence for the original judgement and data_feedback for scoped reports. Both tables are initialized by DatabaseInitializer. Preserve these tables during rollback.

## Structured marking

For [marking submissions](../../modules/Homework/Marking.md), document_json.marking stores the questions beginning on that page, with server-managed receipts and the overall comment on page one. Cross-page responses use normalized source references. reviewEvidence links marks to markingQuestionId and evidenceId. Visual editor saves preserve the server-owned marking member independently of mark batch changes.
