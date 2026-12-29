namespace Exercita.Host.PhotoReviews;

public sealed partial class HomeworkReview
{
    // The caller supplies either a single target, a single anchor, or a group.
    // Multiple locations share one judgement, cross, hint and edit batch.
    private static Spot[] Spots(Answer a)
    {
        var single = a.Target != null || a.Anchor != null || a.Relation != null;
        if (a.Targets != null && (single || a.Targets.Length is < 1 or > 4))
            throw new ReviewConflict($"Use one location form and at most four targets on {a.Ref}.");
        return a.Targets ?? (single ? [new Spot(a.Target, a.Anchor, a.Relation)] : []);
    }

    private static void ValidateSpots(Answer a)
    {
        var spots = Spots(a);
        if (spots.Length > 0 && a.Judgement is not ("wrong" or "incomplete"))
            throw new ReviewConflict("Targets require a wrong or incomplete answer.");
        foreach (var s in spots)
        {
            if (s == null || (s.Anchor == null) == (s.Target == null) ||
                (s.Anchor == null ? s.Relation != null :
                    s.Relation is not ("before" or "after" or "above" or "below") ||
                    a.Judgement != "incomplete" || a.TargetKind is not (null or "insertion")))
                throw new ReviewConflict($"Use a target or an incomplete answer with a relative anchor on {a.Ref}.");
            var t = s.Anchor ?? s.Target!;
            if (t.Width <= 0 || t.Height <= 0 || t.X < 0 || t.Y < 0 ||
                t.X + t.Width > 1 || t.Y + t.Height > 1 ||
                t.X < a.X - .002001 || t.X + t.Width > a.X + a.Width + .002001 ||
                t.Y + t.Height <= a.Y || t.Y >= a.Y + a.Height ||
                t.X + t.Width <= a.X || t.X >= a.X + a.Width)
                throw new ReviewConflict($"Keep the location within answer {a.Ref}.");
        }
    }

    private sealed record Geometry(Target[] Boxes, bool Expanded);

    private static Geometry Resolve(Answer a, double aspect)
    {
        var expanded = false;
        var boxes = Spots(a).Select(s =>
        {
            var t = s.Anchor ?? s.Target!;
            // Tolerance is two units on a 1000-wide page in BOTH directions.
            var slack = Math.Max(Math.Max(a.X - t.X, t.X + t.Width - a.X - a.Width),
                Math.Max(a.Y - t.Y, t.Y + t.Height - a.Y - a.Height) * aspect);
            if (slack > .002001) throw new ReviewConflict($"Keep the location within answer {a.Ref}.");
            expanded |= slack > .000002;
            if (s.Anchor == null) return t;

            var height = Math.Clamp(t.Height * aspect * .73, .009, .019);
            var width = Math.Clamp(height * .42, .005, .008);
            var midX = t.X + t.Width / 2;
            var midY = t.Y + t.Height / 2;
            var offset = .0015;
            var gap = s.Relation switch
            {
                "before" => new Target(t.X - offset - width, midY - height / aspect / 2, width, height / aspect),
                "after" => new Target(t.X + t.Width + offset, midY - height / aspect / 2, width, height / aspect),
                "above" => new Target(midX - height / 2, t.Y - (offset + width) / aspect, height, width / aspect),
                _ => new Target(midX - height / 2, t.Y + t.Height + offset / aspect, height, width / aspect)
            };
            if (gap.X < 0 || gap.Y < 0 || gap.X + gap.Width > 1 || gap.Y + gap.Height > 1)
                throw new ReviewConflict($"Gap outside page on {a.Ref}. Provide an explicit insertion target.");
            return gap;
        }).ToArray();
        return new Geometry(boxes, expanded);
    }
}
