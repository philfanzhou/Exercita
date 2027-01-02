namespace Exercita.Domain.Services;

public sealed class DuplicatePhotoException(int[] positions, DateOnly? usedOn)
    : HomeworkValidationException("HOMEWORK_DUPLICATE_PHOTO", "Remove repeated photos before submitting.")
{
    public int[] Positions { get; } = positions;
    public DateOnly? UsedOn { get; } = usedOn;
}
