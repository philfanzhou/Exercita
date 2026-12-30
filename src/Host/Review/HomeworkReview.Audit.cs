using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Exercita.Host.PhotoReviews;

public sealed partial class HomeworkReview
{
    public sealed record PageAudit(int Position, string PreviewHash, string PolicyVersion, string Visual,
        [property: JsonRequired] bool VisualRequired, string[] RequiredRefs, ItemAudit[] Items,
        string? VisualModel = null, int CorrectionCount = 0);

    public sealed record ItemAudit(string Ref, string Decision, string Model, string[]? Risks = null,
        string? OriginalJudgement = null, string? Reason = null, string[]? VisualIssues = null);

    private static string[]? SelectDetails(Input input, Answer[] answers)
    {
        if (input.AllCrosses)
        {
            var errors = answers.Where(a => a.Judgement is "wrong" or "missing" or "incomplete")
                .Select(a => a.Ref).ToArray();
            if (input.DetailRefs != null || errors.Length > 24)
                throw new ReviewConflict("Use either allCrosses (up to 24) or detailRefs.");
            return errors;
        }
        var refs = input.DetailRefs;
        if (refs != null && (refs.Length > 12 || refs.Distinct().Count() != refs.Length ||
            refs.Any(r => !answers.Any(a => a.Ref == r && a.Judgement != "unclear"))))
            throw new ReviewConflict("Select at most 12 unique marked references for detail images.");
        return refs;
    }

    // The immutable, pre-audit document contains sourceHash, placements, marks and evidence.
    // Include the capability so that even a re-render with identical content invalidates a prior receipt.
    private static string PreviewHash(Preview page, Guid token) =>
        Fingerprint(new { token, page.Position, page.Document }).ToLowerInvariant();

    private static bool ValidFlags(string[]? flags) =>
        flags == null || flags.Length <= 8 && flags.All(f => Short(f, 80));

    // The caller chooses the audit policy. Verify its declared coverage and the final version,
    // never infer the academic correctness of a decision from this receipt.
    private static Preview Audited(Preview page, Guid token, PageAudit audit)
    {
        if (audit == null || audit.Position != page.Position || audit.PreviewHash != PreviewHash(page, token))
            throw new ReviewConflict("Audit does not match the latest preview.");
        if (!Short(audit.PolicyVersion, 80) || audit.CorrectionCount is < 0 or > 8 ||
            audit.Visual is not ("passed" or "skipped") ||
            (audit.Visual == "passed" ? !Short(audit.VisualModel, 80) : audit.VisualRequired || audit.VisualModel != null))
            throw new ReviewConflict("Missing or invalid visual audit.");
        if (audit.RequiredRefs == null || audit.Items == null || audit.Items.Length > page.Answers.Length ||
            audit.RequiredRefs.Length > audit.Items.Length || audit.RequiredRefs.Distinct().Count() != audit.RequiredRefs.Length)
            throw new ReviewConflict("Invalid semantic audit inventory.");
        var answers = page.Answers.ToDictionary(a => a.Ref);
        var items = new Dictionary<string, ItemAudit>();
        foreach (var item in audit.Items)
        {
            if (item == null || !Short(item.Ref, 60) || !answers.TryGetValue(item.Ref, out var answer) ||
                !items.TryAdd(item.Ref, item) || !Short(item.Model, 80) ||
                item.Decision is not ("confirmed" or "corrected" or "unclear") ||
                (item.Decision == "unclear") != (answer.Judgement == "unclear") ||
                item.OriginalJudgement is not (null or "correct" or "wrong" or "incomplete" or "missing" or "unclear") ||
                item.Decision == "confirmed" && item.OriginalJudgement != null && item.OriginalJudgement != answer.Judgement ||
                item.Reason != null && !Short(item.Reason, 160) || !ValidFlags(item.Risks) || !ValidFlags(item.VisualIssues))
                throw new ReviewConflict("Invalid or contradictory answer audit.");
        }
        if (audit.RequiredRefs.Any(r => r == null || !items.ContainsKey(r)))
            throw new ReviewConflict("Missing a required independent answer check.");

        // Each validation owns its own receipt. Never mutate shared previews or kept pages.
        var doc = JsonNode.Parse(page.Document)!;
        doc["reviewMeta"]!["audit"] = JsonSerializer.SerializeToNode(new
        {
            audit.PolicyVersion, audit.PreviewHash, audit.Visual, audit.VisualRequired, audit.VisualModel,
            audit.CorrectionCount, audit.RequiredRefs, checkedRefs = items.Keys, completedAt = DateTimeOffset.UtcNow
        }, JsonSerializerOptions.Web);
        foreach (var entry in doc["reviewEvidence"]!.AsArray())
            if (items.TryGetValue(entry!["ref"]!.GetValue<string>(), out var item))
                entry["audit"] = JsonSerializer.SerializeToNode(item, JsonSerializerOptions.Web);
        var json = doc.ToJsonString(JsonSerializerOptions.Web);
        if (json.Length > 1_000_000)
            throw new ReviewConflict("Audited document exceeds the annotation document size limit.");
        return page with { Document = json };
    }
}
