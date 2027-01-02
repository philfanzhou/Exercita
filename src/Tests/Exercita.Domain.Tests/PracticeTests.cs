using Xunit;
using Exercita.Domain.Models;
using static Exercita.Domain.Models.Practice;

namespace Exercita.Domain.Tests;

public class PracticeTests
{
    [Fact]
    public void LayoutChangesIncludeOnlySelectedDifferencesForCurrentPictureKeys()
    {
        var id = Guid.NewGuid();
        var a = new string('A', 64);
        var b = new string('B', 64);
        var old = new string('C', 64);
        var question = new Question(id, 2, 1, "stem", "plain", [], [], 5, "v1",
            [new(a, "one", 80), new(b, "two", 50)], 123);
        var choice = new Choice(id, true, 5, true, new() { [a] = 80, [old] = 60 });
        Assert.Null(choice.LayoutChange(question));
        var edited = choice with { SpaceMm = 0, PictureWidthsMm = new() { [a] = 80, [b] = 61.5m, [old] = 97 } };
        var change = edited.LayoutChange(question)!;
        Assert.Equal(0m, change.AnswerSpaceMm);
        Assert.Equal(123, change.LayoutRevision);
        Assert.Equal(new KeyValuePair<string, decimal>(b, 61.5m), Assert.Single(change.PictureWidthsMm));
        Assert.Null((edited with { Selected = false }).LayoutChange(question));
        Assert.Null(edited.LayoutChange(question with { LayoutRevision = null }));
        Assert.Null((edited with { SpaceMm = null }).LayoutChange(question)!.AnswerSpaceMm);
    }

    [Fact]
    public void InvalidStoredSettingsCannotBecomeCatalogDefaults()
    {
        var a = new string('A', 64);
        var b = new string('B', 64);
        var question = new Question(Guid.NewGuid(), 2, 1, "stem", "plain", [], [], 5, "v1",
            [new(a, "one", 80), new(b, "two", 50)], 123);
        var choice = new Choice(question.Id, true, -1, PictureWidthsMm: new() { [a] = 0, [b] = 183 });
        Assert.Null(choice.LayoutChange(question));
        var mixed = choice with { PictureWidthsMm = new() { [a] = 60, [b] = 183 } };
        Assert.Null(mixed.LayoutChange(question with { Id = Guid.NewGuid() }));
        var edit = Assert.IsType<LayoutEdit>(mixed.LayoutChange(question));
        Assert.Null(edit.AnswerSpaceMm);
        Assert.Equal(new KeyValuePair<string, decimal>(a, 60), Assert.Single(edit.PictureWidthsMm));
    }

    [Fact]
    public void PictureWidthsBelongToOneDraftAndDoNotTransferToReplacementImages()
    {
        var key = new string('A', 64);
        var other = new string('B', 64);
        Picture[] pictures = [new(key, "a", 80m), new(other, "b", 35m)];
        var draft = new Draft();
        draft.Add([Guid.NewGuid()]);
        var choice = draft.Items.Single() with { PictureWidthsMm = new() { [key] = 61.5m } };
        draft.Edit([choice], "Physics");
        var rendered = choice.ForPrint(pictures)!;
        Assert.Equal(61.5m, rendered[0].PrintWidthMm);
        Assert.Equal(35m, rendered[1].PrintWidthMm);
        Assert.Equal(80m, pictures[0].PrintWidthMm);
        Assert.Equal(90m, choice.ForPrint([new(new string('C', 64), "c", 90m)])![0].PrintWidthMm);
        Assert.Null(choice.ForPrint(null));
        foreach (var width in new[] { -1m, 0m, 183m })
            Assert.Throws<PracticeConflict>(() => draft.Edit([choice with { PictureWidthsMm = new() { [key] = width } }], ""));
    }

    [Fact]
    public void CapacityAndPublicationRetainUnselectedRows()
    {
        var list = new Draft();
        var ids = Enumerable.Range(0, 100).Select(_ => Guid.NewGuid()).ToArray();
        list.Add(ids.Concat(ids));
        Assert.Equal(100, list.Items.Count);
        Assert.Equal(20, list.Items.Count(x => x.Selected));
        Assert.Throws<PracticeConflict>(() => list.Add([Guid.NewGuid()]));
        list.Consume();
        Assert.Equal(ids.Skip(20).Take(20), list.Items.Where(x => x.Selected).Select(x => x.Id));
    }

    [Theory]
    [InlineData("correct", "correct", "correct")]
    [InlineData("correct", "blank", "wrong")]
    [InlineData("blank", "blank", "blank")]
    [InlineData("wrong", "uncertain", "uncertain")]
    public void Rollup(string a, string b, string expected) =>
        Assert.Equal(expected, new Result([new("a", "", a), new("b", "", b)], [], "", "", "", "").Outcome);

    [Fact]
    public void ReturnNeedsAsManyPhotosAsPagesAndTakesExtraSheets()
    {
        static Photo Shot(string digest) => new(Guid.NewGuid(), digest);
        var first = new Item(Guid.NewGuid(), 1, [], new(1, 1));
        var last = new Item(Guid.NewGuid(), 2, [], new(3, 3));
        var paper = new Paper { Locators = ["a", "b", "c"], Items = [first, last] };
        paper.AddExtra(Shot("sheet"));
        paper.Place(1, Shot("one"));
        // The printed page takes its own number and the sheet moves on.
        Assert.Equal("one", paper.Pages[1].Digest);
        Assert.Equal("sheet", paper.Pages[2].Digest);
        Assert.Throws<PracticeConflict>(() => paper.Submit());

        paper.AddExtra(Shot("unread page"));
        paper.Submit();
        Assert.Equal([1, 2, 3], paper.Pages.Keys.Order());
        Assert.True(paper.Covers(first, 2));
        Assert.True(paper.Covers(last, 3));
        Assert.False(paper.Covers(last, 1));

        paper.Place(3, Shot("three"));
        Assert.Equal(["one", "sheet", "three", "unread page"], paper.Pages.OrderBy(p => p.Key).Select(p => p.Value.Digest));
        Assert.Equal("three", paper.Place(3, Shot("again"))!.Digest);
        Assert.Equal("sheet", paper.Remove(2)!.Digest);
        Assert.Equal(["one", "unread page", "again"], paper.Pages.OrderBy(p => p.Key).Select(p => p.Value.Digest));
        Assert.True(paper.Returned);
        Assert.Null(paper.Remove(9));
        paper.Remove(1);
        Assert.Throws<PracticeConflict>(() => paper.Submit());
        Assert.Throws<PracticeConflict>(() => paper.Place(4, Shot("other")));
    }

    [Fact]
    public void ExtraSheetsAreLimited()
    {
        var paper = new Paper { Locators = ["a"] };
        for (var i = 0; i < ExtraLimit; i++) paper.AddExtra(new(Guid.NewGuid(), $"{i}"));
        Assert.Throws<PracticeConflict>(() => paper.AddExtra(new(Guid.NewGuid(), "over")));
        paper.Place(1, new(Guid.NewGuid(), "page"));
        Assert.Equal(ExtraLimit + 1, paper.Pages.Count);
    }

    [Fact]
    public void OneConfirmationAndReopeningUseSubmissionOrder()
    {
        var id = Guid.NewGuid();
        var paper = new Paper { Locators = ["a","b"], Items = [new(id,1,[],new(1,2))] };
        Assert.Throws<PracticeConflict>(()=>paper.Submit());
        paper.Pages[1] = new(Guid.NewGuid(),"a");
        paper.Pages[2] = new(Guid.NewGuid(),"b");
        paper.Submit();
        paper.Start();
        Assert.False(paper.CanUpload);
        paper.State = Review;
        Assert.Throws<PracticeConflict>(()=>paper.Confirm("student"));
        paper.Items[0].Result = new([new("1","","correct")], [], "", "", "", "");
        paper.Confirm("teacher");
        Assert.Throws<PracticeConflict>(()=>paper.Confirm("student"));
        var next = new Source(Guid.NewGuid(),"s",2,7,id.ToString(),paper.SubmittedAt!.Value.AddDays(1),default,null);
        var progress = Progress([next,next],[paper],id);
        Assert.Equal("new", progress.Effective);
        Assert.Equal(1, progress.Attempts);
        Assert.Equal(1, progress.Original);
        paper.Items[0].Result = new([new("1","","blank")], [], "", "", "", "");
        Assert.Equal(0,Progress([next],[paper],id).Attempts);
        Assert.Equal("blank",Progress([next],[paper],id).Effective);
    }
}
