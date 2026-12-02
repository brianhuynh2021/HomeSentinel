#!/usr/bin/env python3
"""Verify Redis-shared tenant quotas across API replicas and fail-closed Redis loss."""
import json, os, subprocess, time, urllib.error, urllib.request, uuid
from auth_client import clear_login_quotas, owner_authorization, setting

BASE=os.environ.get('HOMESENTINEL_URL','http://localhost:8080').rstrip('/')
LIMIT=int(os.environ.get('EXPECTED_RATE_LIMIT','8'))
LOGIN_LIMIT=int(os.environ.get('EXPECTED_LOGIN_LIMIT','10'))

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

clear_login_quotas()
owner=owner_authorization()
code,tenant,_=request('/api/auth/tenants','POST',{'name':'Quota test '+uuid.uuid4().hex[:8]},owner)
assert code==201,f'could not provision quota test household: {code}'
code,session,_=request('/api/auth/login','POST',{'username':setting('HOMESENTINEL_USER','demo'),'password':setting('HOMESENTINEL_PASSWORD','local-demo-change-me'),'tenantId':tenant['tenantId']})
assert code==200,f'could not login to quota test household: {code}'
token='Bearer '+session['accessToken']
results=[request('/api/home',authorization=token) for _ in range(LIMIT+4)]
allowed=[result for result in results if result[0]==200]
limited=[result for result in results if result[0]==429]
assert len(allowed)==LIMIT and len(limited)==4,f'expected {LIMIT} shared successes and 4 throttles; got {len(allowed)} and {len(limited)}'
assert all(result[2].get('X-RateLimit-Limit')==str(LIMIT) for result in allowed+limited),'quota response headers did not report the configured limit'
assert all(int(result[2].get('Retry-After','0'))>0 for result in limited),'429 response omitted Retry-After'
replicas=subprocess.run(['docker','compose','ps','-q','api'],check=True,capture_output=True,text=True).stdout.splitlines()
assert len(replicas)>=2,'run this integration check with at least two API replicas'
for replica in replicas:
    logs=subprocess.run(['docker','logs','--since=5m',replica],check=True,capture_output=True,text=True).stdout
    assert '/api/home' in logs,f'quota requests did not reach API replica {replica[:12]}'

# The preceding owner and household logins consume two source-IP attempts; the remaining requests verify shared login throttling.
brute_username='quota-brute-'+uuid.uuid4().hex[:8]
attempts=[request('/api/auth/login','POST',{'username':brute_username,'password':'definitely-wrong'}) for _ in range(LOGIN_LIMIT+2)]
unauthorized=sum(result[0]==401 for result in attempts)
login_limited=[result for result in attempts if result[0]==429]
assert unauthorized==LOGIN_LIMIT-2 and len(login_limited)==4,'login attempts did not consume the shared username/source-IP quota'
assert all(int(result[2].get('Retry-After','0'))>0 for result in login_limited),'login rate limit did not return throttles with Retry-After'
for replica in replicas:
    logs=subprocess.run(['docker','logs','--since=5m',replica],check=True,capture_output=True,text=True).stdout
    assert '/api/auth/login' in logs,f'login requests did not reach API replica {replica[:12]}'

try:
    subprocess.run(['docker','compose','stop','redis'],check=True,stdout=subprocess.DEVNULL)
    wait_for_health(503)
    code,_,_=request('/api/home',authorization=token)
    assert code==503,f'API did not fail closed when Redis was unavailable: {code}'
finally:
    subprocess.run(['docker','compose','start','redis'],check=True,stdout=subprocess.DEVNULL)
wait_for_health(200)
print(f'PASS: Redis shared tenant quota ({LIMIT}/minute), username/IP login throttling (limit {LOGIN_LIMIT}/minute), Retry-After headers and fail-closed outage recovery')
