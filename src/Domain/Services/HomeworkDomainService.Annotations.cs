using System.Text.Json;
using Exercita.Domain.Models;

namespace Exercita.Domain.Services;

public partial class HomeworkDomainService
{
    public async Task<List<HomeworkAnnotationModel>> GetAnnotationsAsync(Guid homeworkId)
    {
        if (_annotationRepository == null) return new List<HomeworkAnnotationModel>();
        return await _annotationRepository.GetByHomeworkIdAsync(homeworkId);
    }

    public async Task<HomeworkAnnotationModel> SaveAnnotationAsync(
        Guid homeworkId,
        string sourceImagePath,
        string documentJson,
        Guid teacherId,
        Guid? baseEditToken)
    {
        var repository = _annotationRepository
            ?? throw new InvalidOperationException("Annotation repository is not configured");
        var homework = await _homework.GetByIdAsync(homeworkId)
            ?? throw new HomeworkValidationException("HOMEWORK_NOT_FOUND", "作业不存在");
        if (teacherId == Guid.Empty)
            throw new HomeworkValidationException("HOMEWORK_FORBIDDEN", "无法识别批改教师");
        if (homework.HomeworkType != HomeworkTypeConstants.Normal)
            throw new HomeworkValidationException("HOMEWORK_NOT_NORMAL", "作业类型不是一次性作业");
        if (homework.Status is not ((int)HomeworkStatus.Submitted) and not ((int)HomeworkStatus.Reviewed))
            throw new HomeworkValidationException("HOMEWORK_INVALID_STATUS", "只有已提交作业可以添加批注");

        var detail = await _details.GetByHomeworkIdAsync(homeworkId)
            ?? throw new HomeworkValidationException("HOMEWORK_DETAIL_NOT_FOUND", "作业详情不存在");
        var normalizedSource = sourceImagePath.Trim();
        if (!detail.ImagePaths.Contains(normalizedSource, StringComparer.Ordinal))
            throw new HomeworkValidationException("HOMEWORK_INVALID_IMAGE_PATH", "批注原图不属于该作业");
        ValidateDocument(documentJson);

        var annotation = await repository.GetByHomeworkAndSourceAsync(homeworkId, normalizedSource);
        var now = DateTimeOffset.UtcNow;
        if (annotation == null)
        {
            if (baseEditToken.HasValue)
                throw new HomeworkValidationException("HOMEWORK_ANNOTATION_CONFLICT", "批注数据已经变化，请刷新后重试");
            annotation = new HomeworkAnnotationModel
            {
                Id = Guid.NewGuid(),
                HomeworkId = homeworkId,
                SourceImagePath = normalizedSource,
                DocumentJson = documentJson,
                EditToken = Guid.NewGuid(),
                UpdatedBy = teacherId,
                CreatedAt = now,
                UpdatedAt = now
            };
            await repository.AddAsync(annotation);
            await _unitOfWork.SaveChangesAsync();
            return annotation;
        }

        if (!baseEditToken.HasValue || annotation.EditToken != baseEditToken.Value)
        {
            throw new HomeworkValidationException("HOMEWORK_ANNOTATION_CONFLICT", "批注数据已经变化，请刷新后重试");
        }

        var expectedEditToken = annotation.EditToken;
        annotation.DocumentJson = documentJson;
        annotation.EditToken = Guid.NewGuid();
        annotation.UpdatedBy = teacherId;
        annotation.UpdatedAt = now;
        if (!await repository.TryUpdateAsync(annotation, expectedEditToken))
            throw new HomeworkValidationException("HOMEWORK_ANNOTATION_CONFLICT", "批注数据已经变化，请刷新后重试");
        return annotation;
    }

    private static void ValidateDocument(string documentJson)
    {
        if (string.IsNullOrWhiteSpace(documentJson) || documentJson.Length > 1_000_000)
            throw new HomeworkValidationException("HOMEWORK_INVALID_ANNOTATION", "批注数据为空或过大");
        try
        {
            using var document = JsonDocument.Parse(documentJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("marks", out var marks)
                || marks.ValueKind != JsonValueKind.Array
                || marks.GetArrayLength() > 2000)
                throw new HomeworkValidationException("HOMEWORK_INVALID_ANNOTATION", "批注数据格式无效");
        }
        catch (JsonException)
        {
            throw new HomeworkValidationException("HOMEWORK_INVALID_ANNOTATION", "批注数据格式无效");
        }
    }
}
