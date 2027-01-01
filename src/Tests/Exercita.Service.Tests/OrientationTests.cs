using Exercita.Database;
using ImageProcessing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Exercita.Service.Tests;

public sealed class OrientationTests
{
    [PostgresFact]
    public async Task BusyLeavesBudgetUntouchedAndExpiredClaimCannotComplete()
    {
        await using var fixture = await PostgresDatabase.CreateAsync();
        await using var db = fixture.Context();
        var queue = new OrientationQueue(db.Database.GetConnectionString()!,90);
        await DatabaseInitializer.InitializeAsync(db,NullLoggerFactory.Instance);
        await fixture.SqlAsync("""
            INSERT INTO image(image_id,current_file_id,orientation_status,next_retry_at,orientation_operation)
            VALUES(gen_random_uuid(),gen_random_uuid(),'pending',now(),gen_random_uuid());
            INSERT INTO image_file(image_id,file_id,object_key,content_sha256,mime_type,byte_length)
            SELECT image_id,current_file_id,'fixture',repeat('a',64),'image/png',10 FROM image;
            """);
        var first = Assert.IsType<ImageAttempt>(await queue.ClaimAsync(default));
        Assert.Null(await queue.ClaimAsync(default));
        await queue.FailAsync(first,new OrientationError("busy",2),default);
        Assert.Null(await queue.ClaimAsync(default));
        await fixture.SqlAsync("UPDATE image SET next_retry_at=now()");
        var retry = Assert.IsType<ImageAttempt>(await queue.ClaimAsync(default));
        Assert.Equal(0,retry.Retries);
        Assert.Equal(first.Operation,retry.Operation);
        Assert.NotEqual(first.Token,retry.Token);
        await fixture.SqlAsync("UPDATE image SET processing_until=now()");
        var fresh = Assert.IsType<ImageAttempt>(await queue.ClaimAsync(default));
        var result = new OrientationResult("uncertain",null,20,20,false,null,null,null);
        Assert.False(await queue.CompleteAsync(retry,result,null,default));
        Assert.True(await queue.CompleteAsync(fresh,result,null,default));
        Assert.Null(await queue.ClaimAsync(default));
    }
}
