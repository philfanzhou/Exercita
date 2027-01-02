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
        _mockDailySubRepo.Setup(repo => repo.GetByHomeworkAndStudentAsync(It.IsAny<Guid>(), It.IsAny<Guid>(),
            It.IsAny<CancellationToken>())).ReturnsAsync([]);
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
            .Callback<HomeworkModel, CancellationToken>((model, _) => created.Add(model))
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
            .Callback<HomeworkModel, CancellationToken>((model, _) => created.Add(model))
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
            .Callback<HomeworkModel, CancellationToken>((model, _) => created.Add(model))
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DailySubmitAsync_OnlyReorderingChangesTheSamePhotosAsync(bool reorder)
    {
        var id = Guid.NewGuid();
        var student = Guid.NewGuid();
        var today = UserToday();
        var first = PromotedPath(id, student);
        var second = PromotedPath(id, student);
        var original = DateTimeOffset.UtcNow.AddMinutes(-5);
        var existing = new HomeworkDailySubmissionModel
        {
            HomeworkId = id, StudentId = student, SubDate = today, ImagePaths = [first, second],
            Status = SubmissionStatusConstants.Submitted, SubmittedAt = original
        };
        SetupOpenCheckIn(id, student, existing);
        List<string> images = reorder ? [second, first] : [first, second];

        var result = await _service.DailySubmitAsync(id, student, today, images, 0);

        result.ImagePaths.Should().Equal(images);
        if (reorder) result.SubmittedAt.Should().BeAfter(original);
        else result.SubmittedAt.Should().Be(original);
        _mockDailySubRepo.Verify(x => x.UpdateAsync(existing), reorder ? Times.Once() : Times.Never());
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
    public async Task DailySubmitAsync_LocksTheDayBeforeReadingExistingSubmission()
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
            PeriodDays = 10,
            Status = (int)HomeworkStatus.Pending
        };
        var order = new List<string>();
        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockUow.Setup(x => x.LockDailySubmissionAsync(homeworkId, studentId, today, It.IsAny<CancellationToken>()))
            .Callback<Guid, Guid, DateOnly, CancellationToken>((_, _, _, _) => order.Add("lock"))
            .Returns(Task.CompletedTask);
        _mockDailySubRepo.Setup(x => x.GetAsync(homeworkId, studentId, today, It.IsAny<CancellationToken>()))
            .Callback<Guid, Guid, DateOnly, CancellationToken>((_, _, _, _) => order.Add("read"))
            .ReturnsAsync((HomeworkDailySubmissionModel?)null);

        await _service.DailySubmitAsync(homeworkId, studentId, today,
            new List<string> { PromotedPath(homeworkId, studentId) }, 0);

        order.Should().Equal("lock", "read");
        _mockUow.Verify(x => x.LockDailySubmissionAsync(homeworkId, studentId, today,
            It.IsAny<CancellationToken>()), Times.Once);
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
    public async Task DailySubmitAsync_RetryCommittedRepair_KeepsUnchangedPageAndTime()
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var good = PromotedPath(homeworkId, studentId);
        var replacement = PromotedPath(homeworkId, studentId);
        var original = DateTimeOffset.UtcNow.AddMinutes(-15);
        var existing = new HomeworkDailySubmissionModel
        {
            Id = Guid.NewGuid(), HomeworkId = homeworkId, StudentId = studentId, SubDate = UserToday(),
            ImagePaths = [good, replacement], Status = SubmissionStatusConstants.Submitted, SubmittedAt = original,
        };
        SetupOpenCheckIn(homeworkId, studentId, existing);

        var result = await _service.DailySubmitAsync(homeworkId, studentId, UserToday(), [replacement], 0);

        result.ImagePaths.Should().Equal(good, replacement);
        result.SubmittedAt.Should().Be(original);
        _mockDailySubRepo.Verify(x => x.UpdateAsync(existing), Times.Never);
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
    public async Task GetCalendarAsync_IncludesTheLastDayOfTheCalendar()
    {
        var id = Guid.NewGuid();
        var student = Guid.NewGuid();
        var homework = SetupOpenCheckIn(id, student);
        homework.StartDate = DateOnly.MaxValue.AddDays(-1);
        homework.PeriodDays = 2;
        _mockDailySubRepo.Setup(repo => repo.GetByHomeworkAndStudentAsync(id, student)).ReturnsAsync([]);

        var calendar = await _service.GetCalendarAsync(id, student);

        calendar.Submissions.Select(entry => entry.Date).Should().Equal(DateOnly.MaxValue.AddDays(-1), DateOnly.MaxValue);
    }

    [Fact]
    public async Task CreatePeriodicTaskAsync_RejectsAnUnrepresentableWindowBeforeWriting()
    {
        var create = () => _service.CreatePeriodicTaskAsync(["student"], Guid.NewGuid(), 1, "Practice", 2, DateOnly.MaxValue);

        await create.Should().ThrowAsync<HomeworkValidationException>().Where(e => e.ErrorCode == "HOMEWORK_INVALID_DATE");
        _mockHomeworkRepo.Verify(repo => repo.AddAsync(It.IsAny<HomeworkModel>()), Times.Never);
    }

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

    #region GetStudentProgressAsync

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
        result[0].LastSubmittedOn.Should().Be(new DateOnly(2026, 8, 10));
    }

    [Fact]
    public async Task GetStudentProgressAsync_WithoutSubmissions_HasNoLastSubmissionDate()
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var homework = SetupOpenCheckIn(homeworkId, studentId);
        _mockHomeworkRepo.Setup(repo => repo.GetSiblingsByBatchAsync(homework)).ReturnsAsync([homework]);
        _mockDailySubRepo.Setup(repo => repo.GetByHomeworkAndStudentAsync(homeworkId, studentId)).ReturnsAsync([]);

        var progress = await _service.GetStudentProgressAsync(homeworkId, studentId);

        progress.Should().ContainSingle().Which.LastSubmittedOn.Should().BeNull();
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

    #region CreatePeriodicTaskAsync — batch id assignment

    [Fact]
    public async Task CreatePeriodicTaskAsync_SeparateAssignmentsKeepDistinctBatchIds()
    {
        var teacherId = Guid.NewGuid();
        var capturedBatchIds = new List<Guid?>();
        _mockHomeworkRepo.Setup(x => x.AddAsync(It.IsAny<HomeworkModel>()))
            .Callback<HomeworkModel, CancellationToken>((model, _) => capturedBatchIds.Add(model.BatchId))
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
}
