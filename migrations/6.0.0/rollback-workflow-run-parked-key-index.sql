-- Undoes migrations/6.0.0/workflow-run-parked-key-index.sql, for a rollback to a release before the
-- Wait workflow step.
--
-- WHAT IS LOST: the runs that are waiting. A release without the step does not know the Parked
-- status of a run or of a step. It would leave those runs stuck for ever, with a status it serves as
-- a number. So this file ends them first: every run with a parked step becomes Cancelled, whether
-- the run reads Parked or still reads Pending or Running because a step ahead of the parked one was
-- retried. Its parked and pending steps become Cancelled, and a step left running becomes Unknown,
-- each with the reason written on the step, and nothing of them runs. What the waiting steps were for
-- is lost with them, and so is the work the runs would have done.
-- Run it with the API stopped, as every rollback is run, and before the older build starts. Steps
-- that already succeeded keep their outcome. The index is dropped too. It only speeds a query up.
--
-- A workflow that has a Wait step stays saved, and an older host cannot run it: the step fails
-- with "No handler is registered for action type 'Wait'". Take the step out of such workflows
-- before they next fire, or switch them off.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-workflow-run-parked-key-index.sql
--
-- Safe to run twice: the second run finds no parked run and no parked step.
-- barako:rerunnable

UPDATE public.mt_doc_workflow_runs AS r
SET data = jsonb_set(
        jsonb_set(
            jsonb_set(
                jsonb_set(
                    jsonb_set(
                        r.data,
                        '{Actions}',
                        (SELECT COALESCE(jsonb_agg(
                                    CASE WHEN (a.attempt ->> 'Status')::integer IN (0, 7)
                                        THEN a.attempt || jsonb_build_object(
                                            'Status', 6,
                                            'Error', 'Cancelled by the rollback to a release without the Wait step.',
                                            'NextAttemptAt', NULL::text,
                                            'LeasedBy', NULL::text,
                                            'LeaseExpiresAt', NULL::text,
                                            'CompletedAt', to_char(now() AT TIME ZONE 'utc', 'YYYY-MM-DD"T"HH24:MI:SS.US"+00:00"'))
                                        WHEN (a.attempt ->> 'Status')::integer = 1
                                        THEN a.attempt || jsonb_build_object(
                                            'Status', 4,
                                            'Error', 'Stopped by the rollback to a release without the Wait step. It is not known whether it finished.',
                                            'NextAttemptAt', NULL::text,
                                            'LeasedBy', NULL::text,
                                            'LeaseExpiresAt', NULL::text,
                                            'CompletedAt', to_char(now() AT TIME ZONE 'utc', 'YYYY-MM-DD"T"HH24:MI:SS.US"+00:00"'))
                                        ELSE a.attempt
                                    END
                                    ORDER BY a.position), '[]'::jsonb)
                         FROM jsonb_array_elements(r.data -> 'Actions') WITH ORDINALITY AS a(attempt, position))),
                    '{Status}', '5'::jsonb),
                '{CancelledAt}', to_jsonb(to_char(now() AT TIME ZONE 'utc', 'YYYY-MM-DD"T"HH24:MI:SS.US"+00:00"'))),
            '{CompletedAt}', to_jsonb(to_char(now() AT TIME ZONE 'utc', 'YYYY-MM-DD"T"HH24:MI:SS.US"+00:00"'))),
        '{NextDueAt}', 'null'::jsonb)
    || jsonb_build_object('ParkedKey', NULL::text)
WHERE (r.data ->> 'Status')::integer = 6
   OR EXISTS (SELECT 1 FROM jsonb_array_elements(r.data -> 'Actions') AS p(attempt)
              WHERE (p.attempt ->> 'Status')::integer = 7);

DROP INDEX IF EXISTS public.mt_doc_workflow_runs_idx_parked_key;
