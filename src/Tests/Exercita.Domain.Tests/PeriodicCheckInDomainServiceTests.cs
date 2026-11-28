using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Exercita.Domain.Models;
using Exercita.Domain.Repositories;
using Exercita.Domain.Services;

namespace Exercita.Domain.Tests;

public class PeriodicCheckInDomainServiceTests
{
    private readonly Mock<IHomeworkRepository> _mockHomeworkRepo;
    private readonly Mock<IHomeworkDetailRepository> _mockDetailRepo;
    private readonly Mock<IHomeworkProcessLogRepository> _mockLogRepo;
    private readonly Mock<IHomeworkDailySubmissionRepository> _mockDailySubRepo;
    private readonly Mock<IUnitOfWork> _mockUow;
    private readonly Mock<ILogger<HomeworkDomainService>> _mockLogger;
    private readonly HomeworkDomainService _service;

    public PeriodicCheckInDomainServiceTests()
    {
        _mockHomeworkRepo = new Mock<IHomeworkRepository>();
        _mockDetailRepo = new Mock<IHomeworkDetailRepository>();
        _mockLogRepo = new Mock<IHomeworkProcessLogRepository>();
        _mockDailySubRepo = new Mock<IHomeworkDailySubmissionRepository>();
        _mockUow = new Mock<IUnitOfWork>();
        _mockLogger = new Mock<ILogger<HomeworkDomainService>>();

        _service = new HomeworkDomainService(
            _mockHomeworkRepo.Object,
            _mockDetailRepo.Object,
            _mockLogRepo.Object,
            _mockDailySubRepo.Object,
            _mockUow.Object,
            _mockLogger.Object);
    }

    private static DateOnly UserToday(int timezoneOffsetMinutes = 0)
    {
        var userLocalNow = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromMinutes(timezoneOffsetMinutes));
        return DateOnly.FromDateTime(userLocalNow.Date);
    }

    /// <summary>Path in the exact layout Student writes when it promotes a staged image.</summary>
    private static string PromotedPath(Guid homeworkId, Guid studentId, string? partId = null)
        => $"uploads/homework/{homeworkId:D}/{studentId:D}/{partId ?? Guid.NewGuid().ToString("N")}.jpg";

    private HomeworkModel SetupOpenCheckIn(Guid homeworkId, Guid studentId, HomeworkDailySubmissionModel? existing = null)
    {
        var today = UserToday();
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = studentId.ToString(),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = today.AddDays(-1),
            PeriodDays = 10,
            Status = (int)HomeworkStatus.Pending,
        };
        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDailySubRepo.Setup(x => x.GetAsync(homeworkId, studentId, today)).ReturnsAsync(existing);
        return homework;
    }

    #region CreatePeriodicTaskAsync

    [Fact]
    public async Task CreatePeriodicTaskAsync_WithValidData_CreatesOneHomework()
    {
        var studentIds = new List<string> { "student-1" };
        var teacherId = Guid.NewGuid();
        var created = new List<HomeworkModel>();
        _mockHomeworkRepo
            .Setup(repository => repository.AddAsync(It.IsAny<HomeworkModel>()))
            .Callback<HomeworkModel>(created.Add)
            .Returns(Task.CompletedTask);

        var result = await _service.CreatePeriodicTaskAsync(
            studentIds, teacherId, 1, "Daily English", 10, new DateOnly(2026, 7, 1),
            "  Upload one practice photo every day.  ");

        result.Should().ContainSingle();
        created.Should().ContainSingle().Which.StudentId.Should().Be("student-1");
        created.Should().OnlyContain(homework =>
            homework.AssignmentInstructions == "Upload one practice photo every day.");
        _mockHomeworkRepo.Verify(x => x.AddAsync(It.IsAny<HomeworkModel>()), Times.Once);
        _mockUow.Verify(x => x.SaveChangesAsync(), Times.Once);
    }

    [Fact]
    public async Task CreatePeriodicTaskAsync_DuplicateStudent_CreatesOneHomework()
    {
        var created = new List<HomeworkModel>();
        _mockHomeworkRepo
            .Setup(repository => repository.AddAsync(It.IsAny<HomeworkModel>()))
            .Callback<HomeworkModel>(created.Add)
            .Returns(Task.CompletedTask);

        var result = await _service.CreatePeriodicTaskAsync(
            new List<string> { "A", "A" },
            Guid.NewGuid(),
            1,
            "Daily English",
            10,
            new DateOnly(2026, 7, 1));

        result.Should().ContainSingle();
        created.Should().ContainSingle();
        created[0].StudentId.Should().Be("A");
    }

    [Fact]
    public async Task CreatePeriodicTaskAsync_GuidCaseVariants_CreatesOneHomework()
    {
        var canonicalStudentId = Guid.NewGuid().ToString();
        var created = new List<HomeworkModel>();
        _mockHomeworkRepo
            .Setup(repository => repository.AddAsync(It.IsAny<HomeworkModel>()))
            .Callback<HomeworkModel>(created.Add)
            .Returns(Task.CompletedTask);

        await _service.CreatePeriodicTaskAsync(
            new List<string> { canonicalStudentId, canonicalStudentId.ToUpperInvariant() },
            Guid.NewGuid(),
            1,
            "Daily English",
            10,
            new DateOnly(2026, 7, 1));

        created.Should().ContainSingle();
        created[0].StudentId.Should().Be(canonicalStudentId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreatePeriodicTaskAsync_MultipleStudents_RejectsBeforeWriting(bool includeDuplicates)
    {
        var studentIds = includeDuplicates
            ? new List<string> { " A ", "B", "a" }
            : new List<string> { "A", "B" };
        var action = () => _service.CreatePeriodicTaskAsync(
            studentIds, Guid.NewGuid(), 1, "Daily English", 10, new DateOnly(2026, 7, 1));

        await action.Should().ThrowAsync<HomeworkValidationException>()
            .Where(exception => exception.ErrorCode == "HOMEWORK_SINGLE_STUDENT_REQUIRED");
        _mockHomeworkRepo.Verify(repository => repository.AddAsync(It.IsAny<HomeworkModel>()), Times.Never);
        _mockUow.Verify(unitOfWork => unitOfWork.SaveChangesAsync(), Times.Never);
    }

    [Fact]
    public async Task CreatePeriodicTaskAsync_WhitespaceOnlyStudentIds_ThrowsRequired()
    {
        var action = () => _service.CreatePeriodicTaskAsync(
            new List<string> { string.Empty, " ", "\t" },
            Guid.NewGuid(),
            1,
            "Daily English",
            10,
            new DateOnly(2026, 7, 1));

        await action.Should().ThrowAsync<HomeworkValidationException>()
            .Where(exception => exception.ErrorCode == "HOMEWORK_STUDENT_IDS_REQUIRED");
        _mockHomeworkRepo.Verify(
            repository => repository.AddAsync(It.IsAny<HomeworkModel>()),
            Times.Never);
    }

    [Fact]
    public async Task CreatePeriodicTaskAsync_EmptyStudentIds_ThrowsValidation()
    {
        var act = () => _service.CreatePeriodicTaskAsync(
            new List<string>(), Guid.NewGuid(), 1, "Test", 10, new DateOnly(2026, 7, 1));

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .WithMessage("*Student IDs*");
    }

    [Fact]
    public async Task CreatePeriodicTaskAsync_InvalidPeriodDays_ThrowsValidation()
    {
        var act = () => _service.CreatePeriodicTaskAsync(
            new List<string> { "s1" }, Guid.NewGuid(), 1, "Test", 0, new DateOnly(2026, 7, 1));

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .WithMessage("*Period days*");
    }

    [Fact]
    public async Task CreatePeriodicTaskAsync_InvalidSubject_ThrowsValidation()
    {
        var act = () => _service.CreatePeriodicTaskAsync(
            new List<string> { "s1" }, Guid.NewGuid(), 99, "Test", 10, new DateOnly(2026, 7, 1));

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .WithMessage("*Subject value invalid*");
    }

    [Fact]
    public async Task CreatePeriodicTaskAsync_AssignmentInstructionsTooLong_ShouldThrowStableError()
    {
        var act = () => _service.CreatePeriodicTaskAsync(
            new List<string> { "s1" }, Guid.NewGuid(), 1, "Test", 10,
            new DateOnly(2026, 7, 1), new string('a', 2001));

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .Where(exception => exception.ErrorCode == "HOMEWORK_INVALID_INSTRUCTIONS");
        _mockHomeworkRepo.Verify(repository => repository.AddAsync(It.IsAny<HomeworkModel>()), Times.Never);
    }

    #endregion

    #region DailySubmitAsync

    [Fact]
    public async Task DailySubmitAsync_NewSubmission_CreatesSuccessfully()
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var today = UserToday();
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = studentId.ToString(),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = today.AddDays(-2),
            PeriodDays = 10,
            Status = (int)HomeworkStatus.Pending
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDailySubRepo.Setup(x => x.GetAsync(homeworkId, studentId, today))
            .ReturnsAsync((HomeworkDailySubmissionModel?)null);

        var path = PromotedPath(homeworkId, studentId);
        var result = await _service.DailySubmitAsync(
            homeworkId, studentId, today, new List<string> { path }, 0);

        result.Should().NotBeNull();
        result.ImagePaths.Should().Equal(path);
        result.Status.Should().Be(SubmissionStatusConstants.Submitted);
        _mockDailySubRepo.Verify(x => x.AddAsync(It.IsAny<HomeworkDailySubmissionModel>()), Times.Once);
        _mockHomeworkRepo.Verify(x => x.UpdateAsync(It.IsAny<HomeworkModel>()), Times.Once);
    }

    [Fact]
    public async Task DailySubmitAsync_ExistingSubmission_UpdatesIdempotently()
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var today = UserToday();
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = studentId.ToString(),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = today.AddDays(-1),
            PeriodDays = 10
        };

        var existing = new HomeworkDailySubmissionModel
        {
            Id = Guid.NewGuid(),
            HomeworkId = homeworkId,
            StudentId = studentId,
            SubDate = today,
            ImagePaths = new List<string> { "old.jpg" },
            Status = SubmissionStatusConstants.Submitted
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDailySubRepo.Setup(x => x.GetAsync(homeworkId, studentId, today)).ReturnsAsync(existing);

        var first = PromotedPath(homeworkId, studentId);
        var second = PromotedPath(homeworkId, studentId);
        var result = await _service.DailySubmitAsync(
            homeworkId, studentId, today, new List<string> { first, second }, 0);

        result.ImagePaths.Should().HaveCount(2);
        result.ImagePaths.Should().ContainInOrder(first, second);
        _mockDailySubRepo.Verify(x => x.UpdateAsync(It.IsAny<HomeworkDailySubmissionModel>()), Times.Once);
        _mockDailySubRepo.Verify(x => x.AddAsync(It.IsAny<HomeworkDailySubmissionModel>()), Times.Never);
    }

    [Fact]
    public async Task DailySubmitAsync_WrongStudent_ThrowsValidation()
    {
        var homeworkId = Guid.NewGuid();
        var ownerStudentId = Guid.NewGuid();
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = ownerStudentId.ToString(),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = UserToday(),
            PeriodDays = 10
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);

        var act = () => _service.DailySubmitAsync(
            homeworkId, Guid.NewGuid(), UserToday(), new List<string> { "img.jpg" }, 0);

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .Where(exception => exception.ErrorCode == "HOMEWORK_NOT_OWNER");
    }

    [Fact]
    public async Task DailySubmitAsync_UppercaseStoredGuid_AllowsOwner()
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var today = UserToday();
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = studentId.ToString().ToUpperInvariant(),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = today,
            PeriodDays = 1,
            Status = (int)HomeworkStatus.Submitted,
        };
        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDailySubRepo
            .Setup(repository => repository.GetAsync(homeworkId, studentId, today))
            .ReturnsAsync((HomeworkDailySubmissionModel?)null);

        var result = await _service.DailySubmitAsync(
            homeworkId,
            studentId,
            today,
            new List<string> { PromotedPath(homeworkId, studentId) },
            0);

        result.StudentId.Should().Be(studentId);
        _mockDailySubRepo.Verify(
            repository => repository.AddAsync(It.IsAny<HomeworkDailySubmissionModel>()),
            Times.Once);
    }

    [Fact]
    public async Task DailySubmitAsync_InvalidStoredStudentId_ThrowsNotOwner()
    {
        var homeworkId = Guid.NewGuid();
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = "not-a-guid",
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = UserToday(),
            PeriodDays = 1,
        };
        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(homeworkId)).ReturnsAsync(homework);

        var action = () => _service.DailySubmitAsync(
            homeworkId,
            Guid.NewGuid(),
            UserToday(),
            new List<string> { "img.jpg" },
            0);

        await action.Should().ThrowAsync<HomeworkValidationException>()
            .Where(exception => exception.ErrorCode == "HOMEWORK_NOT_OWNER");
    }

    [Fact]
    public async Task DailySubmitAsync_NormalHomework_ThrowsValidation()
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = studentId.ToString(),
            HomeworkType = HomeworkTypeConstants.Normal,
            StartDate = UserToday(),
            PeriodDays = 10
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);

        var act = () => _service.DailySubmitAsync(
            homeworkId, studentId, UserToday(), new List<string> { "img.jpg" }, 0);

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .WithMessage("*not PeriodicCheckIn*");
    }

    [Fact]
    public async Task DailySubmitAsync_OutOfRange_ThrowsValidation()
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var today = UserToday();
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = studentId.ToString(),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = today,
            PeriodDays = 10
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);

        var act = () => _service.DailySubmitAsync(
            homeworkId, studentId, today.AddDays(10), new List<string> { "img.jpg" }, 0);

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .WithMessage("*out of task range*");
    }

    [Fact]
    public async Task DailySubmitAsync_NotToday_ThrowsValidation()
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var today = UserToday();
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = studentId.ToString(),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = today.AddDays(-5),
            PeriodDays = 10
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);

        var act = () => _service.DailySubmitAsync(
            homeworkId, studentId, today.AddDays(-1), new List<string> { "img.jpg" }, 0);

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .WithMessage("*Can only submit for today*");
    }

    public static IEnumerable<object[]> InvalidDailyImagePaths()
    {
        // Each factory receives the homework and student IDs and returns one path that must be rejected.
        yield return new object[] { "staging", (Func<Guid, Guid, string>)((_, _) => $"uploads/staging/{Guid.NewGuid():N}/upload.jpg") };
        yield return new object[] { "other student", (Func<Guid, Guid, string>)((hw, _) => PromotedPath(hw, Guid.NewGuid())) };
        yield return new object[] { "other homework", (Func<Guid, Guid, string>)((_, st) => PromotedPath(Guid.NewGuid(), st)) };
        yield return new object[] { "nested", (Func<Guid, Guid, string>)((hw, st) => $"uploads/homework/{hw:D}/{st:D}/x/{Guid.NewGuid():N}.jpg") };
        yield return new object[] { "traversal", (Func<Guid, Guid, string>)((hw, st) => $"uploads/homework/{hw:D}/{st:D}/../{Guid.NewGuid():N}.jpg") };
        yield return new object[] { "wrong suffix", (Func<Guid, Guid, string>)((hw, st) => $"uploads/homework/{hw:D}/{st:D}/{Guid.NewGuid():N}.png") };
        yield return new object[] { "short part ID", (Func<Guid, Guid, string>)((hw, st) => $"uploads/homework/{hw:D}/{st:D}/abc.jpg") };
        yield return new object[] { "non-hex part ID", (Func<Guid, Guid, string>)((hw, st) => $"uploads/homework/{hw:D}/{st:D}/{new string('z', 32)}.jpg") };
        yield return new object[] { "mistake image", (Func<Guid, Guid, string>)((_, _) => $"mistakes/{Guid.NewGuid():N}.jpg") };
        yield return new object[] { "bare file name", (Func<Guid, Guid, string>)((_, _) => "img.jpg") };
        yield return new object[] { "leading space", (Func<Guid, Guid, string>)((hw, st) => " " + PromotedPath(hw, st)) };
    }

    [Theory]
    [MemberData(nameof(InvalidDailyImagePaths))]
    public async Task DailySubmitAsync_PathOutsidePromotedLayout_ThrowsInvalidImagePath_AndWritesNothing(
        string scenario, Func<Guid, Guid, string> buildPath)
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        SetupOpenCheckIn(homeworkId, studentId);
        var paths = new List<string> { PromotedPath(homeworkId, studentId), buildPath(homeworkId, studentId) };

        var act = () => _service.DailySubmitAsync(homeworkId, studentId, UserToday(), paths, 0);

        await act.Should().ThrowAsync<HomeworkValidationException>(scenario)
            .Where(exception => exception.ErrorCode == "HOMEWORK_INVALID_IMAGE_PATH");
        _mockDailySubRepo.Verify(x => x.GetAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<DateOnly>()), Times.Never);
        _mockDailySubRepo.Verify(x => x.AddAsync(It.IsAny<HomeworkDailySubmissionModel>()), Times.Never);
        _mockDailySubRepo.Verify(x => x.UpdateAsync(It.IsAny<HomeworkDailySubmissionModel>()), Times.Never);
        _mockUow.Verify(x => x.SaveChangesAsync(), Times.Never);
    }

    [Fact]
    public async Task DailySubmitAsync_SameDayOverwriteWithForeignPath_KeepsExistingRow()
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var legacyPath = $"uploads/staging/{Guid.NewGuid():N}/upload.jpg";
        var existing = new HomeworkDailySubmissionModel
        {
            Id = Guid.NewGuid(),
            HomeworkId = homeworkId,
            StudentId = studentId,
            SubDate = UserToday(),
            ImagePaths = new List<string> { legacyPath },
            Status = SubmissionStatusConstants.Submitted,
        };
        SetupOpenCheckIn(homeworkId, studentId, existing);

        var act = () => _service.DailySubmitAsync(
            homeworkId, studentId, UserToday(), new List<string> { PromotedPath(Guid.NewGuid(), studentId) }, 0);

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .Where(exception => exception.ErrorCode == "HOMEWORK_INVALID_IMAGE_PATH");
        existing.ImagePaths.Should().Equal(legacyPath);
        _mockDailySubRepo.Verify(x => x.UpdateAsync(It.IsAny<HomeworkDailySubmissionModel>()), Times.Never);
    }

    [Fact]
    public async Task DailySubmitAsync_SameDayOverwriteOfLegacyStagingRow_StoresPromotedPaths()
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var existing = new HomeworkDailySubmissionModel
        {
            Id = Guid.NewGuid(),
            HomeworkId = homeworkId,
            StudentId = studentId,
            SubDate = UserToday(),
            ImagePaths = new List<string> { $"uploads/staging/{Guid.NewGuid():N}/upload.jpg" },
            Status = SubmissionStatusConstants.Submitted,
        };
        SetupOpenCheckIn(homeworkId, studentId, existing);
        var promoted = PromotedPath(homeworkId, studentId);

        var result = await _service.DailySubmitAsync(
            homeworkId, studentId, UserToday(), new List<string> { promoted }, 0);

        result.ImagePaths.Should().Equal(promoted);
        _mockDailySubRepo.Verify(x => x.UpdateAsync(existing), Times.Once);
    }

    [Fact]
    public async Task DailySubmitAsync_PromotedPathInDifferentCase_IsAccepted()
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        SetupOpenCheckIn(homeworkId, studentId);
        var path = PromotedPath(homeworkId, studentId).ToUpperInvariant().Replace("UPLOADS/HOMEWORK/", "uploads/homework/");

        var result = await _service.DailySubmitAsync(
            homeworkId, studentId, UserToday(), new List<string> { path }, 0);

        result.ImagePaths.Should().Equal(path);
    }

    #endregion

    #region GetCalendarAsync

    [Fact]
    public async Task GetCalendarAsync_ReturnsCorrectDayEntries()
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var startDate = new DateOnly(2026, 7, 1);
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = studentId.ToString(),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = startDate,
            PeriodDays = 3
        };

        var submissions = new List<HomeworkDailySubmissionModel>
        {
            new()
            {
                HomeworkId = homeworkId,
                StudentId = studentId,
                SubDate = new DateOnly(2026, 7, 1),
                Status = SubmissionStatusConstants.Submitted,
                ImagePaths = new List<string> { "a.jpg", "b.jpg" }
            }
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDailySubRepo.Setup(x => x.GetByHomeworkAndStudentAsync(homeworkId, studentId))
            .ReturnsAsync(submissions);

        var result = await _service.GetCalendarAsync(homeworkId, studentId);

        result.RequiredDays.Should().Be(3);
        result.WindowStart.Should().Be(startDate);
        result.WindowEnd.Should().Be(new DateOnly(2026, 7, 3));
        result.Submissions.Should().HaveCount(3);

        result.Submissions[0].Date.Should().Be(new DateOnly(2026, 7, 1));
        result.Submissions[0].Status.Should().Be(SubmissionStatusConstants.Submitted);
        result.Submissions[0].ImageCount.Should().Be(2);
        // Submitted days carry their images so the student can review a finished check-in.
        result.Submissions[0].ImagePaths.Should().Equal("a.jpg", "b.jpg");

        result.Submissions[1].Date.Should().Be(new DateOnly(2026, 7, 2));
        result.Submissions[1].Status.Should().Be(SubmissionStatusConstants.Absent);
        result.Submissions[1].ImagePaths.Should().BeEmpty();

        result.Submissions[2].Date.Should().Be(new DateOnly(2026, 7, 3));
        result.Submissions[2].Status.Should().Be(SubmissionStatusConstants.Absent);
        result.Submissions[2].ImagePaths.Should().BeEmpty();
    }

    [Fact]
    public async Task GetCalendarAsync_DoesNotAliasRepositoryImagePaths()
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var startDate = new DateOnly(2026, 7, 1);
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = studentId.ToString(),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = startDate,
            PeriodDays = 1
        };

        var storedPaths = new List<string> { "a.jpg" };
        var submissions = new List<HomeworkDailySubmissionModel>
        {
            new()
            {
                HomeworkId = homeworkId,
                StudentId = studentId,
                SubDate = startDate,
                Status = SubmissionStatusConstants.Submitted,
                ImagePaths = storedPaths
            }
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDailySubRepo.Setup(x => x.GetByHomeworkAndStudentAsync(homeworkId, studentId))
            .ReturnsAsync(submissions);

        var result = await _service.GetCalendarAsync(homeworkId, studentId);
        result.Submissions[0].ImagePaths.Add("injected.jpg");

        storedPaths.Should().Equal("a.jpg");
    }

    [Fact]
    public async Task GetCalendarAsync_NonPeriodicHomework_ThrowsValidation()
    {
        var homeworkId = Guid.NewGuid();
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            HomeworkType = HomeworkTypeConstants.Normal
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);

        var act = () => _service.GetCalendarAsync(homeworkId, Guid.NewGuid());

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .WithMessage("*not PeriodicCheckIn*");
    }

    #endregion

    #region GetStudentsProgressAsync

    [Fact]
    public async Task GetStudentsProgressAsync_CalculatesProgressCorrectly()
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var teacherId = Guid.NewGuid();
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = studentId.ToString(),
            TeacherId = teacherId,
            Title = "10-day vocab",
            StartDate = new DateOnly(2026, 7, 1),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            PeriodDays = 10,
            Status = 1
        };

        var submissions = new List<HomeworkDailySubmissionModel>
        {
            new() { HomeworkId = homeworkId, StudentId = studentId, SubDate = new DateOnly(2026, 7, 1), Status = SubmissionStatusConstants.Submitted, SubmittedAt = DateTimeOffset.UtcNow },
            new() { HomeworkId = homeworkId, StudentId = studentId, SubDate = new DateOnly(2026, 7, 2), Status = SubmissionStatusConstants.Submitted, SubmittedAt = DateTimeOffset.UtcNow },
            new() { HomeworkId = homeworkId, StudentId = studentId, SubDate = new DateOnly(2026, 7, 3), Status = SubmissionStatusConstants.Submitted, SubmittedAt = DateTimeOffset.UtcNow }
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockHomeworkRepo.Setup(x => x.GetSiblingsByBatchAsync(homework))
            .ReturnsAsync(new List<HomeworkModel> { homework });
        _mockDailySubRepo.Setup(x => x.GetByHomeworkIdsAsync(It.Is<List<Guid>>(l => l.Contains(homeworkId))))
            .ReturnsAsync(submissions);

        var result = await _service.GetStudentsProgressAsync(homeworkId, teacherId);

        result.Should().HaveCount(1);
        result[0].StudentId.Should().Be(studentId.ToString());
        result[0].ActualDays.Should().Be(3);
        result[0].RequiredDays.Should().Be(10);
        result[0].CompletionRate.Should().BeApproximately(0.3, 0.01);
        result[0].LastSubmittedOn.Should().Be(new DateOnly(2026, 7, 3));
    }

    [Fact]
    public async Task GetStudentsProgressAsync_MultipleStudentsInBatch_ReturnsAllStudents()
    {
        var teacherId = Guid.NewGuid();
        var student1Id = Guid.NewGuid();
        var student2Id = Guid.NewGuid();
        var homework1Id = Guid.NewGuid();
        var homework2Id = Guid.NewGuid();

        var homework1 = new HomeworkModel
        {
            Id = homework1Id,
            StudentId = student1Id.ToString(),
            TeacherId = teacherId,
            Title = "10-day vocab",
            StartDate = new DateOnly(2026, 7, 1),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            PeriodDays = 10,
            Status = 1
        };
        var homework2 = new HomeworkModel
        {
            Id = homework2Id,
            StudentId = student2Id.ToString(),
            TeacherId = teacherId,
            Title = "10-day vocab",
            StartDate = new DateOnly(2026, 7, 1),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            PeriodDays = 10,
            Status = 1
        };

        var siblings = new List<HomeworkModel> { homework1, homework2 };

        var submissions = new List<HomeworkDailySubmissionModel>
        {
            new() { HomeworkId = homework1Id, StudentId = student1Id, SubDate = new DateOnly(2026, 7, 1), Status = SubmissionStatusConstants.Submitted },
            new() { HomeworkId = homework1Id, StudentId = student1Id, SubDate = new DateOnly(2026, 7, 2), Status = SubmissionStatusConstants.Submitted },
            new() { HomeworkId = homework2Id, StudentId = student2Id, SubDate = new DateOnly(2026, 7, 1), Status = SubmissionStatusConstants.Submitted },
            new() { HomeworkId = homework2Id, StudentId = student2Id, SubDate = new DateOnly(2026, 7, 2), Status = SubmissionStatusConstants.Submitted },
            new() { HomeworkId = homework2Id, StudentId = student2Id, SubDate = new DateOnly(2026, 7, 3), Status = SubmissionStatusConstants.Submitted }
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homework1Id)).ReturnsAsync(homework1);
        _mockHomeworkRepo.Setup(x => x.GetSiblingsByBatchAsync(homework1)).ReturnsAsync(siblings);
        _mockDailySubRepo.Setup(x => x.GetByHomeworkIdsAsync(It.Is<List<Guid>>(l => l.Contains(homework1Id) && l.Contains(homework2Id))))
            .ReturnsAsync(submissions);

        var result = await _service.GetStudentsProgressAsync(homework1Id, teacherId);

        result.Should().HaveCount(2);
        result.Should().Contain(p => p.StudentId == student1Id.ToString() && p.ActualDays == 2);
        result.Should().Contain(p => p.StudentId == student2Id.ToString() && p.ActualDays == 3);
        result.Single(p => p.StudentId == student1Id.ToString()).CompletionRate.Should().BeApproximately(0.2, 0.01);
        result.Single(p => p.StudentId == student2Id.ToString()).CompletionRate.Should().BeApproximately(0.3, 0.01);
    }

    [Fact]
    public async Task GetStudentsProgressAsync_NoSubmissions_ReturnsStudentWithZeroProgress()
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var teacherId = Guid.NewGuid();
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = studentId.ToString(),
            TeacherId = teacherId,
            Title = "Solo task",
            StartDate = new DateOnly(2026, 7, 1),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            PeriodDays = 5,
            Status = 1
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockHomeworkRepo.Setup(x => x.GetSiblingsByBatchAsync(homework))
            .ReturnsAsync(new List<HomeworkModel> { homework });
        _mockDailySubRepo.Setup(x => x.GetByHomeworkIdsAsync(It.IsAny<List<Guid>>()))
            .ReturnsAsync(new List<HomeworkDailySubmissionModel>());

        var result = await _service.GetStudentsProgressAsync(homeworkId, teacherId);

        result.Should().ContainSingle();
        result[0].StudentId.Should().Be(studentId.ToString());
        result[0].ActualDays.Should().Be(0);
        result[0].CompletionRate.Should().Be(0);
    }

    [Fact]
    public async Task GetStudentsProgressAsync_DuplicateHomeworkRows_ReturnsDistinctStudentAndDate()
    {
        var teacherId = Guid.NewGuid();
        var batchId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var firstHomeworkId = Guid.NewGuid();
        var duplicateHomeworkId = Guid.NewGuid();
        var firstHomework = new HomeworkModel
        {
            Id = firstHomeworkId,
            StudentId = studentId.ToString(),
            TeacherId = teacherId,
            BatchId = batchId,
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            PeriodDays = 1,
        };
        var duplicateHomework = new HomeworkModel
        {
            Id = duplicateHomeworkId,
            StudentId = studentId.ToString().ToUpperInvariant(),
            TeacherId = teacherId,
            BatchId = batchId,
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            PeriodDays = 1,
        };
        var subDate = new DateOnly(2026, 7, 1);
        var submissions = new List<HomeworkDailySubmissionModel>
        {
            new()
            {
                HomeworkId = firstHomeworkId,
                StudentId = studentId,
                SubDate = subDate,
                Status = SubmissionStatusConstants.Submitted,
                SubmittedAt = DateTimeOffset.UtcNow,
            },
            new()
            {
                HomeworkId = duplicateHomeworkId,
                StudentId = studentId,
                SubDate = subDate,
                Status = SubmissionStatusConstants.Submitted,
                SubmittedAt = DateTimeOffset.UtcNow,
            },
        };
        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(firstHomeworkId))
            .ReturnsAsync(firstHomework);
        _mockHomeworkRepo.Setup(repository => repository.GetSiblingsByBatchAsync(firstHomework))
            .ReturnsAsync(new List<HomeworkModel> { firstHomework, duplicateHomework });
        _mockDailySubRepo.Setup(repository => repository.GetByHomeworkIdsAsync(
                It.Is<List<Guid>>(ids => ids.Contains(firstHomeworkId) && ids.Contains(duplicateHomeworkId))))
            .ReturnsAsync(submissions);

        var result = await _service.GetStudentsProgressAsync(firstHomeworkId, teacherId);

        result.Should().ContainSingle();
        result[0].StudentId.Should().Be(studentId.ToString());
        result[0].ActualDays.Should().Be(1);
        result[0].CompletionRate.Should().Be(1);
    }

    [Fact]
    public async Task GetStudentProgressAsync_ReturnsRequestedStudentRegardlessOfTaskCreator()
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = studentId.ToString(),
            TeacherId = Guid.NewGuid(),
            BatchId = Guid.NewGuid(),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            PeriodDays = 4,
        };
        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(homeworkId))
            .ReturnsAsync(homework);
        _mockHomeworkRepo.Setup(repository => repository.GetSiblingsByBatchAsync(homework))
            .ReturnsAsync(new List<HomeworkModel> { homework });
        _mockDailySubRepo.Setup(repository =>
                repository.GetByHomeworkAndStudentAsync(homeworkId, studentId))
            .ReturnsAsync(new List<HomeworkDailySubmissionModel>
            {
                new()
                {
                    HomeworkId = homeworkId,
                    StudentId = studentId,
                    SubDate = new DateOnly(2026, 8, 10),
                    Status = SubmissionStatusConstants.Submitted,
                    SubmittedAt = DateTimeOffset.UtcNow,
                },
            });

        var result = await _service.GetStudentProgressAsync(homeworkId, studentId);

        result.Should().ContainSingle();
        result[0].StudentId.Should().Be(studentId.ToString());
        result[0].ActualDays.Should().Be(1);
        result[0].CompletionRate.Should().Be(0.25);
    }

    #endregion

    #region GetCalendarAsync ownership

    [Fact]
    public async Task GetCalendarAsync_StudentNotOwner_ThrowsNotOwner()
    {
        var homeworkId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var otherStudentId = Guid.NewGuid();
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = ownerId.ToString(),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = new DateOnly(2026, 7, 1),
            PeriodDays = 3
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);

        var act = () => _service.GetCalendarAsync(homeworkId, otherStudentId);

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .Where(ex => ex.ErrorCode == "HOMEWORK_NOT_OWNER");
    }

    [Fact]
    public async Task GetCalendarAsync_UppercaseStoredGuid_AllowsOwner()
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var startDate = new DateOnly(2026, 7, 1);
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = studentId.ToString().ToUpperInvariant(),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = startDate,
            PeriodDays = 1,
        };
        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDailySubRepo
            .Setup(repository => repository.GetByHomeworkAndStudentAsync(homeworkId, studentId))
            .ReturnsAsync(new List<HomeworkDailySubmissionModel>());

        var result = await _service.GetCalendarAsync(homeworkId, studentId);

        result.WindowStart.Should().Be(startDate);
        result.Submissions.Should().ContainSingle();
    }

    #endregion

    #region GetStudentsProgressAsync authorization

    [Fact]
    public async Task GetStudentsProgressAsync_TaskCreatorDoesNotRestrictAccess()
    {
        var homeworkId = Guid.NewGuid();
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = Guid.NewGuid().ToString(),
            TeacherId = Guid.NewGuid(),
            Title = "Task",
            StartDate = new DateOnly(2026, 7, 1),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            PeriodDays = 5
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockHomeworkRepo.Setup(x => x.GetSiblingsByBatchAsync(homework))
            .ReturnsAsync(new List<HomeworkModel> { homework });
        _mockDailySubRepo.Setup(x => x.GetByHomeworkIdsAsync(It.IsAny<List<Guid>>()))
            .ReturnsAsync(new List<HomeworkDailySubmissionModel>());

        var result = await _service.GetStudentsProgressAsync(homeworkId, Guid.NewGuid());

        result.Should().ContainSingle().Which.StudentId.Should().Be(homework.StudentId);
    }

    #endregion

    #region GetStudentCalendarForTeacherAsync

    /// <summary>
    /// Builds a two-student batch where <paramref name="representative"/> is the row the teacher
    /// task list hands out and the second row belongs to <paramref name="otherStudentId"/>.
    /// </summary>
    private (HomeworkModel Representative, HomeworkModel Other) ArrangeBatch(
        Guid teacherId, Guid representativeStudentId, Guid otherStudentId, DateOnly startDate, int periodDays)
    {
        var batchId = Guid.NewGuid();
        var representative = new HomeworkModel
        {
            Id = Guid.NewGuid(),
            StudentId = representativeStudentId.ToString(),
            TeacherId = teacherId,
            BatchId = batchId,
            Title = "10-day vocab",
            StartDate = startDate,
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            PeriodDays = periodDays,
        };
        var other = new HomeworkModel
        {
            Id = Guid.NewGuid(),
            StudentId = otherStudentId.ToString(),
            TeacherId = teacherId,
            BatchId = batchId,
            Title = "10-day vocab",
            StartDate = startDate,
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            PeriodDays = periodDays,
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(representative.Id)).ReturnsAsync(representative);
        _mockHomeworkRepo.Setup(x => x.GetSiblingsByBatchAsync(representative))
            .ReturnsAsync(new List<HomeworkModel> { representative, other });

        return (representative, other);
    }

    [Fact]
    public async Task GetStudentCalendarForTeacherAsync_ResolvesRequestedStudentRowInBatch()
    {
        var teacherId = Guid.NewGuid();
        var representativeStudentId = Guid.NewGuid();
        var targetStudentId = Guid.NewGuid();
        var startDate = new DateOnly(2026, 7, 1);

        var (representative, target) = ArrangeBatch(
            teacherId, representativeStudentId, targetStudentId, startDate, 3);

        _mockDailySubRepo.Setup(x => x.GetByHomeworkAndStudentAsync(target.Id, targetStudentId))
            .ReturnsAsync(new List<HomeworkDailySubmissionModel>
            {
                new()
                {
                    HomeworkId = target.Id,
                    StudentId = targetStudentId,
                    SubDate = startDate,
                    Status = SubmissionStatusConstants.Submitted,
                    ImagePaths = new List<string> { "uploads/a.jpg", "uploads/b.jpg" },
                },
            });

        var result = await _service.GetStudentCalendarForTeacherAsync(
            representative.Id, targetStudentId);

        result.RequiredDays.Should().Be(3);
        result.WindowStart.Should().Be(startDate);
        result.Submissions.Should().HaveCount(3);
        // The teacher must receive the requested student's images, not the representative row's.
        result.Submissions[0].Status.Should().Be(SubmissionStatusConstants.Submitted);
        result.Submissions[0].ImageCount.Should().Be(2);
        result.Submissions[0].ImagePaths.Should().Equal("uploads/a.jpg", "uploads/b.jpg");
        result.Submissions[1].Status.Should().Be(SubmissionStatusConstants.Absent);
        result.Submissions[1].ImagePaths.Should().BeEmpty();

        // The representative row belongs to another student and must never be read for this request.
        _mockDailySubRepo.Verify(
            x => x.GetByHomeworkAndStudentAsync(representative.Id, It.IsAny<Guid>()),
            Times.Never);
    }

    [Fact]
    public async Task GetStudentCalendarForTeacherAsync_UppercaseStoredGuid_ResolvesStudentRow()
    {
        var teacherId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var startDate = new DateOnly(2026, 7, 1);
        var homework = new HomeworkModel
        {
            Id = Guid.NewGuid(),
            StudentId = studentId.ToString().ToUpperInvariant(),
            TeacherId = teacherId,
            BatchId = Guid.NewGuid(),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = startDate,
            PeriodDays = 1,
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homework.Id)).ReturnsAsync(homework);
        _mockHomeworkRepo.Setup(x => x.GetSiblingsByBatchAsync(homework))
            .ReturnsAsync(new List<HomeworkModel> { homework });
        _mockDailySubRepo.Setup(x => x.GetByHomeworkAndStudentAsync(homework.Id, studentId))
            .ReturnsAsync(new List<HomeworkDailySubmissionModel>());

        var result = await _service.GetStudentCalendarForTeacherAsync(homework.Id, studentId);

        result.WindowStart.Should().Be(startDate);
        result.Submissions.Should().ContainSingle();
    }

    [Fact]
    public async Task GetStudentCalendarForTeacherAsync_DoesNotAliasRepositoryImagePaths()
    {
        var teacherId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var startDate = new DateOnly(2026, 7, 1);
        var homework = new HomeworkModel
        {
            Id = Guid.NewGuid(),
            StudentId = studentId.ToString(),
            TeacherId = teacherId,
            BatchId = Guid.NewGuid(),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = startDate,
            PeriodDays = 1,
        };
        var storedPaths = new List<string> { "uploads/a.jpg" };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homework.Id)).ReturnsAsync(homework);
        _mockHomeworkRepo.Setup(x => x.GetSiblingsByBatchAsync(homework))
            .ReturnsAsync(new List<HomeworkModel> { homework });
        _mockDailySubRepo.Setup(x => x.GetByHomeworkAndStudentAsync(homework.Id, studentId))
            .ReturnsAsync(new List<HomeworkDailySubmissionModel>
            {
                new()
                {
                    HomeworkId = homework.Id,
                    StudentId = studentId,
                    SubDate = startDate,
                    Status = SubmissionStatusConstants.Submitted,
                    ImagePaths = storedPaths,
                },
            });

        var result = await _service.GetStudentCalendarForTeacherAsync(homework.Id, studentId);
        result.Submissions[0].ImagePaths.Add("injected.jpg");

        storedPaths.Should().Equal("uploads/a.jpg");
    }

    [Fact]
    public async Task GetStudentCalendarForTeacherAsync_TaskCreatorDoesNotRestrictReadAccess()
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = studentId.ToString(),
            TeacherId = Guid.NewGuid(),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = new DateOnly(2026, 7, 1),
            PeriodDays = 3,
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockHomeworkRepo.Setup(x => x.GetSiblingsByBatchAsync(homework))
            .ReturnsAsync(new List<HomeworkModel> { homework });
        _mockDailySubRepo.Setup(x => x.GetByHomeworkAndStudentAsync(homeworkId, studentId))
            .ReturnsAsync(new List<HomeworkDailySubmissionModel>());

        var result = await _service.GetStudentCalendarForTeacherAsync(homeworkId, studentId);

        result.RequiredDays.Should().Be(3);
    }

    [Fact]
    public async Task GetStudentCalendarForTeacherAsync_StudentNotInBatch_ThrowsNotFound()
    {
        var teacherId = Guid.NewGuid();
        var (representative, _) = ArrangeBatch(
            teacherId, Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 7, 1), 3);

        var act = () => _service.GetStudentCalendarForTeacherAsync(
            representative.Id, Guid.NewGuid());

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .Where(ex => ex.ErrorCode == "HOMEWORK_NOT_FOUND");
        _mockDailySubRepo.Verify(
            x => x.GetByHomeworkAndStudentAsync(It.IsAny<Guid>(), It.IsAny<Guid>()),
            Times.Never);
    }

    [Fact]
    public async Task GetStudentCalendarForTeacherAsync_UsesRequestedStudentRowRegardlessOfCreator()
    {
        // Legacy rows have no BatchId and are grouped by task configuration, so a grouping
        // collision must not let one teacher read another teacher's student rows.
        var teacherId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var representative = new HomeworkModel
        {
            Id = Guid.NewGuid(),
            StudentId = Guid.NewGuid().ToString(),
            TeacherId = teacherId,
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = new DateOnly(2026, 7, 1),
            PeriodDays = 3,
        };
        var foreignSibling = new HomeworkModel
        {
            Id = Guid.NewGuid(),
            StudentId = studentId.ToString(),
            TeacherId = Guid.NewGuid(),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = new DateOnly(2026, 7, 1),
            PeriodDays = 3,
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(representative.Id)).ReturnsAsync(representative);
        _mockHomeworkRepo.Setup(x => x.GetSiblingsByBatchAsync(representative))
            .ReturnsAsync(new List<HomeworkModel> { representative, foreignSibling });
        _mockDailySubRepo.Setup(x => x.GetByHomeworkAndStudentAsync(foreignSibling.Id, studentId))
            .ReturnsAsync(new List<HomeworkDailySubmissionModel>());

        var result = await _service.GetStudentCalendarForTeacherAsync(representative.Id, studentId);

        result.RequiredDays.Should().Be(3);
    }

    [Fact]
    public async Task GetStudentCalendarForTeacherAsync_NonPeriodicHomework_ThrowsNotPeriodic()
    {
        var homeworkId = Guid.NewGuid();
        var teacherId = Guid.NewGuid();
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            TeacherId = teacherId,
            HomeworkType = HomeworkTypeConstants.Normal,
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);

        var act = () => _service.GetStudentCalendarForTeacherAsync(homeworkId, Guid.NewGuid());

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .Where(ex => ex.ErrorCode == "HOMEWORK_NOT_PERIODIC");
    }

    [Fact]
    public async Task GetStudentCalendarForTeacherAsync_HomeworkMissing_ThrowsNotFound()
    {
        var homeworkId = Guid.NewGuid();
        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync((HomeworkModel?)null);

        var act = () => _service.GetStudentCalendarForTeacherAsync(
            homeworkId, Guid.NewGuid());

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .Where(ex => ex.ErrorCode == "HOMEWORK_NOT_FOUND");
    }

    #endregion

    #region GetTeacherPeriodicTasksAsync

    [Fact]
    public async Task GetTeacherPeriodicTasksAsync_ReturnsOnlyCurrentTeacherTasks()
    {
        var teacherId = Guid.NewGuid();
        var summaries = new List<PeriodicBatchSummaryModel>
        {
            new() { RepresentativeHomeworkId = Guid.NewGuid(), Title = "Batch1", StudentCount = 3 },
            new() { RepresentativeHomeworkId = Guid.NewGuid(), Title = "Batch2", StudentCount = 5 },
        };
        _mockHomeworkRepo.Setup(x => x.GetPeriodicBatchesByTeacherAsync(teacherId, 0, 1, 20))
            .ReturnsAsync((summaries, 2));

        var (items, total) = await _service.GetTeacherPeriodicTasksAsync(teacherId, 0, 1, 20);

        items.Should().HaveCount(2);
        items.Should().BeEquivalentTo(summaries);
        total.Should().Be(2);
    }

    [Fact]
    public async Task GetTeacherPeriodicTasksAsync_InvalidPage_NormalizesToPage1()
    {
        var teacherId = Guid.NewGuid();
        _mockHomeworkRepo.Setup(x => x.GetPeriodicBatchesByTeacherAsync(teacherId, 0, 1, 20))
            .ReturnsAsync((new List<PeriodicBatchSummaryModel>(), 0));

        var (items, _) = await _service.GetTeacherPeriodicTasksAsync(teacherId, 0, -1, 20);

        items.Should().BeEmpty();
    }

    #endregion

    #region CreatePeriodicTaskAsync — batch id assignment

    [Fact]
    public async Task CreatePeriodicTaskAsync_SeparateAssignmentsKeepDistinctBatchIds()
    {
        var teacherId = Guid.NewGuid();
        var capturedBatchIds = new List<Guid?>();
        _mockHomeworkRepo.Setup(x => x.AddAsync(It.IsAny<HomeworkModel>()))
            .Callback<HomeworkModel>(m => capturedBatchIds.Add(m.BatchId))
            .Returns(Task.CompletedTask);

        var first = await _service.CreatePeriodicTaskAsync(
            new List<string> { "s1" }, teacherId, 1, "Daily", 10, new DateOnly(2026, 7, 1));
        var second = await _service.CreatePeriodicTaskAsync(
            new List<string> { "s2" }, teacherId, 1, "Daily", 10, new DateOnly(2026, 7, 1));

        first.Should().ContainSingle();
        second.Should().ContainSingle();
        capturedBatchIds.Should().HaveCount(2).And.OnlyHaveUniqueItems();
        capturedBatchIds.Should().OnlyContain(id => id.HasValue && id.Value != Guid.Empty);
    }

    #endregion

    #region GetStudentsProgressAsync — batch-based sibling lookup

    [Fact]
    public async Task GetStudentsProgressAsync_UsesBatchId_NotOtherTasks()
    {
        var teacherId = Guid.NewGuid();
        var batchId = Guid.NewGuid();
        var student1Id = Guid.NewGuid();
        var student2Id = Guid.NewGuid();
        var homework1Id = Guid.NewGuid();
        var homework2Id = Guid.NewGuid();

        var homework1 = new HomeworkModel
        {
            Id = homework1Id,
            StudentId = student1Id.ToString(),
            TeacherId = teacherId,
            BatchId = batchId,
            Title = "10-day vocab",
            StartDate = new DateOnly(2026, 7, 1),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            PeriodDays = 10,
            Status = 1,
        };
        var homework2 = new HomeworkModel
        {
            Id = homework2Id,
            StudentId = student2Id.ToString(),
            TeacherId = teacherId,
            BatchId = batchId,
            Title = "10-day vocab",
            StartDate = new DateOnly(2026, 7, 1),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            PeriodDays = 10,
            Status = 1,
        };

        var siblings = new List<HomeworkModel> { homework1, homework2 };

        var submissions = new List<HomeworkDailySubmissionModel>
        {
            new() { HomeworkId = homework1Id, StudentId = student1Id, SubDate = new DateOnly(2026, 7, 1), Status = SubmissionStatusConstants.Submitted },
            new() { HomeworkId = homework2Id, StudentId = student2Id, SubDate = new DateOnly(2026, 7, 1), Status = SubmissionStatusConstants.Submitted },
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homework1Id)).ReturnsAsync(homework1);
        _mockHomeworkRepo.Setup(x => x.GetSiblingsByBatchAsync(homework1)).ReturnsAsync(siblings);
        _mockDailySubRepo.Setup(x => x.GetByHomeworkIdsAsync(It.Is<List<Guid>>(l => l.Contains(homework1Id) && l.Contains(homework2Id))))
            .ReturnsAsync(submissions);

        var result = await _service.GetStudentsProgressAsync(homework1Id, teacherId);

        result.Should().HaveCount(2);
        result.Should().Contain(p => p.StudentId == student1Id.ToString() && p.ActualDays == 1);
        result.Should().Contain(p => p.StudentId == student2Id.ToString() && p.ActualDays == 1);
    }

    #endregion
}
