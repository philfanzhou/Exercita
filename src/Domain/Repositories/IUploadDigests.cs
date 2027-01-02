namespace Exercita.Domain.Repositories;

public interface IUploadDigests
{
    Task<Dictionary<Guid, string>> ReadAsync(Guid[] parts, CancellationToken ct);
}
