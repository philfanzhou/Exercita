using System.Reflection;
using Exercita.Database;
using Exercita.Database.Entities;
using Exercita.Database.Repositories;
using Exercita.Domain.Repositories;
using Exercita.Domain.Services;
using Exercita.Host.Worksheets;
using Exercita.Service;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Exercita.Service.Tests;

public class WorksheetCleanupTests
{
    private sealed class RecordingWorksheetFiles(IConfiguration config) : WorksheetFiles(config)
    {
        public List<string> Deleted { get; } = new();

        public override Task DeleteAsync(string key, CancellationToken ct)
        {
            Deleted.Add(key);
            return Task.CompletedTask;
        }
    }

    private sealed class PausingUnitOfWork(HomeworkDbContext db, TaskCompletionSource paused,
        TaskCompletionSource release) : IUnitOfWork
    {
        public Task LockDailySubmissionAsync(Guid homeworkId, Guid studentId, DateOnly subDate,
            CancellationToken cancellationToken = default) =>
            new UnitOfWork(db).LockDailySubmissionAsync(homeworkId, studentId, subDate, cancellationToken);

        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            paused.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return await new UnitOfWork(db).SaveChangesAsync(cancellationToken);
        }
    }

    private static IConfiguration FixtureConfig() => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["Worksheets:Storage:Endpoint"] = "http://127.0.0.1:1",
            ["Worksheets:Storage:Bucket"] = "fixture",
            ["Worksheets:Storage:AccessKey"] = Guid.NewGuid().ToString("N"),
            ["Worksheets:Storage:SecretKey"] = Guid.NewGuid().ToString("N")
        }).Build();

    [Fact]
    public async Task CleanupBatchRemovesExpiredPreviewObjectAndRow()
    {
        var options = new DbContextOptionsBuilder<HomeworkDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new HomeworkDbContext(options);
        var sheet = new WorksheetEntity
        {
            Id = Guid.NewGuid(), TeacherId = Guid.NewGuid(), StudentId = Guid.NewGuid(), Subject = 2,
            Title = "Expired", QuestionIds = [Guid.NewGuid()], ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1),
            ByteLength = 10
        };
        db.Worksheets.Add(sheet);
        await db.SaveChangesAsync();
        using var files = new RecordingWorksheetFiles(FixtureConfig());
        var cleanup = new WorksheetCleanup(null!, NullLogger<WorksheetCleanup>.Instance);

        await cleanup.CleanupBatchAsync(db, files, DateTimeOffset.UtcNow, CancellationToken.None);

        files.Deleted.Should().Equal(sheet.ObjectKey);
        (await db.Worksheets.CountAsync()).Should().Be(0);
    }

    [PostgresFact]
    public async Task PublishCommittedAfterExpiryBoundary_PreventsObjectDeletion()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        await using (var init = database.Context()) await init.Database.EnsureCreatedAsync();
        var sheetId = Guid.NewGuid();
        var teacherId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        await using (var seed = database.Context())
        {
            seed.Worksheets.Add(new WorksheetEntity
            {
                Id = sheetId, TeacherId = teacherId, StudentId = studentId, Subject = 2, Title = "Race",
                QuestionIds = [Guid.NewGuid()], ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10), ByteLength = 100
            });
            await seed.SaveChangesAsync();
        }

        await using var publishing = database.Context();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new HomeworkDomainService(
            new HomeworkRepository(publishing), new HomeworkDetailRepository(publishing),
            new HomeworkProcessLogRepository(publishing), new HomeworkDailySubmissionRepository(publishing),
            new PausingUnitOfWork(publishing, paused, release), NullLogger<HomeworkDomainService>.Instance);
        var request = new CreateHomeworkHttpRequest
        {
            Id = sheetId, StudentId = studentId.ToString("D"), TeacherId = teacherId.ToString("D"),
            Subject = 2, Title = "Race"
        };
        var publishMethod = typeof(WorksheetEndpoints).GetMethod("PublishAsync",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var publish = (Task<IResult>)publishMethod.Invoke(null,
            new object[] { sheetId, request, publishing, service, CancellationToken.None })!;
        // Publish read the future expiry and holds the assignment lock while paused before commit.
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await using var cleaning = database.Context();
        using var files = new RecordingWorksheetFiles(FixtureConfig());
        var cleanup = new WorksheetCleanup(null!, NullLogger<WorksheetCleanup>.Instance);
        var cleanupPass = cleanup.CleanupBatchAsync(cleaning, files, DateTimeOffset.UtcNow.AddMinutes(20),
            CancellationToken.None);
        await WaitForAdvisoryLockWaitAsync(database);
        files.Deleted.Should().BeEmpty();

        release.TrySetResult();
        var publishResult = await publish.WaitAsync(TimeSpan.FromSeconds(5));
        await cleanupPass.WaitAsync(TimeSpan.FromSeconds(5));

        ((IStatusCodeHttpResult)publishResult).StatusCode.Should().Be(StatusCodes.Status200OK);
        files.Deleted.Should().BeEmpty();
        await using var verify = database.Context();
        var saved = await verify.Worksheets.SingleAsync(w => w.Id == sheetId);
        saved.PublicationHash.Should().NotBeNull();
        (await verify.Homeworks.CountAsync(h => h.Id == sheetId && h.DeletedAt == null)).Should().Be(1);
    }

    private static async Task WaitForAdvisoryLockWaitAsync(PostgresDatabase database)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var row = await database.QuerySingleAsync(
                "SELECT count(*)::int FROM pg_locks WHERE NOT granted AND locktype = 'advisory' " +
                "AND database = (SELECT oid FROM pg_database WHERE datname = current_database())");
            if (Convert.ToInt32(row[0]) > 0) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("Worksheet cleanup did not wait on the assignment lock.");
    }
}
