#!/usr/bin/env python3
"""Small synthetic vehicle throughput and paused-gateway recovery probe.

Writes events and temporarily pauses forwarding for the authenticated tenant.
Run only against an isolated demo stack; never use real camera data.
"""
import concurrent.futures, datetime, json, math, os, subprocess, sys, threading, time, urllib.error, urllib.request, uuid
sys.path.insert(0,os.path.join(os.path.dirname(__file__),'..','tests'))
from auth_client import owner_authorization
BASE=os.environ.get('HOMESENTINEL_URL','http://localhost:8080').rstrip('/')
COUNT=int(os.environ.get('EVENTS','20'))
CONCURRENCY=int(os.environ.get('CONCURRENCY','4'))
TIMEOUT=float(os.environ.get('TIMEOUT_SECONDS','60'))
if not 1<=COUNT<=1000 or not 1<=CONCURRENCY<=20 or not 5<=TIMEOUT<=300: raise SystemExit('EVENTS must be 1–1000, CONCURRENCY 1–20, TIMEOUT_SECONDS 5–300')
token=owner_authorization()
def request(path,method='GET',body=None):
    headers={'Authorization':token}
    if body is not None:headers['Content-Type']='application/json'
    req=urllib.request.Request(BASE+path,None if body is None else json.dumps(body).encode(),headers,method=method)
    try:
        with urllib.request.urlopen(req,timeout=15) as response:
            data=response.read();return response.status,json.loads(data) if data else None
    except urllib.error.HTTPError as e:return e.code,None

def payload():return {'eventId':'bench-'+uuid.uuid4().hex,'cameraId':'front','type':'vehicle_detected_synthetic','occurredAt':datetime.datetime.now(datetime.timezone.utc).isoformat(),'durationSeconds':0,'plate':None}
def submit(item):
    start=time.monotonic();status,_=request('/api/gateway/events','POST',item)
    if status!=202:raise RuntimeError(f'gateway returned HTTP {status}')
    return start,time.monotonic()
def await_result(item,start):
    deadline=start+TIMEOUT
    while time.monotonic()<deadline:
        status,result=request('/api/vehicles/events/'+item['eventId'])
        if status==200 and result['status']=='completed':return time.monotonic()-start
        if status==200 and result['status']=='failed':raise RuntimeError('enrichment reached the retry limit')
        if status not in (200,404):raise RuntimeError(f'query returned HTTP {status}')
        time.sleep(.5)
    raise TimeoutError('enrichment did not complete')
def percentile(values,p):return round(sorted(values)[max(0,math.ceil(p*len(values))-1)]*1000,1)
def run_one(_):
    item=payload();start,ack=submit(item);return ack-start,await_result(item,start)
status,state=request('/api/gateway/status')
if status!=200 or state['paused']:raise SystemExit('Gateway is unavailable or already paused; refusing to alter its state')
# Optional process sampling: BENCHMARK_PIDS=api:123,worker:456,gateway:789.
processes={}
for entry in filter(None,os.environ.get('BENCHMARK_PIDS','').split(',')):
    name,separator,pid=entry.partition(':')
    if not separator or not name or not pid.isdecimal():raise SystemExit('Invalid BENCHMARK_PIDS entry')
    processes[name]=pid
samples={name:[] for name in processes};done=threading.Event()
def sample_resources():
    while not done.is_set():
        for name,pid in processes.items():
            try:
                values=subprocess.check_output(['ps','-p',pid,'-o','%cpu=','-o','rss='],text=True,stderr=subprocess.DEVNULL).split()
                if len(values)==2:samples[name].append((float(values[0]),int(values[1])))
            except (subprocess.CalledProcessError,ValueError):pass
        done.wait(.5)
monitor=threading.Thread(target=sample_resources,daemon=True);monitor.start()
started=time.monotonic();results=[];errors=[]
with concurrent.futures.ThreadPoolExecutor(max_workers=CONCURRENCY) as pool:
    for future in concurrent.futures.as_completed([pool.submit(run_one,i) for i in range(COUNT)]):
        try:results.append(future.result())
        except Exception as exc:errors.append(str(exc))
elapsed=time.monotonic()-started
done.set();monitor.join()
report={'workload':{'syntheticEvents':COUNT,'concurrency':CONCURRENCY,'timeoutSeconds':TIMEOUT},'completed':len(results),'failed':len(errors),'elapsedSeconds':round(elapsed,2),'completedPerSecond':round(len(results)/elapsed,2),'errors':errors[:10]}
if processes:report['processSamples']={name:({'count':len(data),'maxCpuPercent':max(x[0] for x in data),'maxRssKiB':max(x[1] for x in data)} if data else {'count':0}) for name,data in samples.items()}
if results:
    report['ackMs']={f'p{p}':percentile([x[0] for x in results],p/100) for p in (50,95,99)}
    report['enrichedMs']={f'p{p}':percentile([x[1] for x in results],p/100) for p in (50,95,99)}
paused=False
try:
    status,_=request('/api/gateway/connection','PUT',{'paused':True})
    if status!=200:raise RuntimeError(f'could not pause gateway: HTTP {status}')
    paused=True;item=payload();start,_=submit(item)
    status,queued=request('/api/gateway/events/'+item['eventId'])
    if status!=200 or queued['state']!='pending':raise RuntimeError('event was not observed pending while paused')
    resumed=time.monotonic();status,_=request('/api/gateway/connection','PUT',{'paused':False})
    if status!=200:raise RuntimeError(f'could not resume gateway: HTTP {status}')
    paused=False;total=await_result(item,start)
    report['pauseRecovery']={'observedPending':True,'resumeToEnrichedMs':round((time.monotonic()-resumed)*1000,1),'submissionToEnrichedMs':round(total*1000,1),'note':'Per-tenant forwarding pause, not a physical network or broker outage.'}
except Exception as exc:report['recoveryError']=str(exc)
finally:
    if paused:
        status,_=request('/api/gateway/connection','PUT',{'paused':False})
        if status!=200:report['restoreError']=f'could not resume gateway: HTTP {status}'
print(json.dumps(report,indent=2))
if errors or 'recoveryError' in report or 'restoreError' in report:sys.exit(1)
