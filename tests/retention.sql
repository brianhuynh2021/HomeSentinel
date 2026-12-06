-- All fixture tables are private to this psql session.
\set ON_ERROR_STOP on
SET search_path TO pg_temp;
CREATE TEMP TABLE tenant_home_events(tenant_id text, event_id text, type text, occurred_at timestamptz);
CREATE TEMP TABLE tenant_processed_events(tenant_id text, event_id text, status text);
CREATE TEMP TABLE home_events(event_id text, type text, occurred_at timestamptz);
CREATE TEMP TABLE processed_events(event_id text, status text);
INSERT INTO tenant_home_events VALUES
  ('local-demo','old','heartbeat',now()-interval '40 days'),
  ('local-demo','recent','heartbeat',now()),
  ('local-demo','incident','motion_detected',now()-interval '40 days'),
  ('other','old','heartbeat',now()-interval '40 days');
INSERT INTO tenant_processed_events SELECT tenant_id,event_id,'processed' FROM tenant_home_events;
INSERT INTO home_events SELECT event_id,type,occurred_at FROM tenant_home_events WHERE tenant_id='local-demo';
INSERT INTO processed_events SELECT event_id,'processed' FROM home_events;
\set tenant_id local-demo
\set keep_days 30
\ir ../scripts/retain_heartbeats.sql
DO $$ BEGIN
  IF (SELECT count(*) FROM tenant_home_events) <> 4 THEN RAISE EXCEPTION 'preview changed data'; END IF;
END $$;
\set apply true
\ir ../scripts/retain_heartbeats.sql
\ir ../scripts/retain_heartbeats.sql
DO $$ BEGIN
  IF EXISTS (SELECT FROM tenant_home_events WHERE tenant_id='local-demo' AND event_id='old')
     OR EXISTS (SELECT FROM home_events WHERE event_id='old')
     OR (SELECT count(*) FROM tenant_home_events) <> 3 OR (SELECT count(*) FROM home_events) <> 2
     OR EXISTS (SELECT FROM tenant_processed_events WHERE tenant_id='local-demo' AND event_id='old')
     OR EXISTS (SELECT FROM processed_events WHERE event_id='old')
     OR (SELECT count(*) FROM tenant_processed_events) <> 3 OR (SELECT count(*) FROM processed_events) <> 2
  THEN RAISE EXCEPTION 'retention scope, event history, or expiry receipts are incorrect'; END IF;
END $$;
CREATE TEMP TABLE gateway_outbox(seq bigint PRIMARY KEY,state text,traceparent text,tracestate text,published_at text);
INSERT INTO gateway_outbox VALUES
  (1,'pending','trace','state',NULL),
  (2,'published','trace','state',to_char((now()-interval '40 days') AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US')||'0+00:00'),
  (3,'published','trace','state',to_char(now() AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US')||'0+00:00');
\ir ../scripts/clear_published_trace_context.sql
DO $$ BEGIN
  IF (SELECT count(*) FROM gateway_outbox WHERE state='pending' AND traceparent='trace' AND tracestate='state') <> 1
     OR (SELECT count(*) FROM gateway_outbox WHERE state='published' AND traceparent IS NULL AND tracestate IS NULL) <> 2
  THEN RAISE EXCEPTION 'wrong trace context scrubbed'; END IF;
END $$;
\set keep_days 30
\set apply false
\ir ../scripts/retain_gateway_outbox.sql
DO $$ BEGIN
  IF (SELECT count(*) FROM gateway_outbox) <> 3 THEN RAISE EXCEPTION 'outbox preview changed data'; END IF;
END $$;
\set apply true
\ir ../scripts/retain_gateway_outbox.sql
\ir ../scripts/retain_gateway_outbox.sql
DO $$ BEGIN
  IF EXISTS (SELECT FROM gateway_outbox WHERE seq=2)
     OR (SELECT count(*) FROM gateway_outbox WHERE state='pending') <> 1
     OR (SELECT count(*) FROM gateway_outbox WHERE state='published') <> 1
  THEN RAISE EXCEPTION 'outbox retention removed pending/recent data or was not idempotent'; END IF;
END $$;
