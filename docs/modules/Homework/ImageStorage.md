# Homework image storage

Use the existing private Worksheets storage endpoint and bucket. Grant read and write for uploads/staging/, uploads/homework/ and uploads/homework_assignments/ including thumbnail keys. Use a random shared HomeworkImages__Key of at least 32 characters on Exercita and both portal APIs. Keep port 5009 private. The gateway authorizes access to a learner and assignment before submitting part IDs. The service requires X-Homework-Images for all private image operations.

The /api/oss group accepts POST stage-image (multipart file, 15 MiB maximum), POST homework-images/promote and homework-assignment-images/promote (homeworkId, studentId and up to nine partIds), POST homework-images/delete (submission compensation with imagePaths), and GET homework-image-content (objectPath and optional size). Originals retain their keys and bytes. Only canonical submission and attachment keys are readable. Re-practice writes directly to the private bucket. Cleanup uses the existing durable assignment and practice workers.

## Cutover

Fence homework writers, snapshot PostgreSQL and back up source objects. Inventory every original, attachment, annotation source, daily image, practice return, pending deletion and derivative. Copy the three prefixes from learner storage without overwriting conflicting content. Verify SHA-256 with a second read. For each daily reference to uploads/staging/{part}/upload.jpg also copy to uploads/homework/{homework}/{student}/{part}.jpg with matching variants. Stop on missing references. Retain source copies. The initializer normalizes legacy JSONB string or array columns to text and substitutes these permanent keys in order. Repeated startup leaves permanent keys unchanged. No identifiers, grading fields or annotation documents change.

Switch Exercita, both portal APIs, then Studia. Check row digests, ordered daily lists, every required read, upload retries, teacher attachments, cross-owner rejection and re-practice. Before reversing the switch fence writes and restore Studia routes, copy back new files and check every digest. The previous Exercita reads permanent daily paths. Restore a backup only on an isolated target and reconcile any subsequent writes.

## Owner-published orientation

Enable only after deploying StructaDoc v2 on the private network. Set
`Orientation__Enabled=true`, `Orientation__Endpoint` (StructaDoc origin),
`Orientation__ApiKey` (dedicated image:orient grant) and
`Orientation__S3Origin` (same trusted path-style S3 origin as StructaDoc).
Supply credentials through protected configuration. Never log the grant or signed URLs.

The feature is off by default. Existing rows stay unqueued. Newly admitted originals
are processed from the current content digest with an independent operation and
attempt. Auto may return unchanged upright/uncertain JSON or verified normalized
and/or rotated JPEG/PNG bytes. Explicit clockwise corrections are bound to the
same source revision. Staged files are read back before a single guarded publication.
A stale lease or changed source cannot publish. A crash leaves the old file current
or the new file committed. Retired files remain eligible for delayed cleanup.

Defaults under Orientation are Concurrency 2, HttpSeconds 40, WriteSeconds 30,
LeaseSeconds 90 and SignatureSeconds 120. HTTP 429 honors Retry-After with jitter.
Transient attempts back off for 5, 15, 30, 60 and 300 seconds then 15 minutes.
Invalid media stops. Five consecutive service failures or an authorization error
pause the instance. A 30-second health probe permits a single real call before
recovering affected service retries. Monitor queue age (5/30 minutes), saturation
(over 20% in five minutes, minimum 20 calls), outages (2/10 minutes) and cleanup
overdue by 24 hours. Disable intake and drain before rolling back to old readers.
Retain the additive schema, current image objects and protected database backup.


For new staged uploads the existing part ID resolves to an image row and private
UUID file under uploads/staging/. JPEG, PNG, WebP, BMP, HEIC/HEIF and AVIF inputs
are limited to 30 MiB. StructaDoc checks decoding, at most 16,384 per edge and
52 million pixels, and returns at most 15 MiB, 8,192 per edge and 16 million pixels.
The staging receipt is returned immediately. Private previews can serve the
current file with X-Image-Pending: 1 while processing. Never cache interim
thumbnails. Promotion reserves each immutable destination in
homework_image_promotion. The worker copies the completed revision, verifies
length and SHA-256 from storage and only then releases the reservation.
Reservations protect shared staged files from expiration. Terminal failures reject
promotion with HTTP 422 HOMEWORK_INVALID_PHOTO and one-based positions. Failed
previews return 422. Recheck the submitted paths, including a repeated promotion.
A failure after submission keeps the batch ineligible. The detail and daily
calendar expose failedPositions and imagesPending. Submit new parts for the
reported positions in order, setting replaceFailed to those integers for normal
homework (first nine at a time). A daily repair is limited to the current day.
Resending a subset of the exact promoted parts already on that day replays
the receipt. A new submission uses newly staged parts.
Preserve the other paths and the original timestamp. Release only the failed
reservations in the same transaction. Replay transient requests with their
original part IDs. Direct practice
saves wait for published bytes before recognition. Legacy permanent paths
and staging receipts retain their existing reader. Drain pending copies and
submission work before rollback. See [review dispatch](../review-signals.md).

## Upload identity

The gateway stages an original once per part. Exercita computes SHA-256 before
orientation and records it in homework_upload_digest. The additive table is
created by DatabaseInitializer. It does not rewrite existing submissions. A
promoted receipt retains its digest after temporary orientation files expire.
Only paths on authorized business records participate in duplicate checks.
A legacy path with no digest matches only itself.

Normal submissions append new photos. A fresh receipt with a repeated digest
is rejected before any changes. An unchanged receipt replay is idempotent.
One teacher attachment list cannot contain the same uploaded file twice.
Re-practice uses the input digest per paper and serves the published file with
its own content digest. Different assignments are independent.
Normal and daily submissions return HTTP 409 HOMEWORK_DUPLICATE_PHOTO with
one-based positions and optional usedOn for a prior check-in. Remove repeats
and submit again. A conflict saves none of the batch.
