using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Npgsql;
using Microsoft.Extensions.Logging;

namespace Exercita.Database;

internal static class SchemaInitializer
{
    internal static async Task InitializeAsync(
        HomeworkDbContext context, ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("DatabaseInitializer");

        var pendingMigrations = (await context.Database.GetPendingMigrationsAsync()).ToList();

        var canConnect = await context.Database.CanConnectAsync();
        if (pendingMigrations.Count == 0)
        {
            if (!canConnect)
            {
                logger.LogInformation("数据库不存在，且当前上下文未配置迁移，正在使用 EnsureCreated 自动创建");
                var created = await context.Database.EnsureCreatedAsync();
                logger.LogInformation(created ? "数据库和表已自动创建" : "数据库已存在，无需创建");
                return;
            }

            logger.LogInformation("数据库已是最新状态，无需迁移");
            await EnsureSchemaIntegrityAsync(context, logger);
            return;
        }

        if (!canConnect)
        {
            logger.LogInformation("数据库不存在，将通过迁移自动创建");
            await context.Database.MigrateAsync();
            logger.LogInformation("数据库创建并迁移完成");
            return;
        }

        var appliedMigrations = (await context.Database.GetAppliedMigrationsAsync()).ToList();

        if (appliedMigrations.Count == 0)
        {
            logger.LogInformation("检测到遗留数据库（由 EnsureCreated 创建），正在迁移到 Migrations 模式");

            try
            {
                await context.Database.MigrateAsync();
                logger.LogInformation("遗留数据库迁移完成");
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DuplicateTable)
            {
                logger.LogWarning("遗留数据库中已存在部分表，切换到兼容模式");
                await StampMigrationsAsync(context, pendingMigrations, logger);
                await EnsureSchemaIntegrityAsync(context, logger);
            }
        }
        else
        {
            logger.LogInformation("发现 {Count} 个待应用的数据库迁移：{Migrations}",
                pendingMigrations.Count, string.Join(", ", pendingMigrations));
            await context.Database.MigrateAsync();
            logger.LogInformation("数据库迁移完成");
        }
    }

    private static async Task StampMigrationsAsync(
        HomeworkDbContext context, List<string> pendingMigrations, ILogger logger)
    {
        await context.Database.OpenConnectionAsync();
        try
        {
            await using var cmd = context.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE IF NOT EXISTS ""__EFMigrationsHistory"" (
                    ""MigrationId"" TEXT NOT NULL,
                    ""ProductVersion"" TEXT NOT NULL,
                    CONSTRAINT ""PK___EFMigrationsHistory"" PRIMARY KEY (""MigrationId"")
                )";
            await cmd.ExecuteNonQueryAsync();

            var productVersion = typeof(DbContext).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion ?? "8.0.4";

            foreach (var migration in pendingMigrations)
            {
                await using var insertCmd = context.Database.GetDbConnection().CreateCommand();
                insertCmd.CommandText = @"
                    INSERT INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
                    VALUES (@MigrationId, @ProductVersion)";

                var migrationIdParam = insertCmd.CreateParameter();
                migrationIdParam.ParameterName = "@MigrationId";
                migrationIdParam.Value = migration;
                insertCmd.Parameters.Add(migrationIdParam);

                var versionParam = insertCmd.CreateParameter();
                versionParam.ParameterName = "@ProductVersion";
                versionParam.Value = productVersion;
                insertCmd.Parameters.Add(versionParam);

                await insertCmd.ExecuteNonQueryAsync();
            }

            logger.LogInformation("遗留数据库已标记所有迁移为已应用");
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    private static async Task EnsureSchemaIntegrityAsync(
        HomeworkDbContext context, ILogger logger)
    {
        var entityTypes = context.Model.GetEntityTypes();
        var missingTables = new List<string>();

        await context.Database.OpenConnectionAsync();
        try
        {
            foreach (var entityType in entityTypes)
            {
                var tableName = entityType.GetTableName();
                if (string.IsNullOrEmpty(tableName)) continue;

                await using var cmd = context.Database.GetDbConnection().CreateCommand();
                cmd.CommandText = @"
                    SELECT EXISTS (
                        SELECT FROM information_schema.tables
                        WHERE table_schema = 'public'
                        AND table_name = @tableName
                    )";

                var param = cmd.CreateParameter();
                param.ParameterName = "@tableName";
                param.Value = tableName;
                cmd.Parameters.Add(param);

                var result = await cmd.ExecuteScalarAsync();
                var exists = (bool)result!;
                if (!exists)
                {
                    missingTables.Add(tableName);
                }
            }
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }

        if (missingTables.Count == 0)
        {
            return;
        }

        // Create missing parent tables before their dependants.
        var orderedMissingTables = OrderByDependencies(entityTypes, missingTables);

        logger.LogWarning("检测到缺失的数据库表：{Tables}，正在按 FK 依赖顺序自动修复：{OrderedTables}",
            string.Join(", ", missingTables), string.Join(", ", orderedMissingTables));

        foreach (var tableName in orderedMissingTables)
        {
            var sql = GetTableCreationSql(tableName);
            if (sql != null)
            {
                // Declarative DDL contains literal JSON/function braces, not EF format placeholders.
                await context.Database.ExecuteSqlRawAsync(sql.Replace("{", "{{", StringComparison.Ordinal)
                    .Replace("}", "}}", StringComparison.Ordinal));
                logger.LogInformation("已创建缺失的表：{Table}", tableName);
            }
            else
            {
                logger.LogError("无法自动创建表 {Table}：缺少建表SQL定义，请手动创建", tableName);
            }
        }
    }

    private static List<string> OrderByDependencies(
        IEnumerable<IEntityType> entityTypes,
        List<string> missingTables)
    {
        var missingSet = new HashSet<string>(missingTables);
        var entityTypeByTable = entityTypes
            .Where(e => !string.IsNullOrEmpty(e.GetTableName()))
            .ToDictionary(e => e.GetTableName()!, StringComparer.OrdinalIgnoreCase);

        var dependencies = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in missingTables)
        {
            var deps = new List<string>();
            if (entityTypeByTable.TryGetValue(table, out var entityType))
            {
                foreach (var fk in entityType.GetForeignKeys())
                {
                    var principalTable = fk.PrincipalEntityType.GetTableName();
                    if (!string.IsNullOrEmpty(principalTable)
                        && missingSet.Contains(principalTable)
                        && !principalTable.Equals(table, StringComparison.OrdinalIgnoreCase))
                    {
                        deps.Add(principalTable);
                    }
                }
            }
            dependencies[table] = deps;
        }

        var result = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Visit(string table)
        {
            if (visited.Contains(table)) return;
            if (!visiting.Add(table)) return;

            if (dependencies.TryGetValue(table, out var deps))
            {
                foreach (var dep in deps)
                {
                    Visit(dep);
                }
            }

            visiting.Remove(table);
            visited.Add(table);
            result.Add(table);
        }

        foreach (var table in missingTables)
        {
            Visit(table);
        }

        return result;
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
