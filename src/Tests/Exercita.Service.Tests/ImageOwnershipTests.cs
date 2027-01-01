using Exercita.Database;
using Exercita.Host;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Exercita.Service.Tests;

public sealed class ImageOwnershipTests
{
    [Fact]
    public void OnlyCanonicalHomeworkKeysAreReadable()
    {
        var id = Guid.NewGuid();
        var owner = Guid.NewGuid().ToString();
        foreach (var attachment in new[] { true, false })
        {
            var key = HomeworkImages.Prefix(id, owner, attachment) + $"{Guid.NewGuid():N}.jpg";
            Assert.True(HomeworkImages.Valid(key));
            Assert.False(HomeworkImages.Valid(key + "/../other"));
            Assert.False(HomeworkImages.Valid(key.Replace(owner, Guid.Empty.ToString())));
            Assert.False(HomeworkImages.Valid(key.Replace(".jpg", "_thumbnail.jpg")));
        }
        Assert.False(HomeworkImages.Valid($"uploads/staging/{id:N}/upload.jpg"));
        Assert.False(HomeworkImages.Valid($"repractice/{id:N}.pdf"));
    }

    [PostgresFact]
    public async Task ExistingDailyListsSurviveRepeatedUpgrade()
    {
        await using var fixture = await PostgresDatabase.CreateAsync();
        await using var db = fixture.Context();
        await DatabaseInitializer.InitializeAsync(db, NullLoggerFactory.Instance);
        var homework = Guid.NewGuid();
        var student = Guid.NewGuid().ToString();
        var part = Guid.NewGuid();
        var kept = HomeworkImages.Prefix(homework, student) + $"{Guid.NewGuid():N}.jpg";
        db.Homeworks.Add(new() { Id = homework, StudentId = student, Title = "daily", HomeworkType = "PeriodicCheckIn" });
        db.HomeworkDailySubmissions.Add(new()
        {
            HomeworkId = homework, StudentId = Guid.Parse(student), Id = Guid.NewGuid(), SubDate = new(2026, 12, 1),
            ImagePaths = [kept, $"uploads/staging/{part:N}/upload.jpg", kept]
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE homework_daily_submission ALTER COLUMN image_paths DROP DEFAULT;
            ALTER TABLE homework_daily_submission ALTER COLUMN image_paths TYPE jsonb USING to_jsonb(image_paths);
            """);
        await DatabaseInitializer.InitializeAsync(db, NullLoggerFactory.Instance);
        await DatabaseInitializer.InitializeAsync(db, NullLoggerFactory.Instance);
        var list = (await db.HomeworkDailySubmissions.SingleAsync()).ImagePaths;
        Assert.Equal(new[] { kept, HomeworkImages.Prefix(homework, student) + $"{part:N}.jpg", kept }, list);
    }
}
