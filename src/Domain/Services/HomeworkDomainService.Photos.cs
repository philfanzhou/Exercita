using Exercita.Domain.Models;
using Exercita.Domain.Repositories;

namespace Exercita.Domain.Services;

public partial class HomeworkDomainService
{
    private readonly IUploadDigests? _uploads;

    private async Task<Dictionary<string, bool>> ReservationsAsync(List<string> paths, CancellationToken ct) =>
        _uploads == null ? [] : await _uploads.PendingAsync(paths.ToArray(), ct);

    private static int[] Failures(List<string> paths, Dictionary<string, bool> states) =>
        paths.Select((path, i) => states.GetValueOrDefault(path) ? i + 1 : 0).Where(i => i > 0).ToArray();

    private async Task CheckAttachmentsAsync(List<HomeworkAttachmentModel> attachments, CancellationToken ct)
    {
        var paths = attachments.Where(a => a.ImagePath != null).Select(a => a.ImagePath!).ToList();
        if (paths.Count > 0) await CheckPhotosAsync(paths, [], null, ct);
    }

    // Inputs have passed ownership and path validation. A missing historical digest
    // can match only its own receipt. A null history denotes append, not replacement.
    private async Task<List<string>> CheckPhotosAsync(List<string> incoming, List<string> current,
        List<HomeworkDailySubmissionModel>? history, CancellationToken ct)
    {
        static Guid Part(string path) =>
            Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var part) ? part : Guid.Empty;

        var invalid = Failures(incoming, await ReservationsAsync(incoming, ct));
        if (invalid.Length > 0)
            throw new HomeworkValidationException("HOMEWORK_INVALID_PHOTO", $"第 {string.Join("、", invalid)} 张图片无法处理，请换图");
        var other = history ?? [];
        var parts = incoming.Concat(current).Concat(other.SelectMany(d => d.ImagePaths))
            .Select(Part).Where(p => p != Guid.Empty).Distinct().ToArray();
        var digests = _uploads == null ? new Dictionary<Guid, string>() : await _uploads.ReadAsync(parts, ct);
        string Key(string path) => digests.TryGetValue(Part(path), out var digest) ? digest : path;
        var comparer = StringComparer.OrdinalIgnoreCase;
        var existing = new Dictionary<string, string>(comparer);
        foreach (var path in current) existing.TryAdd(Key(path), path);
        var previous = new Dictionary<string, DateOnly>(comparer);
        foreach (var day in other)
            foreach (var path in day.ImagePaths) previous.TryAdd(Key(path), day.SubDate);

        var seen = new HashSet<string>(comparer);
        var duplicates = new List<int>();
        var resolved = new List<string>();
        DateOnly? firstDate = null;
        for (var i = 0; i < incoming.Count; i++)
        {
            var path = incoming[i];
            var key = Key(path);
            var retained = existing.GetValueOrDefault(key);
            if (previous.TryGetValue(key, out var date))
            {
                firstDate ??= date;
                duplicates.Add(i + 1);
            }
            else if (!seen.Add(key) || (history == null && retained != null && !comparer.Equals(path, retained)))
                duplicates.Add(i + 1);
            else resolved.Add(retained ?? path);
        }
        if (duplicates.Count > 0) throw new DuplicatePhotoException(duplicates.ToArray(), firstDate);
        return resolved;
    }
}
