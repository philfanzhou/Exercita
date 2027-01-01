namespace Exercita.Database;

internal static class ImageOrientationSchema
{
    internal const string Sql = """
        CREATE TABLE IF NOT EXISTS image(
            image_id uuid PRIMARY KEY, current_file_id uuid NOT NULL, revision bigint NOT NULL DEFAULT 1);
        CREATE TABLE IF NOT EXISTS image_file(
            file_id uuid PRIMARY KEY, image_id uuid NOT NULL REFERENCES image(image_id) ON DELETE CASCADE,
            object_key text NOT NULL UNIQUE, content_sha256 text NOT NULL, mime_type text NOT NULL,
            byte_length bigint NOT NULL, retired_at timestamptz);
        CREATE INDEX IF NOT EXISTS image_file_owner ON image_file(image_id);
        ALTER TABLE image
            ADD COLUMN IF NOT EXISTS orientation_status text,
            ADD COLUMN IF NOT EXISTS orientation_started timestamptz,
            ADD COLUMN IF NOT EXISTS orientation_attempt uuid,
            ADD COLUMN IF NOT EXISTS orientation_operation uuid,
            ADD COLUMN IF NOT EXISTS processing_until timestamptz,
            ADD COLUMN IF NOT EXISTS next_retry_at timestamptz,
            ADD COLUMN IF NOT EXISTS retry_count integer NOT NULL DEFAULT 0,
            ADD COLUMN IF NOT EXISTS last_error text,
            ADD COLUMN IF NOT EXISTS last_failure_at timestamptz,
            ADD COLUMN IF NOT EXISTS orientation_result jsonb,
            ADD COLUMN IF NOT EXISTS requested_degrees smallint;
        CREATE INDEX IF NOT EXISTS image_orientation_due ON image(next_retry_at,orientation_started)
            WHERE orientation_status IN ('pending','retry','processing');
        """;
}
