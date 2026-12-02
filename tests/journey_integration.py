#!/usr/bin/env python3
"""Verify individual event status through the gateway proxy and worker."""
import base64, json, time, urllib.error, urllib.request, uuid
from datetime import datetime, timezone

BASE = 'http://localhost:8080'
def request(method, path, body=None):
    data = None if body is None else json.dumps(body).encode()
    req = urllib.request.Request(BASE + path, data, {'Content-Type': 'application/json', 'Authorization': 'Basic '+base64.b64encode(b'demo:local-demo-change-me').decode()}, method=method)
    try:
        with urllib.request.urlopen(req, timeout=10) as response:
            return response.status, json.load(response)
    except urllib.error.HTTPError as error:
        return error.code, json.load(error)

def wait_for(predicate):
    deadline = time.monotonic() + 45
    while time.monotonic() < deadline:
        if predicate(): return
        time.sleep(.5)
    raise AssertionError('timed out waiting for processing')

original = request('GET', '/api/gateway/status')[1]['paused']
event = {'eventId': str(uuid.uuid4()), 'cameraId': 'back', 'type': 'heartbeat',
         'occurredAt': datetime.now(timezone.utc).isoformat(), 'durationSeconds': 0, 'plate': None}
path = '/api/gateway/events/' + event['eventId']
try:
    assert request('GET', path)[0] == 404
    assert request('PUT', '/api/gateway/connection', {'paused': True})[0] == 200
    assert request('POST', '/api/gateway/events', event)[0] == 202
    code, state = request('GET', path)
    assert code == 200 and state['state'] == 'pending' and state['eventId'] == event['eventId']
    assert request('GET', '/api/events/' + event['eventId'])[0] == 404
    assert request('PUT', '/api/gateway/connection', {'paused': False})[0] == 200
    wait_for(lambda: request('GET', path)[1].get('state') == 'published')
    wait_for(lambda: request('GET', '/api/events/' + event['eventId'])[1].get('status') == 'processed')
    assert request('GET', path)[1]['publishedAt'] is not None
    print('PASS: unknown → pending on gateway → broker acknowledged → worker processed')
finally:
    request('PUT', '/api/gateway/connection', {'paused': original})
