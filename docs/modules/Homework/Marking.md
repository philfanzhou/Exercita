# Marking native submissions

The trusted Portal adapter posts JSON to `/internal/material-review/{operation}` using a trusted portal API key or the existing HomeworkReview portal bearer key. Never distribute this credential to students, devices or models. Bind the caller's current actor, student, grant, subject list, source permission and write permission before forwarding a request. The worker and MCP tool catalog are unchanged.

## Trusted backend credentials

PortalAccess:Callers is an optional static array. Configure distinct AppId, KeyHash (SHA-256 hex of the UTF-8 API key), Scopes, and optionally Enabled and ExpiresAt per trusted portal. Apply changes by restarting the service. Only enroll adapters already trusted to derive the current grant. Never issue these keys to workers that can invent a student or grant. The API key authenticates the adapter, while the portal still verifies membership and consent. All existing request checks and version rules apply.

| Permission | Operations |
|---|---|
| marking.read | marking-list, marking-context, marking-page |
| marking.write | marking-submit including revisions, marking-reconcile |
| mistake.pending.read | marking-reconcile | Current snapshot, optional original submission requestId | checkedQuestionIds, pendingSync, synchronized and current revision |
| marking-pending |
| mistake.collect | marking-collect |
| mistake.recrop | marking-recrop |

Use one X-Api-Key header. Simultaneous Authorization and X-Api-Key are refused. An invalid service credential never falls back to the legacy portal credential. Older review operations keep their existing portal-only entry. Keep HomeworkReview:PortalKey while these consumers still use it.

For the outbound named material-review client, first provision an independent adapter key in Emenda and bind it to the existing product owner. Configure MaterialReview:ApiKey with the dedicated secret and Repractice:EmendaUrl with an HTTPS origin. Only isolated test networks may use MaterialReview:AllowIsolatedHttp=true. The client disables redirects and sends only X-Api-Key to that origin. Keep Repractice:EmendaKey for other clients. Absence of MaterialReview:ApiKey selects the previous X-Emenda-Api-Key and X-Material-Review pair at startup. No failed request is retried with another credential. Compare the same historical item ID through both paths before retiring either secret. Keep secrets out of logs, requests to models and client applications.

## Request envelope

Use the existing envelope with UUIDs for actor, student and grant. Supply one authorized kind per request. Valid kinds are `homework`, `repractice`, `exam` and `worksheet`. Use `marking-list` for discovery without a task or lease. The new routes return plain JSON.

```json
{
  "actor": "11111111-1111-1111-1111-111111111111",
  "student": "22222222-2222-2222-2222-222222222222",
  "grant": "33333333-3333-3333-3333-333333333333",
  "subjects": [2],
  "write": false,
  "body": { "kind": "homework", "id": "44444444-4444-4444-4444-444444444444" }
}
```

| Operation | Request body beyond kind and id | Response |
| --- | --- | --- |
| marking-list | Optional subject, offset, pendingOnly and homework-only submittedOn (UTC+8 date) | items and next offset, using existing source filters |
| marking-context | None | Snapshot, student, subject, title, instructions, submission comments, grading scheme, ordered pages（重练的补充照片带 `extra: true`，可以承载任一印刷题的作答）, authorized attachments, known practice items and current result or null |
| marking-page | snapshot and sourceId from pages or an image attachment ID | Original base64 image, width, height and separate marks |
| marking-submit | snapshot, requestId, questions, optional comment, gradeValue or deferGrade, optional existing work ticket | verified, replayed, requestId, latest snapshot and result, pendingSync |
| marking-pending | Optional material id, offset, subject and includeIncomplete | items containing the whole question, kind, id, snapshot, studentId, subject, pages and attachments. Follow next even on empty pages because pagination counts source submissions |
| marking-collect | snapshot, requestId, markingQuestionId, regions and optional composition | verified, replayed, requestId, markingQuestionId, itemId, primary image metadata and authorized image reference |
| marking-recrop | Same as marking-collect, for a previously collected item | Same receipt with the existing itemId |

Set write to true only for submit, reconcile, collect and recrop. Request IDs are UUIDs scoped to a source operation. Retry a lost submission with the same payload and ID. Supply the existing work ticket when processing a lease. For revision specify mode `revision` and the complete replacement for each affected question. Keep the stable question UUID, response evidenceId UUID and unique ref. Omitted questions remain intact. The service checks the current snapshot and saves all changed pages in one native transaction. After a successful revision a nonempty pendingSync lists questions requiring downstream retry. Replay the same request to retry synchronization using the current committed results.

## Question and response contract

Each question has a unique id, optional number and statement, required boolean contextMissing, ordered regions and answers. Specify subject when the source lacks one. The first region identifies a visible part of the question on a submission page. Additional regions can include shared material, figures and image attachments. Use normalized upright fractions `{ sourceId, x0, y0, x1, y1 }` with positive dimensions. An area must reference this submission. The service cannot verify visual completeness.

Each answer supplies evidenceId, ref, judgement and position. Optional fields include studentAnswer, referenceAnswer, evidenceRegions, basis, reason, hint and error locations. A basis includes kind and rule. Use target, up to four targets on the error page, or an anchor with relation before, after, above or below for a missing step. Targets must be inside the response or its evidence. A mark can be on a different page than the final answer.

| Judgement | Required and forbidden data |
| --- | --- |
| correct | Check only. No hint, error reason or target |
| wrong | Cross, target, reason, basis and visible hint of up to 60 characters |
| incomplete | Same as wrong. A relative anchor is also valid |
| missing | A visible blank position, basis and hint. No student answer |
| unclear | Explain uncertainty in reason. No visible mark or hint. May omit position |

A missing photo never proves a blank. Unknown text stays absent. Do not provide a numeric grade for uncertain work. Exam marks do not change school scores. Returned practice must cover each printed item and never enters collection. HTTP 422 errors identify questionId, answerRef, field, code and message. HTTP 409 calls for reloading the source. No model settings, page previews or audit assertions are part of this contract.

## Direct operation and recovery

1. Discover submissions, fetch context and read all relevant original pages using one snapshot. Follow attachment IDs from context. A question may span pages. Include its ordered regions once, with the principal submitted region first. Each response keeps its own position. An error on a separate working page belongs in evidenceRegions and must have a bound target. Several targets may use separate evidence boxes on the same working page.
2. Submit once with a new requestId. A clipped source may have a surviving region, contextMissing=true and an unclear response with a reason and no position. Never invent a blank, crop or score. On ungraded numeric homework send deferGrade=true until all questions are resolved. On practice include one question per printed number. To confirm practice directly set confirmPractice=true on marking-submit without a work ticket, only after checking every page, every item and any dispute. This records the actor and uses the existing domain confirmation. Omit the flag to save for later. An early confirmation returns PRACTICE_NOT_READY and can be resubmitted without the flag.
3. Read result.status on submit or context. verified means the source was saved and read back. allKnownAnswersDecided covers only submitted answers and context flags. Inspect unclearRefs, incompleteQuestions and unreferencedPages separately. A reference does not prove visual coverage. practiceState shows whether a practice result is effective. Retrieve page.annotation to inspect the actual editable strokes.
4. Inspect status.layout by sourceId and position. OVERLAP includes both refs and a normalized intersection. UNUSUAL_EXTENT, FROZEN_OVERLAP and RELAXED_LAYOUT flag presentation risks. If a mark or note cannot fit, MARK_OMITTED or NOTE_OMITTED sets annotationsComplete=false. The original judgement and hint survive. Correct answers receive checks only. A missing annotation cannot turn into a correct answer. Existing preview clients keep strict layout. Invalid evidence, off-page insertion, authorization, stale snapshots, image integrity and document limits still block invalid writes.
5. To fix a response use mode=revision and the latest snapshot. Return only affected whole questions with stable identities. The page containing receipts may be updated even when its marks are unchanged. After a semantic edit check pendingSync. If needed call marking-reconcile with kind, id, latest snapshot and the original requestId. Without a requestId this rechecks the union of historical semantic changes for this source. The sync uses current values and per-revision idempotency keys. status.syncCandidates lists possible repair targets, not an outbox or failure count. A successful retry does not create a new source revision. Re-practice never creates a new mistake.
6. Collect eligible whole questions. If the latest revision changed question or work regions on a previously erroneous question, status.checkCrops suggests which existing crops to inspect. It is a revision hint, not a record of crop completion. Use marking-recrop for an existing item and marking-collect for a new one. Only submit the crop regions needed to display the question. No second judgement, model, polling process or manual review task is required.

## Collection

Only complete questions containing wrong, incomplete or missing qualify. IncludeIncomplete also returns deferred questions for inspection. Correct and uncertain peers remain in the same question. Submit one whole question with 1–12 distinct crop regions. Optional `composition.rows` is an array of nonempty rows of zero-based indices using each region exactly once. The service reads the saved judgement, fetches original bytes and sends the crop plan to Emenda. Crop selection is independent of evidence. Repeated collection resolves to one item for the same scoped question. Re-practice and new mistake pictures do not generate new mistakes.

## Storage and tests

Each existing page document keeps a server-managed marking member. Questions are stored once on the page of the first region. The first page also retains request receipts. reviewEvidence links marks to evidenceId and markingQuestionId. Manual editors cannot inject the marking member. Historical documents are never upgraded automatically. The submission limit is 1152 KiB and individual annotations retain their native limits.

Run PhotoReviewTests with HOMEWORK_REFERENCE_TEST_CONNECTION set to a disposable PostgreSQL admin connection and PRACTICE_TEST_RENDERER pointing to the installed renderer directory. The test uses the actual renderer and PostgreSQL with controlled image and admission responses.

## Explicit manual review upgrade

An authorized direct caller can use marking-submit with mode `upgrade`, a fresh snapshot, a request ID and structured questions to add evidence to an unstructured review. Only version 1 manual pages with marks and no other fields, plus unannotated pages of that submission, are eligible. Reviewed homework may have no annotations. This operation preserves all manual marks in order and leaves the teacher, review time, comment, score and homework status untouched. It cannot carry a grade, summary, deferred grade or work ticket. Practice and already structured results are excluded. Ordinary initial submissions still reject previously reviewed work. Retry the identical request for a receipt, then use revision for further edits. Source recovery provenance survives revisions.

For structured reviewed homework, use mode "placement" to move answers or targets without issuing a new grade. The actor must have marking write permission and supply a current snapshot and a new request ID. This mode takes no score, comment, deferred grading flag or work ticket. Question IDs, response identity, judgement and supporting text must match the stored result. The original teacher assessment and its authorship remain unchanged.

An explicit `initial` submission can publish a first assessment on submitted homework that already has version 1 manual marks. All annotated pages must be manual-only. The API verifies that every manual mark survives in order. Standard grading and deferred scoring rules apply. A missing mode, a published assessment, a structured page or an unknown document format cannot use this exception.
