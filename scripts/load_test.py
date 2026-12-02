#!/usr/bin/env python3
"""Small local end-to-end test; creates synthetic heartbeat events."""
import concurrent.futures, json, math, os, pathlib, random, sys, time, urllib.error, urllib.request, uuid
from collections import Counter
from datetime import datetime, timezone
sys.path.insert(0,str(pathlib.Path(__file__).resolve().parent.parent/'tests'))
from auth_client import setting

base=os.environ.get('HOMESENTINEL_URL','http://localhost:8080').rstrip('/')
count=int(os.environ.get('EVENTS','100'))
workers=int(os.environ.get('CONCURRENCY','10'))
timeout=float(os.environ.get('EVENT_TIMEOUT_SECONDS','45'))
retry_window=float(os.environ.get('THROTTLE_RETRY_SECONDS','20'))
user=setting('HOMESENTINEL_USER','demo')
password=setting('HOMESENTINEL_PASSWORD','local-demo-change-me')
login_request=urllib.request.Request(base+'/api/auth/login',json.dumps({'username':user,'password':password}).encode(),{'Content-Type':'application/json'},method='POST')
with urllib.request.urlopen(login_request,timeout=10) as login_response:
    authorization='Bearer '+json.load(login_response)['accessToken']
if count < 1 or workers < 1 or timeout <= 0 or retry_window <= 0:
    raise SystemExit('EVENTS, CONCURRENCY, EVENT_TIMEOUT_SECONDS and THROTTLE_RETRY_SECONDS must be positive')

throttled=0
throttle_sources=Counter()
transient_retries=Counter()
throttle_lock=__import__('threading').Lock()

def note_throttle(headers):
    global throttled
    source='api' if headers.get('X-RateLimit-Limit') else 'edge'
    with throttle_lock:
        throttled += 1
        throttle_sources[source] += 1

def wait_to_retry(attempt):
    time.sleep(min(1.0, .1*(2**min(attempt,3))) + random.uniform(0,.05))

def note_transient(status):
    with throttle_lock: transient_retries[str(status)] += 1

def wait_http_retry(attempt,headers):
    try: delay=min(3.0,max(0.0,float(headers.get('Retry-After','0'))))
    except ValueError: delay=0
    time.sleep(max(delay,min(1.0,.1*(2**min(attempt,3))))+random.uniform(0,.05))

def send(_):
    event_id=uuid.uuid4().hex
    payload=json.dumps(dict(eventId=event_id,cameraId='front',type='heartbeat',occurredAt=datetime.now(timezone.utc).isoformat(),durationSeconds=0,plate=None)).encode()
    started=time.perf_counter()
    post_deadline=time.monotonic()+retry_window
    attempt=0
    while time.monotonic()<post_deadline:
        request=urllib.request.Request(base+'/api/gateway/events',payload,{'Content-Type':'application/json','Authorization':authorization},method='POST')
        try:
            with urllib.request.urlopen(request,timeout=10) as response:
                if response.status not in (200,202): return (f'http_{response.status}',None,None)
            break
        except urllib.error.HTTPError as error:
            if error.code==429:
                note_throttle(error.headers);wait_to_retry(attempt);attempt+=1
            elif error.code in (502,503,504):
                note_transient(error.code);wait_http_retry(attempt,error.headers);attempt+=1
            else:return (f'http_{error.code}',None,None)
        except (OSError,ValueError):
            return ('network_error',None,None)
    else:
        return ('retry_timeout',None,None)
    accepted=(time.perf_counter()-started)*1000
    deadline=time.monotonic()+timeout
    poll_attempt=0
    poll_delay=.2
    while time.monotonic()<deadline:
        try:
            status_request=urllib.request.Request(base+'/api/events/'+event_id,headers={'Authorization':authorization})
            with urllib.request.urlopen(status_request,timeout=5) as response:
                status=json.load(response).get('status')
            if status=='processed': return ('processed',accepted,(time.perf_counter()-started)*1000)
            if status=='rejected': return ('rejected',accepted,None)
            poll_attempt=0
            poll_delay=min(1.0,poll_delay*1.5)
        except urllib.error.HTTPError as error:
            if error.code==404:
                poll_attempt=0
                poll_delay=min(1.0,poll_delay*1.5)
            elif error.code==429:
                note_throttle(error.headers);wait_to_retry(poll_attempt);poll_attempt+=1;continue
            elif error.code in (502,503,504):
                note_transient(error.code);wait_http_retry(poll_attempt,error.headers);poll_attempt+=1;continue
            else:
                return (f'http_{error.code}',accepted,None)
        except (OSError,ValueError):
            return ('network_error',accepted,None)
        time.sleep(poll_delay+random.uniform(0,.05))
    return ('timeout',accepted,None)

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
outcomes=Counter(status for status,_,_ in results)
print(f'events={count} concurrency={workers} accepted={accepted} processed={processed} failed_or_timeout={count-processed} elapsed_s={elapsed:.2f} completed_per_second={processed/elapsed:.1f}')
print(f'outcomes={dict(sorted(outcomes.items()))} throttled_responses={throttled} throttle_sources={dict(sorted(throttle_sources.items()))} transient_retries={dict(sorted(transient_retries.items()))}')
report('gateway_ack', [ack for _,ack,_ in results if ack is not None])
report('end_to_end', [duration for _,_,duration in results if duration is not None])
print('Synthetic local test includes polling overhead; it is not a capacity or availability certification.')
if processed != count: raise SystemExit(1)
