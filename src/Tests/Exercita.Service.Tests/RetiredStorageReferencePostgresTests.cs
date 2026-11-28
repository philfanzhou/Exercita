using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Exercita.Database;

namespace Exercita.Service.Tests;

/// <summary>StorageReferences is retired (ADR-0030 step 4): startup drops an earlier release's snapshot table.</summary>
public sealed class RetiredStorageReferencePostgresTests
{
    private const string GuardBody = """
        BEGIN
          IF TG_OP='DELETE' AND OLD.expires_at <= clock_timestamp() THEN RETURN OLD; END IF;
          RAISE EXCEPTION 'reference_snapshot_immutable';
        END
        """;
    private static readonly string LegacySnapshotSql = """
        CREATE TABLE IF NOT EXISTS storage_reference_snapshot (
          snapshot_id uuid NOT NULL,
          requester text NOT NULL,
          provider text NOT NULL,
          version text NOT NULL,
          created_at timestamp with time zone NOT NULL,
          expires_at timestamp with time zone NOT NULL,
          coverage text NOT NULL,
          keys jsonb NOT NULL,
          entry_count integer NOT NULL,
          sha256 text NOT NULL,
          CONSTRAINT "PK_storage_reference_snapshot" PRIMARY KEY(snapshot_id)
        );
        CREATE INDEX IF NOT EXISTS "IX_storage_reference_snapshot_expiry" ON storage_reference_snapshot(expires_at);
        """ + $"""
        CREATE OR REPLACE FUNCTION guard_storage_reference_snapshot() RETURNS trigger LANGUAGE plpgsql AS $body$
        {GuardBody}
        $body$;
        DROP TRIGGER IF EXISTS trg_reference_snapshot ON storage_reference_snapshot;
        CREATE TRIGGER trg_reference_snapshot BEFORE UPDATE OR DELETE ON storage_reference_snapshot
          FOR EACH ROW EXECUTE FUNCTION guard_storage_reference_snapshot();
        DROP TRIGGER IF EXISTS trg_reference_snapshot_truncate ON storage_reference_snapshot;
        CREATE TRIGGER trg_reference_snapshot_truncate BEFORE TRUNCATE ON storage_reference_snapshot
          FOR EACH STATEMENT EXECUTE FUNCTION guard_storage_reference_snapshot();
        """;

    [HomeworkPostgresFact]
    public async Task Startup_DropsTheSnapshotTable_AndStaysIdempotentAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var context = fixture.Context();
        await DatabaseInitializer.InitializeAsync(context, NullLoggerFactory.Instance);
        await fixture.SqlAsync(LegacySnapshotSql);
        await fixture.SqlAsync("""
            INSERT INTO storage_reference_snapshot (snapshot_id,requester,provider,version,created_at,expires_at,coverage,keys,entry_count,sha256)
            VALUES (gen_random_uuid(),'ruoyu.admin.storage-audit','homework','storage-references-v1',now(),now()+interval '1 hour','detail','[]'::jsonb,0,'x');
            """);

        await DatabaseInitializer.InitializeAsync(context, NullLoggerFactory.Instance);
        await DatabaseInitializer.InitializeAsync(context, NullLoggerFactory.Instance);

        Assert.False(await fixture.ScalarAsync<bool>("SELECT to_regclass('public.storage_reference_snapshot') IS NOT NULL"));
        Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM pg_proc WHERE proname='guard_storage_reference_snapshot'"));
        Assert.True(await fixture.ScalarAsync<bool>("SELECT to_regclass('public.homework') IS NOT NULL"));
    }

    private sealed class Fixture(string admin, string name) : IAsyncDisposable
    {
        private string Connection { get; } = new NpgsqlConnectionStringBuilder(admin) { Database = name }.ConnectionString;
        public HomeworkDbContext Context() => new(new DbContextOptionsBuilder<HomeworkDbContext>().UseNpgsql(Connection).Options);

        public static async Task<Fixture> CreateAsync()
        {
            var admin = Environment.GetEnvironmentVariable(HomeworkPostgresFactAttribute.Variable)!;
            var name = "homework_refs_" + Guid.NewGuid().ToString("N");
            await using var connection = new NpgsqlConnection(admin); await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection); await command.ExecuteNonQueryAsync();
            return new(admin, name);
        }

        public async Task SqlAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(Connection); await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection); await command.ExecuteNonQueryAsync();
        }

        public async Task<T> ScalarAsync<T>(string sql)
        {
            await using var connection = new NpgsqlConnection(Connection); await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            return (T)(await command.ExecuteScalarAsync())!;
        }

        public async ValueTask DisposeAsync()
        {
            NpgsqlConnection.ClearAllPools();
            await using var connection = new NpgsqlConnection(admin); await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", connection); await command.ExecuteNonQueryAsync();
        }
    }
}
