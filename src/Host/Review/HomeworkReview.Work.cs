using System.Text.Json;
using ReviewWork;

namespace Exercita.Host.PhotoReviews;

public sealed partial class HomeworkReview
{
    private static bool IsWork(string op) => op is "status" or "feedback" or "withdraw" or "claim" or "renew" or "resolve" or "feedback-context";

    private ReviewQueueStore Queue(Scope s) => new(db, "exercita", s.Student.ToString(), s.Body.Kind,
        s.Subjects, s.Actor, s.Grant, s.Body.Id, s.Body.Work ?? new());

    private static void CheckTarget(Ticket? target, Guid?[] pages)
    {
        if (target != null && (target.Page < 0 || target.Page > pages.Length ||
            target.EditToken.HasValue && (target.Page < 1 || target.EditToken != pages[target.Page - 1])))
            throw new ReviewConflict("Feedback target changed.");
    }

    private async Task<ReviewQueueStore.Row?> CheckSubmissionAsync(Scope s, string version, Preview[] pages, CancellationToken ct)
    {
        if (s.Body.Work == null) return null;
        var queue = Queue(s);
        var task = await queue.Lock(ct);
        queue.Require(task, version);
        var target = ReviewQueueStore.Target(task!);
        if (s.Body.Questions != null && target.Category != "initial" &&
            (s.Body.Work.Category != target.Category || target.Category is "crop" or "wrongCrop" or "cause" ||
             ReviewQueueStore.Suggestion(target.Category!)))
            throw new ReviewConflict("Use the operation and category of the claimed feedback.");
        if (target.Page > 0 && !pages.Any(p => !p.Keep && p.Position == target.Page) ||
            target.Reference != null && !pages.Any(p => !p.Keep && (target.Page == 0 || target.Page == p.Position)
                && p.Changed?.Contains(target.Reference) == true))
            throw new ReviewConflict("Feedback target was not revised.");
        return task;
    }

    private Task FinishAsync(Scope s, ReviewQueueStore.Row task, Validation validation, CancellationToken ct) =>
        Queue(s).Finish(task, new { decision = "corrected", reason = s.Body.Work?.Reason, verified = true,
            validation.Mode, validation.Deferred, validation.Positions }, ct);
}
