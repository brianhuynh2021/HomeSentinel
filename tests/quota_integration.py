#!/usr/bin/env python3
"""Verify Redis-shared tenant quotas across API replicas and fail-closed Redis loss."""
import base64, json, os, subprocess, time, urllib.error, urllib.request, uuid
from urllib.parse import urlencode
from auth_client import clear_login_quotas, clear_tenant_request_quota, owner_authorization, setting

BASE=os.environ.get('HOMESENTINEL_URL','http://localhost:8080').rstrip('/')
LIMIT=int(os.environ.get('EXPECTED_RATE_LIMIT','8'))
LOGIN_LIMIT=int(os.environ.get('EXPECTED_LOGIN_LIMIT','10'))
PROMETHEUS=os.environ.get('PROMETHEUS_URL','http://localhost:9090').rstrip('/')

def request(path,method='GET',body=None,authorization=None):
    headers={}
    if body is not None: headers['Content-Type']='application/json'
    if authorization: headers['Authorization']=authorization
    req=urllib.request.Request(BASE+path,None if body is None else json.dumps(body).encode(),headers,method=method)
    try:
        with urllib.request.urlopen(req,timeout=8) as response:
            raw=response.read();return response.status,json.loads(raw) if raw else None,dict(response.headers)
    except urllib.error.HTTPError as error:
        raw=error.read()
        try: data=json.loads(raw) if raw else None
        except ValueError: data=None
        return error.code,data,dict(error.headers)

def wait_for_health(expected,timeout=60):
    end=time.monotonic()+timeout
    while time.monotonic()<end:
        code,body,_=request('/api/health')
        if code==expected:return body
        time.sleep(.5)
    raise AssertionError(f'API health did not return {expected}')

def prometheus_vector(expression):
    url=PROMETHEUS+'/api/v1/query?'+urlencode({'query':expression})
    with urllib.request.urlopen(url,timeout=8) as response: data=json.load(response)
    assert data['status']=='success',data
    return {row['metric'].get('instance',''):float(row['value'][1]) for row in data['data']['result']}

def wait_for_replica_growth(expression,before,replica_count,expected_delta,timeout=45):
    deadline=time.monotonic()+timeout
    while time.monotonic()<deadline:
        after=prometheus_vector(expression)
        deltas={instance:after.get(instance,0)-before.get(instance,0) for instance in after}
        if sum(max(0,value) for value in deltas.values())>=expected_delta and sum(value>0 for value in deltas.values())>=replica_count:
            return deltas
        time.sleep(.5)
    raise AssertionError(f'Prometheus did not observe {expected_delta} increments across {replica_count} API replicas: {deltas}')

clear_login_quotas()
owner=owner_authorization()
owner_payload=owner.split()[1].split('.')[1]
owner_tenant=json.loads(base64.urlsafe_b64decode(owner_payload+'='*((4-len(owner_payload)%4)%4)))['tenant_id']
clear_tenant_request_quota(owner_tenant)
oversized=request('/api/auth/login','POST',{'username':'x'*1_100_000,'password':'not-used'})
assert oversized[0]==413,f'edge accepted request body over 1 MiB: HTTP {oversized[0]}'
code,tenant,_=request('/api/auth/tenants','POST',{'name':'Quota test '+uuid.uuid4().hex[:8]},owner)
assert code==201,f'could not provision quota test household: {code}'
code,session,_=request('/api/auth/login','POST',{'username':setting('HOMESENTINEL_USER','demo'),'password':setting('HOMESENTINEL_PASSWORD','local-demo-change-me'),'tenantId':tenant['tenantId']})
assert code==200,f'could not login to quota test household: {code}'
token='Bearer '+session['accessToken']
replicas=subprocess.run(['docker','compose','ps','-q','api'],check=True,capture_output=True,text=True).stdout.splitlines()
assert len(replicas)>=2,'run this integration check with at least two API replicas'
target_deadline=time.monotonic()+45
while time.monotonic()<target_deadline:
    targets=prometheus_vector('up{job="homesentinel-api"}')
    if len(targets)>=len(replicas) and all(value==1 for value in targets.values()): break
    time.sleep(.5)
assert len(targets)>=len(replicas) and all(value==1 for value in targets.values()),f'Prometheus has not discovered all API replicas: {targets}'
home_429='homesentinel_http_route_requests_total{job="homesentinel-api",method="GET",route="/api/home",status="429"}'
home_before=prometheus_vector(home_429)
results=[request('/api/home',authorization=token) for _ in range(LIMIT+4)]
allowed=[result for result in results if result[0]==200]
limited=[result for result in results if result[0]==429]
assert len(allowed)==LIMIT and len(limited)==4,f'expected {LIMIT} shared successes and 4 throttles; got {len(allowed)} and {len(limited)}'
assert all(result[2].get('X-RateLimit-Limit')==str(LIMIT) for result in allowed+limited),'quota response headers did not report the configured limit'
assert all(int(result[2].get('Retry-After','0'))>0 for result in limited),'429 response omitted Retry-After'
wait_for_replica_growth(home_429,home_before,len(replicas),4)

# Reset only login-quota keys after setup so elapsed time or setup logins cannot move
# this assertion across a fixed-window boundary. Distinct usernames isolate the
# shared source-IP limit across API replicas.
clear_login_quotas()
login_429='homesentinel_http_route_requests_total{job="homesentinel-api",method="POST",route="/api/auth/login",status="429"}'
login_before=prometheus_vector(login_429)
attempts=[request('/api/auth/login','POST',{'username':'quota-ip-'+uuid.uuid4().hex[:8],'password':'definitely-wrong'}) for _ in range(LOGIN_LIMIT+4)]
unauthorized=sum(result[0]==401 for result in attempts)
login_limited=[result for result in attempts if result[0]==429]
assert unauthorized==LOGIN_LIMIT and len(login_limited)==4,'login attempts did not enforce the shared source-IP quota'
assert all(int(result[2].get('Retry-After','0'))>0 for result in login_limited),'login rate limit did not return throttles with Retry-After'
wait_for_replica_growth(login_429,login_before,len(replicas),4)

try:
    subprocess.run(['docker','compose','stop','redis'],check=True,stdout=subprocess.DEVNULL)
    wait_for_health(503)
    code,_,_=request('/api/home',authorization=token)
    assert code==503,f'API did not fail closed when Redis was unavailable: {code}'
finally:
    subprocess.run(['docker','compose','start','redis'],check=True,stdout=subprocess.DEVNULL)
wait_for_health(200)
print(f'PASS: Redis shared tenant quota ({LIMIT}/minute), username/IP login throttling (limit {LOGIN_LIMIT}/minute), Retry-After headers and fail-closed outage recovery')
