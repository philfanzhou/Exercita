# Review dispatch

Normal homework uses the submitted ordered list and its original submission time.
Either write order is valid. The trigger admits one initial task only after all
submission and assignment images are available. A database scan retries admission
after copy completion or restart. The ticket in submission_readiness fences
duplicate dispatch. A changed list supersedes unfinished initial work. Only
a known automatic result is eligible for a new full review after grading.
Teacher edits and unknown prior grades are protected at claim and commit.
Returned practice papers use their published pages. Explicit feedback retains
its own tickets. Claim binds the current version and queue listings expose due
times for lease recovery. Published uncertain pages need no extra direction check.

PostgreSQL notifies ruoyu_review on task writes and ruoyu_change on practice changes with a hashed student routing key. These are hints without content or credentials. Automation can only consume work via an authorized grant. On reconnection list pending work again. No historical import is performed.

Practice maintenance listens on ruoyu_practice before draining work. Its next wake is the earliest actual due time, including recovery from abandoned leases. Keep a dedicated session available and avoid transaction-pooling LISTEN connections.

## Optional audit receipts for ruoyu-review 2.2.0

The review provider supplies evidence and validates receipts. Model selection, policy, independent judgement, disagreement resolution and visual inspection run in the caller. A receipt attests to the caller's work. It does not prove the correctness of the answer or that a model ran. Existing manual callers may omit audits.

* A full page read includes `redInk`, up to 64 normalized boxes containing red strokes near dark writing. Color alone cannot establish who wrote an answer. These hints never enter the coverage inventory. Crop reads keep their original contract.
* `preview` returns the rendered page at image index 0 and a lowercase `previewHash` for that exact preview token and pre-audit document, including the source digest, decisions and editable marks. The digest is opaque. Always use the latest preview. The default remains up to three risk details, comparing the previous overlay during a revision. To compare against the original image instead, set `detailRefs` to at most 12 distinct marked references or `allCrosses` to true for up to 24 crosses. An empty list requests just the page. Each selected placement has a `detailIndex` for a paired image with original above and current overlay below. The provider persists neither the previews nor the crops.
* `validate` optionally accepts `audits` in preview-token order, with one record per supplied page, including only changed pages for a revision. Each record requires `position`, `previewHash`, `policyVersion`, `visualRequired`, `visual`, `requiredRefs` and `items`. A passed visual check names its `visualModel`. A skipped check is legal only when optional and carries no model. Optional `correctionCount` ranges from 0 to 8. The authenticated provider request limit is 1,152 KiB for validation and 64 KiB for other operations.
* The unique `requiredRefs` list declares mandatory semantic checks. Each must have an item with the answer `ref`, `model` and a decision of `confirmed`, `corrected` or `unclear`. Additional sampled answers are allowed. Unclear must match the final judgement. Optional `originalJudgement`, `reason`, `risks` and `visualIssues` record compact changes. Limit policy and model names to 80 characters, reason to 160 and each flag list to eight 80-character entries. Exclude raw prompts, transcripts, credentials and image bytes.
* Submit uses only the validated receipt, rechecking latest-page bindings. The existing JSON document stores the page summary in `reviewMeta.audit` with server completion time, and individual reports in `reviewEvidence[].audit`. No migration or extra write occurs during validation. A later page change invalidates its old page-level report. Frozen evidence retains its per-answer history unless rechecked. Kept pages and human marks remain unchanged.

Upgrade the Emenda annotation validator to accept skill 2.2.0 before switching this provider, then update the portal and Automation. Roll back callers first. Keep the Emenda reader compatible with already stored documents.
