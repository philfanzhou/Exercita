# Homework assignment attachments and image cleanup

## Storage

`homework_attachment` stores one image or link per row. It is owned by Exercita,
not by Student upload records. No numbered image/link columns or migration of
existing submission images are used.

| Column | Type | Contract |
|---|---|---|
| `id` | UUID primary key | Generated attachment identity |
| `homework_id` | UUID, required FK to homework | Exactly one owning assignment |
| `kind` | VARCHAR(10), required | `image` or `link` |
| `image_path` | TEXT, nullable | Required for image; NULL for link |
| `url` | TEXT, nullable | Required for link; NULL for image |
| `display_name` | TEXT, nullable | Optional display label |
| `sort_order` | INT, required | Order in the collection |

A check constraint enforces the mutually exclusive image/link shapes. An index
on `(homework_id, sort_order)` serves detail reads. Collection replacement assigns
new row IDs; object paths are retained for unchanged images. The application
validates count, scope, URL scheme and lengths before persistence.

`homework_image_cleanup` is a durable outbox with `id` (UUID primary key),
`homework_id` (UUID), `student_id` (VARCHAR(36)), `image_path` (TEXT) and
`created_at` (TIMESTAMPTZ), all required, plus nullable `next_attempt_at`
(TIMESTAMPTZ) indexed with `created_at`. Failed groups wait one minute before
retry so they cannot starve later work. It deliberately has no homework FK so
cleanup survives retention changes and failed assignment creation. The BFF
registers candidate paths with a one-hour `next_attempt_at` before image promotion.
Successful attachment saves remove those reservations atomically; failed saves
leave them for eventual cleanup. This also covers a promotion that finishes after
the assignment was deleted. Removing an image reference inserts its path
in this table in the same transaction; only successful physical cleanup removes
the queue entry. The cleaner checks current attachment references before removal. PostgreSQL
transaction advisory locks serialize upload registration, attachment replacement
and cleanup for one homework across processes. A retry renews its reservation
before promotion; replacement requires an unexpired reservation for each new
image and returns `HOMEWORK_UPLOAD_EXPIRED` otherwise. Workers reload candidates
after acquiring the lock, so a second worker cannot act on already consumed rows.
Nullable `claim_id` (UUID) and `lease_until` (TIMESTAMPTZ) mark the worker that
currently owns the physical deletion: a non-null `claim_id` is an exact,
round-trippable in-flight state, and its lease lets another worker reclaim a row
after a crash. Upload registration refuses (`HOMEWORK_CONFLICT`) while a claim is
in flight for one of its paths, and attachment replacement never accepts a
claimed path even if a fresh reservation row exists. The outbound Student delete
runs without the transaction or lock; the claim is committed before the call and
released with an uncancelled save when the call fails or is cancelled.

`homework.deleted_at` defaults to NULL; `assignment_version` defaults to zero.
The former hides deleted tasks while retaining their historical row and logs.
The latter protects an edit based on an older detail view. EF also checks
`updated_at` for submit/edit/delete races. PostgreSQL rollback covers the main
row, attachment changes, student submissions and cleanup inserts together.

## Generated worksheet

The companion `homework_worksheet` table uses the worksheet UUID as its primary key and eventual normal homework ID. It records the teacher, student, subject, preview title, ordered distinct question IDs, byte length, expiry and publication hash. The service derives the private object key from the worksheet UUID. A zero byte length marks an incomplete upload. The hash allows a retried publication with the same assignment fields to return the same assignment. Generated PDFs are exposed in the attachment read model as `kind: worksheet`. They are backed by private SeaweedFS objects. Cleanup holds the assignment lock while re-verifying the expiry/publication predicate and deleting the object, so a publication that commits after the expiry boundary cannot lose its object.

## Upgrade and rollout

The initializer creates both tables and adds the two homework columns
idempotently. Existing IDs, creator IDs, batch membership, text, submission images,
reviews and timestamps remain unchanged. Missing attachments read as an empty
list. No destructive backfill is needed. Editing one old multi-student check-in
row detaches only that row into a fresh single-student batch.

1. Deploy Student's assignment image promotion/deletion routes.
2. Deploy Exercita; ensure the shared `StudentService:Url` resolves to Student
   from its runtime network. Consul already supplies this service endpoint;
   `StudentService__Url` can override it. Local fallback is `http://localhost:5005`.
   The hosted cleanup worker starts after schema initialization.
3. Deploy Teacher BFF and both teacher/student frontends. Old requests without
   attachments preserve existing collections; old multi-student creation is rejected.

Keep the additive schema on rollback. Once a task has been soft-deleted, do not
roll back to an Exercita binary that ignores `deleted_at`: it would expose deleted
rows again. Roll back only to a compatible binary, or carry the deletion filter
and creator/submission guards forward. Stop the worker before maintenance that
changes image ownership; pending cleanup records must be retained.

## Verification

Run the Exercita Release build and tests. Set `HOMEWORK_REFERENCE_TEST_CONNECTION`
to an **owned disposable PostgreSQL 15 instance** to enable real migration and
concurrency tests; the test role must create/drop databases. Each test uses an
isolated database. `HomeworkAssignmentPostgresTests` covers additive upgrade,
legacy-image retention and both outcomes of submit/delete races. Assignment tests
also cover permission checks, partial storage failure and durable retry. Student's
`HomeworkAssignmentImageTests` covers scoped deletion and thumbnail/staging cleanup.
