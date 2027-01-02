namespace Exercita.Domain.Repositories;

public interface IUploadDigests
{
    Task<Dictionary<string, bool>> PendingAsync(string[] paths, CancellationToken ct);
    Task ReleaseFailedAsync(string[] paths, CancellationToken ct);
    Task<Dictionary<Guid, string>> ReadAsync(Guid[] parts, CancellationToken ct);
}
