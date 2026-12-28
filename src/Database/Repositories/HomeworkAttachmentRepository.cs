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
        // Renew retries atomically: an expired reservation must not delete the retry's object.
        var previous = await db.HomeworkImageCleanup.Where(item => item.HomeworkId == homeworkId
            && paths.Contains(item.ImagePath)).ToListAsync(cancellationToken);
        db.HomeworkImageCleanup.RemoveRange(previous);
        foreach (var path in paths.Distinct(StringComparer.Ordinal))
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
        var acceptedUploads = await db.HomeworkImageCleanup.Where(item => item.HomeworkId == homework.Id
            && retainedPaths.Contains(item.ImagePath)).ToListAsync(cancellationToken);
        var existingPaths = previous.Where(a => a.Kind == "image").Select(a => a.ImagePath).ToHashSet(StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;
        // In-progress cleanup reservations use MaxValue and must never satisfy an upload reservation.
        if (retainedPaths.Except(existingPaths).Any(path => !acceptedUploads.Any(item =>
            item.ImagePath == path && item.NextAttemptAt > now && item.NextAttemptAt < DateTimeOffset.MaxValue)))
            throw new HomeworkValidationException("HOMEWORK_UPLOAD_EXPIRED", "Assignment image upload expired; upload again");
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
