"""Check an isolated deployment before and after a rollout using the same receipt."""
import argparse
import json
import pathlib
import sys
import time
import urllib.error
import urllib.request
import uuid
from datetime import datetime, timezone

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'tests'))
from auth_client import BASE, owner_authorization


def call(path, payload=None):
    request = urllib.request.Request(BASE + path,
        data=json.dumps(payload).encode() if payload is not None else None,
        headers={'Content-Type': 'application/json', 'Authorization': owner_authorization()})
    try:
        with urllib.request.urlopen(request, timeout=5) as response:
            return response.status, json.load(response)
    except urllib.error.HTTPError as error:
        return error.code, {}


def check(receipt, replay, budget):
    if replay:
        event = json.loads(receipt.read_text())
    else:
        event = dict(eventId=uuid.uuid4().hex, type='vehicle_detected_synthetic', cameraId='front',
                     occurredAt=datetime.now(timezone.utc).isoformat(), durationSeconds=0, plate=None)
    start = time.monotonic()
    code, result = call('/api/gateway/events', event)
    expected = (200, 'already_queued') if replay else (202, 'queued_locally')
    if (code, result.get('status')) != expected or result.get('eventId') != event['eventId']:
        raise RuntimeError(f'Unexpected gateway receipt (HTTP {code})')
    if not replay:
        receipt.write_text(json.dumps(event))
    for label, prefix, expected_status in [('processed', '/api/events/', 'processed'),
                                           ('enriched', '/api/vehicles/events/', 'completed')]:
        while time.monotonic() - start < budget:
            code, result = call(prefix + event['eventId'])
            elapsed = time.monotonic() - start
            if code == 200 and result.get('status') == expected_status and elapsed <= budget:
                print(f'{label} visible after {elapsed:.2f}s')
                break
            if code not in (200, 404) or result.get('status') in ('failed', 'rejected'):
                raise RuntimeError(f'{label} check failed (HTTP {code})')
            time.sleep(0.25)
        else:
            raise TimeoutError(f'{label} not visible within {budget}s')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('receipt', type=pathlib.Path)
    parser.add_argument('--replay', action='store_true')
    parser.add_argument('--budget', type=int, default=45, help='total probe budget in seconds')
    args = parser.parse_args()
    if args.budget <= 0:
        parser.error('--budget must be positive')
    check(args.receipt, args.replay, args.budget)
