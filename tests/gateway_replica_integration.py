#!/usr/bin/env python3
"""Verify concurrent outbox claims, per-camera idempotency, and gateway peer recovery."""
import json, os, subprocess, time, urllib.error, urllib.parse, urllib.request, uuid
from datetime import datetime, timezone, timedelta
from auth_client import BASE, owner_authorization

TOKEN=owner_authorization()
PROMETHEUS=os.environ.get('PROMETHEUS_URL','http://localhost:9090').rstrip('/')
gateway_ids=subprocess.run(['docker','compose','ps','-q','gateway'],check=True,capture_output=True,text=True).stdout.splitlines()
assert len(gateway_ids)>=2,'start at least two gateway replicas for this integration check'
stopped_id=gateway_ids[0]

def request(path,method='GET',body=None):
    headers={'Authorization':TOKEN}
    payload=None
    if body is not None:
        headers['Content-Type']='application/json';payload=json.dumps(body).encode()
    req=urllib.request.Request(BASE+path,payload,headers,method=method)
    try:
        with urllib.request.urlopen(req,timeout=12) as response:
            raw=response.read();return response.status,json.loads(raw) if raw else None
    except urllib.error.HTTPError as error:
        raw=error.read()
        try: data=json.loads(raw) if raw else None
        except ValueError: data=None
        return error.code,data

def metric_vector(expression):
    query=urllib.parse.urlencode({'query':expression})
    with urllib.request.urlopen(PROMETHEUS+'/api/v1/query?'+query,timeout=8) as response: data=json.load(response)
    assert data['status']=='success',data
    return {row['metric'].get('instance',''):float(row['value'][1]) for row in data['data']['result']}

def wait_for_gateway_targets(timeout=45):
    deadline=time.monotonic()+timeout;started=datetime.now(timezone.utc)
    while time.monotonic()<deadline:
        url=PROMETHEUS+'/api/v1/targets?'+urllib.parse.urlencode({'state':'active'})
        with urllib.request.urlopen(url,timeout=8) as response: data=json.load(response)
        rows=[target for target in data['data']['activeTargets'] if target['labels'].get('job')=='homesentinel-gateway']
        fresh=[datetime.fromisoformat(target['lastScrape'].replace('Z','+00:00'))>=started for target in rows]
        if len(rows)==len(gateway_ids) and all(target['health']=='up' for target in rows) and all(fresh):
            return {target['labels']['instance'] for target in rows}
        time.sleep(.5)
    raise AssertionError(f'Prometheus has not freshly scraped every gateway replica: {rows}')

def wait_for_incidents(events,since,timeout=90):
    expected={event['eventId'] for event in events};deadline=time.monotonic()+timeout
    while time.monotonic()<deadline:
        present=set();cursor_at=None;cursor_id=None
        while True:
            params={'since':since.isoformat()}
            if cursor_at is not None: params.update({'beforeAt':cursor_at,'beforeId':cursor_id})
            code,page=request('/api/home/incidents?'+urllib.parse.urlencode(params))
            assert code==200,page
            present|={item['eventId'] for item in page['items']} & expected
            cursor_at=page.get('nextAt');cursor_id=page.get('nextId')
            if cursor_at is None: break
        if present==expected: return
        time.sleep(.8)
    raise AssertionError(f'events did not reach incident history: {sorted(expected-present)}')

def enqueue_batch(prefix,count):
    events=[]
    base_time=datetime.now(timezone.utc)
    for index in range(count):
        event={'eventId':prefix+uuid.uuid4().hex,'cameraId':['front','gate','back'][index%3],
               'type':'motion_detected','occurredAt':(base_time+timedelta(milliseconds=index)).isoformat(),
               'durationSeconds':0,'plate':None}
        code,result=request('/api/gateway/events','POST',event);assert code==202,result
        duplicate_code,_=request('/api/gateway/events','POST',event)
        assert duplicate_code==200,f"duplicate event was not idempotent: HTTP {duplicate_code}"
        events.append(event)
    code,status=request('/api/gateway/status')
    assert code==200 and status['pending']>=count,status
    return events

paused=False;stopped=False
try:
    targets=wait_for_gateway_targets()
    published='homesentinel_gateway_published_total{job="homesentinel-gateway"}'
    before_parallel=metric_vector(published)
    since_parallel=datetime.now(timezone.utc)-timedelta(seconds=1)
    code,result=request('/api/gateway/connection','PUT',{'paused':True});assert code==200,result
    paused=True
    parallel_events=enqueue_batch('gateway-parallel-',24)
    code,result=request('/api/gateway/connection','PUT',{'paused':False});assert code==200,result
    paused=False
    wait_for_incidents(parallel_events,since_parallel)

    deadline=time.monotonic()+45
    parallel_delta={}
    while time.monotonic()<deadline:
        after=metric_vector(published)
        parallel_delta={instance:after.get(instance,0)-before_parallel.get(instance,0) for instance in targets}
        if all(value>0 for value in parallel_delta.values()): break
        time.sleep(.5)
    assert parallel_delta and all(value>0 for value in parallel_delta.values()),f'both publishers did not claim work: {parallel_delta}'

    # A second paused backlog proves the surviving publisher recovers claims on peer loss.
    since_failure=datetime.now(timezone.utc)-timedelta(seconds=1)
    code,result=request('/api/gateway/connection','PUT',{'paused':True});assert code==200,result
    paused=True
    recovery_events=enqueue_batch('gateway-recovery-',18)
    code,status=request('/api/gateway/status');assert code==200 and status['pending']>=len(recovery_events),status
    subprocess.run(['docker','stop',stopped_id],check=True,stdout=subprocess.DEVNULL)
    stopped=True
    time.sleep(6)  # Let Docker DNS and existing HTTP pools drop the stopped gateway endpoint.
    code,result=request('/api/gateway/connection','PUT',{'paused':False});assert code==200,result
    paused=False
    wait_for_incidents(recovery_events,since_failure)

    ids={event['eventId'] for event in parallel_events+recovery_events}
    found=[];cursor_at=None;cursor_id=None
    while True:
        params={'since':since_parallel.isoformat()}
        if cursor_at is not None: params.update({'beforeAt':cursor_at,'beforeId':cursor_id})
        code,page=request('/api/home/incidents?'+urllib.parse.urlencode(params));assert code==200,page
        found.extend(item for item in page['items'] if item['eventId'] in ids)
        cursor_at=page.get('nextAt');cursor_id=page.get('nextId')
        if cursor_at is None: break
    counts={event_id:0 for event_id in ids}
    for incident in found: counts[incident['eventId']]+=1
    assert all(count==1 for count in counts.values()),f'event effects were duplicated: {counts}'
    print(f'PASS: both gateway replicas published concurrently; one drained {len(recovery_events)} queued events after its peer stopped; all {len(ids)} event effects were unique')
finally:
    if stopped: subprocess.run(['docker','start',stopped_id],check=True,stdout=subprocess.DEVNULL)
    if paused: request('/api/gateway/connection','PUT',{'paused':False})
