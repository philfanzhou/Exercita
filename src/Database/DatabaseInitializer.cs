using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Exercita.Database;

public static class DatabaseInitializer
{
    public static async Task InitializeAsync(HomeworkDbContext context, ILoggerFactory loggerFactory)
    {
        await SchemaInitializer.InitializeAsync(context, loggerFactory);
        await UpgradeSchemaAsync(context, loggerFactory);
        await context.Database.ExecuteSqlRawAsync(HomeworkImageMigration.Sql);
        await context.Database.ExecuteSqlRawAsync(ImageOrientationSchema.Sql);
        await context.Database.ExecuteSqlRawAsync(ReviewQueueSchema.Sql);
        await context.Database.ExecuteSqlRawAsync(SubmissionReadiness.Sql);
        await context.Database.ExecuteSqlRawAsync(ReviewSignals.Sql);
        // StorageReferences is retired (ADR-0030 step 4): drop the snapshot table if an earlier release created it.
        await context.Database.ExecuteSqlRawAsync("""
            DROP TABLE IF EXISTS storage_reference_snapshot;
            DROP FUNCTION IF EXISTS guard_storage_reference_snapshot();
            """);
    }

    private static async Task UpgradeSchemaAsync(
        HomeworkDbContext context, ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("DatabaseInitializer");

        await DropObsoleteColumnsAsync(context, logger, "homework",
            new[] { "period_mode", "window_days", "scoring_model" });

        await DropObsoleteColumnsAsync(context, logger, "homework_daily_submission",
            new[] { "score", "penalty", "reviewed_by", "reviewed_at" });

        // Step 1: ensure columns exist. Must run BEFORE index creation so the indexed column exists.
        var columns = new (string Name, string Definition)[]
        {
            ("deleted_at", "TIMESTAMPTZ NULL"),
            ("assignment_version", "INT NOT NULL DEFAULT 0"),
            ("assigned_at", "TIMESTAMPTZ NULL"),
            ("homework_type", "VARCHAR(30) NOT NULL DEFAULT 'Normal'"),
            ("period_days", "INT NULL"),
            ("start_date", "DATE NULL"),
            ("teacher_id", "UUID NULL"),
            ("batch_id", "UUID NULL"),
            ("plan_id", "UUID NULL"),
            ("operation_id", "UUID NULL"),
            ("assignment_instructions", "TEXT NULL"),
            ("grading_type", "VARCHAR(30) NULL"),
            ("max_score", "NUMERIC(10,2) NULL"),
        };

        foreach (var (name, definition) in columns)
        {
            await EnsureColumnAsync(context, logger, "homework", name, definition);
        }

        var detailColumns = new (string Name, string Definition)[]
        {
            ("assignment_instructions", "TEXT NULL"),
            ("submission_comments", "TEXT NULL"),
            ("submitted_at", "TIMESTAMPTZ NULL"),
            ("score", "INT NULL"),
            ("grade_value", "NUMERIC(10,2) NULL"),
            ("review_comments", "TEXT NULL"),
            ("reviewed_by", "UUID NULL"),
            ("reviewed_at", "TIMESTAMPTZ NULL"),
        };

        foreach (var (name, definition) in detailColumns)
        {
            await EnsureColumnAsync(context, logger, "homework_detail", name, definition);
        }

        await context.Database.ExecuteSqlRawAsync(HomeworkAttachmentSchema.AttachmentsSql);
        await context.Database.ExecuteSqlRawAsync(HomeworkAttachmentSchema.CleanupSql);
        await EnsureColumnAsync(context, logger, "homework_image_cleanup", "claim_id", "UUID NULL");
        await EnsureColumnAsync(context, logger, "homework_image_cleanup", "lease_until", "TIMESTAMPTZ NULL");
        await context.Database.ExecuteSqlRawAsync(WorksheetSchema.Sql);
        await context.Database.ExecuteSqlRawAsync(Entities.PracticeDocument.Schema);
        await BackfillNormalGradingAsync(context, logger);

        // Step 2: ensure indexes exist — only after columns are guaranteed to exist.
        // Idempotent: safe to run on every startup (CREATE INDEX IF NOT EXISTS).
        await EnsureIndexAsync(context, logger, "IX_homework_batch_id", "homework", "batch_id");
        await EnsureCompositeIndexAsync(context, logger, "IX_homework_student_assigned", "homework",
            "student_id, (COALESCE(assigned_at, created_at)) DESC, id DESC");
        await EnsureCompositeIndexAsync(
            context,
            logger,
            "IX_homework_teacher_type_created",
            "homework",
            "teacher_id, homework_type, created_at DESC");
        // Partial unique indexes backing VocabularyPlan guarantees: one live homework row per
        // plan, and one row per (operation, student) so a replayed operation cannot duplicate rows.
        await EnsurePartialUniqueIndexAsync(
            context, logger,
            "UX_homework_plan_id", "homework", "plan_id", "plan_id IS NOT NULL");
        await EnsurePartialUniqueIndexAsync(
            context, logger,
            "UX_homework_operation_student", "homework",
            "operation_id, student_id", "operation_id IS NOT NULL");
        await MigrateAnnotationsAsync(context, logger);
    }

    private static async Task BackfillNormalGradingAsync(
        HomeworkDbContext context,
        ILogger logger)
    {
        var configured = await context.Database.ExecuteSqlRawAsync(@"
            UPDATE homework
            SET grading_type = 'Points',
                max_score = COALESCE(max_score, 100)
            WHERE homework_type = 'Normal'
              AND (grading_type IS NULL OR (grading_type = 'Points' AND max_score IS NULL));");

        var reviewed = await context.Database.ExecuteSqlRawAsync(@"
            UPDATE homework_detail
            SET grade_value = score
            WHERE grade_value IS NULL AND score IS NOT NULL;");

        if (configured > 0 || reviewed > 0)
        {
            logger.LogInformation(
                "Backfilled grading configuration for {HomeworkCount} homework rows and {ReviewCount} review rows",
                configured,
                reviewed);
        }
    }

    private static async Task EnsureColumnAsync(
        HomeworkDbContext context,
        ILogger logger,
        string tableName,
        string columnName,
        string definition)
    {
        await context.Database.OpenConnectionAsync();
        try
        {
            await using var cmd = context.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = @"
                SELECT EXISTS (
                    SELECT 1 FROM information_schema.columns
                    WHERE table_schema = 'public'
                    AND table_name = @tableName
                    AND column_name = @columnName
                )";

            var tableParam = cmd.CreateParameter();
            tableParam.ParameterName = "@tableName";
            tableParam.Value = tableName;
            cmd.Parameters.Add(tableParam);

            var columnParam = cmd.CreateParameter();
            columnParam.ParameterName = "@columnName";
            columnParam.Value = columnName;
            cmd.Parameters.Add(columnParam);

            var exists = (bool)(await cmd.ExecuteScalarAsync())!;
            if (exists) return;

            await using var alterCmd = context.Database.GetDbConnection().CreateCommand();
            // Identifiers and definitions are fixed constants declared in this initializer.
            alterCmd.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {definition}";
            await alterCmd.ExecuteNonQueryAsync();
            logger.LogInformation("Added column {Column} to {Table}", columnName, tableName);
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    /// Runs one idempotent index statement on a dedicated connection, then logs the outcome.
    /// </summary>
    private static async Task ExecuteIndexCommandAsync(
        HomeworkDbContext context,
        string commandText,
        Action logEnsured)
    {
        await context.Database.OpenConnectionAsync();
        try
        {
            await using var cmd = context.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = commandText;
            await cmd.ExecuteNonQueryAsync();
            logEnsured();
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    /// Creates an index idempotently after its target columns exist.
    /// </summary>
    private static async Task EnsureIndexAsync(
        HomeworkDbContext context, ILogger logger,
        string indexName, string tableName, string columnName)
    {
        await ExecuteIndexCommandAsync(context, $@"
                CREATE INDEX IF NOT EXISTS {indexName}
                ON {tableName} ({columnName})",
            () => logger.LogInformation("Ensured index {Index} on {Table}({Column})", indexName, tableName, columnName));
    }

    private static async Task EnsureCompositeIndexAsync(
        HomeworkDbContext context,
        ILogger logger,
        string indexName,
        string tableName,
        string columns)
    {
        await ExecuteIndexCommandAsync(context,
            $"CREATE INDEX IF NOT EXISTS {indexName} ON {tableName} ({columns})",
            () => logger.LogInformation("Ensured index {Index} on {Table}", indexName, tableName));
    }

    /// <summary>
    /// Creates a partial unique index idempotently after its target columns exist. The partial
    /// predicate keeps NULL-keyed rows (other homework types) out of the uniqueness domain.
    /// </summary>
    private static async Task EnsurePartialUniqueIndexAsync(
        HomeworkDbContext context,
        ILogger logger,
        string indexName,
        string tableName,
        string columns,
        string predicate)
    {
        await ExecuteIndexCommandAsync(context,
            $"CREATE UNIQUE INDEX IF NOT EXISTS {indexName} ON {tableName} ({columns}) WHERE {predicate}",
            () => logger.LogInformation("Ensured partial unique index {Index} on {Table}", indexName, tableName));
    }

    private static async Task MigrateAnnotationsAsync(
        HomeworkDbContext context,
        ILogger logger)
    {
        await EnsureColumnAsync(
            context,
            logger,
            "homework_annotation",
            "document_json",
            "JSONB NOT NULL DEFAULT '{\"version\":1,\"marks\":[]}'::jsonb");
        await EnsureColumnAsync(context, logger, "homework_annotation", "edit_token", "UUID NULL");
        await EnsureColumnAsync(context, logger, "homework_annotation", "updated_by", "UUID NULL");

        await context.Database.OpenConnectionAsync();
        try
        {
            await using var cmd = context.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = @"
                DO $$
                BEGIN
                    IF to_regclass('public.homework_annotation_revision') IS NOT NULL
                       AND EXISTS (
                           SELECT 1 FROM information_schema.columns
                           WHERE table_schema = 'public'
                             AND table_name = 'homework_annotation'
                             AND column_name = 'current_revision_id') THEN
                        EXECUTE '
                            UPDATE homework_annotation AS annotation
                            SET document_json = revision.document_json,
                                edit_token = COALESCE(annotation.current_revision_id, annotation.id),
                                updated_by = revision.teacher_id,
                                updated_at = GREATEST(annotation.updated_at, revision.created_at)
                            FROM homework_annotation_revision AS revision
                            WHERE revision.id = annotation.current_revision_id';
                    END IF;
                END $$;

                UPDATE homework_annotation
                SET edit_token = id
                WHERE edit_token IS NULL;

                ALTER TABLE homework_annotation ALTER COLUMN edit_token SET NOT NULL;
                ALTER TABLE homework_annotation DROP COLUMN IF EXISTS current_revision_id;
                ALTER TABLE homework_annotation DROP COLUMN IF EXISTS current_revision_number;
                DROP TABLE IF EXISTS homework_annotation_revision;
            ";
            await cmd.ExecuteNonQueryAsync();
            logger.LogInformation(
                "Migrated homework annotations to current JSON storage and removed obsolete revision data");
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    private static async Task DropObsoleteColumnsAsync(
        HomeworkDbContext context, ILogger logger,
        string tableName, string[] columns)
    {
        foreach (var column in columns)
        {
            // Table and column names are hardcoded by the caller; no user input is interpolated.
#pragma warning disable EF1002
            await context.Database.ExecuteSqlRawAsync(
                $"ALTER TABLE {tableName} DROP COLUMN IF EXISTS {column}");
#pragma warning restore EF1002
            logger.LogInformation(
                "Dropped obsolete column {Column} from {Table}", column, tableName);
        }
    }
}
