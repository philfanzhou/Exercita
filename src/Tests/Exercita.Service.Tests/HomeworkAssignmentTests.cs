using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Exercita.Database;
using Exercita.Database.Entities;
using Exercita.Database.Repositories;
using Exercita.Domain.Models;
using Exercita.Domain.Services;

namespace Exercita.Service.Tests;

public class HomeworkAssignmentTests : IDisposable
{
    private readonly DbContextOptions<HomeworkDbContext> _options = new DbContextOptionsBuilder<HomeworkDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private readonly HomeworkDbContext _db;
    private readonly Guid _teacher = Guid.NewGuid();
    private readonly string _student = Guid.NewGuid().ToString();
    private readonly Handler _handler = new();
    public HomeworkAssignmentTests() => _db = new HomeworkDbContext(_options);

    private HomeworkDomainService Service => new(new HomeworkRepository(_db), new HomeworkDetailRepository(_db),
        new HomeworkProcessLogRepository(_db), new HomeworkDailySubmissionRepository(_db), new UnitOfWork(_db),
        NullLogger<HomeworkDomainService>.Instance, null, new HomeworkAttachmentRepository(_db),
        new HomeworkImageCleaner(_db, new HttpClient(_handler) { BaseAddress = new Uri("http://student/") }, NullLogger<HomeworkImageCleaner>.Instance));

    private HomeworkModel NewHomework(string type = "Normal") => new()
    {
        TeacherId = _teacher, StudentId = _student, Subject = 1, Title = "Practice", HomeworkType = type,
        PeriodDays = type == "PeriodicCheckIn" ? 7 : null, StartDate = type == "PeriodicCheckIn" ? new DateOnly(2026, 11, 7) : null,
        Status = 1,
    };
    private List<HomeworkAttachmentModel> Attachments(HomeworkModel homework) => new()
    {
        new() { Kind = "image", ImagePath = $"uploads/homework_assignments/{homework.Id:D}/{_student}/{Guid.NewGuid():N}.jpg" },
        new() { Kind = "image", ImagePath = $"uploads/homework_assignments/{homework.Id:D}/{_student}/{Guid.NewGuid():N}.jpg" },
        new() { Kind = "link", Url = "https://example.org/one" },
        new() { Kind = "link", Url = "https://example.org/two" },
    };
    private async Task<HomeworkModel> Create(string type = "Normal")
    {
        var homework = NewHomework(type);
        var attachments = Attachments(homework);
        await Service.RegisterAssignmentUploadsAsync(homework.Id, _student, _teacher,
            attachments.Where(a => a.Kind == "image").Select(a => a.ImagePath!).ToList());
        if (type == "Normal") await Service.CreateHomeworkAsync(homework, null, "Original instructions", attachments);
        else await Service.CreatePeriodicTaskAsync(new() { _student }, _teacher, 1, "Practice", 7,
            new DateOnly(2026, 11, 7), "Original instructions", homework.Id, attachments);
        return (await new HomeworkRepository(_db).GetByIdAsync(homework.Id))!;
    }

    [Theory]
    [InlineData("Normal")]
    [InlineData("PeriodicCheckIn")]
    public async Task Edit_RefreshesAssignmentTimeAndTodayListsWithoutChangingCreationOrOtherHomework(string type)
    {
        var homework = await Create(type);
        var other = await Create(type);
        var original = DateTimeOffset.UtcNow.AddDays(-40);
        foreach (var row in await _db.Homeworks.ToListAsync()) row.CreatedAt = original;
        await _db.SaveChangesAsync();
        var repository = new HomeworkRepository(_db);
        var range = HomeworkDateRange.Create(null, null);
        (await repository.GetListAsync(_student, 0, 0, 1, 20, range)).TotalCount.Should().Be(0);

        var before = DateTimeOffset.UtcNow;
        await Service.UpdateAssignmentAsync(homework.Id, new() { ActorId = _teacher, Title = "Updated today" });
        _db.ChangeTracker.Clear();
        var saved = (await repository.GetByIdAsync(homework.Id))!;
        saved.CreatedAt.Should().Be(original);
        saved.AssignedAt.Should().BeOnOrAfter(before).And.BeOnOrBefore(DateTimeOffset.UtcNow);
        saved.AssignedAt.Should().Be(saved.UpdatedAt);
        (await repository.GetByIdAsync(other.Id))!.AssignedAt.Should().BeNull();
        var list = await repository.GetListAsync(_student, 0, 0, 1, 20, range);
        list.Items.Should().ContainSingle().Which.Id.Should().Be(homework.Id);
        list.StatusCounts[0].Should().Be(1);
        var teacherList = await repository.GetStudentTasksAsync(_student, 0, 0, null, 1, 20);
        teacherList.Items.First().Id.Should().Be(homework.Id);
        teacherList.Items.First().AssignedAt.Should().Be(saved.AssignedAt);
    }

    [Theory]
    [InlineData("Points", 75.5, "Percentage", null)]
    [InlineData("Percentage", null, "CommentOnly", null)]
    [InlineData("CommentOnly", null, "Points", 88.25)]
    [InlineData("Points", 75.5, "Points", 120.5)]
    public async Task Normal_ListsAndDetailReflectGradingBeforeAndAfterEdit(
        string initial, double? maximum, string edited, double? newMaximum)
    {
        var homework = NewHomework();
        homework.GradingType = initial;
        homework.MaxScore = (decimal?)maximum;
        await Service.CreateHomeworkAsync(homework, null, null);
        await AssertSchemeAsync(initial, (decimal?)maximum);

        await Service.UpdateAssignmentAsync(homework.Id, new()
        {
            ActorId = _teacher, ExpectedVersion = 0, GradingType = edited, MaxScore = (decimal?)newMaximum
        });
        await Service.UpdateAssignmentAsync(homework.Id, new() { ActorId = _teacher, Title = "Changed" });
        await AssertSchemeAsync(edited, (decimal?)newMaximum);

        async Task AssertSchemeAsync(string scheme, decimal? score)
        {
            _db.ChangeTracker.Clear();
            var repository = new HomeworkRepository(_db);
            var teacher = (await repository.GetStudentTasksAsync(_student, 0, 0, null, 1, 20)).Items.Single();
            var student = (await repository.GetListAsync(_student, 0, 0, 1, 20, HomeworkDateRange.Create(null, null))).Items.Single();
            var (detail, _) = await Service.GetHomeworkAsync(homework.Id);
            (teacher.GradingType, teacher.MaxScore).Should().Be((scheme, score));
            (student.GradingType, student.MaxScore).Should().Be((scheme, score));
            (detail!.GradingType, detail.MaxScore).Should().Be((scheme, score));
        }
    }

    [Fact]
    public async Task GradingEdit_ValidatesSchemeAndRequiresConfirmationOnlyAfterReview()
    {
        var homework = await Create();
        var periodic = await Create("PeriodicCheckIn");
        async Task RejectAsync(Guid id, string? scheme, decimal? score, string code)
        {
            var edit = () => Service.UpdateAssignmentAsync(id, new()
            {
                ActorId = _teacher, GradingType = scheme, MaxScore = score, Title = "Rejected"
            });
            await edit.Should().ThrowAsync<HomeworkValidationException>().Where(ex => ex.ErrorCode == code);
        }

        await RejectAsync(periodic.Id, "Percentage", null, "HOMEWORK_INVALID_GRADING_TYPE");
        await RejectAsync(homework.Id, "Unknown", null, "HOMEWORK_INVALID_GRADING_TYPE");
        await RejectAsync(homework.Id, "Points", 1.001m, "HOMEWORK_INVALID_MAX_SCORE");
        await Service.SubmitHomeworkAsync(homework.Id, _student, null, "Answer");
        await Service.UpdateAssignmentAsync(homework.Id, new() { ActorId = _teacher, MaxScore = 120 });
        await Service.UpdateAssignmentAsync(homework.Id, new() { ActorId = _teacher, GradingType = "Percentage" });
        var staleReview = () => Service.ReviewHomeworkAsync(homework.Id, _teacher.ToString(), "Old form", 95, 1);
        await staleReview.Should().ThrowAsync<HomeworkValidationException>().Where(ex => ex.ErrorCode == "HOMEWORK_CONFLICT");
        await Service.ReviewHomeworkAsync(homework.Id, _teacher.ToString(), "Good", 95, 2);
        await RejectAsync(homework.Id, "Points", 100, "HOMEWORK_REVIEW_RESET_REQUIRED");
        await Service.UpdateAssignmentAsync(homework.Id, new() { ActorId = _teacher, GradingType = "percentage" });
        var (saved, detail) = await Service.GetHomeworkAsync(homework.Id);
        saved!.Title.Should().Be("Practice");
        saved.Status.Should().Be((int)HomeworkStatus.Reviewed);
        saved.AssignmentVersion.Should().Be(3);
        detail!.GradeValue.Should().Be(95);
    }

    [Theory]
    [InlineData("CommentOnly", null)]
    [InlineData("Percentage", null)]
    [InlineData("Points", 120)]
    public async Task ConfirmedChange_ReopensReviewAndPreservesFeedback(string scheme, int? maximum)
    {
        var homework = await Create();
        var path = $"uploads/homework/{homework.Id:D}/{_student}/page.jpg";
        await Service.SubmitHomeworkAsync(homework.Id, _student, new() { path }, "Answer");
        var token = Guid.NewGuid();
        _db.HomeworkAnnotations.Add(new() { Id = Guid.NewGuid(), HomeworkId = homework.Id, SourceImagePath = path, EditToken = token });
        await _db.SaveChangesAsync();
        await Service.ReviewHomeworkAsync(homework.Id, _teacher.ToString(), "Keep this", 95);
        var (reviewed, original) = await Service.GetHomeworkAsync(homework.Id);
        original!.Score.Should().Be(95);
        var update = new HomeworkAssignmentUpdate
        {
            ActorId = _teacher, GradingType = scheme, MaxScore = maximum, ExpectedVersion = reviewed!.AssignmentVersion,
            AssignmentInstructions = "Revised", ConfirmResetForUpdatedAt = reviewed.UpdatedAt!.Value.AddSeconds(-1)
        };
        var stale = () => Service.UpdateAssignmentAsync(homework.Id, update);
        await stale.Should().ThrowAsync<HomeworkValidationException>().Where(ex => ex.ErrorCode == "HOMEWORK_CONFLICT");
        update.ConfirmResetForUpdatedAt = reviewed.UpdatedAt;
        await Service.UpdateAssignmentAsync(homework.Id, update);
        _db.ChangeTracker.Clear();
        var (saved, detail) = await Service.GetHomeworkAsync(homework.Id);
        saved!.Status.Should().Be((int)HomeworkStatus.Submitted);
        saved.GradingType.Should().Be(scheme);
        saved.MaxScore.Should().Be(maximum);
        detail!.Score.Should().BeNull();
        detail.GradeValue.Should().BeNull();
        detail.ReviewedBy.Should().BeNull();
        detail.ReviewedAt.Should().BeNull();
        detail.ReviewComments.Should().Be("Keep this");
        detail.SubmissionComments.Should().Be("Answer");
        detail.SubmittedAt.Should().Be(original.SubmittedAt);
        detail.ImagePaths.Should().Equal(path);
        detail.AssignmentInstructions.Should().Be("Revised");
        (await _db.HomeworkAnnotations.SingleAsync()).EditToken.Should().Be(token);
        await Service.ReviewHomeworkAsync(homework.Id, _teacher.ToString(), detail.ReviewComments, scheme == "CommentOnly" ? null : 90m, saved.AssignmentVersion);
        (await Service.GetHomeworkAsync(homework.Id)).homework!.Status.Should().Be((int)HomeworkStatus.Reviewed);
    }

    [Fact]
    public async Task SubmitAndReview_DoNotRefreshAssignmentTime_AndDeadlineRemainsEditableAfterSubmission()
    {
        var homework = await Create();
        var assigned = DateTimeOffset.UtcNow.AddDays(-30);
        (await _db.Homeworks.SingleAsync()).AssignedAt = assigned;
        await _db.SaveChangesAsync();
        await Service.SubmitHomeworkAsync(homework.Id, _student, null, "My answer");
        await Service.ReviewHomeworkAsync(homework.Id, _teacher.ToString(), "Good", 95);
        (await _db.Homeworks.SingleAsync()).AssignedAt.Should().Be(assigned);
        var detail = await _db.HomeworkDetails.SingleAsync();
        var submittedAt = detail.SubmittedAt;
        var reviewedAt = detail.ReviewedAt;
        var deadline = DateTimeOffset.UtcNow.AddDays(5);
        await Service.UpdateAssignmentAsync(homework.Id, new() { ActorId = _teacher, Deadline = deadline });
        (await _db.Homeworks.SingleAsync()).Deadline.Should().Be(deadline);
        detail.SubmittedAt.Should().Be(submittedAt);
        detail.ReviewedAt.Should().Be(reviewedAt);
        detail.GradeValue.Should().Be(95);
        await Service.UpdateAssignmentAsync(homework.Id, new() { ActorId = _teacher, ClearDeadline = true });
        (await _db.Homeworks.SingleAsync()).Deadline.Should().BeNull();
    }

    [Theory]
    [InlineData("Normal")]
    [InlineData("PeriodicCheckIn")]
    public async Task Create_StoresManyAttachmentsSeparatelyFromStudentSubmissions(string type)
    {
        var homework = await Create(type);
        var attachments = await Service.GetAssignmentAttachmentsAsync(homework.Id);
        attachments.Should().HaveCount(4);
        attachments.Select(a => a.SortOrder).Should().Equal(0, 1, 2, 3);
        (await _db.HomeworkDetails.ToListAsync()).SelectMany(d => d.ImagePaths).Should().BeEmpty();
        (await Service.HasSubmissionsAsync(homework)).Should().BeFalse();
    }

    [Theory]
    [InlineData("Normal")]
    [InlineData("PeriodicCheckIn")]
    public async Task Update_OmittedAttachmentsPreservesThemAndExistingSubmissionData(string type)
    {
        var homework = await Create(type);
        var row = await _db.Homeworks.SingleAsync();
        row.Status = 2;
        await _db.SaveChangesAsync();
        await Service.UpdateAssignmentAsync(homework.Id, new() { ActorId = _teacher, Title = "New title", ExpectedVersion = 0 });
        (await Service.GetAssignmentAttachmentsAsync(homework.Id)).Should().HaveCount(4);
        (await _db.Homeworks.SingleAsync()).Status.Should().Be(2);
        (await _db.Homeworks.SingleAsync()).AssignmentVersion.Should().Be(1);
        (await _db.Homeworks.SingleAsync()).AssignmentInstructions.Should().Be("Original instructions");
    }

    [Theory]
    [InlineData("Normal")]
    [InlineData("PeriodicCheckIn")]
    public async Task Delete_PendingCleansImagesAndOnlyTheSelectedHomework(string type)
    {
        var homework = await Create(type);
        var other = await Create(type);
        var pending = await Service.DeleteAssignmentAsync(homework.Id, _teacher);
        pending.Should().BeFalse();
        (await _db.Homeworks.CountAsync()).Should().Be(1);
        (await _db.Homeworks.SingleAsync()).Id.Should().Be(other.Id);
        (await _db.Homeworks.IgnoreQueryFilters().CountAsync()).Should().Be(2);
        (await _db.HomeworkAttachments.CountAsync(a => a.HomeworkId == homework.Id)).Should().Be(0);
        (await _db.HomeworkImageCleanup.CountAsync()).Should().Be(0);
        _handler.Paths.Should().ContainSingle().Which.Should().EndWith("/homework-assignment-images/delete");
        using var body = JsonDocument.Parse(_handler.Bodies.Single());
        body.RootElement.GetProperty("imagePaths").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task Delete_CleanupFailurePersistsQueueAndRetriesAfterRestart()
    {
        var homework = await Create();
        _handler.Fail = true;
        (await Service.DeleteAssignmentAsync(homework.Id, _teacher)).Should().BeTrue();
        (await _db.HomeworkImageCleanup.CountAsync()).Should().Be(2);
        (await _db.HomeworkImageCleanup.ToListAsync()).Should().OnlyContain(item => item.NextAttemptAt.HasValue);
        foreach (var item in await _db.HomeworkImageCleanup.ToListAsync()) item.NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();
        _handler.Fail = false;
        var cleaner = new HomeworkImageCleaner(_db, new HttpClient(_handler) { BaseAddress = new Uri("http://student/") }, NullLogger<HomeworkImageCleaner>.Instance);
        (await cleaner.CleanAsync()).Should().BeTrue();
        (await _db.HomeworkImageCleanup.CountAsync()).Should().Be(0);
        _handler.Bodies[0].Should().Be(_handler.Bodies[1]);
    }

    [Theory]
    [InlineData("status")]
    [InlineData("reviewed")]
    [InlineData("normal-record")]
    [InlineData("daily-record")]
    [InlineData("submission-log")]
    [InlineData("legacy-review")]
    public async Task Delete_AnySubmissionPreventsDeletionAndImageCleanup(string source)
    {
        var homework = await Create(source == "daily-record" ? "PeriodicCheckIn" : "Normal");
        var row = await _db.Homeworks.SingleAsync();
        if (source == "status") row.Status = 2;
        if (source == "reviewed") row.Status = 3;
        if (source == "normal-record") (await _db.HomeworkDetails.SingleAsync()).SubmittedAt = DateTimeOffset.UtcNow;
        if (source == "legacy-review") (await _db.HomeworkDetails.SingleAsync()).Score = 90;
        if (source == "submission-log") _db.HomeworkProcessLogs.Add(new()
            { HomeworkId = homework.Id, Action = (int)ProcessAction.Submitted });
        if (source == "daily-record") _db.HomeworkDailySubmissions.Add(new()
        { Id = Guid.NewGuid(), HomeworkId = homework.Id, StudentId = Guid.Parse(_student), SubDate = new DateOnly(2026, 11, 7), Status = "submitted", ImagePaths = new() { "legacy.jpg" } });
        await _db.SaveChangesAsync();
        var act = () => Service.DeleteAssignmentAsync(homework.Id, _teacher);
        await act.Should().ThrowAsync<HomeworkValidationException>().Where(e => e.ErrorCode == "HOMEWORK_ALREADY_SUBMITTED");
        (await _db.Homeworks.CountAsync()).Should().Be(1);
        (await _db.HomeworkAttachments.CountAsync()).Should().Be(4);
        _handler.Paths.Should().BeEmpty();
        (await _db.HomeworkImageCleanup.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task OtherTeacherCannotEditOrDeleteAndStaleVersionDoesNotRemoveAttachments()
    {
        var homework = await Create();
        var stranger = Guid.NewGuid();
        var edit = () => Service.UpdateAssignmentAsync(homework.Id, new() { ActorId = stranger, Title = "Spoof" });
        await edit.Should().ThrowAsync<HomeworkValidationException>().Where(e => e.ErrorCode == "HOMEWORK_NOT_CREATOR");
        var delete = () => Service.DeleteAssignmentAsync(homework.Id, stranger);
        await delete.Should().ThrowAsync<HomeworkValidationException>().Where(e => e.ErrorCode == "HOMEWORK_NOT_CREATOR");
        var stale = () => Service.UpdateAssignmentAsync(homework.Id, new() { ActorId = _teacher, ExpectedVersion = 9, Attachments = new() });
        await stale.Should().ThrowAsync<HomeworkValidationException>().Where(e => e.ErrorCode == "HOMEWORK_CONFLICT");
        (await _db.HomeworkAttachments.CountAsync()).Should().Be(4);
    }

    [Fact]
    public async Task Edit_EmptyAttachmentListClearsAttachmentsAndCleansImages()
    {
        var homework = await Create();
        await Service.UpdateAssignmentAsync(homework.Id, new() { ActorId = _teacher, Attachments = new(), AssignmentInstructions = "" });
        (await _db.HomeworkAttachments.CountAsync()).Should().Be(0);
        _handler.Paths.Should().ContainSingle();
        (await _db.HomeworkDetails.SingleAsync()).AssignmentInstructions.Should().BeNull();
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,hello")]
    [InlineData("/relative")]
    [InlineData("https://user:password@example.org")]
    public async Task UnsafeLinksAreRejectedBeforeWriting(string url)
    {
        var homework = NewHomework();
        var act = () => Service.CreateHomeworkAsync(homework, null, null, new() { new() { Kind = "link", Url = url } });
        await act.Should().ThrowAsync<HomeworkValidationException>().Where(e => e.ErrorCode == "HOMEWORK_INVALID_LINK");
        (await _db.Homeworks.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task Edit_LegacyWindowRequiresPositiveDurationWhenChangingItsStart(int? retainedDays)
    {
        var homework = await Create("PeriodicCheckIn");
        var row = await _db.Homeworks.SingleAsync();
        row.PeriodDays = retainedDays;
        await _db.SaveChangesAsync();
        var start = new DateOnly(2026, 12, 1);

        var editStart = () => Service.UpdateAssignmentAsync(homework.Id, new() { ActorId = _teacher, StartDate = start });
        await editStart.Should().ThrowAsync<HomeworkValidationException>().Where(e => e.ErrorCode == "HOMEWORK_INVALID_DATE");
        (await Service.UpdateAssignmentAsync(homework.Id, new() { ActorId = _teacher, StartDate = start, PeriodDays = 2 })).Should().BeTrue();
    }

    [Fact]
    public async Task Edit_ValidatesTheNewStartAgainstTheRetainedPeriod()
    {
        var homework = await Create("PeriodicCheckIn");
        var edit = () => Service.UpdateAssignmentAsync(homework.Id, new() { ActorId = _teacher, StartDate = DateOnly.MaxValue });

        await edit.Should().ThrowAsync<HomeworkValidationException>().Where(e => e.ErrorCode == "HOMEWORK_INVALID_DATE");
        (await new HomeworkRepository(_db).GetByIdAsync(homework.Id))!.StartDate.Should().Be(homework.StartDate);
    }

    [Fact]
    public async Task CheckIn_WithSubmissionRejectsWindowChangesBeforeReplacingAttachments()
    {
        var homework = await Create("PeriodicCheckIn");
        var row = await _db.Homeworks.SingleAsync();
        row.Status = 2;
        await _db.SaveChangesAsync();
        var change = () => Service.UpdateAssignmentAsync(homework.Id, new()
            { ActorId = _teacher, PeriodDays = 1, Attachments = new() });
        await change.Should().ThrowAsync<HomeworkValidationException>().Where(e => e.ErrorCode == "HOMEWORK_WINDOW_LOCKED");
        (await _db.HomeworkAttachments.CountAsync()).Should().Be(4);
        _handler.Paths.Should().BeEmpty();
    }

    [Fact]
    public async Task FailedSave_RegisteredUploadsAreCleanedAfterGracePeriodWithoutAHomeworkRow()
    {
        var homework = NewHomework();
        var paths = Attachments(homework).Where(a => a.Kind == "image").Select(a => a.ImagePath!).ToList();
        await Service.RegisterAssignmentUploadsAsync(homework.Id, _student, _teacher, paths);
        var cleaner = new HomeworkImageCleaner(_db, new HttpClient(_handler) { BaseAddress = new Uri("http://student/") }, NullLogger<HomeworkImageCleaner>.Instance);
        (await cleaner.CleanAsync()).Should().BeFalse();
        _handler.Paths.Should().BeEmpty();
        foreach (var item in await _db.HomeworkImageCleanup.ToListAsync()) item.NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();
        (await cleaner.CleanAsync()).Should().BeTrue();
        (await _db.Homeworks.CountAsync()).Should().Be(0);
        _handler.Paths.Should().ContainSingle();
    }

    [Fact]
    public async Task SuccessfulSave_CancelsUploadCleanupAtomically_ThenDeleteCleansImmediately()
    {
        var homework = NewHomework();
        var attachments = Attachments(homework);
        await Service.RegisterAssignmentUploadsAsync(homework.Id, _student, _teacher,
            attachments.Where(a => a.Kind == "image").Select(a => a.ImagePath!).ToList());
        await Service.CreateHomeworkAsync(homework, null, "Instructions", attachments);
        (await _db.HomeworkImageCleanup.CountAsync()).Should().Be(0);
        _handler.Paths.Should().BeEmpty();
        (await Service.DeleteAssignmentAsync(homework.Id, _teacher)).Should().BeFalse();
        _handler.Paths.Should().ContainSingle();
    }

    [Fact]
    public async Task RetryingAnExpiredUpload_ReplacesOldCleanupReservationBeforePromotion()
    {
        var homework = NewHomework();
        var paths = Attachments(homework).Where(a => a.Kind == "image").Select(a => a.ImagePath!).ToList();
        await Service.RegisterAssignmentUploadsAsync(homework.Id, _student, _teacher, paths);
        foreach (var item in await _db.HomeworkImageCleanup.ToListAsync()) item.NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();
        await Service.RegisterAssignmentUploadsAsync(homework.Id, _student, _teacher, paths);
        (await _db.HomeworkImageCleanup.CountAsync()).Should().Be(2);
        (await _db.HomeworkImageCleanup.ToListAsync()).Should().OnlyContain(item => item.NextAttemptAt > DateTimeOffset.UtcNow);
        var cleaner = new HomeworkImageCleaner(_db, new HttpClient(_handler) { BaseAddress = new Uri("http://student/") }, NullLogger<HomeworkImageCleaner>.Instance);
        (await cleaner.CleanAsync()).Should().BeFalse();
        _handler.Paths.Should().BeEmpty();
    }

    [Fact]
    public async Task ExpiredUpload_CannotBecomeAnAttachmentAfterCleanup()
    {
        var homework = NewHomework();
        var attachments = Attachments(homework);
        var create = () => Service.CreateHomeworkAsync(homework, null, "Instructions", attachments);
        await create.Should().ThrowAsync<HomeworkValidationException>().Where(e => e.ErrorCode == "HOMEWORK_UPLOAD_EXPIRED");
        (await _db.Homeworks.CountAsync()).Should().Be(0);
        (await _db.HomeworkAttachments.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Endpoint_ReturnsConflictForSubmittedHomework_AndForbiddenForOtherTeacher()
    {
        var homework = await Create();
        (await _db.HomeworkDetails.SingleAsync()).SubmissionComments = "Legacy answer";
        await _db.SaveChangesAsync();
        var endpoint = typeof(Exercita.Service.NormalHttpEndpoints).GetMethod("DeleteAsync",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        async Task<int?> Status(Guid teacher)
        {
            var result = await (Task<Microsoft.AspNetCore.Http.IResult>)endpoint.Invoke(null, new object[] { homework.Id, Service, teacher, CancellationToken.None })!;
            return ((Microsoft.AspNetCore.Http.IStatusCodeHttpResult)result).StatusCode;
        }
        (await Status(_teacher)).Should().Be(409);
        (await Status(Guid.NewGuid())).Should().Be(403);
        _handler.Paths.Should().BeEmpty();
    }

    [Fact]
    public async Task MissingAssignmentCannotBeUpdatedOrDeleted()
    {
        (await Service.UpdateAssignmentAsync(Guid.NewGuid(), new() { ActorId = _teacher, Title = "Changed" })).Should().BeFalse();
        (await Service.DeleteAssignmentAsync(Guid.NewGuid(), _teacher)).Should().BeNull();
        _handler.Paths.Should().BeEmpty();
    }

    [Fact]
    public async Task InFlightCleanupClaim_IsNotAcceptedAsUploadReservation_AndRejectsRetryRegistration()
    {
        var homework = NewHomework();
        homework.Id = Guid.NewGuid();
        var path = $"uploads/homework_assignments/{homework.Id:D}/{_student}/{Guid.NewGuid():N}.jpg";
        var claim = Guid.NewGuid();
        _db.HomeworkImageCleanup.Add(new() { HomeworkId = homework.Id, StudentId = _student, ImagePath = path,
            ClaimId = claim, LeaseUntil = DateTimeOffset.UtcNow.AddMinutes(5) });
        await _db.SaveChangesAsync();
        var create = () => Service.CreateHomeworkAsync(homework, null, "Instructions",
            new() { new() { Kind = "image", ImagePath = path } });
        await create.Should().ThrowAsync<HomeworkValidationException>()
            .Where(e => e.ErrorCode == "HOMEWORK_UPLOAD_EXPIRED");
        _db.ChangeTracker.Clear();

        // The physical deletion is in flight, so re-registering the same path must be refused
        // instead of replacing the claim and letting the object be attached before deletion.
        var register = () => Service.RegisterAssignmentUploadsAsync(homework.Id, _student, _teacher, new() { path });
        await register.Should().ThrowAsync<HomeworkValidationException>()
            .Where(e => e.ErrorCode == "HOMEWORK_CONFLICT");
        _db.ChangeTracker.Clear();
        var held = await _db.HomeworkImageCleanup.SingleAsync();
        held.ClaimId.Should().Be(claim);
        held.NextAttemptAt.Should().BeNull();

        // Once the worker releases the claim, a retry replaces the pending row and becomes attachable.
        held.ClaimId = null;
        held.LeaseUntil = null;
        held.NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(1);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        await Service.RegisterAssignmentUploadsAsync(homework.Id, _student, _teacher, new() { path });
        _db.ChangeTracker.Clear();
        (await _db.HomeworkImageCleanup.SingleAsync()).NextAttemptAt.Should().BeAfter(DateTimeOffset.UtcNow);
        await Service.CreateHomeworkAsync(homework, null, "Instructions",
            new() { new() { Kind = "image", ImagePath = path } });
        (await _db.HomeworkAttachments.CountAsync()).Should().Be(1);
        (await _db.HomeworkImageCleanup.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task CleanupClaimOnOnePath_RejectsFreshReservationForTheSamePath()
    {
        var homework = NewHomework();
        homework.Id = Guid.NewGuid();
        var path = $"uploads/homework_assignments/{homework.Id:D}/{_student}/{Guid.NewGuid():N}.jpg";
        _db.HomeworkImageCleanup.Add(new() { HomeworkId = homework.Id, StudentId = _student, ImagePath = path,
            ClaimId = Guid.NewGuid(), LeaseUntil = DateTimeOffset.UtcNow.AddMinutes(5) });
        _db.HomeworkImageCleanup.Add(new() { HomeworkId = homework.Id, StudentId = _student, ImagePath = path,
            NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(30) });
        await _db.SaveChangesAsync();
        var create = () => Service.CreateHomeworkAsync(homework, null, "Instructions",
            new() { new() { Kind = "image", ImagePath = path } });
        await create.Should().ThrowAsync<HomeworkValidationException>()
            .Where(e => e.ErrorCode == "HOMEWORK_UPLOAD_EXPIRED");
        (await _db.HomeworkAttachments.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task CleanupFailure_ReleasesClaimAndSchedulesRetry()
    {
        var homework = NewHomework();
        homework.Id = Guid.NewGuid();
        var path = $"uploads/homework_assignments/{homework.Id:D}/{_student}/{Guid.NewGuid():N}.jpg";
        var row = new HomeworkImageCleanupEntity { HomeworkId = homework.Id, StudentId = _student, ImagePath = path };
        _db.HomeworkImageCleanup.Add(row);
        await _db.SaveChangesAsync();
        _handler.Fail = true;
        var cleaner = new HomeworkImageCleaner(_db, new HttpClient(_handler) { BaseAddress = new Uri("http://student/") },
            NullLogger<HomeworkImageCleaner>.Instance);
        (await cleaner.CleanAsync()).Should().BeFalse();
        _db.ChangeTracker.Clear();
        var released = await _db.HomeworkImageCleanup.SingleAsync();
        released.ClaimId.Should().BeNull();
        released.LeaseUntil.Should().BeNull();
        released.NextAttemptAt.Should().BeAfter(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task CleanupCancellation_ReleasesClaimWithUncancelledToken()
    {
        var homework = NewHomework();
        homework.Id = Guid.NewGuid();
        var path = $"uploads/homework_assignments/{homework.Id:D}/{_student}/{Guid.NewGuid():N}.jpg";
        _db.HomeworkImageCleanup.Add(new() { HomeworkId = homework.Id, StudentId = _student, ImagePath = path });
        await _db.SaveChangesAsync();
        var gate = new BlockingHandler();
        await using var cleanDb = new HomeworkDbContext(_options);
        var cleaner = new HomeworkImageCleaner(cleanDb,
            new HttpClient(gate) { BaseAddress = new Uri("http://student/") }, NullLogger<HomeworkImageCleaner>.Instance);
        using var cancellation = new CancellationTokenSource();
        var clean = cleaner.CleanAsync(null, cancellation.Token);
        await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => clean.WaitAsync(TimeSpan.FromSeconds(5)));
        await using var verify = new HomeworkDbContext(_options);
        var released = await verify.HomeworkImageCleanup.SingleAsync();
        released.ClaimId.Should().BeNull();
        released.LeaseUntil.Should().BeNull();
        released.NextAttemptAt.Should().BeAfter(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task ExpiredCleanupLease_IsReclaimedAndDeleted()
    {
        var homework = NewHomework();
        homework.Id = Guid.NewGuid();
        var path = $"uploads/homework_assignments/{homework.Id:D}/{_student}/{Guid.NewGuid():N}.jpg";
        _db.HomeworkImageCleanup.Add(new() { HomeworkId = homework.Id, StudentId = _student, ImagePath = path,
            ClaimId = Guid.NewGuid(), LeaseUntil = DateTimeOffset.UtcNow.AddMinutes(-1) });
        await _db.SaveChangesAsync();
        var cleaner = new HomeworkImageCleaner(_db, new HttpClient(_handler) { BaseAddress = new Uri("http://student/") },
            NullLogger<HomeworkImageCleaner>.Instance);
        (await cleaner.CleanAsync()).Should().BeTrue();
        _handler.Paths.Should().ContainSingle();
        (await _db.HomeworkImageCleanup.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task ConcurrentCleanerSkipsRowReservedByInFlightWorker()
    {
        var homework = NewHomework();
        homework.Id = Guid.NewGuid();
        var path = $"uploads/homework_assignments/{homework.Id:D}/{_student}/{Guid.NewGuid():N}.jpg";
        _db.HomeworkImageCleanup.Add(new() { HomeworkId = homework.Id, StudentId = _student, ImagePath = path });
        await _db.SaveChangesAsync();
        var gate = new BlockingHandler();
        await using var firstDb = new HomeworkDbContext(_options);
        await using var secondDb = new HomeworkDbContext(_options);
        HomeworkImageCleaner Cleaner(HomeworkDbContext db) => new(db,
            new HttpClient(gate) { BaseAddress = new Uri("http://student/") }, NullLogger<HomeworkImageCleaner>.Instance);

        var first = Cleaner(firstDb).CleanAsync();
        await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            // The in-flight reservation is durable, so a concurrent worker leaves the row alone.
            (await Cleaner(secondDb).CleanAsync()).Should().BeFalse();
            gate.Calls.Should().Be(1);
        }
        finally { gate.Release.TrySetResult(); }
        (await first.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
        gate.Calls.Should().Be(1);
        (await secondDb.HomeworkImageCleanup.CountAsync()).Should().Be(0);
    }

    public void Dispose() => _db.Dispose();
    private sealed class BlockingHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Started.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
    private sealed class Handler : HttpMessageHandler
    {
        public bool Fail { get; set; }
        public List<string> Paths { get; } = new();
        public List<string> Bodies { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(Fail ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        }
    }
}
