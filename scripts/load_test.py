#!/usr/bin/env python3
"""Small local end-to-end test; creates synthetic heartbeat events."""
import concurrent.futures, json, math, os, time, urllib.error, urllib.request, uuid
from datetime import datetime, timezone

base=os.environ.get('HOMESENTINEL_URL','http://localhost:8080').rstrip('/')
count=int(os.environ.get('EVENTS','100'))
workers=int(os.environ.get('CONCURRENCY','10'))
timeout=float(os.environ.get('EVENT_TIMEOUT_SECONDS','45'))
if count < 1 or workers < 1 or timeout <= 0:
    raise SystemExit('EVENTS, CONCURRENCY and EVENT_TIMEOUT_SECONDS must be positive')

def send(_):
    event_id=uuid.uuid4().hex
    payload=json.dumps(dict(eventId=event_id,cameraId='front',type='heartbeat',occurredAt=datetime.now(timezone.utc).isoformat(),durationSeconds=0,plate=None)).encode()
    request=urllib.request.Request(base+'/api/gateway/events',payload,{'Content-Type':'application/json'},method='POST')
    started=time.perf_counter()
    try:
        with urllib.request.urlopen(request,timeout=10) as response:
            if response.status != 202: return ('rejected',None,None)
        accepted=(time.perf_counter()-started)*1000
        deadline=time.monotonic()+timeout
        while time.monotonic()<deadline:
            try:
                with urllib.request.urlopen(base+'/api/events/'+event_id,timeout=5) as response:
                    status=json.load(response).get('status')
                if status=='processed': return ('processed',accepted,(time.perf_counter()-started)*1000)
                if status=='rejected': return ('rejected',accepted,None)
            except urllib.error.HTTPError as error:
                if error.code != 404: return ('error',accepted,None)
            time.sleep(.2)
        return ('timeout',accepted,None)
    except (OSError,ValueError):
        return ('error',None,None)

def report(label, values):
    values=sorted(values)
    if not values: return
    def percentile(p): return values[max(0, math.ceil(len(values)*p)-1)]
    print(f'{label}_ms p50={percentile(.5):.1f} p95={percentile(.95):.1f} p99={percentile(.99):.1f} max={values[-1]:.1f}')

started=time.perf_counter()
with concurrent.futures.ThreadPoolExecutor(max_workers=workers) as pool:
    results=list(pool.map(send,range(count)))
elapsed=time.perf_counter()-started
processed=sum(status=='processed' for status,_,_ in results)
accepted=sum(ack is not None for _,ack,_ in results)
print(f'events={count} concurrency={workers} accepted={accepted} processed={processed} failed_or_timeout={count-processed} elapsed_s={elapsed:.2f} completed_per_second={processed/elapsed:.1f}')
report('gateway_ack', [ack for _,ack,_ in results if ack is not None])
report('end_to_end', [duration for _,_,duration in results if duration is not None])
print('Synthetic local test includes polling overhead; it is not a capacity or availability certification.')
if processed != count: raise SystemExit(1)
