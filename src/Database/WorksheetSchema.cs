namespace Exercita.Database;

internal static class WorksheetSchema
{
    internal const string Sql = """
        CREATE TABLE IF NOT EXISTS homework_worksheet (
            id uuid PRIMARY KEY, teacher_id uuid NOT NULL, student_id uuid NOT NULL, subject int NOT NULL,
            title text NOT NULL, question_ids uuid[] NOT NULL, expires_at timestamptz NOT NULL,
            byte_length int NOT NULL, publication_hash text NULL);
        CREATE INDEX IF NOT EXISTS ix_homework_worksheet_expiry ON homework_worksheet(expires_at)
            WHERE publication_hash IS NULL;
        """;
}
