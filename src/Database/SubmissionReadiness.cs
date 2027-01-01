namespace Exercita.Database;

internal static class SubmissionReadiness
{
    public const string Sql = """
        CREATE TABLE IF NOT EXISTS homework_image_promotion (
            path text PRIMARY KEY, part uuid NOT NULL REFERENCES image(image_id),
            token uuid NOT NULL DEFAULT gen_random_uuid(), due timestamptz NOT NULL DEFAULT now());
        CREATE INDEX IF NOT EXISTS homework_promotion_part ON homework_image_promotion(part);
        CREATE TABLE IF NOT EXISTS submission_readiness (
            homework_id uuid PRIMARY KEY REFERENCES homework(id) ON DELETE CASCADE,
            pages text NOT NULL DEFAULT '', ticket uuid, automatic boolean NOT NULL DEFAULT false,
            protected boolean NOT NULL DEFAULT false, submitted timestamptz);
        CREATE INDEX IF NOT EXISTS submission_waiting ON submission_readiness(homework_id)
            WHERE ticket IS NULL AND NOT protected AND submitted IS NOT NULL;

        CREATE OR REPLACE FUNCTION homework_ready(hid uuid) RETURNS boolean LANGUAGE sql STABLE AS $$
            SELECT NOT EXISTS (
                SELECT FROM homework_image_promotion p WHERE p.path IN (
                    SELECT jsonb_array_elements_text(nullif(image_paths,'')::jsonb)
                    FROM homework_detail WHERE homework_id=hid
                    UNION ALL SELECT image_path FROM homework_attachment WHERE homework_id=hid AND kind='image'))
        $$;

        CREATE OR REPLACE FUNCTION admit_submission(hid uuid) RETURNS void LANGUAGE plpgsql AS $$
        DECLARE
            current_input submission_readiness%ROWTYPE;
            pupil text; course int; status_code int; batch text; sent timestamptz; work uuid;
        BEGIN
            SELECT h.student_id,h.subject,h.status,d.image_paths,d.submitted_at
            INTO pupil,course,status_code,batch,sent FROM homework h JOIN homework_detail d ON d.homework_id=h.id
            WHERE h.id=hid AND h.deleted_at IS NULL AND h.homework_type='Normal';
            IF NOT FOUND OR status_code NOT IN (2,3) OR sent IS NULL THEN RETURN; END IF;
            INSERT INTO submission_readiness(homework_id,protected)
                VALUES(hid,status_code=3 OR EXISTS(SELECT FROM homework_annotation WHERE homework_id=hid))
                ON CONFLICT DO NOTHING;
            SELECT * INTO current_input FROM submission_readiness WHERE homework_id=hid FOR UPDATE;
            IF current_input.protected OR (status_code=3 AND NOT current_input.automatic) THEN RETURN; END IF;
            IF current_input.pages IS DISTINCT FROM batch THEN
                UPDATE review_task SET state='superseded',lease=NULL
                WHERE owner='exercita' AND kind='homework' AND source_id=hid AND payload->>'category'='initial'
                    AND state IN ('pending','processing','retrying','waiting_evidence');
                UPDATE submission_readiness SET pages=batch,ticket=NULL,submitted=sent WHERE homework_id=hid;
                current_input.ticket := NULL;
            END IF;
            IF batch IN ('','[]') OR NOT homework_ready(hid) THEN RETURN; END IF;
            IF current_input.ticket IS NOT NULL AND EXISTS(SELECT FROM review_task WHERE id=current_input.ticket)
                THEN RETURN; END IF;
            work:=gen_random_uuid();
            INSERT INTO review_task(id,owner,student_id,subject,kind,source_id,version,state,due,attempts,payload,created_at)
                VALUES(work,'exercita',pupil,course,'homework',hid,'queued','pending',now(),0,
                    jsonb_build_object('category','initial'),sent);
            UPDATE submission_readiness SET ticket=work WHERE homework_id=hid;
        END $$;

        CREATE OR REPLACE FUNCTION protect_assessment() RETURNS trigger LANGUAGE plpgsql AS $$
        DECLARE hid uuid:=NEW.homework_id;
        BEGIN
            IF current_setting('exercita.automatic_source',true)=hid::text THEN RETURN NULL; END IF;
            IF TG_TABLE_NAME='homework_detail' THEN
                IF NEW.reviewed_at IS NULL THEN RETURN NULL; END IF;
                IF TG_OP='UPDATE' AND NEW.reviewed_at IS NOT DISTINCT FROM OLD.reviewed_at AND
                    NEW.review_comments IS NOT DISTINCT FROM OLD.review_comments AND
                    NEW.grade_value IS NOT DISTINCT FROM OLD.grade_value AND NEW.score IS NOT DISTINCT FROM OLD.score
                    THEN RETURN NULL; END IF;
            END IF;
            INSERT INTO submission_readiness(homework_id,protected) VALUES(hid,true)
                ON CONFLICT(homework_id) DO UPDATE SET protected=true;
            UPDATE review_task SET state='superseded',lease=NULL
                WHERE owner='exercita' AND kind='homework' AND source_id=hid AND payload->>'category'='initial'
                    AND state IN ('pending','processing','retrying','waiting_evidence');
            RETURN NULL;
        END $$;
        CREATE OR REPLACE TRIGGER protect_grade AFTER INSERT OR UPDATE OF reviewed_at,grade_value,score,review_comments
            ON homework_detail FOR EACH ROW EXECUTE FUNCTION protect_assessment();
        CREATE OR REPLACE TRIGGER protect_annotation AFTER INSERT OR UPDATE OF document_json ON homework_annotation
            FOR EACH ROW EXECUTE FUNCTION protect_assessment();
        """;
}
