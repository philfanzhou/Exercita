using Exercita.Database;
using Exercita.Database.Entities;
using Exercita.Database.Repositories;
using Exercita.Domain.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Exercita.Service.Tests;

public sealed class PhotoDedupTests
{
    [PostgresFact]
    public async Task TwoReceiptsForOnePhotoRespectTaskAndDayAsync()
    {
        await using var fixture = await PostgresDatabase.CreateAsync();
        var student = Guid.NewGuid();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var normal = Guid.NewGuid();
        var daily = Guid.NewGuid();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var time = DateTimeOffset.UtcNow.AddHours(-1);
        string PathFor(Guid task, Guid part) => $"uploads/homework/{task}/{student}/{part:N}.jpg";
        await using (var db = fixture.Context())
        {
            await DatabaseInitializer.InitializeAsync(db, NullLoggerFactory.Instance);
            foreach (var id in new[] { normal, daily })
            {
                db.Homeworks.Add(new HomeworkEntity { Id=id, TeacherId=Guid.NewGuid(), StudentId=student.ToString(),
                    Subject=5, Title="Photo test", Status=2, GradingType="CommentOnly",
                    HomeworkType=id == normal ? "Normal" : "PeriodicCheckIn", StartDate=today.AddDays(-1), PeriodDays=5 });
                db.HomeworkDetails.Add(new HomeworkDetailEntity { HomeworkId=id,
                    ImagePaths=id == normal ? [PathFor(id,a)] : [], SubmittedAt=time });
            }
            db.HomeworkDailySubmissions.Add(new HomeworkDailySubmissionEntity { HomeworkId=daily, StudentId=student,
                SubDate=today.AddDays(-1), ImagePaths=[PathFor(daily,c)], SubmittedAt=time, Status="submitted" });
            await db.SaveChangesAsync();
        }
        await fixture.SqlAsync($"""
            INSERT INTO homework_upload_digest(part_id,upload_sha256,promoted)
            VALUES ('{a}',repeat('a',64),true),('{b}',repeat('a',64),true),('{c}',repeat('c',64),true)
            """);
        static HomeworkDomainService Service(HomeworkDbContext db) => new(
            new HomeworkRepository(db), new HomeworkDetailRepository(db), new HomeworkProcessLogRepository(db),
            new HomeworkDailySubmissionRepository(db), new UnitOfWork(db), NullLogger<HomeworkDomainService>.Instance,
            null, uploads: new UploadDigests(db));
        await using (var db = fixture.Context())
        {
            var error = await Assert.ThrowsAsync<DuplicatePhotoException>(() =>
                Service(db).SubmitHomeworkAsync(normal, student.ToString(), [PathFor(normal,c),PathFor(normal,b)], null));
            Assert.Equal([2], error.Positions);
        }
        async Task<DateTimeOffset?> SubmitAsync(Guid part)
        {
            await using var db = fixture.Context();
            var result = await Service(db).DailySubmitAsync(daily, student, today, [PathFor(daily,part)], 0);
            Assert.Equal(PathFor(daily,a), Assert.Single(result.ImagePaths));
            return result.SubmittedAt;
        }
        var first = await SubmitAsync(a);
        var times = await Task.WhenAll(SubmitAsync(b),SubmitAsync(b));
        Assert.All(times, value => Assert.Equal(first!.Value.Ticks / 10, value!.Value.Ticks / 10));
        var blocked = await Assert.ThrowsAsync<DuplicatePhotoException>(() => SubmitAsync(c));
        Assert.Equal(today.AddDays(-1), blocked.UsedOn);
    }
}
