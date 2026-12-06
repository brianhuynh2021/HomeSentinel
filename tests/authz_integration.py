#!/usr/bin/env python3
"""Exercise local bearer login, membership roles, password change, and revocation."""
import base64, datetime, json, os, time, urllib.error, urllib.request, uuid
from auth_client import clear_login_quotas, owner_authorization, setting

BASE=os.environ.get('HOMESENTINEL_URL','http://localhost:8080').rstrip('/')
GATEWAY=os.environ.get('TEST_GATEWAY_URL','http://localhost:8081').rstrip('/')
OWNER=setting('HOMESENTINEL_USER','demo')
OWNER_PASSWORD=setting('HOMESENTINEL_PASSWORD','local-demo-change-me')
clear_login_quotas()
owner=owner_authorization()
username='authz-'+uuid.uuid4().hex[:12]
password='Member-test-'+uuid.uuid4().hex
changed='Changed-test-'+uuid.uuid4().hex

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

def direct_gateway_status(authorization=None):
    headers={'Authorization':authorization} if authorization else {}
    req=urllib.request.Request(GATEWAY+'/status?tenantId=local-demo',headers=headers)
    try:
        with urllib.request.urlopen(req,timeout=5) as response:return response.status
    except urllib.error.HTTPError as error:return error.code

try:
    assert request('/api/home')[0]==401, 'unauthenticated request was accepted'
    assert direct_gateway_status()==401, 'direct gateway access without a service token was accepted'
    assert direct_gateway_status(owner)==401, 'user bearer token was accepted as gateway service authentication'
    assert request('/api/auth/login','POST',{'username':OWNER,'password':'wrong'})[0]==401, 'invalid password was accepted'
    if setting('ALLOW_DEMO_BASIC_AUTH','false').lower()!='true':
        assert request('/api/home',authorization='Basic '+base64.b64encode(f'{OWNER}:{OWNER_PASSWORD}'.encode()).decode())[0]==401, 'legacy Basic auth should be disabled by default'
    code,tenant_result=request('/api/auth/tenants','POST',{'name':'Isolation test '+uuid.uuid4().hex[:8]},owner)
    assert code==201, f'owner could not create a second household: {code}'
    tenant_id=tenant_result['tenantId']
    code,tenant_login=request('/api/auth/login','POST',{'username':OWNER,'password':OWNER_PASSWORD,'tenantId':tenant_id})
    assert code==200, f'owner could not sign into the new household: {code}'
    tenant_owner='Bearer '+tenant_login['accessToken']
    isolated_home=request('/api/home',authorization=tenant_owner)[1]
    assert len(isolated_home['cameras'])==3 and not isolated_home['incidents'] and not isolated_home['alerts'], 'new household inherited another household data'
    isolated_rule={**isolated_home['rule'],'motionEnabled':not isolated_home['rule']['motionEnabled']}
    assert request('/api/home/rule','PUT',isolated_rule,tenant_owner)[0]==200, 'new household rule update failed'
    assert request('/api/home',authorization=owner)[1]['rule']['motionEnabled']!=isolated_rule['motionEnabled'], 'household rule leaked across tenants'
    code,_=request('/api/auth/users','POST',{'username':username,'password':password,'role':'viewer'},owner)
    assert code==201, f'owner could not create viewer membership: {code}'
    code,session=request('/api/auth/login','POST',{'username':username,'password':password})
    assert code==200 and session['tokenType']=='Bearer', f'viewer login failed: {code}'
    token='Bearer '+session['accessToken']
    assert request('/api/home',authorization=token)[0]==200, 'viewer could not read home data'
    assert request('/api/auth/users','POST',{'username':username+'-child','password':password,'role':'viewer'},token)[0]==403, 'viewer provisioned another account'
    assert request('/api/home/rule','PUT',{'personEnabled':True,'unknownEnabled':True,'departureEnabled':True,'offlineEnabled':True,'startHour':23,'endHour':5,'minimumSeconds':30,'motionEnabled':True},token)[0]==403, 'viewer modified owner-only settings'
    assert request('/api/gateway/connection','PUT',{'paused':True},token)[0]==403, 'viewer modified gateway controls'
    assert request('/api/auth/users/'+username+'/role','PUT',{'role':'member'},owner)[0]==204, 'owner could not change household role'
    assert request('/api/home',authorization=token)[0]==401, 'role change did not revoke the viewer session'
    code,member_session=request('/api/auth/login','POST',{'username':username,'password':password})
    member_token='Bearer '+member_session['accessToken']
    event={'eventId':uuid.uuid4().hex,'cameraId':'front','type':'heartbeat','occurredAt':datetime.datetime.now(datetime.timezone.utc).isoformat(),'durationSeconds':0,'plate':None}
    assert request('/api/home/events','POST',event,member_token)[0]==202, 'member could not submit an event'
    deadline=time.monotonic()+30
    while time.monotonic()<deadline and request('/api/events/'+event['eventId'],authorization=owner)[0]!=200: time.sleep(.25)
    assert request('/api/events/'+event['eventId'],authorization=owner)[0]==200, 'owner could not see their own event status'
    assert request('/api/events/'+event['eventId'],authorization=tenant_owner)[0]==404, 'another household could read the event status'
    gateway_event={**event,'eventId':uuid.uuid4().hex}
    assert request('/api/gateway/events','POST',gateway_event,owner)[0]==202, 'owner could not enqueue a gateway event'
    assert request('/api/gateway/events/'+gateway_event['eventId'],authorization=owner)[0]==200, 'owner could not read gateway event status'
    assert request('/api/gateway/events/'+gateway_event['eventId'],authorization=tenant_owner)[0]==404, 'another household could read gateway event status'
    assert request('/api/auth/password','PUT',{'currentPassword':password,'newPassword':changed},member_token)[0]==204, 'password change failed'
    assert request('/api/home',authorization=member_token)[0]==401, 'password change did not revoke existing sessions'
    assert request('/api/auth/login','POST',{'username':username,'password':password})[0]==401, 'old password remained valid'
    code,updated_session=request('/api/auth/login','POST',{'username':username,'password':changed})
    assert code==200, 'new password did not work'
    updated_token='Bearer '+updated_session['accessToken']
    assert request('/api/home',authorization=updated_token)[0]==200, 'new password session did not work'
    assert request('/api/auth/users/'+username,'DELETE',authorization=owner)[0]==204, 'owner could not revoke membership'
    assert request('/api/auth/login','POST',{'username':username,'password':changed})[0]==401, 'revoked membership still logged in'
    assert request('/api/home',authorization=updated_token)[0]==401, 'membership revocation did not revoke existing sessions'
    print('PASS: bearer login, password change, owner/member/viewer permissions, household provisioning, data isolation and membership revocation')
finally:
    request('/api/auth/users/'+username,'DELETE',authorization=owner)
