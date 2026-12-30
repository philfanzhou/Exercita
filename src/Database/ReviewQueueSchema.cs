namespace Exercita.Database;

public static class ReviewQueueSchema
{
    public const string Sql = """
        CREATE TABLE IF NOT EXISTS review_task (
            id uuid NOT NULL PRIMARY KEY,
            owner text NOT NULL,
            student_id text NOT NULL,
            subject integer NOT NULL,
            kind text NOT NULL,
            source_id uuid NOT NULL,
            version text NOT NULL,
            state text NOT NULL,
            lease uuid,
            holder uuid,
            due timestamp with time zone NOT NULL,
            attempts integer NOT NULL,
            payload jsonb NOT NULL,
            result jsonb,
            created_at timestamp with time zone NOT NULL);
        CREATE INDEX IF NOT EXISTS review_task_queue_idx ON review_task(owner,student_id,kind,state,due);
        CREATE INDEX IF NOT EXISTS review_task_source_idx ON review_task(owner,student_id,kind,source_id);
        CREATE TABLE IF NOT EXISTS data_feedback (
            id uuid NOT NULL PRIMARY KEY,
            task_id uuid NOT NULL,
            actor uuid NOT NULL,
            category text NOT NULL,
            intent text NOT NULL,
            target jsonb NOT NULL,
            note text NOT NULL,
            created_at timestamp with time zone NOT NULL);
        CREATE INDEX IF NOT EXISTS data_feedback_task_idx ON data_feedback(task_id);
        """;

}
