namespace Exercita.Host.PhotoReviews;

public sealed partial class HomeworkReview
{
    public sealed record Region(string Id, Target Box, string Proof, string[]? Slots = null, int? Expected = null);
    public sealed record Resolution(string Id, string State, string Proof);
    public sealed record Signal(string Kind, Target Box, double[] Rows)
    {
        public Target InspectionArea(IReadOnlyList<Target> boxes)
        {
            // A ruled run can cover only part of a vocabulary column. Expand
            // only if several answers are present, all on the opposite side.
            if (Kind == "ruled" && boxes.Count >= 3)
            {
                if (Box.X + Box.Width / 2 < .45 && boxes.All(b => b.X + b.Width / 2 >= .5))
                    return new(0, 0, .5, 1);
                if (Box.X + Box.Width / 2 > .55 && boxes.All(b => b.X + b.Width / 2 < .5))
                    return new(.5, 0, .5, 1);
            }
            var top = Math.Max(0, Box.Y - Box.Height * .65);
            return Box with { Y = top, Height = Math.Min(1, Box.Y + Box.Height * 1.45) - top };
        }

        // Box includes generous context for cropping. Only credit the measured
        // row centers. One answer in the surrounding gutter cannot clear a run.
        public bool IsRepresentedBy(IEnumerable<Target> boxes)
        {
            if (Rows.Length < 2) return false;
            var pitch = (Rows[^1] - Rows[0]) / (Rows.Length - 1);
            if (pitch <= 0) return false;
            var centers = boxes.Where(b =>
                Math.Min(b.X + b.Width, Box.X + Box.Width) - Math.Max(b.X, Box.X) >=
                    .35 * Math.Min(b.Width, Box.Width))
                .Select(b => b.Y + b.Height / 2).Order().ToList();
            var represented = 0;
            foreach (var row in Rows)
            {
                int hit = centers.FindIndex(y => Math.Abs(row - y) <= pitch * .65);
                if (hit < 0) continue;
                centers.RemoveAt(hit);
                represented++;
            }
            return represented * 2 >= Rows.Length;
        }
    }
    public sealed record Gap(string Id, string Reason, Target Box, string[] Missing, int? Count);
    public sealed record Inventory(string Version, string Status, Region[] Regions, Gap[] Gaps,
        Resolution[] Resolutions, int Reviewed, int Pending, string[] Recovered);
    private sealed record Checkpoint(Inventory Inventory, Answer[]? Decisions, int Round);

    private static bool Covers(Target area, Target b) =>
        b.X + b.Width / 2 >= area.X && b.X + b.Width / 2 <= area.X + area.Width &&
        b.Y + b.Height / 2 >= area.Y && b.Y + b.Height / 2 <= area.Y + area.Height;

    private static Gap[] Missing(Region[] regions, Observation[] positions, Signal[] signals)
    {
        if (regions.Length > 40 || regions.Any(r => r == null || !Short(r.Id, 48) || r.Id.StartsWith('$') ||
            !ValidBox(r.Box) || !Short(r.Proof, 160) || r.Expected is < 1 or > 150 ||
            r.Slots is { Length: 0 or > 150 } || r.Slots?.Any(s => !Short(s, 60)) == true ||
            r.Expected.HasValue && r.Slots != null && r.Expected != r.Slots.Length) ||
            regions.DistinctBy(r => r.Id).Count() != regions.Length)
            throw new ReviewConflict("Invalid coverage region, scope proof or expected positions.");
        var slots = regions.SelectMany(r => r.Slots ?? []).ToArray();
        if (slots.Length > 150 || slots.Distinct().Count() != slots.Length)
            throw new ReviewConflict("Use unique page-local slot refs.");
        // A partial visual cue must not restrict recovery on an unobserved page.
        // Keep declared slots authoritative when an inventory is available.
        if (positions.Length == 0 && regions.Length == 0)
            return [new("$page", "emptyPage", new(0, 0, 1, 1), [], null)];
        var gaps = new List<Gap>();
        var assigned = new HashSet<string>();
        foreach (var r in regions.OrderByDescending(r => r.Slots != null).ThenBy(r => r.Box.Width * r.Box.Height))
        {
            var covered = positions.Select(p => p.Reading).Where(p =>
                (r.Slots == null || r.Slots.Contains(p.Ref)) && Covers(r.Box, p.Box) && assigned.Add(p.Ref))
                .Select(p => p.Ref).ToHashSet();
            var missing = r.Slots?.Except(covered).ToArray() ?? [];
            int? count = r.Expected ?? r.Slots?.Length;
            if (missing.Length > 0 || covered.Count < (count ?? 1))
                gaps.Add(new(r.Id, "unaccountedSlots", r.Box, missing, count - covered.Count));
        }

        // A numeric skip alone is legitimate. Require two neighboring rows with the
        // same pitch, aligned boxes and a corresponding physical hole.
        var numbered = positions.Select(p => p.Reading).Where(r => r.Scope != "excluded" &&
            r.Ref == r.Question && int.TryParse(r.Ref, out var n) && n is > 0 and < 1000 &&
            r.Ref == n.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .ToDictionary(r => int.Parse(r.Ref, System.Globalization.CultureInfo.InvariantCulture), r => r.Box);
        foreach (var (n, a) in numbered)
        {
            if (!numbered.TryGetValue(n - 1, out var prev) || numbered.ContainsKey(n + 1) ||
                !numbered.TryGetValue(n + 2, out var b) || !numbered.TryGetValue(n + 3, out var next)) continue;
            var pitch = (b.Y - a.Y) / 2;
            if (pitch < .008 || pitch > .15 || Math.Abs(a.Y - prev.Y - pitch) > pitch * .32 ||
                Math.Abs(next.Y - b.Y - pitch) > pitch * .32 ||
                new[] { prev, b, next }.Any(t => Math.Abs(t.X - a.X) > .035)) continue;
            var key = (n + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var box = new Target(Math.Max(0, a.X - .03), a.Y + pitch * .72,
                Math.Min(1 - Math.Max(0, a.X - .03), a.Width + .06), pitch * 1.25);
            if (regions.Any(r => r.Slots != null && Covers(r.Box, box)) || slots.Contains(key) || positions.Any(p => Covers(box, p.Reading.Box)) ||
                gaps.Any(g => Intersects(g.Box, box))) continue;
            gaps.Add(new($"$row{key}", "rowGap", box, [key], 1));
        }

        var boxes = positions.Select(p => p.Reading.Box).ToArray();
        foreach (var (i, signal) in signals.Index())
        {
            if (signal.IsRepresentedBy(boxes) ||
                gaps.Any(g => Intersects(g.Box, signal.Box))) continue;
            gaps.Add(new($"$area{i}", signal.Kind, signal.InspectionArea(boxes), [], null));
        }
        return gaps.ToArray();
    }

    private (IResult? Reply, Input Input) Cover(string operation, string snapshot, Input input, Page page, int count,
        Draft? prior)
    {
        var checkpoint = prior?.Checkpoint;
        if (input.BaseEditToken.HasValue || input.BasePreviewToken.HasValue ||
            prior != null && (checkpoint == null || input.Regions != null) ||
            prior == null && (input.Regions == null || input.Repair || input.DraftToken != null) ||
            !input.Repair && (input.Resolutions != null || prior != null && input.Readings != null))
            throw new ReviewConflict("Start a new coverage draft or repair the supplied draft.");
        var regions = input.Regions ?? checkpoint!.Inventory.Regions;
        var old = prior?.Positions ?? [];
        var extra = input.Readings is { Length: > 0 } readings
            ? ReadPositions(readings, page, snapshot, count).Positions : [];
        var positions = old.Concat(extra).ToArray();
        if (positions.Length > 150 || positions.DistinctBy(p => p.Reading.Ref).Count() != positions.Length)
            throw new ReviewConflict("Duplicate or excessive positions in coverage repair.");

        var decisions = input.Answers;
        var resolutions = checkpoint?.Inventory.Resolutions ?? [];
        var recovered = checkpoint?.Inventory.Recovered ?? [];
        var round = checkpoint?.Round ?? 0;
        if (input.Repair)
        {
            var gaps = checkpoint!.Inventory.Gaps;
            var resolved = input.Resolutions ?? [];
            if (++round > 2 || gaps.Length == 0 || extra.Length + resolved.Length == 0 ||
                resolved.Length > gaps.Length || resolved.Any(r => r == null || !Short(r.Proof, 160) ||
                    r.State is not ("noResponse" or "outsideScope" or "pending") ||
                    !gaps.Any(g => g.Id == r.Id && (g.Reason != "unaccountedSlots" || r.State == "pending"))) ||
                resolved.DistinctBy(r => r.Id).Count() != resolved.Length)
                throw new ReviewConflict("Resolve only open visual gaps. Supply missing slots or record uncertainty.");
            foreach (var p in extra)
            {
                var r = p.Reading;
                if (!gaps.Any(g => Covers(g.Box, r.Box) && (g.Missing.Length == 0 || g.Missing.Contains(r.Ref)) &&
                    resolved.All(s => s.Id != g.Id)) ||
                    old.Any(a => a.Reading.Box == r.Box ||
                        (a.Reading.Fragments ?? []).Any(f => f.Purpose == "insertion" &&
                            (r.Fragments ?? []).Any(b => b.Purpose == "insertion" && b.Region == f.Region))))
                    throw new ReviewConflict("Repair outside open region or conflicting evidence.");
            }
            if (checkpoint.Decisions == null && old.Any(p => p.Reading.Scope != "excluded"))
                throw new ReviewConflict("Check initial decisions before incremental repair.");
            decisions = (checkpoint.Decisions ?? []).Concat(input.Answers ?? []).ToArray();
            resolutions = [.. resolutions, .. resolved];
            recovered = [.. recovered, .. extra.Select(p => p.Reading.Ref)];
        }
        else if (checkpoint?.Decisions != null && decisions is null or { Length: 0 })
            decisions = checkpoint.Decisions;

        if (regions.Any(r => r != null && r.Expected.HasValue && r.Slots == null && ValidBox(r.Box) &&
            positions.Count(p => Covers(r.Box, p.Reading.Box)) > r.Expected))
            throw new ReviewConflict("More observations than declared. Reconcile the region inventory.");
        var remaining = Missing(regions, positions, page.Signals)
            .Where(g => resolutions.All(r => r.Id != g.Id)).ToArray();
        var draft = new Draft(page, positions);
        var issues = new List<string>();
        var checking = operation == "prepare" || input.CheckOnly;
        var active = positions.Where(p => p.Reading.Scope != "excluded").ToArray();
        var incomplete = checking && (decisions is null or { Length: 0 }) && active.Length != 0;
        var answers = incomplete ? [] : Assess(draft, decisions ?? [], issues);
        var pending = answers.Count(a => a.Judgement == "unclear") + resolutions.Count(r => r.State == "pending");
        var declared = regions.Length > 0 && regions.All(r => r.Slots != null) &&
            regions.Sum(r => r.Slots!.Length) == positions.Length;
        var status = remaining.Length > 0 ? "partial" : incomplete || pending > 0 ? "pending" :
            active.Length == 0 ? "notApplicable" : declared ? "complete" : "checked";
        var inventory = new Inventory("coverage-1", status, regions, remaining, resolutions,
            incomplete ? 0 : active.Length - answers.Count(a => a.Judgement == "unclear"), pending, recovered);
        var ready = !incomplete && issues.Count == 0 && remaining.Length == 0;
        if (checking)
        {
            var next = draft with { Checkpoint = new(inventory, incomplete || issues.Count > 0 ? null : decisions, round) };
            return (Reply(new { draftToken = drafts.Put(snapshot, next), positions, coverage = inventory,
                issues, ready, remainingRepairs = 2 - round }), input);
        }
        if (!ready) throw new ReviewConflict("Unresolved coverage or evidence. Run checkOnly first.");
        return (null, input with { Answers = answers, Coverage = inventory,
            NoAnswersReason = answers.Length > 0 ? null : pending > 0 ? "unreadable" : input.NoAnswersReason ?? "promptOnly",
            Excluded = positions.Where(p => p.Reading.Scope == "excluded").ToArray() });
    }
}
