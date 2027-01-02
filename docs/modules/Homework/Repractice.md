# Paper-based mistake re-practice

## Trusted callers

Only portal backends call POST /internal/repractice/{op} with the configured bearer key. The envelope contains studentId (UUID), actorId (verified account or teacher), teacher (boolean), subjects (permitted positive IDs) and body (operation-specific JSON). The gateway must verify current management or family access every time. Keep this route on the service network. A QR token locates a page under this scope and never authenticates the caller.

The owner is learner plus student or teacher plus teacher ID, always partitioned by student and subject. All linked family accounts share a learner list. Creator identity is retained separately for cancellation. Authorized viewers share the published work.

| Operation | Body and effect |
|---|---|
| book | Empty object. Resolve current source and printable catalog batches. Prune invalid links, return lists, records and printable questions. |
| add | ids, optionally token set to recommend. Deduplicate, group and reject the entire operation above 100 per subject. |
| save | subject, version, title, items with id, selected, spaceMm, breakBefore and optional pictureWidthsMm. Can only reorder, configure or remove existing entries. |
| recommend | subject, groups, count, order and seen. Rank wrong, blank and new in that order. Exclude saved or open questions. |
| preview / preview-page | subject and version return a rendered PDF that expires after 24 hours: id, count and questions, each with its id and its first (start) and last (end) page. [Unchanged content reuses the stored preview](#preview-reuse-and-rendering-limits). Use id and page to read a JPEG data URL. |
| publish | Preview id, subject, list version and optional teacher deadline. Return duplicates and a challenge on conflict. Repeat with override equal to that challenge to accept exactly that overlap. The preview id also identifies the published homework on replay. |
| tasks / resolve | Empty body lists authorized summaries. A page token resolves to one authorized paper ID. |
| detail / file / photo | id. Return current detail, official PDF bytes or the current JPEG for page. detail 的 `photos` 按位置列出每张照片的 `page`、`id` 和 `extra`，见[答卷照片](#答卷照片)。 |
| history | itemId. Current confirmed results in descending submission order. |
| upload | id, version and base64 JPEG photo. 带 `extra: true` 时，没有页码二维码的照片直接收为补充照片；不带时返回 needsPage，再用 page 重传。该页已有照片时返回 duplicatePage，用 page 加 `replace: true` 替换，或加 `extra: true` 两张都保留。A change after submission resubmits. |
| remove-photo | id、version 和 page。删除该位置的照片，仅限学生端，且照片未锁定。已提交的答卷不能少于试卷页数。 |
| submit / grade / confirm | id and version. Save the complete return, explicitly queue grading, or confirm a resolved review. A repeated confirmation returns the current summary. |
| cancel / comment | id and version plus returnToList (default true) or teacher comment. Only the creator can cancel pending work. |
| edit / reanalyze / adopt | id, version, itemId plus edit or proposal as applicable. Edit the current result. Reanalysis preserves parts and crops and returns a ten-minute proposal bound to actor and version. Use sticky routing for adoption across multiple instances. |

## 答卷照片

试卷页数是照片张数的下限。照片数不少于试卷页数时才能提交，因此学生可以加纸答题。

- 识别到二维码的照片使用试卷页码。没有识别到的照片是补充照片（`extra`），按上传顺序占用最小的空位置。张数够了之后，位置从 1 开始连续，没有空缺。
- 添加、替换或删除照片后，补充照片的位置可能改变。客户端用 `id` 识别照片，用当前的 `page` 读取。
- 补充照片可能是加的纸，也可能是二维码拍不清的试卷页，上面的作答可以属于任何一题。批改每道题时，先送该题的试卷页，再送全部补充照片；补充照片缩到最长边 1800 像素，以免超过请求大小上限。
- 一份答卷最多 12 张补充照片。

## Storage and recovery

The initializer creates homework_practice with UUID primary key, student_id, owner, subject, kind, state, integer concurrency version, due and jsonb payload. Partial uniqueness enforces one list per student, owner and subject. Mutation transactions take a PostgreSQL advisory lock per learner. A revision mismatch rejects stale writes. The normal homework table and the paper share an ID. Only the specialized reader handles these rows. Clients merge cards into ordinary homework views.

Pending includes staged work already promoted to durable homework paths. Submitted is an explicit return. Grading locks pages. Failed allows a retry or replacement. Review blocks confirmation on uncertain parts. Completed allows teacher-only correction. Canceled is terminal. Compute counters from the latest current results, excluding canceled, unfinished and blank attempts. A fresh original error can reopen a previously successful question. Repeated original links never multiply the attempt.

Keep PostgreSQL, the private worksheet bucket and Studia homework images in the same recovery window. Preserve repractice/{id:N}.pdf and the current page parts under uploads/homework/{homeworkId}/{studentId}/{part:N}.jpg. Compare digests before grading. The worker reclaims a grading job after a 22-minute lease with a 20-minute processing budget. It retires consumed previews, expires unpublished previews after 24 hours and retries cleanup of replaced parts. Monitor old due rows. Reconcile unreferenced uploads after interrupted cross-store writes before deleting any objects.

## Printed paper

Re-practice uses portrait A4 with 25 mm at the top, 14 mm on each side and 12 mm at the bottom. Each question starts with 2 mm of padding. Another 5 mm separates consecutive questions on the same page. Questions retain their answer space without a divider. The title repeats above the body and page numbers appear in the footer.

Stems and options use 10 pt Song type with a 1.65 line height. Chromium prefers SimSun (宋体). The Linux image includes Noto Serif CJK SC as the Song fallback. To match a Windows SimSun proof exactly, provide the licensed SimSun font to the renderer through the system font directory before startup. Font metrics can change line breaks. Ordinary worksheets retain their own fonts, margins and title block.

Both worksheet modes measure each question at the A4 body width after loading fonts and decoding pictures. A question up to 260 mm tall stays together when possible. Taller questions can start in the remaining space and split across pages, including immediately below the ordinary worksheet title block. A manual page break before a re-practice question still takes precedence.

The renderer scans standalone figures in reading order, including a trailing block of image references on separate lines and the plain picture gallery. Two consecutive figures share a centered row when the shorter height is at least 80% of the taller height and both printed widths plus a 6 mm gap fit with 1 mm to spare. Keep a pair together across page breaks. Do not scale pictures to create a pair or move inline and option images. These decisions use only local layout measurements. Re-practice reserves the full configured answer space after all figure rows and choices, below the taller figure in the final pair. The end of the answer area determines the last page of the question.

For re-practice, try the first unpaired figure at the right of the first line when it precedes all other figures. Reserve a 5 mm gap and at least 18 full-width characters for the text. Chromium checks the result with 1 mm reserved for print rounding. If the text overflows or the layout saves no height, center the figure below the stem. Additional standalone figures follow in order. Leave in-sentence references and option pictures in place. A complete grid of short choices can share the space to the left of a tall figure when it fits without changing columns. Keep the requested print width and answer space throughout.

After fonts and pictures load, Chromium measures the options for each re-practice question against the A4 body width. For four choices, try four columns, then two, then a single column. If all choices fit in one row, use the natural width of each label and its content, including inline math and pictures, and distribute the remaining space evenly between choices. Keep at least 5 mm between columns. When choices span multiple rows, align columns across rows. Preserve reading order and the requested picture sizes. Options with manual line breaks or display equations keep the single-column layout. The PDF preview and published paper share the same line breaks.

The preview JPEG shows a 20 mm square guide 4 mm from the top and 14 mm from the right. The stored preview PDF stays clean. Publication stamps each page with a distinct QR code in the same square, including the quiet zone, and adds the paper number in the footer. Print at actual size when checking physical dimensions and verify photo recognition on paper after changing print settings.

## Configuration and tests

Configure PortalUrl (student portal root). A trusted gateway may use X-Api-Key with the explicit repractice.access grant under [PortalAccess:Callers](Marking.md#trusted-backend-credentials). Repractice:PortalKey (at least 32 characters) remains supported for existing gateways. Send only one credential. The worker starts with a configured legacy key or an enabled repractice caller. Under the same section set EmendaUrl and EmendaKey for the existing product partition, CatalogUrl and CatalogKey for Quaestura WorksheetCatalog:ReaderKey, TutorUrl and TutorKey for AI Tutor REPRACTICE_WORKER_KEY. Use separate secrets. Configure Worksheets:Storage with Endpoint, Bucket, AccessKey, SecretKey and optional Region. Limit Worksheets:ImageOrigins to the signed catalog image origins. Install renderer dependencies and Chromium, or build the host image.

Practice photo responses stream from the private Exercita bucket; each copy is limited to the 10 MiB upload budget and aborts after `Repractice:PhotoCopyTimeoutSeconds` (default 30).

The renderer consumes ordered `pictures` entries from the printable catalog, including a stable key, a signed path and a printWidthMm value per image. The same rule applies to normal worksheets. Keep the original aspect ratio and cap oversized images to the available width and 230 mm height. Older catalogs that only supply picturePaths use 60 mm. Explicit widths already stored in the catalog still take priority over this default. Draft `pictureWidthsMm` is an optional map from picture keys to 1–182 mm overrides. Removing a key restores its catalog value. Replaced images have new keys and ignore old overrides.

Both worksheet paths accept canonical UTF-8 SVG line diagrams from Quaestura (up to 512 KiB) through the existing origin and byte limits. Static diagrams use their own zero-origin viewBox. Responsive diagrams carry five `data-heights-mm` values and ordered nested SVGs with classes `size w40`, `size w50`, `size w60`, `size w80` and `size w100`. The print renderer selects the nearest design width, switching up at 45, 55, 70 and 90 mm. It verifies each viewBox against the metadata and prints just the selected drawing as an isolated image. Only approved vector elements and presentation attributes are used. Invalid inputs fail preview. No uploaded CSS or scripts run in the page.

The selected layer's aspect ratio sets the actual image height before measuring choices, wrapping stems and computing PDF page ranges. For example, a 100 × 28 mm horizontal layout occupies 28 mm at 100 mm, even if a narrow variant stacks the same drawings vertically. Between design widths all dimensions scale proportionally. Fitting never changes the stored width. Deploy this renderer before enabling catalog SVG uploads. Restore compatible raster references before a downgrade. No new credentials, data migration or changes to published files are required.

Set `Repractice:CatalogLayoutKey` to the separate Quaestura `WorksheetCatalog:LayoutKey` secret (at least 32 characters) after upgrading Quaestura. Without this key or a printable `layoutRevision`, the paper retains its private layout. The preview fingerprint covers the revision. After overlap checks and successful PDF storage, publication queues a `layout` document in the same transaction as the assignment. Each edit contains the question ID and revision, changed answer space (including zero) and changed widths by current picture key. Recheck stored overrides before queuing edits. Ignore negative answer spaces, invalid picture keys and widths outside 1–182 mm. Empty batches create no work.

After commit, Exercita immediately tries POST `/internal/v1/worksheet-catalog/questions/print-layout` at CatalogUrl using `X-Worksheet-Layout` with a three-second budget. The existing worker picks up outstanding jobs after 30 seconds and retries failures every five minutes. Acknowledged skips for missing or changed questions are final. Monitor overdue `layout` documents and check both services' credentials if delivery stalls. Drain these jobs before reverting the worker. No schema changes are required.

The image build runs `node --test /app/renderer/repractice.test.cjs /app/renderer/picture-widths.test.cjs` with the packaged Chromium. Run `node --test src/Host/renderer/repractice.test.cjs src/Host/renderer/picture-widths.test.cjs` locally with the matching browser. The tests measure printed stem and option pictures, font size and placement, check long titles and exact page ranges for answer spaces and manual breaks, compare the rasterized preview and official body, and verify divider removal, QR geometry and per-page scanning.

For the PostgreSQL flow test set HOMEWORK_REFERENCE_TEST_CONNECTION to a disposable database admin connection, PRACTICE_TEST_RENDERER to the installed renderer directory and PRACTICE_TEST_S3 to an isolated S3rver endpoint with a practice bucket and its default test credentials. Run dotnet test src/Exercita.sln -c Release. The flow uses a real database, storage, Chromium, QR scanning and worker with controlled partner responses. Do not point it at production.

## Preview reuse and rendering limits

A preview is laid out once for each distinct content. The fingerprint covers the title, the selected questions in order with their print settings, and the catalog revisions. It leaves the list version out, so opening, reloading or saving a list again without a printable change returns the stored preview and extends it to 24 hours. Reuse also requires the same actor, an existing PDF, the installed renderer revision (a hash of the renderer scripts and lock file) and at least five minutes before expiry. Publication still checks the current list version, catalog and sources.

Layout runs between two short transactions. Neither the learner's advisory lock nor a database connection is held while Chromium works, and the second transaction checks the list version again. Each list has at most one layout under way on an instance. Requests for the same content join it, and newer content cancels it; readers of the cancelled one receive 409. A reader who disconnects does not cancel the work, so a reload picks up the layout already started.

Page images are drawn six at a time in one Node process and kept in memory for ten minutes after the last use. Concurrent requests for a page share the work.

| Setting | Default | Purpose |
|---|---|---|
| `Worksheets:LayoutConcurrency` | 2 | Chromium layouts running at once, shared with teacher worksheets. |
| `Worksheets:LayoutQueue` | 24 | Layouts that may wait. A full queue, or a wait over 30 seconds, answers 429 with `Retry-After`. |
| `Worksheets:PageConcurrency` | 2 | Node-only jobs at once: page images, QR stamps, scans and photo thumbnails. Layouts never delay them. |
| `Repractice:PreviewCacheMegabytes` | 64 | Memory limit for page images. |

The limits apply per instance. The 60-second render limit starts when a job gets its slot. Logs record the duration of each layout and page batch.

## Direct native marking

The [native submission API](Marking.md) supports an explicit confirmPractice flag for direct marking writes. Without a work ticket, the authorized caller can commit fully resolved practice in the same transaction as the annotations. Omit the flag for an incomplete draft. The existing work-ticket adoption and interactive confirmation paths remain available.
