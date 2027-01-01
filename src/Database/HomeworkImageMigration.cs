namespace Exercita.Database;

// The deployer verifies staged objects at their permanent keys before starting this version.
// Keep list order, duplicates and every existing permanent image path.
internal static class HomeworkImageMigration
{
    internal const string Sql = """
        DO $migration$
        BEGIN
          IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema=current_schema()
              AND table_name='homework_daily_submission' AND column_name='image_paths' AND data_type='jsonb') THEN
            ALTER TABLE homework_daily_submission ALTER COLUMN image_paths DROP DEFAULT;
            ALTER TABLE homework_daily_submission ALTER COLUMN image_paths TYPE text USING
              CASE WHEN jsonb_typeof(image_paths)='string' THEN image_paths #>> ARRAY[]::text[] ELSE image_paths::text END;
            ALTER TABLE homework_daily_submission ALTER COLUMN image_paths SET DEFAULT '[]';
          END IF;
          UPDATE homework_daily_submission d SET image_paths=(
            SELECT jsonb_agg(CASE WHEN path ~ '^uploads/staging/[0-9a-f]{{32}}/upload[.]jpg$'
              THEN 'uploads/homework/' || d.homework_id::text || '/' || lower(d.student_id::text) || '/'
                || split_part(path,'/',3) || '.jpg' ELSE path END ORDER BY ord)::text
            FROM jsonb_array_elements_text(d.image_paths::jsonb) WITH ORDINALITY AS item(path,ord)
          ) WHERE image_paths LIKE '%uploads/staging/%';
        END $migration$;
        """;
}
