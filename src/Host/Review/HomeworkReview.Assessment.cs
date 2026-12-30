using System.Globalization;
using System.Text.RegularExpressions;

namespace Exercita.Host.PhotoReviews;

public sealed partial class HomeworkReview
{
    private static readonly Dictionary<string, (string Dimension, decimal Scale)> Units = new()
    {
        [""] = ("number", 1m), ["mg"] = ("mass", .001m), ["g"] = ("mass", 1m), ["kg"] = ("mass", 1000m),
        ["s"] = ("time", 1m), ["min"] = ("time", 60m), ["h"] = ("time", 3600m),
        ["mW"] = ("power", .001m), ["W"] = ("power", 1m), ["kW"] = ("power", 1000m),
        ["mA"] = ("current", .001m), ["A"] = ("current", 1m), ["%"] = ("number", .01m)
    };

    private static (string, decimal)? Quantity(string? value)
    {
        var m = Regex.Match(value ?? "", @"^([+-]?\d+(?:\.\d+)?)\s*([a-zA-Z%]*)$", RegexOptions.NonBacktracking);
        if (!m.Success || !Units.TryGetValue(m.Groups[2].Value, out var unit) ||
            !decimal.TryParse(m.Groups[1].Value, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var n) || n is > 1e20m or < -1e20m) return null;
        return (unit.Dimension, n * unit.Scale);
    }

    private static bool ValidCalculation(Calculation c)
    {
        try
        {
            return c.Op switch
            {
                "+" => c.Left + c.Right == c.Result,
                "-" => c.Left - c.Right == c.Result,
                "*" => c.Left * c.Right == c.Result,
                "/" => c.Right != 0 && c.Left / c.Right == c.Result,
                _ => false
            };
        }
        catch (OverflowException) { return false; }
    }

    private static void CheckBasis(Answer a, Reading r, Action<string> flag)
    {
        var b = a.Basis;
        var error = a.Judgement is "wrong" or "missing" or "incomplete";
        if (a.Judgement == "unclear")
        {
            if (b != null) flag("REMOVE_UNCERTAIN_BASIS");
            return;
        }
        if (r.State is "pending" or "unreadable" or "missing_answer_region" ||
            r.State == "no_final_answer" && a.Judgement == "correct") flag("READING_PENDING");
        if ((a.Judgement == "missing") != (r.State == "blank_answer_line")) flag("SCOPE_UNPROVEN");
        if (error && (!Short(a.Reason, 120) || !Short(a.Correction, 120) || b == null))
            flag("BASIS_MISSING");
        if (b == null) return;
        if (!Short(b.Rule, 180) || b.Condition != null && !Short(b.Condition, 180) ||
            b.Kind is not ("choice" or "quantity" or "language" or "reasoning" or "formula" or "other"))
            flag("INVALID_BASIS");
        if (b.Kind is "quantity" or "choice" or "formula" && b.Condition == null) flag("CONDITION_MISSING");
        if (b.Calculation != null && !ValidCalculation(b.Calculation)) flag("CALCULATION_CONFLICT");
        if (b.Kind != "choice" && b.Options != null) flag("INVALID_OPTION");
        if (b.Kind == "choice")
        {
            static string Set(string? s) => string.Concat((s ?? "").Where(c => !" 、,，".Contains(c)).Distinct().Order());
            var observed = Set(r.Answer);
            var expected = Set(a.Correction);
            if (observed.Length == 0 && r.State != "blank_answer_line" || !Short(b.Options, 26) || b.Options!.Any(c => c is < 'A' or > 'Z') ||
                observed.Concat(expected).Any(c => !b.Options!.Contains(c))) flag("INVALID_OPTION");
            if (error && expected.Length == 0) flag("INVALID_OPTION");
            if (error && observed == expected) flag("ANSWER_EQUIVALENT");
        }
        if (error && (r.Answer != null && r.Answer == a.Correction ||
            b.Kind == "quantity" && Quantity(r.Answer) is { } q && Quantity(a.Correction) == q))
            flag("ANSWER_EQUIVALENT");
    }

    private static Answer[] Assess(Draft draft, Answer[] supplied, List<string> issues)
    {
        var positions = draft.Positions.Where(p => p.Reading.Scope != "excluded").ToDictionary(p => p.Reading.Ref);
        if (supplied.Length > 150 || supplied.Any(a => a == null || !Short(a.Ref, 60)) ||
            supplied.DistinctBy(a => a.Ref).Count() != supplied.Length ||
            !positions.Keys.ToHashSet().SetEquals(supplied.Select(a => a.Ref)))
            throw new ReviewConflict("COVERAGE_CONFLICT: send each included ref exactly once.");
        var decisions = supplied.ToDictionary(a => a.Ref);
        var results = new List<Answer>();
        var aspect = (double)draft.Source.Height / draft.Source.Width;
        var occupied = new List<(string Ref, Target Area, bool Ring)>();
        foreach (var (key, position) in positions)
        {
            var r = position.Reading;
            var a = decisions[key];
            void Flag(string code) => issues.Add(code + ":" + key);
            if (a.X != 0 || a.Y != 0 || a.Width != 0 || a.Height != 0 || a.TargetText != null)
                Flag("USE_PREPARED_POSITION");
            CheckBasis(a, r, Flag);
            if (a.Follows != null)
            {
                if (a.Follows == key || !decisions.TryGetValue(a.Follows, out var root) || root.Follows != null ||
                    positions[a.Follows].Reading.Question != r.Question ||
                    root.Judgement is not ("wrong" or "incomplete") || a.Judgement is not ("wrong" or "incomplete") ||
                    a.Hint != null || a.TargetKind != null || Spots(a).Length != 0)
                    Flag("INVALID_ERROR_GROUP");
                continue;
            }
            var children = supplied.Where(c => c.Follows == key).Select(c =>
                new Consequence(positions[c.Ref], c.Judgement, c.Reason, c.Correction, c.Basis)).ToArray();
            var box = r.Box;
            var answer = a with { X = box.X, Y = box.Y, Width = box.Width, Height = box.Height,
                TargetText = r.Answer is { Length: <= 120 } ? r.Answer : null, Evidence = new Proof(position, children) };
            if (a.Judgement is "wrong" or "incomplete" && a.Target == null && a.Anchor == null && a.Targets == null)
                answer = answer with { Target = box, TargetKind = a.TargetKind ?? "step" };
            try
            {
                ValidateAnswers([answer], null);
                // A cropped table may occupy much of a short landscape image. Bound its
                // physical extent by the long side and keep full-height columns invalid.
                var tallCrop = box.Height > .45 &&
                    (box.Width > .45 || box.Height > .85 || box.Height * aspect > .45);
                if (box.Width < .003 || box.Height < .003 || tallCrop) Flag("INVALID_BOX");
                var targets = Resolve(answer, aspect).Boxes;
                foreach (var t in targets.Length == 0 ? new[] { box } : targets)
                {
                    foreach (var old in occupied.Where(p => Intersects(t, p.Area)))
                    {
                        var other = old.Area;
                        var dx = Math.Min(t.X + t.Width, other.X + other.Width) - Math.Max(t.X, other.X);
                        var dy = Math.Min(t.Y + t.Height, other.Y + other.Height) - Math.Max(t.Y, other.Y);
                        if (old.Ring || targets.Length > 0 ||
                            dx > Math.Min(.004, Math.Min(t.Width, other.Width) * .12) &&
                            dy > Math.Min(.004 / aspect, Math.Min(t.Height, other.Height) * .12))
                            Flag("OVERLAP:" + old.Ref);
                    }
                    occupied.Add((key, t, targets.Length > 0));
                }
            }
            catch (ReviewConflict) { Flag("INVALID_MARK"); }
            results.Add(answer);
        }
        return results.ToArray();
    }
}
