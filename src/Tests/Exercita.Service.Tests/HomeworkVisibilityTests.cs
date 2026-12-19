using System.Linq.Expressions;
using Exercita.Database;
using Exercita.Database.Entities;
using Exercita.Domain.Models;
using Microsoft.EntityFrameworkCore;

namespace Exercita.Service.Tests;

public sealed class HomeworkVisibilityTests
{
    [Fact]
    public async Task RelatedRowsFollowHomeworkVisibilityAsync()
    {
        await using var db = new HomeworkDbContext(new DbContextOptionsBuilder<HomeworkDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        await VerifyVisibilityAsync(db);
    }

    [PostgresFact]
    public async Task RelatedRowsFollowHomeworkVisibilityOnPostgresAsync()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        await using var db = database.Context();
        await db.Database.EnsureCreatedAsync();
        await VerifyVisibilityAsync(db);
    }

    private static async Task VerifyVisibilityAsync(HomeworkDbContext db)
    {
        var visible = new HomeworkEntity();
        var deleted = new HomeworkEntity { DeletedAt = DateTimeOffset.UtcNow };
        var practice = new HomeworkEntity { HomeworkType = Practice.Kind };
        foreach (var homework in new[] { visible, deleted, practice })
        {
            db.Homeworks.Add(homework);
            db.HomeworkDetails.Add(new() { HomeworkId = homework.Id });
            db.HomeworkProcessLogs.Add(new() { HomeworkId = homework.Id });
            db.HomeworkDailySubmissions.Add(new() { HomeworkId = homework.Id, SubDate = new DateOnly(2026, 1, 1) });
            db.HomeworkAnnotations.Add(new() { HomeworkId = homework.Id });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await VerifyRowsAsync(db.HomeworkDetails, row => row.HomeworkId, row => row.Homework);
        await VerifyRowsAsync(db.HomeworkProcessLogs, row => row.HomeworkId, row => row.Homework);
        await VerifyRowsAsync(db.HomeworkDailySubmissions, row => row.HomeworkId, row => row.Homework);
        await VerifyRowsAsync(db.HomeworkAnnotations, row => row.HomeworkId, row => row.Homework);

        async Task VerifyRowsAsync<T>(DbSet<T> rows, Expression<Func<T, Guid>> key,
            Expression<Func<T, HomeworkEntity>> parent) where T : class
        {
            Assert.Equal(visible.Id, await rows.Select(key).SingleAsync());
            var joined = await rows.AsNoTracking().Include(parent).SingleAsync();
            Assert.Equal(visible.Id, parent.Compile()(joined).Id);
            Assert.Equal(3, await rows.IgnoreQueryFilters().CountAsync());
        }
    }
}
