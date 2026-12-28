using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;
using Exercita.Database;
using Exercita.Database.Entities;
using Exercita.Database.Repositories;
using Exercita.Domain.Models;
using Exercita.Domain.Repositories;
using Exercita.Domain.Services;
using Exercita.Service;

namespace Exercita.Service.Tests;

public sealed class HomeworkListRangeTests
{
    [Fact]
    public void DefaultRange_IsFourteenUtcCalendarDaysAsync()
    {
        var range = HomeworkDateRange.Create(null, null);
        range.Before.Should().Be(new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero));
        (range.Before - range.From).Should().Be(TimeSpan.FromDays(14));
    }

    [Theory]
    [InlineData("2026-03-08T00:00:00-05:00", "2026-03-09T00:00:00-04:00", 23)]
    [InlineData("2025-11-02T00:00:00-04:00", "2025-11-03T00:00:00-05:00", 25)]
    public void Range_PreservesEachBoundaryOffsetAcrossDaylightSavingAsync(string from, string before, int hours)
    {
        var range = HomeworkDateRange.Create(DateTimeOffset.Parse(from), DateTimeOffset.Parse(before));
        (range.Before - range.From).TotalHours.Should().Be(hours);
    }

    [Fact]
    public void Range_RejectsMissingReversedFutureNonMidnightAndOverlongBoundsAsync()
    {
        var before = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
        foreach (var pair in new (DateTimeOffset? From, DateTimeOffset? Before)[] {
            (null, before), (before.AddDays(-14), null), (before, before), (before, before.AddDays(-1)),
            (before.AddDays(-91), before), (before.AddDays(-1).AddMinutes(1), before),
            (before, before.AddDays(1)) })
        {
            var action = () => HomeworkDateRange.Create(pair.From, pair.Before);
            action.Should().Throw<HomeworkValidationException>().Which.ErrorCode.Should().Be("HOMEWORK_INVALID_DATE_RANGE");
        }
        HomeworkDateRange.Create(before.AddDays(-90), before).Should().NotBeNull();
    }

    [Fact]
    public async Task Repository_FiltersBeforeCountingAndPaging_WithNoLongTaskExemptionAsync()
    {
        await using var db = new HomeworkDbContext(new DbContextOptionsBuilder<HomeworkDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        await VerifyRepositoryAsync(db);
    }

    [PostgresFact]
    public async Task Repository_PostgresFiltersCountsAndPagesAsync()
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable))
        { Database = "homework_list_" + Guid.NewGuid().ToString("N") };
        await using var db = new HomeworkDbContext(new DbContextOptionsBuilder<HomeworkDbContext>()
            .UseNpgsql(connection.ConnectionString).Options);
        try
        {
            await db.Database.EnsureCreatedAsync();
            await VerifyRepositoryAsync(db);
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    private static async Task VerifyRepositoryAsync(HomeworkDbContext db)
    {
        var repository = new HomeworkRepository(db);
        var range = HomeworkDateRange.Create(DateTimeOffset.Parse("2026-01-01T00:00:00+08:00"),
            DateTimeOffset.Parse("2026-01-15T00:00:00+08:00"));
        HomeworkEntity Row(int id, int subject, int status, DateTimeOffset created, string type = "Normal", string student = "student") => new()
        {
            Id = Guid.Parse($"00000000-0000-0000-0000-{id:D12}"), StudentId = student,
            Subject = subject, Status = status, CreatedAt = created.ToUniversalTime(), HomeworkType = type
        };
        db.Homeworks.AddRange(
            Row(1, 2, 1, range.From.AddTicks(-1), "VocabularyPlan"),
            Row(2, 2, 1, range.From),
            Row(3, 2, 2, range.Before.AddTicks(-1), "PeriodicCheckIn"),
            Row(4, 2, 1, range.Before),
            Row(5, 3, 3, range.From.AddDays(1)),
            Row(6, 2, 1, range.From.AddDays(1), student: "other"),
            Row(7, 2, 3, range.From.AddDays(1)),
            Row(8, 2, 1, range.From.AddDays(1)),
            Row(9, 2, 1, range.From.AddDays(2), "VocabularyPlan"),
            Row(10, 2, 2, range.From.AddDays(2), "VocabularyPlan"));
        await db.SaveChangesAsync();

        var first = await repository.GetListAsync("student", 2, 0, 1, 1, range);
        first.TotalCount.Should().Be(4);
        first.Items.Single().Id.Should().Be(Guid.Parse("00000000-0000-0000-0000-000000000003"));
        first.StatusCounts.Should().BeEquivalentTo(new Dictionary<int, int> { [0] = 4, [1] = 2, [2] = 1, [3] = 1 });
        var second = await repository.GetListAsync("student", 2, 0, 2, 1, range);
        second.Items.Single().Id.Should().Be(Guid.Parse("00000000-0000-0000-0000-000000000008"));
        var status = await repository.GetListAsync("student", 2, 2, 1, 20, range);
        status.TotalCount.Should().Be(1);
        status.StatusCounts.Should().BeEquivalentTo(first.StatusCounts);
        (await repository.GetListAsync("student", 0, 0, 1, 20, range)).TotalCount.Should().Be(5);

        // A recent submission/review alone does not reassign old homework.
        var edited = Row(11, 2, 1, range.From.AddDays(-40));
        edited.UpdatedAt = range.From.AddDays(1).ToUniversalTime();
        db.Homeworks.Add(edited);
        await db.SaveChangesAsync();
        (await repository.GetListAsync("student", 2, 0, 1, 20, range)).TotalCount.Should().Be(4);
        // Assignment timestamps use the same inclusive/exclusive bounds and stable ID tie-break.
        edited.AssignedAt = range.From.ToUniversalTime();
        await db.SaveChangesAsync();
        (await repository.GetListAsync("student", 2, 0, 1, 20, range)).TotalCount.Should().Be(5);
        edited.AssignedAt = range.Before.ToUniversalTime();
        await db.SaveChangesAsync();
        (await repository.GetListAsync("student", 2, 0, 1, 20, range)).TotalCount.Should().Be(4);
        edited.AssignedAt = range.Before.AddSeconds(-1).ToUniversalTime();
        var tied = Row(12, 2, 1, range.From.AddDays(-39));
        tied.AssignedAt = edited.AssignedAt;
        db.Homeworks.Add(tied);
        await db.SaveChangesAsync();
        var reassigned = await repository.GetListAsync("student", 2, 1, 1, 1, range);
        reassigned.Items.Single().Id.Should().Be(tied.Id);
        reassigned.TotalCount.Should().Be(4);
        reassigned.StatusCounts[0].Should().Be(6);
        (await repository.GetListAsync("student", 2, 1, 2, 1, range)).Items.Single().Id.Should().Be(edited.Id);
    }

    [Fact]
    public async Task Endpoint_RejectsUnboundedHalfRangeAndReturnsCountsAsync()
    {
        var repository = new Mock<IHomeworkRepository>();
        repository.Setup(repo => repo.GetListAsync("student", 2, 0, 1, 20, It.IsAny<HomeworkDateRange>()))
            .ReturnsAsync((new List<HomeworkModel>(), 25, new Dictionary<int, int> { [0] = 25, [1] = 25 }));
        var service = new HomeworkDomainService(repository.Object, Mock.Of<IHomeworkDetailRepository>(),
            Mock.Of<IHomeworkProcessLogRepository>(), Mock.Of<IHomeworkDailySubmissionRepository>(),
            Mock.Of<IUnitOfWork>(), NullLogger<HomeworkDomainService>.Instance);
        var endpoint = typeof(NormalHttpEndpoints).GetMethod("ListAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        var before = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
        async Task<IResult> Invoke(DateTimeOffset? from) => await (Task<IResult>)endpoint.Invoke(null,
            new object?[] { "student", 2, 0, 1, 20, from, before, service, CancellationToken.None })!;
        var invalid = await Invoke(null);
        ((IStatusCodeHttpResult)invalid).StatusCode.Should().Be(400);
        repository.VerifyNoOtherCalls();
        var valid = await Invoke(before.AddDays(-14));
        ((IStatusCodeHttpResult)valid).StatusCode.Should().Be(200);
        var json = System.Text.Json.JsonSerializer.Serialize(((IValueHttpResult)valid).Value);
        json.Should().Contain("\"totalCount\":25").And.Contain("\"totalPages\":2").And.Contain("\"statusCounts\":");
    }
}
