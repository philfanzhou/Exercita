# Homework

A teacher may attach one question-bank worksheet to a normal assignment. The portal provides ordered question content. Exercita generates the A4 preview, persists the PDF and publishes that same object as an assignment attachment. The download requires the assignment's student ID and a published, active assignment. Replaying the same publication returns the existing homework ID.

普通题单和错题重练共用[学生用卷版式](Repractice.md#printed-paper)。普通题单保留姓名、日期填写栏和题量，不加重练二维码或卷号。

Exercita owns teacher assignments, student submissions and reviews. New assignments
support `Normal` and `PeriodicCheckIn`, each assigned to exactly one student.
Vocabulary learning is a continuous Daily activity owned by Student; legacy
`VocabularyPlan` homework is retained for audit and excluded from homework lists.
See [list compatibility](./ListQuery.md) and
[ADR-0024](https://gitee.com/philfanzhou/Ruoyu.Study/blob/4181bb6431561bb4be85d3acb09f75463b44a062/docs/adr/0024-vocabulary-continuous-daily-routine.md).

## Assignment creation

The Teacher Portal form selects one managed student for either homework type.
Normal creation sends one request, with no per-student loop. Periodic creation
also creates exactly one homework row. A request targeting multiple distinct
students is rejected in full, before adding rows or saving changes; it is never
silently truncated to the first student.

| Type | HTTP route | Student input | Success response |
|---|---|---|---|
| Normal | `POST /api/homework` | `studentId` | `{ "success": true, "data": { "homework_id": "uuid" } }` |
| PeriodicCheckIn | `POST /api/admin/homework/periodic` | `studentIds: ["uuid"]` | `{ "homework_ids": ["uuid"] }` |

The periodic request and response retain their array shapes for existing
single-student clients. After trimming, removing blank IDs and case-insensitive
deduplication, the request must contain exactly one student. Repeated forms of
the same ID still create one row. The BFF resolves the canonical ID from Student;
Exercita independently enforces the one-student rule for internal callers.

Example periodic request from the browser:

```json
{
  "studentIds": ["11111111-1111-1111-1111-111111111111"],
  "subject": 1,
  "title": "Daily practice",
  "assignmentInstructions": "Upload a practice photo each day.",
  "periodDays": 10,
  "startDate": "2026-11-07"
}
```

The trusted BFF injects the authenticated teacher's `teacherId`. The service
requires a non-empty teacher ID. The browser cannot select or impersonate the
creator. Subject values are 0–9 in Homework; the BFF additionally checks the
teacher's assigned subjects and managed students.

Both types accept optional `assignmentInstructions`, trimmed to at most 2,000
characters. The form requires a title. Normal accepts optional `deadline`, plus
`gradingType` (`Percentage`, `Points`, `CommentOnly`) and `maxScore` for points.
The default is `Points / 100`; a points maximum is 0.01–10,000 with at most two
decimal places. The form converts a selected deadline date to the end of that
local day. The Normal API also retains legacy `imagePaths` and `comments` inputs;
creation does not require student submission content. Instructions are distinct
from submission comments and review comments; see
[Normal lifecycle](./NormalHomeworkLifecycle.md).

Periodic creation requires `periodDays >= 1` and a non-default `startDate`.
The BFF accepts only a real calendar date in strict `yyyy-MM-dd` format. This
homework type uses completion progress, with no scoring or grace-window fields.

### Creation errors

Domain errors carry a stable `HOMEWORK_*` code. Errors use
`{ "success": false, "errorCode": "...", "message": "..." }`.

| HTTP | Code | Condition |
|---|---|---|
| 400 | `HOMEWORK_STUDENT_IDS_REQUIRED` | No nonblank student ID |
| 400 | `HOMEWORK_SINGLE_STUDENT_REQUIRED` | Periodic creation targets more than one distinct student |
| 400 | `HOMEWORK_TEACHER_ID_REQUIRED` | Missing or empty trusted creator ID |
| 400 | `HOMEWORK_INVALID_SUBJECT` | Subject outside the Homework range |
| 400 | `HOMEWORK_SUBJECT_NOT_ASSIGNED` | Subject not assigned to the teacher (BFF) |
| 403 | `HOMEWORK_FORBIDDEN` | Teacher identity or managed-student authorization fails (BFF) |
| 400 | `HOMEWORK_INVALID_INSTRUCTIONS` | Instructions exceed the limit |
| 400 | `HOMEWORK_INVALID_GRADING_TYPE` | Unknown Normal grading scheme |
| 400 | `HOMEWORK_INVALID_MAX_SCORE` | Invalid points maximum |
| 400 | `HOMEWORK_INVALID_PERIOD_DAYS` | Nonpositive duration |
| 400 | `HOMEWORK_INVALID_DATE` | Invalid start date or date format |
| 400 | `HOMEWORK_INVALID_REQUEST` | Invalid JSON, types or conflicting case-variant fields (BFF) |

The BFF completes authorization before forwarding and the domain validates before
persistence. Unauthorized-student errors take precedence over the multi-student
error in the BFF. An old periodic client selecting multiple students receives
400 and creates no tasks. Normal's existing single-student wire contract is
unchanged; the bulk loop was a frontend behavior.

## Historical data and task batches

Removing bulk creation does not require a schema change, migration, backfill or
data deletion. Existing homework IDs, ownership, instructions, submissions,
reviews, daily images and process history remain intact.

Each new periodic assignment keeps a fresh non-empty `BatchId`, even though it
contains one student. Separate assignments with identical settings receive
different batch IDs. Existing queries continue to support historical batches:

- Rows with `BatchId` are grouped by that ID, including batches with many students.
- Legacy rows without `BatchId` use the full signature
  `(teacherId, title, subject, startDate, periodDays)`. Subject remains part of
  the signature so unrelated tasks do not merge.
- Batch pagination counts batches. `studentCount` counts distinct student IDs;
  historical duplicates do not inflate the number of students.
- A batch response includes `batchId` (nullable for legacy rows),
  `representativeHomeworkId`, title, subject, start date, duration, original creation
  and latest assignment times, student count and homework type. Ordering is start date descending, assignment
  time descending, then representative ID.
- Progress groups historical duplicate rows by student GUID, counts distinct
  submitted dates and caps completion at 1.

These are read-compatibility rules, not permission to create new multi-student
assignments. Keep the batch queries. Editing one historical check-in assignment gives that
student's row a fresh batch ID; other students' rows remain unchanged.

## Assignment attachments, editing and deletion

Normal homework and check-in tasks accept multiple teacher images and links.
They use an ordered `attachments` collection, stored as one row per attachment in
[homework_attachment](../../database/tables/homework_attachment.md). This is
separate from student submission images, comments, reviews and annotations.
Existing homework without attachment rows returns `attachments: []`; no old
submission image is copied or reclassified.

The BFF accepts `assignmentImagePartIds`, retained `assignmentImagePaths` and
`assignmentLinks`. It authorizes the student and creator before promotion,
assigns the creation ID, registers future image cleanup through the internal
`POST /api/homework/assignment-uploads` route (`homeworkId`, `studentId`, trusted
`actorId`, `imagePaths`), and then converts staged images through Student.
Registration must succeed before storage is touched. Accepted attachments cancel
their reservations in the same transaction as the assignment save. Failed or
interrupted saves leave a one-hour grace period before cleanup, including images
never attached to a homework row. Upload registration, reference changes and
cleanup are serialized for each homework; expired uploads cannot be attached
after cleanup (`HOMEWORK_UPLOAD_EXPIRED`) and must be uploaded again. Upload registration
returns `HOMEWORK_CONFLICT` while a cleanup deletion is in flight for one of its paths.
No browser endpoint exposes this registration. Retained
paths must already belong to that assignment. The internal create/update API
accepts `attachments: [{kind: "image", imagePath: "..."}, {kind: "link", url: "..."}]`.
At most 9 images and 10 links are accepted. Image paths must exactly match
`uploads/homework_assignments/{homeworkId}/{studentId}/{partId:N}.jpg`.
Links must be absolute HTTP(S) URLs without credentials or control characters,
at most 2,048 characters. Optional display names are at most 200 characters;
array order determines `sortOrder`. External URLs are stored, never fetched.

`GET /api/homework/{id}` adds `attachments`, `assignmentVersion`, `hasSubmissions`,
`periodDays` and `startDate`. Teacher BFF adds `canEdit` for the creator of a
Normal/check-in assignment and `canDelete` only when it has no submissions.
`canManage` and `canReview` retain managed-student review/annotation semantics.
Rows with an unknown historical creator remain readable, but cannot be claimed
by another teacher for editing or deletion.

Updates include trusted `actorId` and optional `expectedVersion`. The UI always
sends the version read when opening the editor. Editable fields are title,
instructions, attachments, Normal deadline (explicit `clearDeadline` internally),
and check-in start date/duration before the first submission. Student, homework
type and creator stay fixed. The creator can change Normal grading via
optional `gradingType` and `maxScore` on the same PUT, including after submission
or the deadline. Creation limits apply. Switching away from `Points` clears the
maximum. Check-ins reject grading fields.

Omitted or unchanged grading fields preserve the review. Changing the scheme
or points maximum on Reviewed work requires explicit confirmation. Send the
assignment's original `expectedVersion` and echo the exact detail `updatedAt`
(`createdAt` if absent) as `confirmResetForUpdatedAt` only after confirmation.
Missing confirmation returns 409 `HOMEWORK_REVIEW_RESET_REQUIRED`. A stale
confirmation or version returns 409 `HOMEWORK_CONFLICT`. The save atomically
returns the work to Submitted and clears `gradeValue`, legacy `score`, `reviewedBy`
and `reviewedAt`. Review comments, submission data, annotations and historical
process logs remain. Review requests accept `expectedVersion` to reject a grade
entered against a previous scheme.

Omitted/null `attachments` preserves
the collection; an explicit empty array removes it. Old clients omitting the
new fields therefore do not erase attachments.

Every successful teacher assignment edit records server UTC time in `assignedAt`,
including edits to submitted homework. The original `createdAt` remains immutable.
Date filters, counts, list and teacher-summary ordering use `assignedAt ?? createdAt`;
legacy rows need no timestamp backfill. Submission, check-in, annotation and review
updates do not refresh assignment time. Detail and summary responses expose the
additive `assignedAt` field. Editing assignment time does not move a check-in window.

The Normal editor places its deadline immediately after the title, with a local
date-only input and an explicit clear action. New or changed dates save the end of
the selected local calendar day (23:59:59.999), serialized as UTC, matching the
creation form. Editing other fields preserves the exact original timestamp,
including seconds; historical deadlines are not rewritten in bulk.

Deletion is prohibited if status is not Pending, any daily submission exists,
Normal detail contains submission/review timestamps, review results or reviewer,
student images or submission comments, or a submission/review process log exists. This also protects inconsistent
historical rows whose status was never updated. It returns 409
`HOMEWORK_ALREADY_SUBMITTED`; another creator returns 403 `HOMEWORK_NOT_CREATOR`.
A submitted check-in date-window change returns 409 `HOMEWORK_WINDOW_LOCKED`.
Stale edits and racing writes return `HOMEWORK_CONFLICT`. PostgreSQL concurrency
checks and an atomic save prevent a successful submit and delete from both
committing, including the first daily check-in.

Allowed deletion soft-deletes only the selected homework row. The same transaction
removes its attachment references and queues teacher image paths for cleanup.
Student submission data and logs are not deleted. All normal homework queries
exclude soft-deleted rows. The service immediately asks Student to remove each
image, its thumbnails and retained staging copy. Failed physical removal remains
in a durable queue scanned every 30 seconds; failed groups wait at least one
minute before their next attempt. Delete responds with
`{success:true,data:{cleanupPending:boolean}}`; the UI distinguishes deferred
cleanup. Removing images during editing uses the same queue. Link removal only
removes the database reference; it never affects the remote website.

The additive migration, deployment order and rollback constraints are documented
with the [attachment tables](../../database/tables/homework_attachment.md).

## Queries and submission lifecycle

| Route | Purpose |
|---|---|
| `GET /api/homework` | Student homework list; range, counts and paging follow [ListQuery](./ListQuery.md) |
| `GET /api/homework/{id}` | Homework details including instructions and Normal submission/review data |
| `PUT /api/homework/{id}` | Creator-only assignment update; see below |
| `DELETE /api/homework/{id}?actorId=` | Creator-only deletion before any submission |
| `POST /api/homework/{id}/submit` | Normal student submission |
| `POST /api/homework/{id}/review` | Normal grading and revision of the current review |
| `POST /api/homework/{id}/annotations` | Current annotation document for a submitted original image |
| `GET /api/admin/homework/teacher/tasks` | Student-scoped teacher summaries |
| `GET /api/student/homework/{id}/calendar` | Student check-in calendar |
| `POST /api/student/homework/{id}/daily-submit` | Today's check-in submission |
| `GET /api/admin/homework/{id}/students-progress?studentId=` | Progress for the managed student |
| `GET /api/admin/homework/{id}/student-calendar?studentId=` | Managed student's calendar and daily photos |

[Normal lifecycle](./NormalHomeworkLifecycle.md) owns submission, grading,
annotation and teacher-access rules.
[Periodic submission](./PeriodicCheckInSubmission.md) owns image limits, path
validation, date/timezone rules and same-day replacement. A daily submission is
stored separately from Normal detail, uniquely by homework, student and date.

Calendar responses are direct objects containing `requiredDays`, `windowStart`,
`windowEnd` and `submissions`. Each day has `date`, `status` (`submitted` or
`absent`), `imageCount` and `imagePaths`; absent days have no images. Progress
responses are direct arrays of `studentId`, `studentName`, `actualDays`,
`requiredDays`, `completionRate` and `lastSubmittedOn`. The last submission date is
null when the student has no timestamped submission. These responses do not use
the Normal success envelope.

A teacher calendar may start from a historical batch's representative homework
ID. The service locates the requested student's own row inside that batch before
reading daily photos. A student outside the batch returns `HOMEWORK_NOT_FOUND`;
a non-periodic task returns `HOMEWORK_NOT_PERIODIC`. The teacher view is read-only.

## Architecture and trust

Exercita is HTTP-only; see
[ADR-003](../../overview/ADR-003-homework-webapi-only.md). Portal BFFs authenticate
the user and authorize the student scope. Exercita trusts their injected IDs and
does not authenticate user JWTs. The Teacher BFF checks managed-student access
for details, changes, reviews, annotations, progress and calendars. Editing and
deletion additionally require the original creator in both the BFF and Exercita.
Read, review and annotation permissions remain shared among managed-student teachers.

Endpoints delegate to `HomeworkDomainService`, which accesses repository
interfaces and commits through the unit of work. PostgreSQL table contracts are
maintained under [database documentation](../../README.md); image promotion and
reference ownership follow
[ADR-0005](https://gitee.com/philfanzhou/Ruoyu.Study/blob/4181bb6431561bb4be85d3acb09f75463b44a062/docs/adr/0005-homework-image-promotion-and-reference-ownership.md).
Coding and logging conventions follow the repository coding policy. API inputs
carry image path references, not base64 image contents.

## Verification

Run from `src`:

```bash
dotnet build Exercita.sln --configuration Release
dotnet test Exercita.sln --configuration Release
```

`PeriodicCheckInDomainServiceTests` covers single-student creation, validation
before writing and independent batch IDs. `PeriodicCheckInEndpointsTests`
checks error status codes and the retained success response shape.
`HomeworkRepositoryBatchTests` covers historical multi-student batches,
legacy signatures and duplicate rows. Normal lifecycle and list tests cover
existing submission and query behavior. Optional PostgreSQL checks and their
isolated database requirements are documented in [ListQuery](./ListQuery.md).
Teacher BFF and form checks are listed in
[Teacher homework](https://gitee.com/philfanzhou/Ruoyu.Study/blob/4181bb6431561bb4be85d3acb09f75463b44a062/src/teacher_portal/docs/modules/H/Homework.md).

## MistakeRepractice

See the [dedicated command and state contract](Repractice.md). The ordinary list and mutation endpoints exclude this kind. The portals merge its authorized cards by state.
