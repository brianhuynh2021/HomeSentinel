#!/usr/bin/env python3
"""Check process-local metrics across a real gateway -> broker -> worker event."""
import json, time, urllib.request, uuid
from datetime import datetime, timezone

def read(url):
    with urllib.request.urlopen(url, timeout=5) as response:
        return response.read().decode()
def metric(port, name):
    lines = read(f'http://localhost:{port}/metrics').splitlines()
    return float(next(line.split(' ', 1)[1] for line in lines if line.startswith(name + ' ')))

before_worker = metric(8082, 'homesentinel_events_processed_total')
before_gateway = metric(8081, 'homesentinel_gateway_published_total')
event = dict(eventId=str(uuid.uuid4()), cameraId='front', type='heartbeat', occurredAt=datetime.now(timezone.utc).isoformat(), durationSeconds=0, plate=None, tenantId='local-demo')
request = urllib.request.Request('http://localhost:8081/events', json.dumps(event).encode(), {'Content-Type':'application/json'}, method='POST')
with urllib.request.urlopen(request, timeout=5) as response:
    assert response.status == 202
end = time.monotonic() + 45
while time.monotonic() < end:
    if metric(8082, 'homesentinel_events_processed_total') > before_worker and metric(8081, 'homesentinel_gateway_published_total') > before_gateway:
        break
    time.sleep(.5)
else:
    raise AssertionError('event counters did not advance')
assert metric(8081, 'homesentinel_http_requests_total') >= 1
print('PASS: gateway and worker metrics advance for a real event')
