using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Exercita.Database;
using Exercita.Database.Entities;
using Exercita.Database.Repositories;
using Exercita.Domain.Models;
using Exercita.Domain.Repositories;
using Exercita.Domain.Services;

namespace Exercita.Service.Tests;

public sealed class HomeworkAssignmentPostgresTests
{
    [PostgresFact]
    public async Task TaskPagesGroupBeforePagingAndKeepStatusCountsAsync()
    {
        await WithDatabase(async options =>
        {
            await using var db = new HomeworkDbContext(options);
            var student = Guid.NewGuid().ToString();
            var teacher = Guid.NewGuid();
            var batch = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < 100; i++)
                db.Homeworks.Add(new HomeworkEntity
                {
                    StudentId = student, TeacherId = teacher, Title = $"Homework {i}", Subject = 2,
                    HomeworkType = HomeworkTypeConstants.Normal, Status = 1 + i % 2, CreatedAt = now.AddDays(-i)
                });
            foreach (var id in new Guid?[] { null, null, batch, batch })
                db.Homeworks.Add(new HomeworkEntity
                {
                    StudentId = student, TeacherId = teacher, Title = "Check-in", Subject = 2,
                    HomeworkType = HomeworkTypeConstants.PeriodicCheckIn, BatchId = id, Status = 1,
                    CreatedAt = now.AddDays(-101), AssignedAt = now.AddDays(id == null ? 1 : 2)
                });
            await db.SaveChangesAsync();

            var repo = new HomeworkRepository(db);
            var first = await repo.GetStudentTasksAsync(student, 2, 0, null, 1, 3);
            first.TotalCount.Should().Be(102);
            first.Items.Select(x => x.Title).Should().Equal("Check-in", "Check-in", "Homework 0");
            first.Items[0].BatchId.Should().Be(batch);
            first.Items[1].BatchId.Should().BeNull();
            var second = await repo.GetStudentTasksAsync(student, 2, 0, null, 2, 3);
            second.Items.Select(x => x.Title).Should().Equal("Homework 1", "Homework 2", "Homework 3");
            var filtered = await repo.GetStudentTasksAsync(student, 2, 2, null, 2, 2);
            filtered.Items.Select(x => x.Title).Should().Equal("Homework 5", "Homework 7");
            filtered.TotalCount.Should().Be(50);
            filtered.StatusCounts[1].Should().Be(50);
        });
    }

    [PostgresFact]
    public async Task Migration_PreservesOldHomeworkAndSubmissionImages_AndIsRepeatable()
    {
        await WithDatabase(async options =>
        {
            await using var db = new HomeworkDbContext(options);
            var homework = await SeedAsync(db);
            var detail = await db.HomeworkDetails.SingleAsync();
            detail.ImagePaths = new() { "old/submission.jpg" };
            detail.SubmittedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var createdAt = (await db.Homeworks.SingleAsync()).CreatedAt;
            await db.Database.ExecuteSqlRawAsync("DROP TABLE homework_attachment; DROP TABLE homework_image_cleanup; ALTER TABLE homework DROP COLUMN deleted_at, DROP COLUMN assignment_version, DROP COLUMN assigned_at");
            db.ChangeTracker.Clear();
            await DatabaseInitializer.InitializeAsync(db, NullLoggerFactory.Instance);
            await DatabaseInitializer.InitializeAsync(db, NullLoggerFactory.Instance);
            var original = await db.Homeworks.SingleAsync();
            original.Id.Should().Be(homework.Id);
            original.AssignmentVersion.Should().Be(0);
            original.DeletedAt.Should().BeNull();
            original.CreatedAt.Should().Be(createdAt);
            original.AssignedAt.Should().BeNull();
            var deadline = new DateTimeOffset(2027, 1, 2, 18, 30, 0, TimeSpan.FromHours(8));
            await Service(db).UpdateAssignmentAsync(homework.Id, new()
                { ActorId = homework.TeacherId!.Value, Title = "Updated after upgrade", Deadline = deadline });
            db.ChangeTracker.Clear();
            var edited = await db.Homeworks.SingleAsync();
            edited.CreatedAt.Should().Be(createdAt);
            edited.AssignedAt.Should().NotBeNull();
            edited.Deadline.Should().Be(deadline.ToUniversalTime());
            (await db.HomeworkDetails.SingleAsync()).ImagePaths.Should().Equal("old/submission.jpg");
            (await db.HomeworkAttachments.CountAsync()).Should().Be(0);
            var delete = () => Service(db).DeleteAssignmentAsync(homework.Id, homework.TeacherId!.Value);
            await delete.Should().ThrowAsync<HomeworkValidationException>().Where(e => e.ErrorCode == "HOMEWORK_ALREADY_SUBMITTED");
        });
    }

    [PostgresFact]
    public async Task WorksheetPreviewIsHiddenUntilPublishedAndSurvivesAttachmentEdits()
    {
        await WithDatabase(async options =>
        {
            await using var db = new HomeworkDbContext(options);
            var homework = await SeedAsync(db);
            var sheet = new WorksheetEntity { Id = homework.Id, TeacherId = homework.TeacherId!.Value,
                StudentId = Guid.Parse(homework.StudentId), Subject = homework.Subject, Title = homework.Title!,
                QuestionIds = [Guid.NewGuid()], ExpiresAt = DateTimeOffset.UtcNow.AddDays(1), ByteLength = 100 };
            db.Worksheets.Add(sheet);
            await db.SaveChangesAsync();
            var repository = new HomeworkAttachmentRepository(db);
            (await repository.GetAsync(homework.Id)).Should().BeEmpty();
            sheet.PublicationHash = "published";
            await db.SaveChangesAsync();
            await repository.ReplaceAsync(homework, []);
            await db.SaveChangesAsync();
            var file = (await repository.GetAsync(homework.Id)).Should().ContainSingle().Subject;
            file.Kind.Should().Be("worksheet");
            file.Id.Should().Be(homework.Id);
            file.DisplayName.Should().Be(homework.Title + ".pdf");
        });
    }

    [PostgresFact]
    public async Task NewReviewWinsRace_ConfirmationCannotClearTheNewScore()
    {
        await WithDatabase(async options =>
        {
            await using var editing = new HomeworkDbContext(options);
            var homework = await SeedAsync(editing);
            var teacher = homework.TeacherId!.Value;
            await Service(editing).SubmitHomeworkAsync(homework.Id, homework.StudentId, null, "Answer");
            await Service(editing).ReviewHomeworkAsync(homework.Id, teacher.ToString(), "First", 80);
            editing.ChangeTracker.Clear();
            var reviewed = await editing.Homeworks.SingleAsync();
            await using var reviewing = new HomeworkDbContext(options);
            var gate = new BeforeSave(editing, async () =>
                (await Service(reviewing).ReviewHomeworkAsync(homework.Id, teacher.ToString(), "Revised", 90)).Should().BeTrue());
            var edit = () => Service(editing, gate).UpdateAssignmentAsync(homework.Id, new()
            {
                ActorId = teacher, GradingType = GradingTypeConstants.CommentOnly,
                ExpectedVersion = reviewed.AssignmentVersion, ConfirmResetForUpdatedAt = reviewed.UpdatedAt
            });
            await edit.Should().ThrowAsync<HomeworkValidationException>().Where(e => e.ErrorCode == "HOMEWORK_CONFLICT");
            await using var verify = new HomeworkDbContext(options);
            (await verify.Homeworks.SingleAsync()).Status.Should().Be((int)HomeworkStatus.Reviewed);
            var detail = await verify.HomeworkDetails.SingleAsync();
            detail.GradeValue.Should().Be(90);
            detail.ReviewComments.Should().Be("Revised");
        });
    }

    [PostgresFact]
    public async Task FirstSubmissionWinsRace_GradingEditCannotOverwriteSubmission()
    {
        await WithDatabase(async options =>
        {
            await using var editing = new HomeworkDbContext(options);
            var homework = await SeedAsync(editing);
            await using var submitting = new HomeworkDbContext(options);
            var gate = new BeforeSave(editing, async () =>
                (await Service(submitting).SubmitHomeworkAsync(homework.Id, homework.StudentId, null, "Answer")).Should().BeTrue());
            var edit = () => Service(editing, gate).UpdateAssignmentAsync(homework.Id, new()
            {
                ActorId = homework.TeacherId!.Value, GradingType = GradingTypeConstants.CommentOnly
            });
            await edit.Should().ThrowAsync<HomeworkValidationException>().Where(e => e.ErrorCode == "HOMEWORK_CONFLICT");

            await using var verify = new HomeworkDbContext(options);
            var saved = await verify.Homeworks.SingleAsync();
            saved.Status.Should().Be((int)HomeworkStatus.Submitted);
            saved.GradingType.Should().Be(GradingTypeConstants.Points);
            saved.MaxScore.Should().Be(100);
            (await verify.HomeworkDetails.SingleAsync()).SubmissionComments.Should().Be("Answer");
        });
    }

    [PostgresFact]
    public async Task SubmissionWinsRace_DeleteRollsBackAttachmentRemovalAndCleanupQueue()
    {
        await WithDatabase(async options =>
        {
            await using var deleting = new HomeworkDbContext(options);
            var homework = await SeedAsync(deleting);
            deleting.HomeworkAttachments.Add(new() { HomeworkId = homework.Id, Kind = "image",
                ImagePath = $"uploads/homework_assignments/{homework.Id:D}/{homework.StudentId}/{Guid.NewGuid():N}.jpg" });
            await deleting.SaveChangesAsync();
            await using var submitting = new HomeworkDbContext(options);
            var gate = new BeforeSave(deleting, async () =>
                (await Service(submitting).SubmitHomeworkAsync(homework.Id, homework.StudentId, null, "Student answer")).Should().BeTrue());
            var delete = () => Service(deleting, gate).DeleteAssignmentAsync(homework.Id, homework.TeacherId!.Value);
            await delete.Should().ThrowAsync<HomeworkValidationException>().Where(e => e.ErrorCode == "HOMEWORK_CONFLICT");
            await using var verify = new HomeworkDbContext(options);
            (await verify.Homeworks.SingleAsync()).Status.Should().Be(2);
            (await verify.HomeworkDetails.SingleAsync()).SubmissionComments.Should().Be("Student answer");
            (await verify.HomeworkAttachments.CountAsync()).Should().Be(1);
            (await verify.HomeworkImageCleanup.CountAsync()).Should().Be(0);
        });
    }

    [PostgresFact]
    public async Task DeletionWinsRace_StudentSubmissionCannotResurrectDeletedHomework()
    {
        await WithDatabase(async options =>
        {
            await using var submitting = new HomeworkDbContext(options);
            var homework = await SeedAsync(submitting);
            await using var deleting = new HomeworkDbContext(options);
            var gate = new BeforeSave(submitting, async () =>
                await Service(deleting).DeleteAssignmentAsync(homework.Id, homework.TeacherId!.Value));
            var submit = () => Service(submitting, gate).SubmitHomeworkAsync(homework.Id, homework.StudentId, null, "Student answer");
            await submit.Should().ThrowAsync<HomeworkValidationException>().Where(e => e.ErrorCode == "HOMEWORK_CONFLICT");
            await using var verify = new HomeworkDbContext(options);
            (await verify.Homeworks.CountAsync()).Should().Be(0);
            (await verify.HomeworkDetails.IgnoreQueryFilters().SingleAsync()).SubmittedAt.Should().BeNull();
            (await verify.HomeworkProcessLogs.IgnoreQueryFilters().CountAsync(log => log.Action == 2)).Should().Be(0);
        });
    }

    [PostgresFact]
    public async Task DailySubmissionWinsRace_DeleteCannotRemoveCheckInTask()
    {
        await WithDatabase(async options =>
        {
            await using var deleting = new HomeworkDbContext(options);
            var homework = await SeedAsync(deleting, "PeriodicCheckIn");
            await using var submitting = new HomeworkDbContext(options);
            var gate = new BeforeSave(deleting, async () => await Service(submitting).DailySubmitAsync(
                homework.Id, Guid.Parse(homework.StudentId), DateOnly.FromDateTime(DateTime.UtcNow),
                new() { $"uploads/homework/{homework.Id:D}/{homework.StudentId}/{Guid.NewGuid():N}.jpg" }, 0));
            var delete = () => Service(deleting, gate).DeleteAssignmentAsync(homework.Id, homework.TeacherId!.Value);
            await delete.Should().ThrowAsync<HomeworkValidationException>().Where(e => e.ErrorCode == "HOMEWORK_CONFLICT");
            await using var verify = new HomeworkDbContext(options);
            (await verify.Homeworks.CountAsync()).Should().Be(1);
            (await verify.HomeworkDailySubmissions.CountAsync()).Should().Be(1);
        });
    }

    [PostgresFact]
    public async Task ConcurrentCleaners_DeleteOnce_AndDoNotFailAfterTheOtherWorkerCommits()
    {
        await WithDatabase(async options =>
        {
            await using var first = new HomeworkDbContext(options);
            var homework = await SeedAsync(first);
            first.HomeworkImageCleanup.Add(new() { HomeworkId = homework.Id, StudentId = homework.StudentId,
                ImagePath = $"uploads/homework_assignments/{homework.Id:D}/{homework.StudentId}/{Guid.NewGuid():N}.jpg" });
            await first.SaveChangesAsync();
            await using var second = new HomeworkDbContext(options);
            var handler = new CleanupGate();
            HomeworkImageCleaner Cleaner(HomeworkDbContext db) => new(db,
                new HttpClient(handler) { BaseAddress = new Uri("http://student/") }, NullLogger<HomeworkImageCleaner>.Instance);
            var firstClean = Cleaner(first).CleanAsync();
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                // The first worker holds a durable cleanup reservation, so a concurrent worker leaves the row alone.
                (await Cleaner(second).CleanAsync().WaitAsync(TimeSpan.FromSeconds(5))).Should().BeFalse();
                handler.Calls.Should().Be(1);
            }
            finally { handler.Release.TrySetResult(); }
            (await firstClean.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
            handler.Calls.Should().Be(1);
            await using var verify = new HomeworkDbContext(options);
            (await verify.HomeworkImageCleanup.CountAsync()).Should().Be(0);
        });
    }

    [PostgresFact]
    public async Task CleanupAndLateAttachmentSave_SerializeAndRejectAlreadyCleanedImage()
    {
        await WithDatabase(async options =>
        {
            await using var cleaning = new HomeworkDbContext(options);
            var homework = await SeedAsync(cleaning);
            var path = $"uploads/homework_assignments/{homework.Id:D}/{homework.StudentId}/{Guid.NewGuid():N}.jpg";
            cleaning.HomeworkImageCleanup.Add(new() { HomeworkId = homework.Id, StudentId = homework.StudentId, ImagePath = path });
            await cleaning.SaveChangesAsync();
            var handler = new CleanupGate();
            var clean = new HomeworkImageCleaner(cleaning,
                new HttpClient(handler) { BaseAddress = new Uri("http://student/") }, NullLogger<HomeworkImageCleaner>.Instance).CleanAsync();
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                await using var writing = new HomeworkDbContext(options);
                // The in-flight cleanup reservation must never satisfy a late attachment save.
                var edit = () => Service(writing).UpdateAssignmentAsync(homework.Id, new()
                {
                    ActorId = homework.TeacherId!.Value,
                    Attachments = new() { new() { Kind = "image", ImagePath = path } }
                });
                await edit.Should().ThrowAsync<HomeworkValidationException>()
                    .Where(e => e.ErrorCode == "HOMEWORK_UPLOAD_EXPIRED");
            }
            finally { handler.Release.TrySetResult(); }
            (await clean).Should().BeTrue();
            await using var verify = new HomeworkDbContext(options);
            (await verify.HomeworkAttachments.CountAsync()).Should().Be(0);
            (await verify.HomeworkImageCleanup.CountAsync()).Should().Be(0);
        });
    }

    [PostgresFact]
    public async Task CleanupFailureReleasesClaimAndSchedulesRetry()
    {
        await WithDatabase(async options =>
        {
            await using var cleaning = new HomeworkDbContext(options);
            var homework = await SeedAsync(cleaning);
            cleaning.HomeworkImageCleanup.Add(new() { HomeworkId = homework.Id, StudentId = homework.StudentId,
                ImagePath = $"uploads/homework_assignments/{homework.Id:D}/{homework.StudentId}/{Guid.NewGuid():N}.jpg" });
            await cleaning.SaveChangesAsync();
            var cleaner = new HomeworkImageCleaner(cleaning,
                new HttpClient(new FailingHandler()) { BaseAddress = new Uri("http://student/") },
                NullLogger<HomeworkImageCleaner>.Instance);
            (await cleaner.CleanAsync()).Should().BeFalse();
            await using var verify = new HomeworkDbContext(options);
            var released = await verify.HomeworkImageCleanup.SingleAsync();
            released.ClaimId.Should().BeNull();
            released.LeaseUntil.Should().BeNull();
            released.NextAttemptAt.Should().BeAfter(DateTimeOffset.UtcNow);
        });
    }

    [PostgresFact]
    public async Task CleanupCancellationRoundTripsClaimAndReleasesReservation()
    {
        await WithDatabase(async options =>
        {
            await using var cleaning = new HomeworkDbContext(options);
            var homework = await SeedAsync(cleaning);
            cleaning.HomeworkImageCleanup.Add(new() { HomeworkId = homework.Id, StudentId = homework.StudentId,
                ImagePath = $"uploads/homework_assignments/{homework.Id:D}/{homework.StudentId}/{Guid.NewGuid():N}.jpg" });
            await cleaning.SaveChangesAsync();
            var gate = new CleanupGate();
            var cleaner = new HomeworkImageCleaner(cleaning,
                new HttpClient(gate) { BaseAddress = new Uri("http://student/") },
                NullLogger<HomeworkImageCleaner>.Instance);
            using var cancellation = new CancellationTokenSource();
            var clean = cleaner.CleanAsync(null, cancellation.Token);
            await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using var during = new HomeworkDbContext(options);
            var claimed = await during.HomeworkImageCleanup.SingleAsync();
            claimed.ClaimId.Should().NotBeNull();
            claimed.LeaseUntil.Should().BeAfter(DateTimeOffset.UtcNow);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => clean.WaitAsync(TimeSpan.FromSeconds(5)));
            await using var verify = new HomeworkDbContext(options);
            var released = await verify.HomeworkImageCleanup.SingleAsync();
            released.ClaimId.Should().BeNull();
            released.LeaseUntil.Should().BeNull();
            released.NextAttemptAt.Should().BeAfter(DateTimeOffset.UtcNow);
        });
    }

    [PostgresFact]
    public async Task ConcurrentWriteBetweenReadAndUpdate_RaisesHomeworkConflict()
    {
        await WithDatabase(async options =>
        {
            await using var reader = new HomeworkDbContext(options);
            var homework = await SeedAsync(reader);
            reader.ChangeTracker.Clear();
            var teacher = homework.TeacherId!.Value;
            await using var concurrent = new HomeworkDbContext(options);
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var service = new HomeworkDomainService(
                new PausingHomeworkRepository(new HomeworkRepository(reader), paused, release),
                new HomeworkDetailRepository(reader), new HomeworkProcessLogRepository(reader),
                new HomeworkDailySubmissionRepository(reader), new UnitOfWork(reader),
                NullLogger<HomeworkDomainService>.Instance);
            var stale = service.UpdateAssignmentAsync(homework.Id, new() { ActorId = teacher, Title = "Stale" });
            await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
            (await Service(concurrent).UpdateAssignmentAsync(homework.Id,
                new() { ActorId = teacher, Title = "Concurrent" })).Should().BeTrue();
            release.TrySetResult();
            var edit = () => stale.WaitAsync(TimeSpan.FromSeconds(5));
            await edit.Should().ThrowAsync<HomeworkValidationException>()
                .Where(e => e.ErrorCode == "HOMEWORK_CONFLICT");
            await using var verify = new HomeworkDbContext(options);
            (await verify.Homeworks.SingleAsync()).Title.Should().Be("Concurrent");
        });
    }

    [PostgresFact]
    public async Task ConcurrentFirstDailySubmits_AreSerializedPerHomeworkStudentAndDate()
    {
        await WithDatabase(async options =>
        {
            await using var setup = new HomeworkDbContext(options);
            var homework = await SeedAsync(setup, "PeriodicCheckIn");
            var studentId = Guid.Parse(homework.StudentId);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var firstPaths = new List<string>
                { $"uploads/homework/{homework.Id:D}/{studentId:D}/{Guid.NewGuid():N}.jpg" };
            var secondPaths = new List<string>
                { $"uploads/homework/{homework.Id:D}/{studentId:D}/{Guid.NewGuid():N}.jpg" };
            await using var firstDb = new HomeworkDbContext(options);
            await using var secondDb = new HomeworkDbContext(options);
            var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstService = new HomeworkDomainService(new HomeworkRepository(firstDb),
                new HomeworkDetailRepository(firstDb), new HomeworkProcessLogRepository(firstDb),
                new HomeworkDailySubmissionRepository(firstDb), new GatedDailyUnitOfWork(firstDb, locked, release),
                NullLogger<HomeworkDomainService>.Instance);
            var secondService = new HomeworkDomainService(new HomeworkRepository(secondDb),
                new HomeworkDetailRepository(secondDb), new HomeworkProcessLogRepository(secondDb),
                new HomeworkDailySubmissionRepository(secondDb), new UnitOfWork(secondDb),
                NullLogger<HomeworkDomainService>.Instance);
            var first = firstService.DailySubmitAsync(homework.Id, studentId, today, firstPaths, 0);
            await locked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = secondService.DailySubmitAsync(homework.Id, studentId, today, secondPaths, 0);
            await WaitForAdvisoryLockWaitAsync(options);
            release.TrySetResult();
            var firstSaved = await first.WaitAsync(TimeSpan.FromSeconds(5));
            var secondSaved = await second.WaitAsync(TimeSpan.FromSeconds(5));
            firstSaved.Id.Should().Be(secondSaved.Id);
            await using var verify = new HomeworkDbContext(options);
            var rows = await verify.HomeworkDailySubmissions.ToListAsync();
            rows.Should().ContainSingle();
            rows[0].ImagePaths.Should().Equal(secondPaths);
        });
    }

    private static async Task WaitForAdvisoryLockWaitAsync(DbContextOptions<HomeworkDbContext> options)
    {
        await using var context = new HomeworkDbContext(options);
        var connectionString = context.Database.GetConnectionString();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT count(*)::int FROM pg_locks WHERE NOT granted AND locktype = 'advisory' " +
                "AND database = (SELECT oid FROM pg_database WHERE datname = current_database())", connection);
            if (Convert.ToInt32(await command.ExecuteScalarAsync()) > 0) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("Daily submission did not wait on the daily advisory lock.");
    }

    private sealed class PausingHomeworkRepository(IHomeworkRepository inner, TaskCompletionSource paused,
        TaskCompletionSource release) : IHomeworkRepository
    {
        public Task AddAsync(HomeworkModel entity, CancellationToken cancellationToken = default) =>
            inner.AddAsync(entity, cancellationToken);

        public async Task<HomeworkModel?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var model = await inner.GetByIdAsync(id, cancellationToken);
            paused.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return model;
        }

        public Task<bool> UpdateAsync(HomeworkModel model, CancellationToken cancellationToken = default) =>
            inner.UpdateAsync(model, cancellationToken);

        public Task<(List<HomeworkModel> Items, int TotalCount, Dictionary<int, int> StatusCounts)> GetListAsync(
            string studentId, int subject, int status, int page, int size, HomeworkDateRange range,
            CancellationToken cancellationToken = default) =>
            inner.GetListAsync(studentId, subject, status, page, size, range, cancellationToken);

        public Task<List<HomeworkModel>> GetSiblingsByBatchAsync(HomeworkModel homework,
            CancellationToken cancellationToken = default) =>
            inner.GetSiblingsByBatchAsync(homework, cancellationToken);

        public Task<(List<TeacherTaskSummaryModel> Items, int TotalCount, Dictionary<int, int> StatusCounts)>
            GetStudentTasksAsync(string studentId, int subject, int status, string? homeworkType, int page, int size,
                CancellationToken cancellationToken = default) =>
            inner.GetStudentTasksAsync(studentId, subject, status, homeworkType, page, size, cancellationToken);
    }

    private sealed class GatedDailyUnitOfWork(HomeworkDbContext db, TaskCompletionSource locked,
        TaskCompletionSource release) : IUnitOfWork
    {
        public async Task LockDailySubmissionAsync(Guid homeworkId, Guid studentId, DateOnly subDate,
            CancellationToken cancellationToken = default)
        {
            await new UnitOfWork(db).LockDailySubmissionAsync(homeworkId, studentId, subDate, cancellationToken);
            locked.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            new UnitOfWork(db).SaveChangesAsync(cancellationToken);
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
    }

    private sealed class CleanupGate : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Started.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }
    }

    private static HomeworkDomainService Service(HomeworkDbContext db, IUnitOfWork? unitOfWork = null) =>
        new(new HomeworkRepository(db), new HomeworkDetailRepository(db), new HomeworkProcessLogRepository(db),
            new HomeworkDailySubmissionRepository(db), unitOfWork ?? new UnitOfWork(db),
            NullLogger<HomeworkDomainService>.Instance, null, new HomeworkAttachmentRepository(db));

    private static async Task<HomeworkModel> SeedAsync(HomeworkDbContext db, string type = "Normal")
    {
        var homework = new HomeworkModel { StudentId = Guid.NewGuid().ToString(), TeacherId = Guid.NewGuid(),
            Subject = 1, Title = "Historical assignment", HomeworkType = type };
        if (type == "Normal") await Service(db).CreateHomeworkAsync(homework, null, "Original instructions");
        else await Service(db).CreatePeriodicTaskAsync(new() { homework.StudentId }, homework.TeacherId!.Value,
            1, homework.Title, 7, DateOnly.FromDateTime(DateTime.UtcNow), null, homework.Id);
        return homework;
    }

    private static async Task WithDatabase(Func<DbContextOptions<HomeworkDbContext>, Task> action)
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable))
            { Database = "homework_attachments_" + Guid.NewGuid().ToString("N") };
        var options = new DbContextOptionsBuilder<HomeworkDbContext>().UseNpgsql(connection.ConnectionString).Options;
        await using var db = new HomeworkDbContext(options);
        try { await db.Database.EnsureCreatedAsync(); await action(options); }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    private sealed class BeforeSave(HomeworkDbContext db, Func<Task> otherWrite) : IUnitOfWork
    {
        public Task LockDailySubmissionAsync(Guid homeworkId, Guid studentId, DateOnly subDate,
            CancellationToken cancellationToken = default) =>
            new UnitOfWork(db).LockDailySubmissionAsync(homeworkId, studentId, subDate, cancellationToken);

        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            await otherWrite();
            return await new UnitOfWork(db).SaveChangesAsync(cancellationToken);
        }
    }
}
