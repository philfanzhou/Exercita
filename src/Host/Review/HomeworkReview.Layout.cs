using System.Text.Json;

namespace Exercita.Host.PhotoReviews;

public sealed partial class HomeworkReview
{
    // A preview token certifies the actual editable strokes, not just the expected totals.
    private static void VerifyLayout(Rendered render, Answer[] answers)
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
        Require(render.Aspect > 0 && groups.Count == expected.Count && render.Placements.Length == expected.Count);
        foreach (var p in render.Placements)
        {
            Require(ids.Add(p.BatchId) && expected.ContainsKey(p.Ref) && p.Size is >= .016 and <= .0381);
            var a = expected[p.Ref];
            expected.Remove(p.Ref);
            var marks = groups[p.BatchId].ToArray();
            var types = marks.Select(m => m.GetProperty("type").GetString()).ToArray();
            var t = a.Target ?? new Target(a.X, a.Y, a.Width, a.Height);
            var pointer = p.Flags.Contains("pointer");
            if (!pointer)
            {
                Require(p.Y >= t.Y && p.Y <= t.Y + t.Height &&
                    p.X >= t.X - .042 && p.X <= t.X + t.Width + .042);
                if (a.Judgement == "missing")
                    Require(Near(p.X, t.X + t.Width / 2) && Near(p.Y, t.Y + t.Height / 2));
            }
            if (a.Judgement == "correct")
            {
                Require(!pointer && types is ["check"] && Near(X(marks[0]), p.X) && Near(Y(marks[0]), p.Y));
                continue;
            }
            Require(pointer ? types is ["pen", "pen", "pen", "text"] : types is ["pen", "pen", "text"]);
            var text = marks[^1].GetProperty("text").GetString();
            Require(text == a.Hint!.Trim() || text == a.Ref + " " + a.Hint.Trim());
            for (var i = 0; i < 2; i++)
            {
                var points = marks[i].GetProperty("points");
                var d = p.Size * .38;
                var dy = (i == 0 ? -d : d) / render.Aspect;
                Require(points.GetArrayLength() == 2 && Near(X(points[0]), p.X - d) && Near(X(points[1]), p.X + d)
                    && Near(Y(points[0]), p.Y - dy) && Near(Y(points[1]), p.Y + dy));
            }
            if (!pointer) continue;
            var line = marks[2].GetProperty("points");
            Require(a.Target != null && line.GetArrayLength() == 2 &&
                Math.Abs(X(line[0]) - p.X) <= p.Size / 2 && Math.Abs(Y(line[0]) - p.Y) * render.Aspect <= p.Size / 2 &&
                X(line[1]) >= t.X - .00001 && X(line[1]) <= t.X + t.Width + .00001 &&
                Y(line[1]) >= t.Y - .00001 && Y(line[1]) <= t.Y + t.Height + .00001);
        }
    }
}
