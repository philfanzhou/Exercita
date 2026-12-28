using Mapster;
using Microsoft.EntityFrameworkCore;
using Exercita.Database.Entities;
using Exercita.Domain.Models;
using Exercita.Domain.Repositories;
using Exercita.Domain.Services;

namespace Exercita.Database.Repositories;

public class HomeworkAttachmentRepository(HomeworkDbContext db) : IHomeworkAttachmentRepository
{
    private const int UploadReservationHours = 1;

    public async Task RegisterUploadsAsync(Guid homeworkId, string studentId, List<string> paths,
        CancellationToken cancellationToken = default)
    {
        await db.LockAssignmentAsync(homeworkId, cancellationToken);
        var uniquePaths = paths.Distinct(StringComparer.Ordinal).ToList();
        // Renew retries atomically: an expired reservation must not delete the retry's object.
        var previous = await db.HomeworkImageCleanup.Where(item => item.HomeworkId == homeworkId
            && uniquePaths.Contains(item.ImagePath)).ToListAsync(cancellationToken);
        // A path whose object deletion is in flight cannot be re-reserved: accepting the upload
        // would let an attachment be stored while the worker deletes its object.
        if (previous.Any(item => item.ClaimId != null))
        {
            await db.RollbackAssignmentTransactionAsync();
            throw new HomeworkValidationException("HOMEWORK_CONFLICT",
                "Assignment image cleanup is in progress; upload again");
        }
        db.HomeworkImageCleanup.RemoveRange(previous);
        foreach (var path in uniquePaths)
            db.HomeworkImageCleanup.Add(new() { HomeworkId = homeworkId, StudentId = studentId,
                ImagePath = path, NextAttemptAt = DateTimeOffset.UtcNow.AddHours(UploadReservationHours) });
    }

    public async Task<List<HomeworkAttachmentModel>> GetAsync(Guid homeworkId, CancellationToken cancellationToken = default)
    {
        var attachments = (await db.HomeworkAttachments.AsNoTracking().Where(a => a.HomeworkId == homeworkId)
            .OrderBy(a => a.SortOrder).ThenBy(a => a.Id).ToListAsync(cancellationToken)).Adapt<List<HomeworkAttachmentModel>>();
        var worksheet = await db.Worksheets.AsNoTracking()
            .SingleOrDefaultAsync(w => w.Id == homeworkId && w.PublicationHash != null, cancellationToken);
        if (worksheet != null) attachments.Add(new() { Id = worksheet.Id, HomeworkId = homeworkId,
            Kind = "worksheet", DisplayName = worksheet.Title + ".pdf", SortOrder = attachments.Count });
        return attachments;
    }

    public async Task ReplaceAsync(HomeworkModel homework, List<HomeworkAttachmentModel> attachments,
        CancellationToken cancellationToken = default)
    {
        await db.LockAssignmentAsync(homework.Id, cancellationToken);
        var previous = await db.HomeworkAttachments.Where(a => a.HomeworkId == homework.Id).ToListAsync(cancellationToken);
        var retainedPaths = attachments.Where(a => a.Kind == "image").Select(a => a.ImagePath).ToHashSet(StringComparer.Ordinal);
        var reservations = await db.HomeworkImageCleanup.Where(item => item.HomeworkId == homework.Id
            && retainedPaths.Contains(item.ImagePath)).ToListAsync(cancellationToken);
        var existingPaths = previous.Where(a => a.Kind == "image").Select(a => a.ImagePath).ToHashSet(StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;
        // A non-null claim id marks an in-flight cleanup. It never satisfies an upload reservation,
        // even when a fresh reservation row exists for the same path.
        var claimedPaths = reservations.Where(item => item.ClaimId != null).Select(item => item.ImagePath)
            .ToHashSet(StringComparer.Ordinal);
        var validReservations = reservations.Where(item => item.ClaimId == null && item.NextAttemptAt > now)
            .Select(item => item.ImagePath).ToHashSet(StringComparer.Ordinal);
        if (retainedPaths.Except(existingPaths).Any(path =>
                claimedPaths.Contains(path!) || !validReservations.Contains(path!)))
            throw new HomeworkValidationException("HOMEWORK_UPLOAD_EXPIRED", "Assignment image upload expired; upload again");
        var acceptedUploads = reservations.Where(item => item.ClaimId == null).ToList();
        db.HomeworkImageCleanup.RemoveRange(acceptedUploads);
        foreach (var removed in previous.Where(a => a.Kind == "image" && !retainedPaths.Contains(a.ImagePath)))
            db.HomeworkImageCleanup.Add(new HomeworkImageCleanupEntity
            {
                HomeworkId = homework.Id, StudentId = homework.StudentId, ImagePath = removed.ImagePath!
            });
        db.HomeworkAttachments.RemoveRange(previous);
        // New IDs avoid tracking conflicts when replacing the ordered collection.
        foreach (var attachment in attachments)
        {
            var entity = attachment.Adapt<HomeworkAttachmentEntity>();
            entity.Id = Guid.NewGuid();
            entity.HomeworkId = homework.Id;
            db.HomeworkAttachments.Add(entity);
        }
    }
}
