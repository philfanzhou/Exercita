using Xunit;
using Exercita.Domain.Models;
using static Exercita.Domain.Models.Practice;

namespace Exercita.Domain.Tests;

public class PracticeTests
{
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
