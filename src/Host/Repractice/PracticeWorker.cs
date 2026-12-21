using System.Text.Json;
using Exercita.Database;
using Exercita.Database.Entities;
using Exercita.Host.Worksheets;
using Microsoft.EntityFrameworkCore;
using static Exercita.Domain.Models.Practice;
using static Exercita.Host.Repractice.PracticeProviders;

namespace Exercita.Host.Repractice;

public sealed class PracticeWorker(IServiceScopeFactory factory, IConfiguration config, ILogger<PracticeWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (config["Repractice:PortalKey"] is not { Length: >= 32 }) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = factory.CreateAsyncScope();
                var services = scope.ServiceProvider;
                var db = services.GetRequiredService<HomeworkDbContext>();
                var doc = await db.PracticeDocuments.Where(x => x.Due <= DateTimeOffset.UtcNow)
                    .OrderBy(x => x.Due).FirstOrDefaultAsync(stoppingToken);
                if (doc != null)
                {
                    doc.Due = DateTimeOffset.UtcNow.AddMinutes(22);
                    if (doc.Kind == "preview") doc.State = "expiring";
                    doc.Version++;
                    await db.SaveChangesAsync(stoppingToken);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    timeout.CancelAfter(TimeSpan.FromMinutes(20));
                    try { await ProcessAsync(services, db, doc, timeout.Token); }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        log.LogWarning("Repractice processing failed ({Category})", ex.GetType().Name);
                        if (doc.State == Grading)
                        {
                            var failed = doc.Read<Paper>();
                            failed.State = doc.State = Failed;
                            doc.Due = null;
                            doc.Write(failed);
                        }
                        else doc.Due = DateTimeOffset.UtcNow.AddMinutes(5);
                    }
                    await db.SaveChangesAsync(stoppingToken);
                    continue;
                }
            }
            catch (DbUpdateConcurrencyException) { }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            { log.LogWarning("Repractice queue unavailable ({Category})", ex.GetType().Name); }
            await Task.Delay(2000, stoppingToken);
        }
    }

    private static async Task ProcessAsync(IServiceProvider services, HomeworkDbContext db, PracticeDocument doc, CancellationToken ct)
    {
        var provider = services.GetRequiredService<PracticeProviders>();
        if (doc.Kind == "layout")
        {
            await provider.SaveLayoutAsync(doc.Read<LayoutEdit[]>(), ct);
            db.Remove(doc);
            return;
        }
        if (doc.Kind == "cleanup")
        {
            await provider.RemoveAsync(JsonSerializer.Deserialize<JsonElement>(doc.Payload), ct);
            db.Remove(doc);
            return;
        }
        var files = services.GetRequiredService<WorksheetFiles>();
        if (doc.Kind is "preview" or "retired")
        {
            var previewId = doc.Kind == "retired" ? doc.Read<Guid>() : doc.Id;
            await files.DeleteAsync($"repractice/previews/{previewId:N}.pdf", ct);
            if (doc.Kind == "preview")
            {
                await files.DeleteAsync(FileKey(doc.Id), ct);
                db.Remove(doc);
            }
            else db.Remove(doc);
            return;
        }

        var paper = doc.Read<Paper>();
        var pdf = await files.ReadAsync(FileKey(doc.Id), ct);
        if (Digest(pdf) != paper.Digest) throw new InvalidDataException();
        var past = (await db.PracticeDocuments.AsNoTracking().Where(x => x.StudentId == doc.StudentId &&
            x.Subject == doc.Subject && x.Kind == "paper" && x.State == Completed).ToListAsync(ct))
            .Select(x => x.Read<Paper>()).ToList();
        var images = await provider.ImagesAsync(pdf, Enumerable.Range(1, paper.PageCount), ct);
        foreach (var item in paper.Items)
            item.Result = await provider.AnalyzeAsync(paper, item, paper.RunId!.Value, doc.Version, images, past, false, ct);
        paper.State = doc.State = Review;
        doc.Due = null;
        doc.Write(paper);
    }
}
