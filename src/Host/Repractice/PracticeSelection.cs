using System.Security.Cryptography;
using System.Text.Json;
using Exercita.Database.Entities;
using Microsoft.EntityFrameworkCore;
using static Exercita.Domain.Models.Practice;
using static Exercita.Host.Repractice.PracticeProviders;

namespace Exercita.Host.Repractice;

public sealed partial class PracticeApi
{
    private sealed record Dispute(Guid Task, string Target);
    private sealed record Preview(string Fingerprint, Guid[] Questions, Region[] Ranges, int Count, string Digest, string Creator,
        string? Renderer = null);
    private sealed record Plan(string Fingerprint, int Version, object Request);
    private sealed record Rendered(byte[] Pdf, Region[] Ranges, int Count);
    private PracticeDocument? pendingLayout;
    /// <summary>A layout nobody has made yet. It runs after the transaction, which then resumes with <see cref="finished"/>.</summary>
    private Plan? plan;
    private (string Fingerprint, Rendered Layout)? finished;

    private PracticeDocument New(string kind, int subject)
    {
        var doc = new PracticeDocument { Kind = kind, Subject = subject, Owner = scope.Owner, StudentId = scope.StudentId };
        db.PracticeDocuments.Add(doc);
        return doc;
    }

    private async Task<IResult> SelectionAsync(string op)
    {
        var input = Body;
        if (op is not ("book" or "add") && !scope.Subjects.Contains(input.Subject)) return Forbidden();
        if (op == "publish" && await Papers.AnyAsync(x => x.Id == input.Id && x.Owner == scope.Owner, token))
            return Ok(new { input.Id });
        // Layout edits can only retain/reorder IDs already present in the versioned list.
        // Recheck eligibility at preview and publication instead of resolving all images on every keystroke.
        if (op == "save")
        {
            var saved = await Lists.SingleOrDefaultAsync(d => d.Subject == input.Subject, token);
            if (saved == null && input.Version == 0 && input.Items.Count == 0) saved = New("list", input.Subject);
            if (saved == null) return Results.NotFound();
            CheckVersion(saved, input.Version);
            var layout = saved.Read<Draft>();
            layout.Edit(input.Items, input.Title?.Trim() ?? "");
            saved.Write(layout);
            return Ok(new { saved.Version });
        }
        var sources = prefetchedSources;
        var catalog = prefetchedCatalog;
        if (sources == null || catalog == null)
        {
            sources = await providers.SourcesAsync(scope.StudentId, scope.Subjects, token);
            catalog = await providers.CatalogAsync(sources.Select(s => s.Key), token);
        }
        var originals = sources.Where(s => catalog.GetValueOrDefault(s.Key)?.Subject == s.Subject)
            .GroupBy(s => s.Key).ToDictionary(g => g.Key, g => g.ToArray());
        var lists = (await Lists.ToListAsync(token)).ToDictionary(d => d.Subject);
        var drafts = lists.ToDictionary(x => x.Key, x => x.Value.Read<Draft>());
        foreach (var (subject, saved) in drafts)
            if (saved.Items.RemoveAll(i => !originals.ContainsKey(i.Id) || catalog[i.Id].Subject != subject) > 0)
                lists[subject].Write(saved);

        if (op == "add")
        {
            var ids = input.Ids.Distinct().ToArray();
            Require(ids.Length > 0 && ids.All(originals.ContainsKey), "请选择已关联题库的错题");
            var groups = ids.GroupBy(id => catalog[id].Subject).ToList();
            var issues = new List<string>();
            foreach (var group in groups)
            {
                var saved = drafts.GetValueOrDefault(group.Key) ?? new Draft();
                if (group.Except(saved.Items.Select(x => x.Id)).Count() > saved.Remaining)
                    issues.Add($"学科 {group.Key} 还可加入 {saved.Remaining} 道题");
            }
            Require(issues.Count == 0, string.Join("，", issues));
            if (input.Token == "recommend")
            {
                var active = await Papers.Where(d => d.State != Completed && d.State != Canceled).ToListAsync(token);
                Require(!active.Any(d => d.Read<Paper>().Items.Any(i => ids.Contains(i.Id))), "推荐题目已有作业，请重新推荐");
            }
            foreach (var group in groups)
            {
                var saved = drafts.GetValueOrDefault(group.Key) ?? new Draft();
                saved.Add(group);
                (lists.GetValueOrDefault(group.Key) ?? New("list", group.Key)).Write(saved);
            }
            return Ok(new { success = true });
        }
        var doc = lists.GetValueOrDefault(input.Subject);
        var draft = drafts.GetValueOrDefault(input.Subject) ?? new Draft();
        var papers = (await Papers.AsNoTracking().ToListAsync(token)).Select(d => d.Read<Paper>()).ToList();
        var disputes = await db.Database.SqlQuery<Dispute>($"""
            SELECT source_id AS "Task",payload::text AS "Target" FROM review_task
            WHERE student_id={scope.StudentId} AND owner='exercita' AND kind='repractice'
              AND state IN ('pending','processing','retrying','waiting_evidence')
              AND payload->>'category' IN ('misjudged','answer','other','missing','merged','wrongCrop')
            """).ToListAsync(token);
        foreach (var dispute in disputes)
        {
            var affected = papers.FirstOrDefault(p => p.Id == dispute.Task);
            if (affected == null) continue;
            var issue = JsonSerializer.Deserialize<ReviewWork.Ticket>(dispute.Target, JsonSerializerOptions.Web)!;
            foreach (var item in affected.Items.Where(i => issue.Question.HasValue ? i.Id == issue.Question :
                issue.Page == 0 || issue.Page >= i.Region.Start && issue.Page <= i.Region.End))
                affected.Disputed.Add(item.Id);
        }
        var stats = originals.ToDictionary(g => g.Key, g => Progress(g.Value, papers, g.Key));
        var selected = drafts.Values.SelectMany(d => d.Items).Select(i => i.Id).ToHashSet();
        if (op == "book")
        {
            // Published item provenance survives a catalog removal. Keep history readable,
            // without turning a missing link back into an eligible print selection.
            var provenance = papers.Where(p => p.State == Completed).SelectMany(p =>
                p.Items.SelectMany(i => i.Sources.Select(id => (id, p.Subject, i.Id))))
                .Distinct().ToLookup(r => (r.id, r.Subject), r => r.Id);
            var history = sources.Select(x => (row:x, key:x.Key != Guid.Empty ? x.Key :
                provenance[(x.Id, x.Subject)].FirstOrDefault())).ToArray();
            var fallback = history.Where(h => h.key != Guid.Empty && !stats.ContainsKey(h.key))
                .GroupBy(h => (h.key, h.row.Subject)).ToDictionary(g => g.Key, g =>
                    Progress(g.Select(h => h.row), papers.Where(p => p.Subject == g.Key.Subject), g.Key.key));
            return Ok(new {
                lists = lists.Values.Select(d => new { d.Subject, d.Version, draft = drafts[d.Subject] }),
                records = history.OrderByDescending(h => h.row.CollectedAt).ThenByDescending(h => h.row.Id).Select(h =>
                {
                    var x = h.row;
                    var linked = originals.ContainsKey(x.Key) && catalog[x.Key].Subject == x.Subject;
                    return new { x.Id, x.Subject, x.Grade, x.ExamId, x.Statement, x.CollectedAt, questionId = h.key, linked,
                        stats = linked ? stats[x.Key] : fallback.GetValueOrDefault((h.key, x.Subject)),
                        added = linked && selected.Contains(x.Key) };
                }),
                questions = catalog.Values.Where(q => originals.ContainsKey(q.Id)).Select(q => new
                    { q.Id, q.Content, q.Subject, q.AnswerSpaceMm, q.Type, q.Options, q.PicturePaths, q.Pictures })
            });
        }
        if (op == "recommend")
        {
            Require(input.Count is > 0 and <= PaperLimit, "每次推荐 1 至 20 道题");
            var seen = input.Seen.ToHashSet();
            var eligible = stats.Where(x => catalog[x.Key].Subject == input.Subject && !x.Value.Open &&
                input.Groups.Contains(x.Value.Effective) && x.Value.Priority < 3 && !selected.Contains(x.Key) && !seen.Contains(x.Key));
            var rows = eligible.OrderBy(x => x.Value.Priority).ThenBy(x => input.Order switch
                { "random" => Random.Shared.NextInt64(), "newest" => -x.Value.Age.UtcTicks, _ => x.Value.Age.UtcTicks })
                .ThenBy(x => x.Key).Take(input.Count).Select(x => new { id = x.Key, reason = x.Value.Effective });
            return Ok(rows);
        }
        if (doc == null) return Results.NotFound();
        CheckVersion(doc, input.Version);
        var chosen = draft.Items.Where(x => x.Selected).ToArray();
        if (op is "preview" or "publish" && chosen.Any(c => papers.Any(p => p.Disputed.Contains(c.Id))))
            throw new Exercita.Domain.Models.PracticeConflict("所选题目存在待核反馈，请刷新组卷列表");
        Require(chosen.Length is > 0 and <= PaperLimit && draft.Title.Length is > 0 and <= 100, "请填写试卷名称并选择 1 至 20 道题");
        var ordered = chosen.Select(x => x.Id).ToArray();
        var edits = providers.LayoutEnabled
            ? chosen.Select(c => c.LayoutChange(catalog[c.Id])).OfType<LayoutEdit>().ToArray()
            : [];
        // Only what is printed counts. Saving the same content again keeps the preview that is already there.
        var fingerprint = Digest(JsonSerializer.SerializeToUtf8Bytes(new { doc.Id, draft.Title, edits,
            items = chosen.Select(c => new { c, catalog[c.Id].UpdatedAt, catalog[c.Id].LayoutRevision }) }));
        if (op == "preview")
        {
            plan = null;
            if (await ReusablePreviewAsync(input.Subject, fingerprint) is { } existing) return existing;
            if (finished?.Fingerprint != fingerprint)
            {
                // The list version was just checked, so only a changed catalog entry can lead here twice.
                Require(finished == null, "题目或设置已变化，请重新预览");
                var questions = chosen.Select(c =>
                {
                    var q = catalog[c.Id];
                    Require(!string.IsNullOrWhiteSpace(q.Content) || q.PicturePaths.Length > 0, "题目内容不完整");
                    return new { q.Content, q.ContentFormat, q.Options, q.PicturePaths, pictures = c.ForPrint(q.Pictures),
                        spaceMm = c.SpaceMm ?? q.AnswerSpaceMm, c.BreakBefore };
                }).ToArray();
                plan = new(fingerprint, doc.Version, new { practice = true, draft.Title, questions });
                return Ok(new { });
            }
            var rendered = finished.Value.Layout;
            Require(rendered.Count > 0 && rendered.Ranges.Length == ordered.Length, "试卷分页失败");
            var preview = New("preview", input.Subject);
            preview.Due = DateTimeOffset.UtcNow.AddHours(24);
            var snap = new Preview(fingerprint, ordered, rendered.Ranges, rendered.Count, Digest(rendered.Pdf), scope.Actor,
                renderer.Revision);
            preview.Write(snap);
            await Files.PutAsync(PreviewKey(preview.Id), rendered.Pdf, token);
            return PreviewResult(preview.Id, snap);
        }

        var pending = await Visible.SingleOrDefaultAsync(d => d.Kind == "preview" && d.State == "" && d.Id == input.Id &&
            d.Owner == scope.Owner && d.Subject == input.Subject && d.Due > DateTimeOffset.UtcNow, token);
        if (pending == null) return Results.NotFound();
        var snapshot = pending.Read<Preview>();
        Require(snapshot.Creator == scope.Actor && snapshot.Fingerprint == fingerprint, "题目或设置已变化，请重新预览");
        var overlaps = papers.Where(p => p.Open).SelectMany(p => p.Items.Where(i => ordered.Contains(i.Id))
            .Select(i => new { paper = p.Id, question = i.Id })).OrderBy(x => x.paper).ThenBy(x => x.question).ToArray();
        var challenge = Digest(JsonSerializer.SerializeToUtf8Bytes(new { input.Id, fingerprint, overlaps }));
        if (overlaps.Length > 0 && input.Override != challenge)
            return Ok(new { challenge, duplicates = overlaps.Select(x => x.question).Distinct() });
        var bytes = await Files.ReadAsync(PreviewKey(pending.Id), token);
        Require(Digest(bytes) == snapshot.Digest, "试卷预览已失效");
        var links = Enumerable.Range(1, snapshot.Count).Select(_ => Convert.ToHexString(RandomNumberGenerator.GetBytes(24))).ToArray();
        var pdf = await renderer.RunAsync(new { action = "stamp", pdf = bytes, urls = links.Select(providers.Link),
            number = "R-" + pending.Id.ToString("N")[..12].ToUpperInvariant() }, token, quick: true);
        var paper = new Paper
        {
            Id = pending.Id, Creator = scope.Actor, Owner = scope.Owner, Subject = input.Subject, StudentId = scope.StudentId,
            Title = draft.Title, Locators = links, Digest = Digest(pdf), Deadline = scope.Teacher ? input.Deadline?.ToUniversalTime() : null,
            Items = ordered.Select((id, index) => new Item(id, index+1, originals[id].Select(s => s.Id).ToArray(),
                snapshot.Ranges[index])).ToList()
        };
        await Files.PutAsync(FileKey(paper.Id), pdf, token);
        db.Homeworks.Add(new HomeworkEntity { Id = paper.Id, StudentId = scope.StudentId, Subject = paper.Subject,
            Title = paper.Title, HomeworkType = Kind, Status = 1, TeacherId = scope.Teacher ? Guid.Parse(scope.ActorId) : null,
            Deadline = paper.Deadline, AssignedAt = paper.AssignedAt });
        var retired = New("retired", paper.Subject);
        retired.Write(pending.Id);
        retired.Due = DateTimeOffset.UtcNow;
        pending.Due = null;
        pending.Kind = "paper";
        pending.State = Pending;
        pending.Write(paper);
        if (edits.Length > 0)
        {
            // Commit the retry record with the paper. Give the publishing request the first attempt.
            pendingLayout = New("layout", paper.Subject);
            pendingLayout.Write(edits);
            pendingLayout.Due = DateTimeOffset.UtcNow.AddSeconds(30);
        }
        draft.Consume();
        doc.Write(draft);
        return Ok(new { paper.Id });
    }
    /// <summary>The unexpired preview this person already has of exactly this content, if any.</summary>
    private async Task<IResult?> ReusablePreviewAsync(int subject, string fingerprint)
    {
        // Leave clear of the expiry, where the worker may already be removing the file.
        var soon = DateTimeOffset.UtcNow.AddMinutes(5);
        var recent = await Visible.Where(d => d.Kind == "preview" && d.State == "" && d.Owner == scope.Owner &&
            d.Subject == subject && d.Due > soon).OrderByDescending(d => d.Due).Take(50).ToListAsync(token);
        foreach (var doc in recent)
        {
            var snap = doc.Read<Preview>();
            if (snap.Fingerprint != fingerprint || snap.Creator != scope.Actor || snap.Renderer != renderer.Revision) continue;
            if (!await Files.ExistsAsync(PreviewKey(doc.Id), token)) continue;
            doc.Due = DateTimeOffset.UtcNow.AddHours(24);
            return PreviewResult(doc.Id, snap);
        }
        return null;
    }

    private static IResult PreviewResult(Guid id, Preview snap) => Ok(new { id, snap.Count,
        questions = snap.Questions.Zip(snap.Ranges, (question, pages) => new { id = question, pages.Start, pages.End }) });

    private static string PreviewKey(Guid id) => $"repractice/previews/{id:N}.pdf";
}
