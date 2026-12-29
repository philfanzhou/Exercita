using System.Text.Json;
using Exercita.Domain.Models;

namespace Exercita.Host.PhotoReviews;

public sealed partial class HomeworkReview
{
    private static string ActionOf(Preview p) => p.Keep ? "keep" : "replace";

    // Studia promotes unique, non-overwriting homework paths. A legacy page can be kept
    // by identity, but a page patch also requires intact evidence for all visible groups.
    private static Preview? Stored(HomeworkAnnotationModel? annotation, int position)
    {
        if (annotation == null) return null;
        try { return Inspect(annotation, position); }
        catch (Exception ex) when (ex is KeyNotFoundException or JsonException or InvalidOperationException or FormatException)
        {
            // Unrecognized legacy shapes must remain readable and require an explicit fresh preview.
            return null;
        }
    }

    private static Preview? Inspect(HomeworkAnnotationModel annotation, int position)
    {
        using var parsed = JsonDocument.Parse(annotation.DocumentJson);
        var doc = parsed.RootElement;
        if (!doc.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.Number ||
            !v.TryGetInt32(out var version) || version != 1) return null;
        var groups = doc.GetProperty("marks").EnumerateArray().ToLookup(m =>
            m.TryGetProperty("batchId", out var id) && id.ValueKind == JsonValueKind.String &&
            id.TryGetGuid(out var key) ? key : Guid.Empty);
        var evidence = doc.TryGetProperty("reviewEvidence", out var e) && e.ValueKind == JsonValueKind.Array
            ? e.EnumerateArray().ToArray() : [];
        var answers = evidence.Select(a => a.Deserialize<Answer>(JsonSerializerOptions.Web)!).ToArray();
        var source = "";
        var partial = false;
        string? reason = null;
        if (doc.TryGetProperty("reviewMeta", out var meta))
        {
            partial = meta.GetProperty("evidenceState").GetString() != "complete";
            source = meta.GetProperty("sourceHash").GetString()!;
            reason = meta.GetProperty("noAnswersReason").GetString();
        }
        if (groups.Count == 0 && answers.Length == 0 && reason == null) return null;
        var checks = answers.Count(a => a.Judgement == "correct");
        var unclear = answers.Where(a => a.Judgement == "unclear").Select(a => a.Ref).ToArray();
        var ids = evidence.Where(a => a.GetProperty("judgement").GetString() != "unclear")
            .Select(a => a.GetProperty("batchId").GetGuid()).ToHashSet();
        var complete = !partial && evidence.Length > 0 && !groups.Contains(Guid.Empty) && ids.Count == answers.Length - unclear.Length &&
            ids.SetEquals(groups.Select(g => g.Key)) && evidence.All(a => a.TryGetProperty("resolvedTargets", out _));
        var coverage = meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("coverage", out var info)
            ? info.GetProperty("status").GetString() : null;
        return new Preview(position, annotation.DocumentJson, checks, answers.Length - checks - unclear.Length,
            unclear, reason, answers, source, [], Keep: true, CoverageStatus: coverage, Complete: complete || reason != null && groups.Count == 0 && answers.Length == 0);
    }

    private static Answer[] Patch(Preview prior, Input input)
    {
        var updates = input.Answers!.ToDictionary(a => a.Ref);
        var added = input.AddRefs ?? [];
        var removed = input.RemoveRefs ?? [];
        var existing = prior.Answers.Select(a => a.Ref).ToHashSet();
        if (!prior.Complete || added.Concat(removed).Distinct().Count() != added.Length + removed.Length ||
            !updates.Keys.Except(existing).ToHashSet().SetEquals(added) ||
            removed.Any(r => !existing.Contains(r) || updates.ContainsKey(r)))
            throw new ReviewConflict("Use intact evidence, existing refs and explicit addRefs/removeRefs.");
        if (prior.Answers.Any(a => a.Evidence != null && updates.TryGetValue(a.Ref, out var update) && update.Evidence == null))
            throw new ReviewConflict("Re-prepare edited evidence before replacing its decision.");
        var result = prior.Answers.Where(a => !removed.Contains(a.Ref))
            .Select(a => updates.GetValueOrDefault(a.Ref, a)).Concat(added.Select(r => updates[r])).ToArray();
        ValidateAnswers(result, input.NoAnswersReason);
        return result;
    }

    private static (string[] Changed, object[] Frozen) Compare(Preview prior, Answer[] answers)
    {
        var next = answers.ToDictionary(a => a.Ref);
        var stable = prior.Answers.Where(a => next.TryGetValue(a.Ref, out var n) &&
            JsonSerializer.Serialize(a) == JsonSerializer.Serialize(n)).Select(a => a.Ref).ToHashSet();
        var changed = prior.Answers.Select(a => a.Ref).Union(next.Keys).Except(stable).ToArray();
        using var parsed = JsonDocument.Parse(prior.Document);
        var doc = parsed.RootElement;
        if (stable.Count == 0) return (changed, []);
        var marks = doc.GetProperty("marks").EnumerateArray().ToLookup(m => m.GetProperty("batchId").GetGuid());
        object[] frozen = doc.GetProperty("reviewEvidence").EnumerateArray()
            .Where(e => stable.Contains(e.GetProperty("ref").GetString()!) &&
                e.GetProperty("judgement").GetString() != "unclear")
            .Select(e => (object)new { evidence = e.Clone(), marks = marks[e.GetProperty("batchId").GetGuid()]
                .Select(m => m.Clone()).ToArray() }).ToArray();
        return (changed, frozen);
    }

    private Preview[] Collect(Guid[]? tokens, int[] positions, Preview?[] saved, string[] bindings, string mode)
    {
        if (tokens == null || positions.Length != tokens.Length ||
            !positions.SequenceEqual(positions.Distinct().Order()) || positions.Any(i => i < 1 || i > saved.Length))
            throw new ReviewConflict("Use one latest token per changed page in submission order.");
        var merged = saved.ToArray();
        for (var j = 0; j < positions.Length; j++)
        {
            var i = positions[j] - 1;
            var page = drafts.Bound<Preview>(bindings[i], tokens[j]);
            if (page.Position != i + 1 || (mode != "revision" && page.Patched))
                throw new ReviewConflict("Regrade requires complete new page previews.");
            merged[i] = page;
        }
        var pages = merged.Select((p, i) => p ??
            throw new ReviewConflict($"Page {i + 1} needs a preview.")).ToArray();
        foreach (var proof in pages.SelectMany(p => p.Answers).Select(a => a.Evidence).OfType<Proof>())
        {
            foreach (var source in proof.Consequences.SelectMany(c => c.Position.Material).Concat(proof.Position.Material))
            {
                if (source.Position < 1 || source.Position > pages.Length ||
                    pages[source.Position - 1].ImageHash != source.Hash)
                    throw new ReviewConflict("Referenced material changed. Review dependent responses again.");
            }
        }
        if (pages.All(p => p.Checks + p.Crosses == 0 && p.Complete))
            throw new ReviewConflict("No gradable answer positions. Do not publish a comment alone.");
        return pages;
    }
}
