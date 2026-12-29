using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Exercita.Host.PhotoReviews;

public sealed partial class HomeworkReview
{
    public sealed record Fragment(string Purpose, Target Region, string? Text = null);
    public sealed record Reading(string Ref, string Question, string Scope, Target Box, string? Answer = null,
        string State = "answered", string? ScopeProof = null, Fragment[]? Fragments = null,
        Guid[]? Material = null, bool ContextMissing = false, bool Contested = false);
    public sealed record Calculation(decimal Left, string Op, decimal Right, decimal Result);
    public sealed record Basis(string Kind, string Rule, string? Condition = null,
        string? Options = null, Calculation? Calculation = null);
    public sealed record Citation(int Position, string Hash);
    public sealed record Observation(string PositionId, Reading Reading, Citation[] Material, string[] Checks);
    public sealed record Consequence(Observation Position, string Judgement, string? Reason, string? Correction, Basis? Basis);
    public sealed record Proof(Observation Position, Consequence[] Consequences);
    private sealed record Draft(Page Source, Observation[] Positions, Checkpoint? Checkpoint = null);

    private static bool ValidBox(Target? b) => b != null && b.X >= 0 && b.Y >= 0 &&
        b.Width > 0 && b.Height > 0 && b.X + b.Width <= 1.000000001 && b.Y + b.Height <= 1.000000001;

    private static bool Short(string? value, int limit) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= limit && value == value.Trim() && !value.Any(char.IsControl);

    private Draft ReadPositions(Reading[] rows, Page page, string snapshot, int count)
    {
        if (rows.Length is 0 or > 150 || rows.Any(r => r == null || !Short(r.Ref, 60) || !Short(r.Question, 60) ||
            !ValidBox(r.Box) || r.Scope is not ("required" or "attempted" or "excluded" or "uncertain") ||
            r.State is not ("answered" or "blank_answer_line" or "pending" or "missing_answer_region" or
                "unreadable" or "no_final_answer" or "answer_outside_box") ||
            r.ScopeProof != null && !Short(r.ScopeProof, 160) || r.Answer != null && !Short(r.Answer, 500) ||
            r.Fragments is { Length: > 64 } || r.Fragments?.Any(f => f == null || !ValidBox(f.Region) ||
                !VisualReading.Purposes.Contains(f.Purpose) || f.Text != null && !Short(f.Text, 160)) == true ||
            r.Material is { Length: > 30 }) || rows.DistinctBy(r => r.Ref).Count() != rows.Length)
            throw new ReviewConflict("Invalid reading, fragment or duplicate ref.");
        var contested = rows.SelectMany(r => (r.Fragments ?? []).Where(f => f.Purpose == "insertion")
            .Select(f => (r.Ref, f.Region))).GroupBy(x => x.Region)
            .Where(g => g.Select(x => x.Ref).Distinct().Count() > 1).Select(g => g.Key).ToHashSet();
        Observation Interpret(Reading r)
        {
            var parts = r.Fragments ?? [];
            var purposes = parts.Select(f => f.Purpose).ToArray();
            var reading = VisualReading.Decide(r.State, r.Answer,
                parts.FirstOrDefault(f => f.Purpose is "working" or "scratch")?.Text,
                parts.FirstOrDefault(f => f.Purpose == "marginNote")?.Text, purposes,
                r.Contested || parts.Any(f => f.Purpose == "insertion" && contested.Contains(f.Region)),
                parts.Any(f => f.Purpose == "answerArea") && parts.Any(f => f.Purpose == "response") &&
                !parts.Where(f => f.Purpose == "answerArea").Any(a =>
                    parts.Any(f => f.Purpose == "response" && Intersects(a.Region, f.Region))));
            var checks = reading.Checks.ToList();
            var state = reading.State;
            if (r.State == "blank_answer_line" && (r.Scope != "required" || r.Answer != null ||
                !purposes.Contains("answerArea") || purposes.Any(p => p is "response" or "drawing" or "insertion")))
            {
                state = "pending";
                checks.Add("BLANK_UNPROVEN");
            }
            if (r.Scope is "required" or "excluded" && r.ScopeProof == null)
            {
                state = "pending";
                checks.Add("SCOPE_UNPROVEN");
            }
            if (r.Contested || r.Scope == "uncertain" || r.ContextMissing)
            {
                state = "pending";
                checks.Add(r.Contested ? "ANSWER_CONFLICT" : r.ContextMissing ? "QUESTION_CONTEXT_MISSING" : "SCOPE_UNPROVEN");
            }
            if (r.State is "answered" or "answer_outside_box" && (r.Answer == null && !purposes.Contains("drawing") ||
                parts.Length > 0 && !parts.Any(f => f.Purpose is "response" or "drawing" && Intersects(f.Region, r.Box))))
            {
                state = "pending";
                checks.Add("TARGET_NOT_BOUND");
            }
            var material = (r.Material ?? []).Select(token => drafts.Get<Page>(token, snapshot))
                .Append(page).Select(p => new Citation(p.Position, p.Hash)).Distinct().OrderBy(p => p.Position).ToArray();
            if (material.Any(p => p.Position < 1 || p.Position > count) || material.DistinctBy(p => p.Position).Count() != material.Length)
                throw new ReviewConflict("Stale material. Reload the original.");
            var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(new { page.Hash, page.Position, r.Question, r.Ref }))))[..32];
            var effective = r.Scope == "excluded" && r.ScopeProof == null ? "uncertain" : r.Scope;
            return new(id, r with { State = state, Scope = effective, Material = null }, material, checks.Distinct().ToArray());
        }
        return new Draft(page, rows.Select(Interpret).ToArray());
    }

    private static bool Intersects(Target a, Target b) => a.X < b.X + b.Width && b.X < a.X + a.Width &&
        a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;

    private (IResult? Reply, Input Input) Prepare(string operation, string snapshot, Input input, Page page, int count)
    {
        if (input.Answers?.Any(a => a?.Evidence != null) == true)
            throw new ReviewConflict("Do not supply server evidence.");
        var prior = input.DraftToken is Guid key ? drafts.Get<Draft>(key, snapshot) : null;
        if (prior != null && prior.Source != page) throw new ReviewConflict("Draft belongs to another page.");
        if (prior?.Checkpoint != null || input.Regions != null || input.Repair || input.Resolutions != null)
            return Cover(operation, snapshot, input, page, count, prior);
        if (input.Readings != null && input.DraftToken != null)
            throw new ReviewConflict("Choose readings or draftToken.");
        var draft = prior ??
            ReadPositions(input.Readings ?? [], page, snapshot, count);
        if (draft.Source != page) throw new ReviewConflict("Draft belongs to another page.");
        if (operation == "prepare" && input.Answers == null ||
            input.CheckOnly && input.Answers is { Length: 0 } && draft.Positions.Any(p => p.Reading.Scope != "excluded"))
            return (Reply(new { draftToken = input.DraftToken ?? drafts.Put(snapshot, draft), draft.Positions }), input);
        var issues = new List<string>();
        var answers = Assess(draft, input.Answers ?? [], issues);
        if (answers.Length == 0 && input.NoAnswersReason == null && operation == "preview")
            input = input with { NoAnswersReason = "promptOnly" };
        if (operation == "prepare" || input.CheckOnly)
            return (Reply(new { draftToken = input.DraftToken ?? drafts.Put(snapshot, draft), draft.Positions,
                issues, ready = issues.Count == 0 }), input);
        if (issues.Count > 0)
        {
            var message = string.Join(", ", issues.Take(3));
            throw new ReviewConflict(message[..Math.Min(195, message.Length)]);
        }
        return (null, input with { Answers = answers, Excluded = draft.Positions.Where(p => p.Reading.Scope == "excluded").ToArray() });
    }
}
