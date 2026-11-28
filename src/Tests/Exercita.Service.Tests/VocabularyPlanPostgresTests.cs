using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Exercita.Database;

namespace Exercita.Service.Tests;

/// <summary>
/// PostgreSQL-backed tests for the VocabularyPlan homework schema and guarantees: column/index
/// parity between fresh and upgraded databases and retained partial unique indexes.
/// No test invokes the retired assignment operation. Skipped unless
/// HOMEWORK_REFERENCE_TEST_CONNECTION points at an owned PostgreSQL 15 instance.
/// </summary>
public sealed class VocabularyPlanPostgresTests
{
    [PostgresFact]
    public async Task FreshDatabase_CreatesColumnsAndPartialUniqueIndexes_IdempotentlyAsync()
    {
        await using var fixture = await PostgresDatabase.CreateAsync();
        await using var context = fixture.Context();
        await DatabaseInitializer.InitializeAsync(context, NullLoggerFactory.Instance);
        await DatabaseInitializer.InitializeAsync(context, NullLoggerFactory.Instance);

        var columns = await fixture.QueryAsync(
            "SELECT column_name, data_type, is_nullable FROM information_schema.columns " +
            "WHERE table_schema='public' AND table_name='homework' ORDER BY column_name");
        var planColumn = columns.Single(row => row[0] as string == "plan_id");
        planColumn[1].Should().Be("uuid");
        planColumn[2].Should().Be("YES");
        var operationColumn = columns.Single(row => row[0] as string == "operation_id");
        operationColumn[1].Should().Be("uuid");
        operationColumn[2].Should().Be("YES");

        // Unquoted CREATE INDEX names are stored lowercased by PostgreSQL.
        var planIndex = await fixture.QuerySingleAsync(
            "SELECT indexdef FROM pg_indexes " +
            "WHERE schemaname='public' AND tablename='homework' AND indexname='ux_homework_plan_id'");
        ((string)planIndex[0]).Should().StartWith("CREATE UNIQUE INDEX");
        ((string)planIndex[0]).Should().Contain("WHERE (plan_id IS NOT NULL)");

        var operationIndex = await fixture.QuerySingleAsync(
            "SELECT indexdef FROM pg_indexes " +
            "WHERE schemaname='public' AND tablename='homework' AND indexname='ux_homework_operation_student'");
        ((string)operationIndex[0]).Should().StartWith("CREATE UNIQUE INDEX");
        ((string)operationIndex[0]).Should().Contain("WHERE (operation_id IS NOT NULL)");
    }

    [PostgresFact]
    public async Task PartialUniqueIndexes_RejectDuplicatesButAllowNullsAsync()
    {
        await using var fixture = await PostgresDatabase.CreateAsync();
        await using var context = fixture.Context();
        await DatabaseInitializer.InitializeAsync(context, NullLoggerFactory.Instance);

        // Multiple rows with NULL plan_id / operation_id coexist (other homework types).
        await fixture.SqlAsync($"""
            INSERT INTO homework(id,student_id,subject,status,created_at,homework_type)
              VALUES('{Guid.NewGuid()}','{Guid.NewGuid()}',1,1,now(),'Normal');
            INSERT INTO homework(id,student_id,subject,status,created_at,homework_type)
              VALUES('{Guid.NewGuid()}','{Guid.NewGuid()}',1,1,now(),'Normal');
            """);

        var planId = Guid.NewGuid();
        await fixture.SqlAsync(VocabularyInsert(planId: planId, operationId: Guid.NewGuid()));
        await AssertDuplicateKeyAsync(fixture, VocabularyInsert(planId: planId, operationId: Guid.NewGuid()),
            "the same plan must not be assigned twice while its homework row exists");

        var operationId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        await fixture.SqlAsync(VocabularyInsert(
            planId: Guid.NewGuid(), operationId: operationId, studentId: studentId));
        await AssertDuplicateKeyAsync(fixture, VocabularyInsert(
            planId: Guid.NewGuid(), operationId: operationId, studentId: studentId),
            "the same operation must not create a second row for one student");
    }

    [PostgresFact]
    public async Task LegacyDatabase_IsUpgradedToFreshStructureAndKeepsPlanIdNullAsync()
    {
        await using var fixture = await PostgresDatabase.CreateAsync();

        // Pre-upgrade shape: the homework table exactly as the pre-change initializer created
        // it (columns and indexes), i.e. without plan_id / operation_id and their unique indexes.
        await fixture.SqlAsync("""
            CREATE TABLE homework (
                id uuid NOT NULL,
                student_id character varying(36) NOT NULL,
                subject integer NOT NULL,
                title character varying(200) NULL,
                status integer NOT NULL,
                deadline timestamp with time zone NULL,
                created_at timestamp with time zone NOT NULL,
                updated_at timestamp with time zone NULL,
                homework_type character varying(30) NOT NULL DEFAULT 'Normal',
                period_days integer NULL,
                start_date date NULL,
                teacher_id uuid NULL,
                batch_id uuid NULL,
                assignment_instructions text NULL,
                grading_type character varying(30) NULL,
                max_score numeric(10,2) NULL,
                CONSTRAINT PK_homework PRIMARY KEY (id)
            );
            CREATE INDEX IF NOT EXISTS IX_homework_student_id ON homework (student_id);
            CREATE INDEX IF NOT EXISTS IX_homework_student_id_subject_status ON homework (student_id, subject, status);
            CREATE INDEX IF NOT EXISTS IX_homework_status ON homework (status);
            CREATE INDEX IF NOT EXISTS IX_homework_created_at ON homework (created_at);
            CREATE INDEX IF NOT EXISTS IX_homework_homework_type ON homework (homework_type);
            CREATE INDEX IF NOT EXISTS IX_homework_teacher_id ON homework (teacher_id);
            CREATE INDEX IF NOT EXISTS IX_homework_teacher_type_created
                ON homework (teacher_id, homework_type, created_at DESC);
            CREATE INDEX IF NOT EXISTS IX_homework_batch_id ON homework (batch_id);
            """);
        var legacyId = Guid.NewGuid();
        await fixture.SqlAsync(
            $"INSERT INTO homework(id,student_id,subject,status,created_at) VALUES('{legacyId}','legacy-student',1,3,now())");

        await using (var context = fixture.Context())
        {
            await DatabaseInitializer.InitializeAsync(context, NullLoggerFactory.Instance);
        }

        var legacyRow = await fixture.QuerySingleAsync(
            $"SELECT plan_id, operation_id FROM homework WHERE id='{legacyId}'");
        legacyRow[0].Should().Be(DBNull.Value, "existing rows keep NULL plan_id after the upgrade");
        legacyRow[1].Should().Be(DBNull.Value);

        // Column and index parity with a fresh database.
        await using var fresh = await PostgresDatabase.CreateAsync();
        await using (var freshContext = fresh.Context())
        {
            await DatabaseInitializer.InitializeAsync(freshContext, NullLoggerFactory.Instance);
        }

        var upgradedColumns = await ColumnNamesAsync(fixture);
        var freshColumns = await ColumnNamesAsync(fresh);
        upgradedColumns.Should().Equal(freshColumns,
            "an upgraded database must match the fresh-database structure");

        var upgradedIndexes = await IndexNamesAsync(fixture);
        var freshIndexes = await IndexNamesAsync(fresh);
        upgradedIndexes.Should().Equal(freshIndexes);
    }

    private static string VocabularyInsert(Guid planId, Guid operationId, Guid? studentId = null)
        => $"""
            INSERT INTO homework(id,student_id,subject,status,created_at,homework_type,plan_id,operation_id,batch_id)
              VALUES('{Guid.NewGuid()}','{studentId ?? Guid.NewGuid()}',3,1,now(),'VocabularyPlan',
                     '{planId}','{operationId}','{Guid.NewGuid()}');
            """;

    private static async Task AssertDuplicateKeyAsync(PostgresDatabase fixture, string sql, string because)
    {
        var act = () => fixture.SqlAsync(sql);
        (await act.Should().ThrowAsync<PostgresException>(because))
            .Where(exception => exception.SqlState == "23505");
    }

    private static async Task<List<string>> ColumnNamesAsync(PostgresDatabase fixture)
    {
        var rows = await fixture.QueryAsync(
            "SELECT column_name FROM information_schema.columns " +
            "WHERE table_schema='public' AND table_name='homework' ORDER BY column_name");
        return rows.Select(row => (string)row[0]).ToList();
    }

    private static async Task<List<string>> IndexNamesAsync(PostgresDatabase fixture)
    {
        var rows = await fixture.QueryAsync(
            "SELECT indexname FROM pg_indexes " +
            "WHERE schemaname='public' AND tablename='homework' ORDER BY indexname");
        return rows.Select(row => (string)row[0]).ToList();
    }
}
