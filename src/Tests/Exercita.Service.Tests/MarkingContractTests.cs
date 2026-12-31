using static Exercita.Host.PhotoReviews.HomeworkReview;

namespace Exercita.Service.Tests;

public sealed class MarkingContractTests
{
    private readonly Area stem = new(Guid.NewGuid(), .1, .2, .8, .5);
    private readonly Area work = new(Guid.NewGuid(), .3, .4, .7, .8);

    [Fact]
    public void CapacityAndMalformedEvidenceAreReportedTogether()
    {
        var answers = Enumerable.Range(1,151).Select(i =>
            new Response(Guid.NewGuid(), i.ToString(), "correct", stem)).ToArray();
        answers[0] = answers[0] with { Judgement = "wrong", Reason = "two\nlines", Targets = [null!] };
        var issues = ValidateMarking([new(Guid.NewGuid(),false,[stem],answers)],[stem.SourceId],[3]);
        Assert.Contains(issues, p => p.Code == "PAGE_CAPACITY" && p.AnswerRef == "151");
        Assert.Contains(issues, p => p.Code == "INVALID_REASON");
        Assert.Contains(issues, p => p.Code == "INVALID_TARGET");
    }

    [Fact]
    public void SeparateWorkPageMustBeAuthorizedAndBoundToTheAnswer()
    {
        var answer = new Response(Guid.NewGuid(), "1", "wrong", stem, Reason: "Sign", Hint: "Check the sign.",
            Basis: new("other", "Signed sum"), Target: work, EvidenceRegions: [work]);
        var question = new Question(Guid.NewGuid(), false, [stem], [answer]);
        List<Problem> Check(Response a) => ValidateMarking([question with { Answers = [a] }], [stem.SourceId, work.SourceId], [2]);
        Assert.Empty(Check(answer));
        Assert.Contains(Check(answer with { EvidenceRegions = null }), p => p.Code == "UNBOUND_TARGET");
        Assert.Contains(Check(answer with { Target = work with { SourceId = Guid.NewGuid() } }), p => p.Code == "INVALID_TARGET");
        Assert.Contains(Check(answer with { Target = null }), p => p.Code == "TARGET_REQUIRED");
        Assert.Contains(Check(answer with { Hint = new string('x', 61) }), p => p.Code == "HINT_REQUIRED");
        Assert.Contains(Check(answer with { Basis = null }), p => p.Code == "BASIS_REQUIRED");
        Assert.Contains(Check(answer with { Position = stem with { X0 = -1 } }), p => p.Code == "INVALID_POSITION");
        var omission = answer with { Judgement = "incomplete", Target = null, Anchor = work, Relation = "after" };
        Assert.Empty(Check(omission));
        Assert.Contains(Check(omission with { Relation = null }), p => p.Code == "INVALID_TARGET");
    }

    [Fact]
    public void MissingIsDistinctFromUnclearAndResponseIdentityCannotBeShared()
    {
        var blank = new Response(Guid.NewGuid(), "1", "missing", stem,
            Hint: "Answer here.", Basis: new("other", "Complete blank line."));
        var uncertain = new Response(Guid.NewGuid(), "2", "unclear", null, Reason: "Not visible.");
        var correct = new Response(Guid.NewGuid(), "3", "correct", work, ReferenceAnswer: "5");
        var whole = new Question(Guid.NewGuid(), false, [stem, work], [blank, uncertain, correct]);
        var deferred = new Question(Guid.NewGuid(), true, [stem], [blank with { EvidenceId = Guid.NewGuid(), Ref = "4" }]);
        var noError = new Question(Guid.NewGuid(), false, [stem], [uncertain, correct]);
        List<Problem> Check(params Question[] q) => ValidateMarking(q, [stem.SourceId, work.SourceId], [2]);
        Assert.Empty(Check(whole, deferred));
        Assert.Contains(Check(whole, noError), p => p.Code == "INVALID_ANSWER_ID");
        Assert.Contains(Check(whole, whole), p => p.Code == "INVALID_QUESTION_ID");
        Assert.Contains(Check(whole with { Answers = [blank with { StudentAnswer = "8" }] }), p => p.Code == "NOT_BLANK");
        Assert.Contains(Check(whole with { Answers = [blank with { Position = null }] }), p => p.Code == "INVALID_POSITION");
        Assert.Contains(Check(whole with { Answers = [uncertain with { Reason = null }] }), p => p.Code == "UNCERTAINTY_REASON_REQUIRED");
        Assert.Contains(Check(whole with { Answers = [correct with { Hint = "Good" }] }), p => p.Code == "COMMENT_FORBIDDEN");
        var collected = new HashSet<Guid>();
        Assert.Equal(whole, Assert.Single(Candidates("exam", [whole, deferred, noError], collected, false)));
        Assert.Equal(2, Candidates("worksheet", [whole, deferred, noError], collected, true).Count());
        Assert.Empty(Candidates("repractice", [whole], collected, true));
        collected.Add(whole.Id);
        Assert.Empty(Candidates("homework", [whole, deferred, noError], collected, false));
    }
}
