namespace Exercita.Domain.Models;

public static class Practice
{
    public const string Kind = "MistakeRepractice";
    public const string Pending = "pending", Submitted = "submitted", Grading = "grading", Failed = "failed",
        Review = "review", Completed = "completed", Canceled = "canceled";
    public const int Capacity = 100, PaperLimit = 20;
    public record Source(Guid Id, string StudentId, int Subject, int Grade, string? QuestionId,
        DateTimeOffset CollectedAt, DateTimeOffset Revision, string? RootCause, Guid? ExamId = null, string? Statement = null)
    {
        public Guid Key => Guid.TryParse(QuestionId, out var id) ? id : Guid.Empty;
    }
    public record Picture(string Key, string Path, decimal PrintWidthMm);
    public record Question(Guid Id, int Subject, int Type, string Content, string ContentFormat, string[] Options,
        string[] PicturePaths, decimal AnswerSpaceMm, string UpdatedAt, Picture[]? Pictures = null,
        long? LayoutRevision = null);
    public record LayoutEdit(Guid Id, long LayoutRevision, decimal? AnswerSpaceMm, Dictionary<string, decimal> PictureWidthsMm);
    private static bool ValidWidth(string key, decimal width) =>
        key.Length == 64 && key.All(char.IsAsciiHexDigit) && width is >= 1 and <= 182;

    public record Choice(Guid Id, bool Selected, decimal? SpaceMm = null, bool BreakBefore = false,
        Dictionary<string, decimal>? PictureWidthsMm = null)
    {
        public Picture[]? ForPrint(Picture[]? pictures) =>
            pictures?.Select(p => PictureWidthsMm != null && PictureWidthsMm.TryGetValue(p.Key, out var width)
                ? p with { PrintWidthMm = width } : p).ToArray();

        public LayoutEdit? LayoutChange(Question question)
        {
            if (!Selected || Id != question.Id || question.LayoutRevision is not long revision) return null;
            var space = SpaceMm is >= 0 && SpaceMm != question.AnswerSpaceMm ? SpaceMm : null;
            var widths = new Dictionary<string, decimal>();
            foreach (var picture in question.Pictures ?? [])
                if (PictureWidthsMm != null && PictureWidthsMm.TryGetValue(picture.Key, out var width)
                    && width != picture.PrintWidthMm && ValidWidth(picture.Key, width))
                    widths.Add(picture.Key, width);
            return space == null && widths.Count == 0 ? null : new(Id, revision, space, widths);
        }
    }
    public sealed class Draft
    {
        public string Title { get; set; } = "";
        public List<Choice> Items { get; set; } = [];

        public int Remaining => Capacity - Items.Count;
        public void Add(IEnumerable<Guid> ids)
        {
            var adding = ids.Except(Items.Select(x => x.Id)).ToArray();
            Require(adding.Length <= Remaining, $"待组卷列表还可加入 {Remaining} 道题");
            int selected = Items.Count(x => x.Selected);
            Items.AddRange(adding.Select(id => new Choice(id, selected++ < PaperLimit)));
        }

        public void Edit(List<Choice> items, string title)
        {
            Require(items.All(i => i.SpaceMm is not < 0 && Items.Any(x => x.Id == i.Id))
                && items.DistinctBy(i => i.Id).Count() == items.Count && title.Length <= 100, "无效的组卷设置");
            Require(items.Count(i => i.Selected) <= PaperLimit, "每份试卷最多 20 道题");
            Require(items.All(i => i.PictureWidthsMm == null || i.PictureWidthsMm.All(pair =>
                ValidWidth(pair.Key, pair.Value))),
                "每张配图的打印宽度应为 1 至 182 毫米");
            Items = items;
            Title = title;
        }

        public void Consume()
        {
            Items = Items.Where(x => !x.Selected).Select((x, i) => x with { Selected = i < PaperLimit }).ToList();
            Title = "";
        }
    }

    public record Part(string Label, string Response, string Verdict);
    public record Crop(int Page, double X, double Y, double W, double H);
    public sealed record Result(Part[] Parts, Crop[] Crops, string Answer, string Solution, string Cause, string Trend)
    {
        public string Outcome => Parts.Length == 0 || Parts.Any(p => p.Verdict is not ("correct" or "wrong" or "blank"))
            ? "uncertain" : Parts.All(p => p.Verdict == "correct") ? "correct"
            : Parts.All(p => p.Verdict == "blank") ? "blank" : "wrong";
    }
    public record Region(int Start, int End);
    public record Item(Guid Id, int Number, Guid[] Sources, Region Region)
    {
        public Result? Result { get; set; }
    }
    public record Photo(Guid Part, string Digest, string? UploadDigest = null);
    public sealed class Paper
    {
        public Guid Id { get; init; }
        public string Title { get; init; } = "";
        public string Creator { get; init; } = "";
        public string Owner { get; init; } = "";
        public int Subject { get; init; }
        public string StudentId { get; init; } = "";
        public DateTimeOffset AssignedAt { get; init; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? Deadline { get; init; }
        public DateTimeOffset? SubmittedAt { get; set; }
        public DateTimeOffset? ConfirmedAt { get; set; }
        public string? Confirmer { get; set; }
        public Guid[] AutoAccepted { get; set; } = [];
        [System.Text.Json.Serialization.JsonIgnore]
        public HashSet<Guid> Disputed { get; } = [];
        public bool EffectiveFor(Guid id) => !Disputed.Contains(id) &&
            (State == Completed || State == Review && AutoAccepted.Contains(id)) &&
            Items.Any(i => i.Id == id && i.Result?.Outcome is "correct" or "wrong" or "blank");
        public string Comment { get; set; } = "";
        public string Digest { get; init; } = "";
        public string[] Locators { get; init; } = [];
        public List<Item> Items { get; init; } = [];
        public Dictionary<int,Photo> Pages { get; init; } = [];
        public string State { get; set; } = Pending;
        public Guid? RunId { get; set; }
        public bool Open => State is not (Completed or Canceled);
        public bool CanUpload => State is Pending or Submitted or Failed;
        public int PageCount => Locators.Length;

        public void Submit()
        {
            Require(CanUpload && PageCount > 0 && Enumerable.Range(1, PageCount).All(Pages.ContainsKey), "请上传完整答卷");
            SubmittedAt = DateTimeOffset.UtcNow;
            State = Submitted;
        }
        public void Start()
        {
            Require(State is Submitted or Failed, "当前状态不能启动批改");
            State = Grading;
            RunId = Guid.NewGuid();
        }
        public void Confirm(string actor)
        {
            Require(State == Review && Items.Count > 0 && Items.All(x => x.Result != null && x.Result.Outcome != "uncertain"),
                "请先人工判定所有不确定的小问");
            Confirmer = actor;
            ConfirmedAt = DateTimeOffset.UtcNow;
            State = Completed;
        }
    }

    public record Stats(int Original, int Attempts, int Wrong, int Blank, DateTimeOffset? Latest,
        string? Outcome, string Effective, bool Open, DateTimeOffset Age)
    {
        public int Priority => Effective switch { "wrong" => 0, "blank" => 1, "new" => 2, _ => 3 };
    }
    public static Stats Progress(IEnumerable<Source> originals, IEnumerable<Paper> papers, Guid key)
    {
        var sources = originals.DistinctBy(s => s.Id).ToList();
        var matching = papers.Where(p => p.Items.Any(i => i.Id == key)).ToList();
        var history = matching.Where(p => p.EffectiveFor(key)).OrderByDescending(p => p.SubmittedAt)
            .ThenByDescending(p => p.Id).ToList();
        var results = history.Select(p => p.Items.Single(i => i.Id == key).Result!.Outcome).ToArray();
        var last = history.FirstOrDefault()?.SubmittedAt;
        var outcome = results.FirstOrDefault();
        var fresh = sources.Where(s => last == null || s.CollectedAt > last).ToArray();
        var effective = outcome == null || outcome == "correct" && fresh.Length > 0 ? "new" : outcome;
        return new(sources.Count, results.Count(x => x is "correct" or "wrong"), results.Count(x => x == "wrong"),
            results.Count(x => x == "blank"), last, outcome, effective, matching.Any(p => p.Disputed.Contains(key) || p.Open && !p.EffectiveFor(key)),
            effective == "new" && fresh.Length > 0 ? fresh.Min(s => s.CollectedAt) : last ?? DateTimeOffset.MinValue);
    }
    public static void Require(bool ok, string error)
    {
        if (!ok) throw new PracticeConflict(error);
    }
}

public sealed class PracticeConflict(string message) : Exception(message);
