#!/usr/bin/env python3
"""Exercise synthetic vehicle ingestion, enrichment, isolation, deduplication and cache TTL.

Writes synthetic events and a new household; run only against an isolated demo stack.
Set REDIS_CONTAINER or TEST_REDIS_PORT to additionally inspect the cache key and expiry.
"""
import datetime, hashlib, json, os, subprocess, time, urllib.error, urllib.request, uuid
from auth_client import owner_authorization, setting

BASE=os.environ.get('HOMESENTINEL_URL','http://localhost:8080').rstrip('/')
def request(path, method='GET', body=None, authorization=None):
    headers={}
    if body is not None: headers['Content-Type']='application/json'
    if authorization: headers['Authorization']=authorization
    req=urllib.request.Request(BASE+path,None if body is None else json.dumps(body).encode(),headers,method=method)
    try:
        with urllib.request.urlopen(req,timeout=15) as response:
            raw=response.read();return response.status,json.loads(raw) if raw else None
    except urllib.error.HTTPError as error:
        raw=error.read()
        try: data=json.loads(raw) if raw else None
        except ValueError: data=None
        return error.code,data

owner=owner_authorization()
code,tenant=request('/api/auth/tenants','POST',{'name':'Vehicle isolation '+uuid.uuid4().hex[:8]},owner)
assert code==201,(code,tenant)
code,session=request('/api/auth/login','POST',{'username':setting('HOMESENTINEL_USER','demo'),'password':setting('HOMESENTINEL_PASSWORD','local-demo-change-me'),'tenantId':tenant['tenantId']})
assert code==200,(code,session)
other='Bearer '+session['accessToken']
identifier='vehicle-'+uuid.uuid4().hex
payload={'eventId':identifier,'cameraId':'front','type':'vehicle_detected_synthetic','occurredAt':datetime.datetime.now(datetime.timezone.utc).isoformat(),'durationSeconds':0,'plate':None}
path='/api/vehicles/events/'+identifier
assert request(path,authorization=owner)[0]==404
assert request('/api/gateway/events','POST',payload,owner)[0]==202
assert request('/api/gateway/events','POST',payload,owner)[0]==200
assert request('/api/gateway/events','POST',{**payload,'durationSeconds':1},owner)[0]==409
end=time.monotonic()+45
while time.monotonic()<end:
    code,result=request(path,authorization=owner)
    if code==200 and result['status']=='completed':break
    time.sleep(.25)
else: raise AssertionError('vehicle enrichment did not complete')
assert result['provider']=='synthetic-v1' and result['vehicleClass'] in ('simulated-car','simulated-truck'),result
assert request(path,authorization=other)[0]==404, 'cross-tenant leak'
assert request(path+'/retry','POST',{},other)[0]==404, 'cross-tenant retry leak'
assert request(path+'/retry','POST',{},owner)[0]==409, 'completed enrichment should not be retried'
viewer_name='viewer-'+uuid.uuid4().hex[:12]
viewer_password='Viewer-test-'+uuid.uuid4().hex
try:
    assert request('/api/auth/users','POST',{'username':viewer_name,'password':viewer_password,'role':'viewer'},owner)[0]==201
    code,viewer_session=request('/api/auth/login','POST',{'username':viewer_name,'password':viewer_password})
    assert code==200,(code,viewer_session)
    viewer='Bearer '+viewer_session['accessToken']
    assert request(path+'/retry','POST',{},viewer)[0]==403, 'viewer must not retry jobs'
finally:
    request('/api/auth/users/'+viewer_name,'DELETE',authorization=owner)

assert request(path)[0]==401, 'unauthenticated access'
assert request(path,authorization=owner)[1]==result
container=os.environ.get('REDIS_CONTAINER')
local_port=os.environ.get('TEST_REDIS_PORT')
if container or local_port:
    # The owner defaults to local-demo; compute the same length-prefixed hash as the application.
    tenant_id=request('/api/auth/session',authorization=owner)[1]['tenantId']
    raw=f'{len(tenant_id)}:{tenant_id}{len(identifier)}:{identifier}'
    key='homesentinel:vehicle:{cache-v1}:'+hashlib.sha256(raw.encode()).hexdigest().upper()
    command=['docker','exec',container,'redis-cli'] if container else ['redis-cli','-h','127.0.0.1','-p',local_port]
    ttl=int(subprocess.check_output(command+['TTL',key],text=True).strip())
    assert 0 < ttl <= 60, f'cache TTL not bounded: {ttl}'
print('PASS: synthetic vehicle event, async enrichment, duplicate/conflict, tenant isolation, cache'+(' TTL' if container or local_port else ' (TTL not inspected)'))
