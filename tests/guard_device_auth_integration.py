#!/usr/bin/env python3
"""Check camera credentials are owner-managed, camera-scoped and revocable."""
import json, os, urllib.error, urllib.request, uuid
from auth_client import owner_authorization

BASE=os.environ.get('HOMESENTINEL_URL','http://localhost:8080').rstrip('/')
owner=owner_authorization()
tenant_ids=[]
device_credentials=[]
username='guard-viewer-'+uuid.uuid4().hex[:10]
password='Viewer-test-'+uuid.uuid4().hex

def request(path,method='GET',body=None,authorization=None):
    headers={}
    if body is not None: headers['Content-Type']='application/json'
    if authorization: headers['Authorization']=authorization
    req=urllib.request.Request(BASE+path,None if body is None else json.dumps(body).encode(),headers,method=method)
    try:
        with urllib.request.urlopen(req,timeout=15) as response:
            raw=response.read()
            return response.status,json.loads(raw) if raw else None
    except urllib.error.HTTPError as error:
        raw=error.read()
        try: data=json.loads(raw) if raw else None
        except ValueError: data=None
        return error.code,data

def create_tenant():
    code,result=request('/api/auth/tenants','POST',{'name':'Guard device '+uuid.uuid4().hex[:8]},owner)
    assert code==201, f'could not create isolated household: {code}'
    tenant=result['tenantId'];tenant_ids.append(tenant)
    code,session=request('/api/auth/login','POST',{'username':os.environ.get('HOMESENTINEL_USER','demo'),'password':os.environ.get('HOMESENTINEL_PASSWORD','local-demo-change-me'),'tenantId':tenant})
    assert code==200, f'could not sign into isolated household: {code}'
    return 'Bearer '+session['accessToken']

def provision(auth,camera='front'):
    code,result=request('/api/guard/devices/'+camera+'/token','POST',authorization=auth)
    assert code==200, f'owner could not provision {camera} camera: {code}'
    credential='Bearer '+result['deviceToken']
    device_credentials.append((auth,camera))
    return credential

try:
    assert request('/api/guard/device/status')[0]==401, 'camera status accepted a missing credential'
    first_owner=create_tenant();second_owner=create_tenant()
    first=provision(first_owner);second=provision(second_owner)
    status=request('/api/guard/device/status',authorization=first)
    assert status[0]==200 and status[1]['cameraId']=='front', f'camera credential did not resolve: {status}'
    assert request('/api/guard/device/status?camera=back',authorization=first)[0]==403, 'camera credential crossed camera scope'
    assert request('/api/guard/device/status',authorization=second)[0]==200, 'second household camera credential failed'
    rotated=provision(first_owner)
    assert request('/api/guard/device/status',authorization=first)[0]==401, 'rotated camera credential remained valid'
    assert request('/api/guard/device/status',authorization=rotated)[0]==200, 'rotated camera credential was rejected'
    code,_=request('/api/auth/users','POST',{'username':username,'password':password,'role':'viewer'},owner)
    assert code==201, f'could not create viewer for provisioning check: {code}'
    code,session=request('/api/auth/login','POST',{'username':username,'password':password})
    assert code==200, f'viewer sign-in failed: {code}'
    viewer='Bearer '+session['accessToken']
    assert request('/api/guard/devices/back/token','POST',authorization=viewer)[0]==403, 'viewer provisioned a camera credential'
    assert request('/api/guard/device/photo?camera=back&reason=motion','POST',authorization=rotated)[0]==403, 'camera credential uploaded a photo for a different camera'
    assert request('/api/guard/devices/front/token','DELETE',authorization=first_owner)[0]==204, 'owner could not revoke camera credential'
    assert request('/api/guard/device/status',authorization=rotated)[0]==401, 'revoked camera credential remained valid'
    print('PASS: camera credentials are tenant/camera scoped, owner provisioned, rotated, revoked and viewer protected')
finally:
    request('/api/auth/users/'+username,'DELETE',authorization=owner)
    for auth,camera in device_credentials:
        request('/api/guard/devices/'+camera+'/token','DELETE',authorization=auth)
