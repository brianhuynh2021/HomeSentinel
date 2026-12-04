WITH stages AS (
 SELECT EXTRACT(EPOCH FROM (o.published_at::timestamptz-o.created_at::timestamptz))*1000 AS outbox_ms,
        EXTRACT(EPOCH FROM (p.processed_at-o.published_at::timestamptz))*1000 AS broker_to_transaction_ms,
        EXTRACT(EPOCH FROM (v.completed_at-p.processed_at))*1000 AS processing_to_enrichment_ms
 FROM gateway_outbox o JOIN tenant_processed_events p ON p.tenant_id=o.tenant_id AND p.event_id=o.event_id
 JOIN vehicle_enrichments v ON v.tenant_id=o.tenant_id AND v.event_id=o.event_id
 WHERE o.event_id LIKE 'bench-%' AND o.published_at IS NOT NULL AND v.completed_at IS NOT NULL
)
SELECT count(*) AS samples,
 round((percentile_cont(.5) WITHIN GROUP (ORDER BY outbox_ms))::numeric,1) AS outbox_p50_ms,
 round((percentile_cont(.95) WITHIN GROUP (ORDER BY outbox_ms))::numeric,1) AS outbox_p95_ms,
 round((percentile_cont(.5) WITHIN GROUP (ORDER BY broker_to_transaction_ms))::numeric,1) AS broker_to_transaction_p50_ms,
 round((percentile_cont(.95) WITHIN GROUP (ORDER BY broker_to_transaction_ms))::numeric,1) AS broker_to_transaction_p95_ms,
 round((percentile_cont(.5) WITHIN GROUP (ORDER BY processing_to_enrichment_ms))::numeric,1) AS processing_to_enrichment_p50_ms,
 round((percentile_cont(.95) WITHIN GROUP (ORDER BY processing_to_enrichment_ms))::numeric,1) AS processing_to_enrichment_p95_ms,
 count(*) FILTER (WHERE broker_to_transaction_ms<0) AS negative_broker_measurements
FROM stages;
