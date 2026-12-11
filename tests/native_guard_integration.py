#!/usr/bin/env python3
"""Synthetic native-client pairing and liveness; writes isolated households, no camera/mail."""
import json, os, urllib.error, urllib.request, uuid
from auth_client import owner_authorization

BASE=os.environ.get('HOMESENTINEL_URL','http://localhost:8080').rstrip('/')
owner=owner_authorization()

def request(path,method='GET',body=None,auth=None):
    headers={'Content-Type':'application/json'}
    if auth: headers['Authorization']=auth
    req=urllib.request.Request(BASE+path,None if body is None else json.dumps(body).encode(),headers,method=method)
    try:
        with urllib.request.urlopen(req,timeout=15) as response:
            raw=response.read(); return response.status,json.loads(raw) if raw else None,response.headers
    except urllib.error.HTTPError as response:
        raw=response.read()
        try: result=json.loads(raw) if raw else None
        except ValueError: result=None
        return response.code,result,response.headers

def household():
    code,result,_=request('/api/auth/tenants','POST',{'name':'Native test '+uuid.uuid4().hex[:8]},owner)
    assert code==201
    code,result,_=request('/api/auth/login','POST',{'username':os.environ.get('HOMESENTINEL_USER','demo'),'password':os.environ.get('HOMESENTINEL_PASSWORD','local-demo-change-me'),'tenantId':result['tenantId']})
    assert code==200
    return 'Bearer '+result['accessToken']

first,second=household(),household()
try:
    code,pair,headers=request('/api/guard/devices/front/pairing','POST',auth=first)
    assert code==200 and headers.get('Cache-Control')=='no-store'
    token=uuid.uuid4().hex+uuid.uuid4().hex[:11]
    claim={'code':pair['code'],'deviceToken':token}
    assert request('/api/guard/device/pair','POST',claim)[0]==200
    assert request('/api/guard/device/pair','POST',claim)[0]==400, 'pairing was reused'
    device='Bearer '+token
    assert request('/api/guard/device/heartbeat','POST',{'state':'watching','frameAgeSeconds':0,'torch':False,'batteryPercent':90},device)[0]==200
    devices=request('/api/guard/devices',auth=first)[1]
    assert len(devices)==1 and devices[0]['online'] and devices[0]['state']=='watching'
    assert request('/api/guard/devices',auth=second)[1]==[], 'native state crossed households'
    assert request('/api/guard/device/heartbeat','POST',{'state':'watching','frameAgeSeconds':-1,'torch':False},device)[0]==400
    assert request('/api/guard/device/heartbeat','POST',{'state':'stopped','torch':True},device)[0]==400
    assert request('/api/guard/device/heartbeat','POST',{'state':'stopped','torch':False},device)[0]==200
    assert not request('/api/guard/devices',auth=first)[1][0]['online']
    pending=request('/api/guard/devices/front/pairing','POST',auth=first)[1]
    assert request('/api/guard/devices/front/token','DELETE',auth=first)[0]==204
    assert request('/api/guard/device/status',auth=device)[0]==401
    assert request('/api/guard/device/pair','POST',{'code':pending['code'],'deviceToken':token})[0]==400
    assert request('/api/guard/devices',auth=first)[1]==[]
    print('PASS: one-time pairing, no-store response, native heartbeat, tenant isolation, validation, stop and revocation')
finally:
    request('/api/guard/devices/front/pairing','DELETE',auth=first)
    request('/api/guard/devices/front/token','DELETE',auth=first)
