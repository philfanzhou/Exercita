using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using Exercita.Domain.Models;
using Exercita.Domain.Repositories;
using Exercita.Domain.Services;
using Exercita.Service;
using Xunit;

namespace Exercita.Service.Tests;

/// <summary>
/// Validation and error-code mapping tests for PeriodicCheckInEndpoints.
/// Private endpoint methods are invoked through reflection to verify stable DailySubmit errors.
/// </summary>
public class PeriodicCheckInEndpointsTests
{
    private readonly Mock<IHomeworkRepository> _mockHomeworkRepo;
    private readonly Mock<IHomeworkDetailRepository> _mockDetailRepo;
    private readonly Mock<IHomeworkProcessLogRepository> _mockLogRepo;
    private readonly Mock<IHomeworkDailySubmissionRepository> _mockDailySubRepo;
    private readonly Mock<IUnitOfWork> _mockUow;
    private readonly Mock<ILogger<HomeworkDomainService>> _mockLogger;
    private readonly HomeworkDomainService _domainService;

    public PeriodicCheckInEndpointsTests()
    {
        _mockHomeworkRepo = new Mock<IHomeworkRepository>();
        _mockDetailRepo = new Mock<IHomeworkDetailRepository>();
        _mockLogRepo = new Mock<IHomeworkProcessLogRepository>();
        _mockDailySubRepo = new Mock<IHomeworkDailySubmissionRepository>();
        _mockUow = new Mock<IUnitOfWork>();
        _mockLogger = new Mock<ILogger<HomeworkDomainService>>();

        _domainService = new HomeworkDomainService(
            _mockHomeworkRepo.Object,
            _mockDetailRepo.Object,
            _mockLogRepo.Object,
            _mockDailySubRepo.Object,
            _mockUow.Object,
            _mockLogger.Object);
    }

    private static async Task<IResult> InvokeDailySubmit(DailySubmitRequest req, HomeworkDomainService svc)
    {
        var method = typeof(PeriodicCheckInEndpoints).GetMethod("DailySubmit",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (IResult)await ((Task<IResult>)method.Invoke(null, new object[] { Guid.NewGuid(), req, svc })!)!;
    }

    private static async Task<IResult> InvokeCreatePeriodic(
        CreatePeriodicTaskRequest request,
        HomeworkDomainService service)
    {
        var method = typeof(PeriodicCheckInEndpoints).GetMethod(
            "CreatePeriodicTask",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (IResult)await ((Task<IResult>)method.Invoke(null, new object[] { request, service })!)!;
    }

    private static async Task<IResult> InvokeGetStudentCalendarForTeacher(
        Guid homeworkId,
        Guid studentId,
        HomeworkDomainService service)
    {
        var method = typeof(PeriodicCheckInEndpoints).GetMethod(
            "GetStudentCalendarForTeacher",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (IResult)await ((Task<IResult>)method.Invoke(
            null, new object[] { homeworkId, studentId, service })!)!;
    }

    private static Envelope ExtractEnvelope(IResult result)
    {
        var resultType = result.GetType();
        object? inner = null;

        var valueProperty = resultType.GetProperty("Value") ?? resultType.GetProperty("ResponseValue");
        if (valueProperty != null)
            inner = valueProperty.GetValue(result);

        if (inner == null)
        {
            foreach (var prop in resultType.GetProperties())
            {
                var val = prop.GetValue(result);
                if (val != null && val.GetType().GetProperties().Any(p => p.Name == "success"))
                {
                    inner = val;
                    break;
                }
            }
        }

        if (inner == null)
            throw new InvalidOperationException($"Cannot extract envelope from {resultType.Name}");

        var type = inner.GetType();
        return new Envelope
        {
            Success = (bool?)type.GetProperty("success")?.GetValue(inner),
            ErrorCode = (string?)type.GetProperty("errorCode")?.GetValue(inner),
            Message = (string?)type.GetProperty("message")?.GetValue(inner),
            Data = type.GetProperty("data")?.GetValue(inner),
        };
    }

    private sealed class Envelope
    {
        public bool? Success { get; set; }
        public string? ErrorCode { get; set; }
        public string? Message { get; set; }
        public object? Data { get; set; }
    }

    private static DateOnly Today(int offset = 0)
        => DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromMinutes(offset)).Date);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreatePeriodic_MissingOrEmptyBffTeacherId_ReturnsStableError(bool useEmptyGuid)
    {
        var request = new CreatePeriodicTaskRequest
        {
            StudentIds = new List<string> { Guid.NewGuid().ToString() },
            TeacherId = useEmptyGuid ? Guid.Empty : null,
            Subject = 1,
            PeriodDays = 10,
            StartDate = new DateOnly(2026, 7, 1),
        };

        var result = await InvokeCreatePeriodic(request, _domainService);
        var envelope = ExtractEnvelope(result);

        envelope.Success.Should().BeFalse();
        envelope.ErrorCode.Should().Be("HOMEWORK_TEACHER_ID_REQUIRED");
        _mockHomeworkRepo.Verify(
            repository => repository.AddAsync(It.IsAny<HomeworkModel>()),
            Times.Never);
    }

    [Fact]
    public async Task CreatePeriodic_MultipleStudents_Returns400WithoutWriting()
    {
        var request = new CreatePeriodicTaskRequest
        {
            StudentIds = new List<string> { Guid.NewGuid().ToString(), Guid.NewGuid().ToString() },
            TeacherId = Guid.NewGuid(),
            Subject = 1,
            PeriodDays = 10,
            StartDate = new DateOnly(2026, 7, 1),
        };

        var result = await InvokeCreatePeriodic(request, _domainService);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        ExtractEnvelope(result).ErrorCode.Should().Be("HOMEWORK_SINGLE_STUDENT_REQUIRED");
        _mockHomeworkRepo.Verify(repository => repository.AddAsync(It.IsAny<HomeworkModel>()), Times.Never);
        _mockUow.Verify(unitOfWork => unitOfWork.SaveChangesAsync(), Times.Never);
    }

    [Fact]
    public async Task CreatePeriodic_OneStudent_KeepsExistingResponseShape()
    {
        var request = new CreatePeriodicTaskRequest
        {
            StudentIds = new List<string> { Guid.NewGuid().ToString() },
            TeacherId = Guid.NewGuid(),
            Subject = 1,
            PeriodDays = 10,
            StartDate = new DateOnly(2026, 7, 1),
        };

        var result = await InvokeCreatePeriodic(request, _domainService);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status200OK);
        var value = result.Should().BeAssignableTo<IValueHttpResult>().Which.Value!;
        var ids = (List<string>)value.GetType().GetProperty("homework_ids")!.GetValue(value)!;
        ids.Should().ContainSingle();
        _mockHomeworkRepo.Verify(repository => repository.AddAsync(
            It.Is<HomeworkModel>(homework => homework.StudentId == request.StudentIds[0])), Times.Once);
        _mockUow.Verify(unitOfWork => unitOfWork.SaveChangesAsync(), Times.Once);
    }

    // GetStudentCalendarForTeacher trusts the BFF's managed-student authorization and rejects
    // a missing student identifier before any repository is touched.

    [Fact]
    public async Task GetStudentCalendarForTeacher_EmptyStudentId_Returns_400_HOMEWORK_STUDENT_IDS_REQUIRED()
    {
        var result = await InvokeGetStudentCalendarForTeacher(
            Guid.NewGuid(), Guid.Empty, _domainService);
        var envelope = ExtractEnvelope(result);

        envelope.Success.Should().BeFalse();
        envelope.ErrorCode.Should().Be("HOMEWORK_STUDENT_IDS_REQUIRED");
        _mockHomeworkRepo.Verify(repository => repository.GetByIdAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task GetStudentCalendarForTeacher_DifferentCreatorStillReturnsManagedStudentCalendar()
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
        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockHomeworkRepo.Setup(repository => repository.GetSiblingsByBatchAsync(homework))
            .ReturnsAsync(new List<HomeworkModel> { homework });
        _mockDailySubRepo.Setup(repository => repository.GetByHomeworkAndStudentAsync(homeworkId, studentId))
            .ReturnsAsync(new List<HomeworkDailySubmissionModel>());

        var result = await InvokeGetStudentCalendarForTeacher(
            homeworkId, studentId, _domainService);

        result.GetType().Name.Should().NotContain("BadRequest");
    }

    [Fact]
    public async Task GetStudentCalendarForTeacher_OwningTeacher_ReturnsCalendarWithImagePaths()
    {
        var homeworkId = Guid.NewGuid();
        var teacherId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var startDate = new DateOnly(2026, 7, 1);
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = studentId.ToString(),
            TeacherId = teacherId,
            BatchId = Guid.NewGuid(),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = startDate,
            PeriodDays = 2,
        };

        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockHomeworkRepo.Setup(repository => repository.GetSiblingsByBatchAsync(homework))
            .ReturnsAsync(new List<HomeworkModel> { homework });
        _mockDailySubRepo
            .Setup(repository => repository.GetByHomeworkAndStudentAsync(homeworkId, studentId))
            .ReturnsAsync(new List<HomeworkDailySubmissionModel>
            {
                new()
                {
                    HomeworkId = homeworkId,
                    StudentId = studentId,
                    SubDate = startDate,
                    Status = SubmissionStatusConstants.Submitted,
                    ImagePaths = new List<string> { "uploads/a.jpg" },
                },
            });

        var result = await InvokeGetStudentCalendarForTeacher(
            homeworkId, studentId, _domainService);

        result.GetType().Name.Should().NotContain("BadRequest");
        var value = result.GetType().GetProperty("Value")!.GetValue(result);
        value.Should().BeOfType<CalendarViewModel>();
        var calendar = (CalendarViewModel)value!;
        calendar.RequiredDays.Should().Be(2);
        calendar.Submissions.Should().HaveCount(2);
        calendar.Submissions[0].ImagePaths.Should().Equal("uploads/a.jpg");
    }

    // DailySubmit server-side validation.

    [Fact]
    public async Task DailySubmit_EmptyImageList_Returns_400_HOMEWORK_IMAGE_OR_COMMENT_REQUIRED()
    {
        var req = new DailySubmitRequest
        {
            StudentId = Guid.NewGuid(),
            SubDate = Today(),
            ImagePaths = new List<string>(),
            TimezoneOffsetMinutes = 480,
        };

        var result = await InvokeDailySubmit(req, _domainService);
        var env = ExtractEnvelope(result);

        env.Success.Should().BeFalse();
        env.ErrorCode.Should().Be("HOMEWORK_IMAGE_OR_COMMENT_REQUIRED");
    }

    [Fact]
    public async Task DailySubmit_NullImageList_Returns_400()
    {
        var req = new DailySubmitRequest
        {
            StudentId = Guid.NewGuid(),
            SubDate = Today(),
            ImagePaths = null!,
            TimezoneOffsetMinutes = 480,
        };

        var result = await InvokeDailySubmit(req, _domainService);
        var env = ExtractEnvelope(result);

        env.Success.Should().BeFalse();
        env.ErrorCode.Should().Be("HOMEWORK_IMAGE_OR_COMMENT_REQUIRED");
    }

    [Fact]
    public async Task DailySubmit_MoreThanNineImages_Returns_400_HOMEWORK_INVALID_IMAGE_COUNT()
    {
        var images = new List<string>();
        for (var i = 0; i < 10; i++) images.Add($"img{i}.jpg");

        var req = new DailySubmitRequest
        {
            StudentId = Guid.NewGuid(),
            SubDate = Today(),
            ImagePaths = images,
            TimezoneOffsetMinutes = 480,
        };

        var result = await InvokeDailySubmit(req, _domainService);
        var env = ExtractEnvelope(result);

        env.Success.Should().BeFalse();
        env.ErrorCode.Should().Be("HOMEWORK_INVALID_IMAGE_COUNT");
    }

    [Fact]
    public async Task DailySubmit_TimezoneTooLow_Returns_400_HOMEWORK_INVALID_TIMEZONE()
    {
        // -800 minutes exceeds the -12h (-720 min) lower bound.
        var req = new DailySubmitRequest
        {
            StudentId = Guid.NewGuid(),
            SubDate = Today(),
            ImagePaths = new List<string> { "img.jpg" },
            TimezoneOffsetMinutes = -800,
        };

        var result = await InvokeDailySubmit(req, _domainService);
        var env = ExtractEnvelope(result);

        env.Success.Should().BeFalse();
        env.ErrorCode.Should().Be("HOMEWORK_INVALID_TIMEZONE");
    }

    [Fact]
    public async Task DailySubmit_TimezoneTooHigh_Returns_400_HOMEWORK_INVALID_TIMEZONE()
    {
        // 900 minutes = +15h, exceeds the +14h (840 min) upper bound.
        var req = new DailySubmitRequest
        {
            StudentId = Guid.NewGuid(),
            SubDate = Today(),
            ImagePaths = new List<string> { "img.jpg" },
            TimezoneOffsetMinutes = 900,
        };

        var result = await InvokeDailySubmit(req, _domainService);
        var env = ExtractEnvelope(result);

        env.Success.Should().BeFalse();
        env.ErrorCode.Should().Be("HOMEWORK_INVALID_TIMEZONE");
    }

    [Fact]
    public async Task DailySubmit_ValidBoundaryTimezone_Accepted()
    {
        // Valid boundary: UTC+14 (840) — should pass input validation and reach domain service.
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var today = Today(840);
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = studentId.ToString(),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = today,
            PeriodDays = 10,
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDailySubRepo.Setup(x => x.GetAsync(homeworkId, studentId, today))
            .ReturnsAsync((HomeworkDailySubmissionModel?)null);

        var req = new DailySubmitRequest
        {
            StudentId = studentId,
            SubDate = today,
            ImagePaths = new List<string> { $"uploads/homework/{homeworkId:D}/{studentId:D}/{Guid.NewGuid():N}.jpg" },
            TimezoneOffsetMinutes = 840,
        };

        var method = typeof(PeriodicCheckInEndpoints).GetMethod("DailySubmit",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var result = (IResult)await ((Task<IResult>)method.Invoke(null, new object[] { homeworkId, req, _domainService })!)!;

        // Should succeed (200) — passes input validation and domain processing.
        result.GetType().Name.Should().NotContain("BadRequest");
    }

    [Theory]
    [InlineData("staging")]
    [InlineData("foreign")]
    public async Task DailySubmit_PathOutsidePromotedLayout_Returns400_HOMEWORK_INVALID_IMAGE_PATH(string kind)
    {
        var homeworkId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var today = Today(480);
        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(new HomeworkModel
        {
            Id = homeworkId,
            StudentId = studentId.ToString(),
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            StartDate = today,
            PeriodDays = 10,
        });
        var path = kind == "staging"
            ? $"uploads/staging/{Guid.NewGuid():N}/upload.jpg"
            : $"uploads/homework/{Guid.NewGuid():D}/{Guid.NewGuid():D}/{Guid.NewGuid():N}.jpg";
        var req = new DailySubmitRequest
        {
            StudentId = studentId,
            SubDate = today,
            ImagePaths = new List<string> { path },
            TimezoneOffsetMinutes = 480,
        };

        var method = typeof(PeriodicCheckInEndpoints).GetMethod("DailySubmit",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var result = (IResult)await ((Task<IResult>)method.Invoke(null, new object[] { homeworkId, req, _domainService })!)!;

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        ExtractEnvelope(result).ErrorCode.Should().Be("HOMEWORK_INVALID_IMAGE_PATH");
        _mockDailySubRepo.Verify(x => x.AddAsync(It.IsAny<HomeworkDailySubmissionModel>()), Times.Never);
        _mockDailySubRepo.Verify(x => x.UpdateAsync(It.IsAny<HomeworkDailySubmissionModel>()), Times.Never);
    }
}
