using System.Text.Json;

namespace Exercita.Host.PhotoReviews;

public sealed partial class HomeworkReview
{
    // A preview token certifies the actual editable strokes, not just the expected totals.
    private static void VerifyLayout(Rendered render, Answer[] answers, Dictionary<string, Geometry> geometry, double aspect)
    {
        static double X(JsonElement p) => p.GetProperty("x").GetDouble();
        static double Y(JsonElement p) => p.GetProperty("y").GetDouble();
        static bool Near(double a, double b) => Math.Abs(a - b) < .00001;
        static void Require(bool ok)
        {
            if (!ok) throw new ReviewConflict("Inconsistent mark geometry. Check the answer targets.");
        }

        var groups = render.Document.GetProperty("marks").EnumerateArray()
            .ToLookup(mark => mark.GetProperty("batchId").GetGuid());
        var expected = answers.Where(a => a.Judgement != "unclear").ToDictionary(a => a.Ref);
        var ids = new HashSet<Guid>();
        Require(Near(render.Aspect, aspect) && render.Aspect > 0 && groups.Count == expected.Count && render.Placements.Length == expected.Count);
        foreach (var p in render.Placements)
        {
            Require(ids.Add(p.BatchId) && expected.ContainsKey(p.Ref) && p.Size is >= .006 and <= .0221);
            var a = expected[p.Ref];
            expected.Remove(p.Ref);
            var marks = groups[p.BatchId].ToArray();
            var types = marks.Select(m => m.GetProperty("type").GetString()).ToArray();
            var targets = geometry[p.Ref].Boxes;
            Require(p.ResolvedTargets != null && p.ResolvedTargets.SequenceEqual(targets));
            var t = targets.FirstOrDefault() ?? new Target(a.X, a.Y, a.Width, a.Height);
            var circle = p.Flags.Contains("circle");
            Require(circle == (targets.Length != 0));
            if (Spots(a).FirstOrDefault()?.Anchor != null || a.TargetKind == "insertion")
            {
                var radius = p.Size * .49 / aspect;
                Require(p.Y + radius <= t.Y || p.Y - radius >= t.Y + t.Height);
            }
            if (!circle)
            {
                Require(p.Y >= t.Y && p.Y <= t.Y + t.Height &&
                    p.X >= t.X - .042 && p.X <= t.X + t.Width + .042);
                if (a.Judgement == "missing")
                    Require(Near(p.X, t.X + t.Width / 2) && Near(p.Y, t.Y + t.Height / 2));
            }
            if (a.Judgement == "correct")
            {
                Require(!circle && types is ["check"] && Near(X(marks[0]), p.X) && Near(Y(marks[0]), p.Y));
                continue;
            }
            var noNote = p.Flags.Contains("noteOmitted") &&
                render.Warnings?.Any(w => w.Code == "NOTE_OMITTED" && w.AnswerRef == p.Ref) == true;
            var strokes = 2 + targets.Length;
            Require(types.Length == strokes + (noNote ? 0 : 1) && types.Take(strokes).All(m => m == "pen"));
            if (!noNote)
            {
                Require(types[^1] == "text");
                var text = marks[^1].GetProperty("text").GetString()?.Replace("\n", "");
                Require(text == a.Hint!.Trim() || text == a.Ref + " " + a.Hint.Trim());
            }
            for (var i = 0; i < 2; i++)
            {
                var points = marks[i].GetProperty("points");
                var d = p.Size * .38;
                var dy = (i == 0 ? -d : d) / render.Aspect;
                Require(points.GetArrayLength() == 2 && Near(X(points[0]), p.X - d) && Near(X(points[1]), p.X + d)
                    && Near(Y(points[0]), p.Y - dy) && Near(Y(points[1]), p.Y + dy));
            }
            if (!circle) continue;
            Require(p.X >= t.X - .03 && p.X <= t.X + t.Width + .03 &&
                p.Y >= t.Y - .03 / render.Aspect && p.Y <= t.Y + t.Height + .03 / render.Aspect);
            for (var i = 0; i < targets.Length; i++)
                VerifyRing(marks[2 + i], targets[i], aspect);
        }

        static void VerifyRing(JsonElement mark, Target t, double aspect)
        {
            var ring = mark.GetProperty("points").EnumerateArray().ToArray();
            Require(ring.Length == 41 && Near(X(ring[0]), X(ring[^1])) && Near(Y(ring[0]), Y(ring[^1])));
            const double dx = .00401;
            var dyMax = dx / aspect;
            Require(ring.All(point => X(point) >= t.X - dx && X(point) <= t.X + t.Width + dx &&
                Y(point) >= t.Y - dyMax && Y(point) <= t.Y + t.Height + dyMax));
            Require(ring.Min(X) <= t.X + .00001 && ring.Max(X) >= t.X + t.Width - .00001 &&
                ring.Min(Y) <= t.Y + .00001 && ring.Max(Y) >= t.Y + t.Height - .00001);
        }
    }
}
