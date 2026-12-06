-- psql -v tenant_id=... -v keep_days=... [-v apply=true] -f scripts/retain_heartbeats.sql
-- Preview by default. Each invocation handles at most 500 processed heartbeat rows and receipts.
\set ON_ERROR_STOP on
\if :{?apply}
\else
  \set apply false
\endif
BEGIN;
CREATE TEMP TABLE retention_policy (
    tenant_id text CHECK (length(tenant_id) > 0),
    keep_days integer CHECK (keep_days >= 1)
) ON COMMIT DROP;
INSERT INTO retention_policy VALUES (:'tenant_id', :'keep_days'::integer);
CREATE TEMP TABLE expired_heartbeats ON COMMIT DROP AS
SELECT e.tenant_id, e.event_id
FROM tenant_home_events e
JOIN tenant_processed_events p USING (tenant_id, event_id)
JOIN retention_policy policy USING (tenant_id)
WHERE e.type = 'heartbeat' AND p.status = 'processed'
  AND e.occurred_at < now() - make_interval(days => policy.keep_days)
ORDER BY e.occurred_at, e.event_id
LIMIT 500
FOR UPDATE OF e SKIP LOCKED;

SELECT count(*) AS batch_size FROM expired_heartbeats;
\if :apply
  -- Startup can import the original local-demo table. Remove its matching source as well.
  DELETE FROM home_events legacy USING expired_heartbeats expired, retention_policy policy
  WHERE expired.tenant_id = 'local-demo' AND legacy.event_id = expired.event_id
    AND legacy.type = 'heartbeat' AND legacy.occurred_at < now() - make_interval(days => policy.keep_days);
  DELETE FROM processed_events legacy USING expired_heartbeats expired
  WHERE expired.tenant_id = 'local-demo' AND legacy.event_id = expired.event_id;
  DELETE FROM tenant_processed_events p USING expired_heartbeats expired
  WHERE (p.tenant_id,p.event_id)=(expired.tenant_id,expired.event_id) AND p.status='processed';
  DELETE FROM tenant_home_events e USING expired_heartbeats expired
  WHERE (e.tenant_id, e.event_id) = (expired.tenant_id, expired.event_id);
  COMMIT;
\else
  ROLLBACK;
\endif
