using Exercita.Database.Repositories;
using Exercita.Domain.Services;
using Exercita.Database;
using Exercita.Database.Entities;
using ImageProcessing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Exercita.Service.Tests;

public sealed class SubmissionReadinessTests
{
    [PostgresFact]
    public async Task RepairKeepsOldVersionBlockedUntilTheDetailWrite()
    {
        await using var fixture = await PostgresDatabase.CreateAsync();
        await using var db = fixture.Context();
        await DatabaseInitializer.InitializeAsync(db, NullLoggerFactory.Instance);
        await using var source = NpgsqlDataSource.Create(db.Database.GetConnectionString()!);
        var id = Guid.NewGuid();
        var student = Guid.NewGuid().ToString();
        var part = Guid.NewGuid();
        var path = $"uploads/homework/{id}/{student}/{part:N}.jpg";
        await fixture.SqlAsync($"""
            INSERT INTO image(image_id,current_file_id,orientation_status)
            VALUES('{part}',gen_random_uuid(),'retry');
            INSERT INTO image_file(image_id,file_id,object_key,content_sha256,mime_type,byte_length)
            SELECT image_id,current_file_id,'preview',repeat('b',64),'image/png',10 FROM image
            """);
        Assert.True(await HomeworkPromotion.BindAsync(source,part,path,default));
        await fixture.SqlAsync("UPDATE image SET orientation_status='failed'");
        db.Homeworks.Add(new HomeworkEntity { Id=id, StudentId=student, Status=2, Subject=5,
            TeacherId=Guid.NewGuid(), Title="Repair", GradingType="CommentOnly" });
        var sent = DateTimeOffset.Parse("2026-01-01T16:01:00Z");
        db.HomeworkDetails.Add(new HomeworkDetailEntity { HomeworkId=id, ImagePaths=["one",path],SubmittedAt=sent });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = new HomeworkDomainService(new HomeworkRepository(db), new HomeworkDetailRepository(db),
            new HomeworkProcessLogRepository(db), new HomeworkDailySubmissionRepository(db), new UnitOfWork(db),
            NullLogger<HomeworkDomainService>.Instance, null, uploads:new UploadDigests(db));
        await using var tx = await db.Database.BeginTransactionAsync();
        var replacement = $"uploads/homework/{id}/{student}/{Guid.NewGuid():N}.jpg";
        Assert.True(await service.SubmitHomeworkAsync(id, student, [replacement], null, default, [2]));
        await tx.CommitAsync();
        Assert.Equal(1,await fixture.ScalarAsync<int>("SELECT count(*)::int FROM review_task"));
        Assert.True(await fixture.ScalarAsync<bool>("SELECT created_at=submitted_at FROM review_task,homework_detail"));
        Assert.Equal(0,await fixture.ScalarAsync<int>("SELECT count(*)::int FROM homework_image_promotion"));
        var detail = (await service.GetHomeworkAsync(id)).detail!;
        Assert.Equal(sent,detail.SubmittedAt);
        Assert.Equal(["one",replacement],detail.ImagePaths);
    }

    [PostgresFact]
    public async Task LastPhotoAndAutomaticResubmissionRespectManualChanges()
    {
        await using var fixture = await PostgresDatabase.CreateAsync();
        await using var db = fixture.Context();
        await DatabaseInitializer.InitializeAsync(db, NullLoggerFactory.Instance);
        await using var source = NpgsqlDataSource.Create(db.Database.GetConnectionString()!);
        var id = Guid.NewGuid();
        var student = Guid.NewGuid().ToString();
        var part = Guid.NewGuid();
        var path = $"uploads/homework/{id}/{student}/{part:N}.jpg";
        await fixture.SqlAsync($"""
            INSERT INTO image(image_id,current_file_id,orientation_status)
            VALUES('{part}',gen_random_uuid(),'retry');
            INSERT INTO image_file(image_id,file_id,object_key,content_sha256,mime_type,byte_length)
            SELECT image_id,current_file_id,'preview',repeat('b',64),'image/png',10 FROM image
            """);
        Assert.True(await HomeworkPromotion.BindAsync(source,part,path,default));
        Assert.Equal(new HomeworkPromotion.Preview("preview",true),await HomeworkPromotion.PreviewAsync(source,path,null,default));
        await fixture.SqlAsync("UPDATE image SET orientation_status='failed'");
        var preview = await HomeworkPromotion.PreviewAsync(source,path,null,default);
        Assert.True(preview!.Failed);
        Assert.False(preview.Pending);
        Assert.False(await HomeworkPromotion.BindAsync(source,part,path,default));
        var receipts = new Exercita.Database.Repositories.UploadDigests(db);
        Assert.True((await receipts.PendingAsync([path],default))[path]);
        db.Homeworks.Add(new HomeworkEntity { Id=id, StudentId=student, Status=2, Subject=5,
            TeacherId=Guid.NewGuid(), Title="Readiness", GradingType="CommentOnly" });
        var detail = new HomeworkDetailEntity { HomeworkId=id, ImagePaths=["one","two",path],
            SubmittedAt=DateTimeOffset.Parse("2026-01-01T16:01:00Z") };
        db.HomeworkDetails.Add(detail);
        await db.SaveChangesAsync();
        await HomeworkPromotion.ReconcileAsync(source,default);
        Assert.Equal(0,await CountAsync());
        // Publishing the file alone does not prove the promoted copy was verified.
        await fixture.SqlAsync("UPDATE image SET orientation_status='complete'");
        await HomeworkPromotion.ReconcileAsync(source,default);
        Assert.Equal(0,await CountAsync());
        await fixture.SqlAsync("DELETE FROM homework_image_promotion");
        await Task.WhenAll(Enumerable.Range(0,5).Select(_=>HomeworkPromotion.ReconcileAsync(source,default)));
        Assert.Equal(1,await CountAsync());
        Assert.True(await fixture.ScalarAsync<bool>("SELECT created_at=submitted_at FROM review_task,homework_detail"));
        await fixture.SqlAsync("UPDATE review_task SET state='processing',lease=gen_random_uuid()");
        detail.ImagePaths.Add("more");
        await db.SaveChangesAsync();
        Assert.Equal(1,await CountAsync());
        Assert.Equal(1L,await fixture.ScalarAsync<long>("SELECT count(*) FROM review_task WHERE state='superseded' AND lease IS NULL"));
        await fixture.SqlAsync("""
            UPDATE submission_readiness SET automatic=true;
            UPDATE review_task SET state='completed' WHERE state='pending';
            UPDATE homework SET status=3;
            """);
        detail.ImagePaths.Add("after-automatic");
        await db.SaveChangesAsync();
        Assert.Equal(1,await CountAsync());
        await fixture.SqlAsync("UPDATE homework_detail SET reviewed_at=now(),review_comments='manual'");
        detail.ImagePaths.Add("after-teacher");
        await db.SaveChangesAsync();
        await HomeworkPromotion.ReconcileAsync(source,default);
        Assert.Equal(0,await CountAsync());
        Assert.Equal("manual",await fixture.ScalarAsync<string>("SELECT review_comments FROM homework_detail"));

        Task<long> CountAsync() => fixture.ScalarAsync<long>(
            "SELECT count(*) FROM review_task WHERE state IN ('pending','processing','retrying')");
    }
}
