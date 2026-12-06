-- Run in an isolated restore or as a bounded maintenance step on an older outbox.
-- A zero UPDATE count means there are no more unlocked published rows to scrub.
WITH batch AS (
    SELECT seq FROM gateway_outbox
    WHERE state = 'published' AND (traceparent IS NOT NULL OR tracestate IS NOT NULL)
    ORDER BY seq
    LIMIT 500
    FOR UPDATE SKIP LOCKED
)
UPDATE gateway_outbox AS o SET traceparent = NULL, tracestate = NULL
FROM batch WHERE o.seq = batch.seq;
