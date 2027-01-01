namespace Exercita.Database;

internal static class ReviewSignals
{
    internal const string Sql = """
        CREATE OR REPLACE FUNCTION exercita_signal() RETURNS trigger LANGUAGE plpgsql AS $signal$
        DECLARE
            pupil text; course int; category text; material uuid; tenant text := 'exercita'; candidate uuid;
        BEGIN
            IF TG_TABLE_NAME='review_task' THEN
                PERFORM pg_notify('ruoyu_review',md5(NEW.student_id));
                RETURN NULL;
            END IF;
            IF TG_TABLE_NAME='homework_practice' THEN
                IF NEW.due IS NOT NULL THEN PERFORM pg_notify('ruoyu_practice',''); END IF;
                IF NEW.kind='paper' THEN
                    PERFORM pg_notify('ruoyu_change',md5(NEW.student_id));
                    IF NEW.state='submitted' AND (TG_OP='INSERT' OR OLD.state IS DISTINCT FROM NEW.state
                        OR OLD.payload->'pages' IS DISTINCT FROM NEW.payload->'pages') THEN
                        IF TG_OP='UPDATE' AND OLD.payload->'pages' IS DISTINCT FROM NEW.payload->'pages' THEN
                            UPDATE review_task SET state='superseded',lease=NULL
                            WHERE owner=tenant AND kind='repractice' AND source_id=NEW.id
                                AND payload->>'category'='initial'
                                AND state IN ('pending','processing','retrying','waiting_evidence');
                        END IF;
                        pupil:=NEW.student_id; course:=NEW.subject; category:='repractice'; material:=NEW.id;
                    END IF;
                END IF;
            ELSE
                IF TG_TABLE_NAME='homework_detail' THEN
                    candidate:=NEW.homework_id;
                ELSE
                    candidate:=NEW.id;
                END IF;
                PERFORM admit_submission(candidate);
                RETURN NULL;
            END IF;
            IF material IS NOT NULL THEN
                INSERT INTO review_task(id,owner,student_id,subject,kind,source_id,version,state,due,attempts,payload,created_at)
                SELECT gen_random_uuid(),tenant,pupil,course,category,material,'queued','pending',now(),0,
                    jsonb_build_object('category','initial'),now()
                WHERE NOT EXISTS (SELECT FROM review_task WHERE owner=tenant AND student_id=pupil
                    AND kind=category AND source_id=material AND subject=course AND payload->>'category'='initial'
                    AND state IN ('pending','processing','retrying'));
            END IF;
            RETURN NULL;
        END;
        $signal$;
        CREATE OR REPLACE TRIGGER review_ready AFTER INSERT OR UPDATE OF status ON homework
            FOR EACH ROW EXECUTE FUNCTION exercita_signal();
        CREATE OR REPLACE TRIGGER review_ready AFTER INSERT OR UPDATE OF image_paths,submitted_at ON homework_detail
            FOR EACH ROW EXECUTE FUNCTION exercita_signal();
        CREATE OR REPLACE TRIGGER review_ready AFTER INSERT OR UPDATE OF due,state,payload ON homework_practice
            FOR EACH ROW EXECUTE FUNCTION exercita_signal();
        CREATE OR REPLACE TRIGGER review_ready AFTER INSERT OR UPDATE OF due,state ON review_task
            FOR EACH ROW EXECUTE FUNCTION exercita_signal();
        """;
}
