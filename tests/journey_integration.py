#!/usr/bin/env python3
"""Verify individual event status through the gateway proxy and worker."""
import json, time, urllib.error, urllib.request, uuid
from datetime import datetime, timezone
from auth_client import BASE, owner_authorization

def request(method, path, body=None):
    data = None if body is None else json.dumps(body).encode()
    req = urllib.request.Request(BASE + path, data, {'Content-Type': 'application/json', 'Authorization': owner_authorization()}, method=method)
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
    backlog = [{**event, 'eventId': str(uuid.uuid4())} for _ in range(4)]
    for queued in backlog:
        assert request('POST', '/api/gateway/events', queued)[0] == 202
    assert request('POST', '/api/gateway/events', event)[1]['status'] == 'already_queued'
    started = time.monotonic()
    assert request('PUT', '/api/gateway/connection', {'paused': False})[0] == 200
    wait_for(lambda: request('GET', path)[1].get('state') == 'published')
    wait_for(lambda: request('GET', '/api/events/' + event['eventId'])[1].get('status') == 'processed')
    assert request('GET', path)[1]['publishedAt'] is not None
    for queued in backlog:
        wait_for(lambda: request('GET', '/api/events/' + queued['eventId'])[1].get('status') == 'processed')
    print(f'{len(backlog) + 1} queued records visible after resume in {time.monotonic() - started:.2f}s')
    print('PASS: unknown → pending on gateway → broker acknowledged → worker processed')
finally:
    request('PUT', '/api/gateway/connection', {'paused': original})
