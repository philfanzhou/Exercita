namespace Exercita.Database;

public static class HomeworkAttachmentSchema
{
    public const string AttachmentsSql = """
        CREATE TABLE IF NOT EXISTS homework_attachment (
            id UUID PRIMARY KEY,
            homework_id UUID NOT NULL REFERENCES homework(id),
            kind VARCHAR(10) NOT NULL,
            image_path TEXT NULL,
            url TEXT NULL,
            display_name TEXT NULL,
            sort_order INT NOT NULL,
            CONSTRAINT ck_homework_attachment_kind CHECK (
                (kind = 'image' AND image_path IS NOT NULL AND url IS NULL) OR
                (kind = 'link' AND url IS NOT NULL AND image_path IS NULL))
        );
        CREATE INDEX IF NOT EXISTS ix_homework_attachment_order ON homework_attachment(homework_id, sort_order);
        """;
    public const string CleanupSql = """
        CREATE TABLE IF NOT EXISTS homework_image_cleanup (
            id UUID PRIMARY KEY,
            homework_id UUID NOT NULL,
            student_id VARCHAR(36) NOT NULL,
            image_path TEXT NOT NULL,
            created_at TIMESTAMPTZ NOT NULL,
            next_attempt_at TIMESTAMPTZ NULL,
            claim_id UUID NULL,
            lease_until TIMESTAMPTZ NULL
        );
        CREATE INDEX IF NOT EXISTS ix_homework_image_cleanup_next_attempt ON homework_image_cleanup(next_attempt_at, created_at);
        """;
}
