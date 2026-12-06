#!/usr/bin/env python3
"""Check process-local metrics across a real gateway -> broker -> worker event."""
import json, os, time, urllib.request, uuid
from datetime import datetime, timezone
from auth_client import BASE as api, owner_authorization

def read(url):
    with urllib.request.urlopen(url, timeout=5) as response:
        return response.read().decode()
gateway=os.environ.get('TEST_GATEWAY_URL','http://localhost:8081').rstrip('/')
worker=os.environ.get('TEST_WORKER_URL','http://localhost:8082').rstrip('/')
def metric(base, name):
    lines = read(base+'/metrics').splitlines()
    return float(next(line.split(' ', 1)[1] for line in lines if line.startswith(name + ' ')))

before_worker = metric(worker, 'homesentinel_events_processed_total')
before_gateway = metric(gateway, 'homesentinel_gateway_published_total')
before_enrichment = metric(worker, 'homesentinel_vehicle_enrichment_completed_total')
event = dict(eventId=str(uuid.uuid4()), cameraId='front', type='vehicle_detected_synthetic', occurredAt=datetime.now(timezone.utc).isoformat(), durationSeconds=0, plate=None)
request = urllib.request.Request(api+'/api/gateway/events', json.dumps(event).encode(), {'Content-Type':'application/json','Authorization':owner_authorization()}, method='POST')
with urllib.request.urlopen(request, timeout=5) as response:
    assert response.status == 202
end = time.monotonic() + 45
while time.monotonic() < end:
    if metric(worker, 'homesentinel_events_processed_total') > before_worker and metric(gateway, 'homesentinel_gateway_published_total') > before_gateway and metric(worker, 'homesentinel_vehicle_enrichment_completed_total') > before_enrichment:
        break
    time.sleep(.5)
else:
    raise AssertionError('event counters did not advance')
assert metric(gateway, 'homesentinel_http_requests_total') >= 1
gateway_metrics = read(gateway+'/metrics')
assert 'homesentinel_gateway_outbox_pending_events ' in gateway_metrics
assert 'homesentinel_gateway_outbox_oldest_pending_age_seconds ' in gateway_metrics
assert 'homesentinel_gateway_outbox_observation_timestamp_seconds ' in gateway_metrics
assert metric(gateway, 'homesentinel_gateway_outbox_observation_timestamp_seconds') > 0
print('PASS: gateway, worker and synthetic enrichment metrics advance')
