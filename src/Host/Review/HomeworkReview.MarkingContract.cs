using System.Text.Json;
using System.Text.Json.Serialization;

namespace Exercita.Host.PhotoReviews;

public sealed partial class HomeworkReview
{
    public sealed record Area(Guid SourceId, double X0, double Y0, double X1, double Y1)
    {
        internal Target Box => new(X0, Y0, X1 - X0, Y1 - Y0);
        internal bool Valid => X0 >= 0 && X0 < X1 && X1 <= 1 && Y0 >= 0 && Y0 < Y1 && Y1 <= 1;
    }

    public sealed record Response(Guid EvidenceId, string Ref, string Judgement, Area? Position,
        string? StudentAnswer = null, string? ReferenceAnswer = null, string? Reason = null, Basis? Basis = null,
        string? Hint = null, Area? Target = null, Area[]? Targets = null, Area[]? EvidenceRegions = null,
        Area? Anchor = null, string? Relation = null);

    public sealed record Question(Guid Id, bool? ContextMissing, Area[] Regions, Response[] Answers,
        string? Number = null, string? Statement = null, int? Subject = null)
    {
        [JsonIgnore] public bool HasError => Answers.Any(a => a.Judgement is "wrong" or "missing" or "incomplete");
    }

    public sealed record Composition(int[][] Rows);
    public sealed record Problem(string Code, Guid? QuestionId, string? AnswerRef, string Field, string Message);
    private sealed record Receipt(Guid RequestId, string Digest, Guid[] Changed, Guid[]? CheckCrops = null);
    private sealed record MarkingPage(Question[] Questions, Receipt[] Receipts, string? Comment);
    private static readonly JsonSerializerOptions MarkingJson = new(JsonSerializerDefaults.Web)
    { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static List<Problem> ValidateMarking(Question[]? questions, Guid[] pages, int[] subjects, Guid[]? attachments = null)
    {
        var issues = new List<Problem>();
        if (questions is not { Length: > 0 and <= 1000 } || questions.Any(q => q == null))
            return [new("INVALID_QUESTIONS", null, null, "questions", "Supply the complete question structure.")];
        var counts = new Dictionary<Guid, int>();
        var ids = new HashSet<Guid>();
        var evidence = new HashSet<Guid>();
        var refs = new HashSet<string>(StringComparer.Ordinal);
        bool Valid(Area? r) => r is { Valid: true } && pages.Contains(r.SourceId);
        static bool Text(string? v, int max) => !string.IsNullOrWhiteSpace(v) && v.Length <= max;
        foreach (var q in questions)
        {
            void Issue(string code, string field, string message, string? reference = null)
                => issues.Add(new(code, q.Id, reference, field, message));
            if (q.Id == Guid.Empty || !ids.Add(q.Id)) Issue("INVALID_QUESTION_ID", "id", "Use a unique question ID.");
            if (q.ContextMissing == null || q.Number?.Length > 60 || q.Statement?.Length > 32000 ||
                q.Subject is int subject && !subjects.Contains(subject))
                Issue("INVALID_QUESTION", "question", "Declare context completeness and use an authorized subject.");
            if (q.Regions is not { Length: > 0 and <= 100 } || !Valid(q.Regions[0]) ||
                q.Regions.Any(r => !Valid(r) && !(r is { Valid: true } && attachments?.Contains(r.SourceId) == true)))
                Issue("INVALID_QUESTION_REGION", "regions", "Reference visible question material or its surviving portion.");
            if (q.Answers == null || q.Answers.Any(a => a == null))
            {
                Issue("INVALID_ANSWERS", "answers", "Supply the identified responses.");
                continue;
            }
            foreach (var a in q.Answers)
            {
                void Error(string code, string field, string message) => Issue(code, field, message, a.Ref);
                if (a.EvidenceId == Guid.Empty || !evidence.Add(a.EvidenceId) || !Text(a.Ref, 60) ||
                    a.Ref != a.Ref.Trim() || a.Ref.Any(char.IsControl) || !refs.Add(a.Ref))
                    Error("INVALID_ANSWER_ID", "ref", "Use unique evidence IDs and response references.");
                if (a.Judgement is not ("correct" or "wrong" or "missing" or "incomplete" or "unclear"))
                    Error("INVALID_JUDGEMENT", "judgement", "Use a supported judgement.");
                if ((a.Position != null || a.Judgement != "unclear") && !Valid(a.Position) ||
                    a.EvidenceRegions != null && !a.EvidenceRegions.All(Valid))
                    Error("INVALID_POSITION", "position", "Reference a valid original and normalized region.");
                if (a.Position != null)
                {
                    var source = (a.Target ?? a.Targets?.FirstOrDefault() ?? a.Anchor ?? a.Position).SourceId;
                    counts[source] = counts.GetValueOrDefault(source) + 1;
                    if (counts[source] == 151)
                        Error("PAGE_CAPACITY", "position", "At most 150 positioned responses per page.");
                }
                if (a.Reason != null && (string.IsNullOrWhiteSpace(a.Reason) || a.Reason.Any(char.IsControl)))
                    Error("INVALID_REASON", "reason", "Use one line for a reason.");
                if (a.StudentAnswer?.Length > 16000 || a.ReferenceAnswer?.Length > 16000 || a.Reason?.Length > 120 ||
                    a.Basis != null && (!Text(a.Basis.Kind, 60) || !Text(a.Basis.Rule, 2000)))
                    Error("INVALID_EVIDENCE", "basis", "Check text lengths and basis.");
                var targets = a.Targets ?? (a.Target == null ? [] : [a.Target]);
                if (a.Judgement is "correct" or "unclear")
                {
                    if (a.Hint != null || a.Judgement == "correct" && a.Reason != null)
                        Error("COMMENT_FORBIDDEN", "hint", "No visible note on correct or uncertain answers.");
                    if (a.Judgement == "unclear" && !Text(a.Reason, 120))
                        Error("UNCERTAINTY_REASON_REQUIRED", "reason", "Explain the uncertainty.");
                }
                else
                {
                    if (!Text(a.Hint, 60) || a.Hint!.Any(char.IsControl))
                        Error("HINT_REQUIRED", "hint", "Supply a short visible correction (up to 60 characters).");
                    if (a.Basis == null) Error("BASIS_REQUIRED", "basis", "Supply the basis of the judgement.");
                    if (a.Judgement == "missing" && !string.IsNullOrEmpty(a.StudentAnswer))
                        Error("NOT_BLANK", "studentAnswer", "A blank cannot contain an answer.");
                    if (a.Judgement is "wrong" or "incomplete")
                    {
                        if (!Text(a.Reason, 120)) Error("REASON_REQUIRED", "reason", "Identify the error.");
                        if (targets.Length == 0 && a.Anchor == null)
                            Error("TARGET_REQUIRED", "target", "Locate the error or missing step.");
                    }
                }
                if (a.Target != null && a.Targets != null || a.Targets is { Length: 0 or > 4 } ||
                    a.Judgement is not ("wrong" or "incomplete") && targets.Length > 0 ||
                    a.Anchor == null && a.Relation != null ||
                    a.Anchor != null && (a.Judgement != "incomplete" || targets.Length != 0 || !Valid(a.Anchor) ||
                        a.Relation is not ("before" or "after" or "above" or "below")) ||
                    targets.Any(t => !Valid(t)) || targets.Select(t => t.SourceId).Distinct().Count() > 1)
                    Error("INVALID_TARGET", "targets", "Use one error location form on one evidence page.");
                else if (targets.Concat(a.Anchor == null ? [] : [a.Anchor]).Any(t => !Areas(a).Any(r =>
                    r != null && r.SourceId == t.SourceId && t.X0 >= r.X0 && t.X1 <= r.X1 && t.Y0 >= r.Y0 && t.Y1 <= r.Y1)))
                    Error("UNBOUND_TARGET", "target", "Locate the error within the response or its evidence.");
            }
        }
        if (evidence.Count == 0)
            issues.Add(new("EMPTY_SUBMISSION", null, null, "questions", "Supply at least one response, including uncertain responses."));
        return issues;
    }

    private static IEnumerable<Area> Areas(Response a) =>
        a.Position == null ? a.EvidenceRegions ?? [] : (a.EvidenceRegions ?? []).Prepend(a.Position);

    // The mark may belong on a separate working page. Retain the original answer position in the question.
    private static (Guid Page, Answer Value) ToAnswer(Question q, Response a)
    {
        var target = a.Target ?? a.Targets?.FirstOrDefault() ?? a.Anchor;
        var area = target == null ? a.Position ?? q.Regions[0] : Areas(a).First(r => r.SourceId == target.SourceId &&
            r.X0 <= target.X0 && r.Y0 <= target.Y0 && r.X1 >= target.X1 && r.Y1 >= target.Y1);
        // A response can have several separately evidenced mistakes on the same working page.
        // Keep the individual evidence boxes in the source model and span only the rendered targets.
        if (a.Targets is { Length: > 1 } spots)
            area = new(area.SourceId, Math.Min(area.X0, spots.Min(s => s.X0)), Math.Min(area.Y0, spots.Min(s => s.Y0)),
                Math.Max(area.X1, spots.Max(s => s.X1)), Math.Max(area.Y1, spots.Max(s => s.Y1)));
        var box = area.Box;
        var reading = new Reading(a.Ref, q.Number ?? q.Id.ToString(), "required", box, a.StudentAnswer,
            a.Judgement switch { "missing" => "blank_answer_line", "unclear" => "unreadable", _ => "answered" });
        return (area.SourceId, new Answer(a.Ref, a.Judgement, box.X, box.Y, box.Width, box.Height, a.Hint,
            Target: a.Target?.Box, Targets: a.Targets?.Select(t => new Spot(t.Box)).ToArray(),
            Anchor: a.Anchor?.Box, Relation: a.Relation, Basis: a.Basis,
            Correction: a.Judgement is "correct" or "unclear" ? null : a.ReferenceAnswer is { Length: <= 120 and > 0 } &&
                !string.IsNullOrWhiteSpace(a.ReferenceAnswer) && !a.ReferenceAnswer.Any(char.IsControl) ? a.ReferenceAnswer : null,
            Reason: a.Judgement == "unclear" ? null : a.Reason)
        { Evidence = new(new(a.EvidenceId.ToString("N"), reading, [], []), []) });
    }
}
