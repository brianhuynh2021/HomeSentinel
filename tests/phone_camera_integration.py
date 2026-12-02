#!/usr/bin/env python3
"""Exercise a phone-style motion event through gateway, worker, alert and timeline."""
import base64, json, time, urllib.error, urllib.parse, urllib.request, uuid
from datetime import datetime, timezone
BASE='http://localhost:8080'
def req(method,path,body=None):
    request=urllib.request.Request(BASE+path,None if body is None else json.dumps(body).encode(),{'Content-Type':'application/json','Authorization':'Basic '+base64.b64encode(b'demo:local-demo-change-me').decode()},method=method)
    try:
        with urllib.request.urlopen(request,timeout=10) as response:return response.status,json.load(response)
    except urllib.error.HTTPError as error:return error.code,json.load(error)
old=req('GET','/api/home')[1]['rule']
try:
    assert req('PUT','/api/home/rule',{**old,'motionEnabled':True})[0]==200
    event={'eventId':str(uuid.uuid4()),'cameraId':'front','type':'motion_detected','occurredAt':datetime.now(timezone.utc).isoformat(),'durationSeconds':0,'plate':None}
    assert req('POST','/api/gateway/events',event)[0]==202
    end=time.monotonic()+45
    while time.monotonic()<end:
        code,result=req('GET','/api/events/'+event['eventId'])
        if code==200 and result['status']=='processed':break
        time.sleep(.5)
    else:raise AssertionError('worker did not process motion event')
    code,page=req('GET','/api/home/incidents?camera=front&type=motion_detected')
    assert code==200 and any(row['eventId']==event['eventId'] for row in page['items'])
    assert any(a['title']=='Phát hiện chuyển động' for a in req('GET','/api/home')[1]['alerts'])
    assert req('GET','/api/home/incidents?camera=bad')[0]==400
    print('PASS: motion through gateway, worker, alert and filtered timeline')
finally:req('PUT','/api/home/rule',old)
