using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Exercita.Database;

public static class DatabaseInitializer
{
    public static async Task InitializeAsync(HomeworkDbContext context, Microsoft.Extensions.Logging.ILoggerFactory loggerFactory)
    {
        await HomeworkSchemaInitializer.InitializeAsync(context, loggerFactory, GetTableCreationSql);
        await EnsureHomeworkColumnsAsync(context, loggerFactory);
        // StorageReferences is retired (ADR-0030 step 4): drop the snapshot table if an earlier release created it.
        await context.Database.ExecuteSqlRawAsync("""
            DROP TABLE IF EXISTS storage_reference_snapshot;
            DROP FUNCTION IF EXISTS guard_storage_reference_snapshot();
            """);
    }

    private static async Task EnsureHomeworkColumnsAsync(
        HomeworkDbContext context, Microsoft.Extensions.Logging.ILoggerFactory loggerFactory)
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
        await MigrateHomeworkAnnotationsAsync(context, logger);
    }

    private static async Task BackfillNormalGradingAsync(
        HomeworkDbContext context,
        Microsoft.Extensions.Logging.ILogger logger)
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
        Microsoft.Extensions.Logging.ILogger logger,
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
    /// Creates an index idempotently after its target columns exist.
    /// </summary>
    private static async Task EnsureIndexAsync(
        HomeworkDbContext context, Microsoft.Extensions.Logging.ILogger logger,
        string indexName, string tableName, string columnName)
    {
        await context.Database.OpenConnectionAsync();
        try
        {
            await using var cmd = context.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = $@"
                CREATE INDEX IF NOT EXISTS {indexName}
                ON {tableName} ({columnName})";
            await cmd.ExecuteNonQueryAsync();
            logger.LogInformation("Ensured index {Index} on {Table}({Column})", indexName, tableName, columnName);
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    private static async Task EnsureCompositeIndexAsync(
        HomeworkDbContext context,
        Microsoft.Extensions.Logging.ILogger logger,
        string indexName,
        string tableName,
        string columns)
    {
        await context.Database.OpenConnectionAsync();
        try
        {
            await using var cmd = context.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = $"CREATE INDEX IF NOT EXISTS {indexName} ON {tableName} ({columns})";
            await cmd.ExecuteNonQueryAsync();
            logger.LogInformation("Ensured index {Index} on {Table}", indexName, tableName);
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    /// Creates a partial unique index idempotently after its target columns exist. The partial
    /// predicate keeps NULL-keyed rows (other homework types) out of the uniqueness domain.
    /// </summary>
    private static async Task EnsurePartialUniqueIndexAsync(
        HomeworkDbContext context,
        Microsoft.Extensions.Logging.ILogger logger,
        string indexName,
        string tableName,
        string columns,
        string predicate)
    {
        await context.Database.OpenConnectionAsync();
        try
        {
            await using var cmd = context.Database.GetDbConnection().CreateCommand();
            cmd.CommandText =
                $"CREATE UNIQUE INDEX IF NOT EXISTS {indexName} ON {tableName} ({columns}) WHERE {predicate}";
            await cmd.ExecuteNonQueryAsync();
            logger.LogInformation("Ensured partial unique index {Index} on {Table}", indexName, tableName);
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    private static async Task MigrateHomeworkAnnotationsAsync(
        HomeworkDbContext context,
        Microsoft.Extensions.Logging.ILogger logger)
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
        HomeworkDbContext context, Microsoft.Extensions.Logging.ILogger logger,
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

    private static string? GetTableCreationSql(string tableName)
    {
        return tableName switch
        {
            "homework_attachment" => HomeworkAttachmentSchema.AttachmentsSql,
            "homework_image_cleanup" => HomeworkAttachmentSchema.CleanupSql,
            "homework" => @"
                CREATE TABLE IF NOT EXISTS homework (
                    deleted_at TIMESTAMPTZ NULL,
                    assignment_version INT NOT NULL DEFAULT 0,
                    assigned_at TIMESTAMPTZ NULL,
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
                    plan_id uuid NULL,
                    operation_id uuid NULL,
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
                CREATE UNIQUE INDEX IF NOT EXISTS UX_homework_plan_id
                    ON homework (plan_id) WHERE plan_id IS NOT NULL;
                CREATE UNIQUE INDEX IF NOT EXISTS UX_homework_operation_student
                    ON homework (operation_id, student_id) WHERE operation_id IS NOT NULL;",

            "homework_detail" => @"
                CREATE TABLE IF NOT EXISTS homework_detail (
                    id uuid NOT NULL,
                    homework_id uuid NOT NULL,
                    image_paths text NOT NULL DEFAULT '[]',
                    comments text NULL,
                    assignment_instructions text NULL,
                    submission_comments text NULL,
                    submitted_at timestamp with time zone NULL,
                    score integer NULL,
                    grade_value numeric(10,2) NULL,
                    review_comments text NULL,
                    reviewed_by uuid NULL,
                    reviewed_at timestamp with time zone NULL,
                    CONSTRAINT PK_homework_detail PRIMARY KEY (id),
                    CONSTRAINT FK_homework_detail_homework_homework_id 
                        FOREIGN KEY (homework_id) REFERENCES homework(id) ON DELETE CASCADE
                );
                CREATE INDEX IF NOT EXISTS IX_homework_detail_homework_id ON homework_detail (homework_id);",

            "homework_process_log" => @"
                CREATE TABLE IF NOT EXISTS homework_process_log (
                    id uuid NOT NULL,
                    homework_id uuid NOT NULL,
                    action integer NOT NULL,
                    details text NULL,
                    created_at timestamp with time zone NOT NULL,
                    CONSTRAINT PK_homework_process_log PRIMARY KEY (id),
                    CONSTRAINT FK_homework_process_log_homework_homework_id
                        FOREIGN KEY (homework_id) REFERENCES homework(id) ON DELETE CASCADE
                );
                CREATE INDEX IF NOT EXISTS IX_homework_process_log_homework_id_created_at ON homework_process_log (homework_id, created_at);
                CREATE INDEX IF NOT EXISTS IX_homework_process_log_created_at ON homework_process_log (created_at);",

            "homework_daily_submission" => @"
                CREATE TABLE IF NOT EXISTS homework_daily_submission (
                    id uuid NOT NULL,
                    homework_id uuid NOT NULL,
                    student_id uuid NOT NULL,
                    sub_date date NOT NULL,
                    image_paths jsonb NOT NULL DEFAULT '[]',
                    status character varying(20) NOT NULL DEFAULT 'absent',
                    submitted_at timestamp with time zone NULL,
                    created_at timestamp with time zone NOT NULL DEFAULT now(),
                    CONSTRAINT PK_homework_daily_submission PRIMARY KEY (id),
                    CONSTRAINT FK_homework_daily_submission_homework
                        FOREIGN KEY (homework_id) REFERENCES homework(id) ON DELETE CASCADE,
                    CONSTRAINT UQ_hds_homework_student_date
                        UNIQUE (homework_id, student_id, sub_date)
                );
                CREATE INDEX IF NOT EXISTS idx_hds_calendar
                    ON homework_daily_submission (homework_id, student_id, sub_date);",

            "homework_annotation" => @"
                CREATE TABLE IF NOT EXISTS homework_annotation (
                    id uuid NOT NULL,
                    homework_id uuid NOT NULL,
                    source_image_path text NOT NULL,
                    document_json jsonb NOT NULL DEFAULT '{""version"":1,""marks"":[]}'::jsonb,
                    edit_token uuid NOT NULL,
                    updated_by uuid NULL,
                    created_at timestamp with time zone NOT NULL,
                    updated_at timestamp with time zone NOT NULL,
                    CONSTRAINT PK_homework_annotation PRIMARY KEY (id),
                    CONSTRAINT FK_homework_annotation_homework
                        FOREIGN KEY (homework_id) REFERENCES homework(id) ON DELETE CASCADE
                );
                CREATE UNIQUE INDEX IF NOT EXISTS UX_homework_annotation_homework_source
                    ON homework_annotation (homework_id, source_image_path);",

            _ => null
        };
    }
}
