-- Preview by default. Each invocation handles at most 500 published rows.
-- Example: psql -X -v keep_days=30 -f scripts/retain_gateway_outbox.sql
-- Apply:   psql -X -v keep_days=30 -v apply=true -f scripts/retain_gateway_outbox.sql
\set ON_ERROR_STOP on
\if :{?apply}
\else
  \set apply false
\endif
BEGIN;
CREATE TEMP TABLE gateway_retention_policy (
    keep_days integer CHECK (keep_days >= 1)
) ON COMMIT DROP;
INSERT INTO gateway_retention_policy VALUES (:'keep_days'::integer);
CREATE TEMP TABLE expired_gateway_outbox ON COMMIT DROP AS
SELECT o.seq
FROM gateway_outbox o
CROSS JOIN gateway_retention_policy policy
WHERE o.state='published' AND o.published_at IS NOT NULL
  AND o.published_at < (
    SELECT to_char(date_trunc('day',now() AT TIME ZONE 'UTC') - make_interval(days => policy.keep_days),
                   'YYYY-MM-DD"T"HH24:MI:SS.US') || '0+00:00'
  )
ORDER BY o.published_at,o.seq
LIMIT 500
FOR UPDATE OF o SKIP LOCKED;

SELECT count(*) AS batch_size FROM expired_gateway_outbox;
\if :apply
  DELETE FROM gateway_outbox o USING expired_gateway_outbox expired
  WHERE o.seq=expired.seq AND o.state='published';
  COMMIT;
\else
  ROLLBACK;
\endif
