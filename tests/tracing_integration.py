#!/usr/bin/env python3
"""Verify W3C traces cross API, durable gateway outbox, Kafka and worker without query leakage."""
import json, time, urllib.request, uuid
from datetime import datetime, timezone
from auth_client import BASE, owner_authorization

JAEGER='http://localhost:16686'
TOKEN=owner_authorization()

def trace_spans(trace_id):
    with urllib.request.urlopen(f'{JAEGER}/api/traces/{trace_id}',timeout=4) as response:
        data=json.load(response)
    spans=[]
    for trace in data.get('data',[]):
        processes=trace.get('processes',{})
        for span in trace.get('spans',[]):
            service=processes.get(span.get('processID'),{}).get('serviceName')
            spans.append((service,span.get('operationName'),span.get('tags',[])))
    return spans,json.dumps(data,separators=(',',':'))

def wait_for_trace(trace_id,required_services,required_operations):
    deadline=time.monotonic()+45
    while time.monotonic()<deadline:
        try: spans,encoded=trace_spans(trace_id)
        except Exception: spans,encoded=[],''
        services={service for service,_,_ in spans}
        operations={operation for _,operation,_ in spans}
        if required_services<=services and required_operations<=operations:
            return spans,encoded
        time.sleep(.5)
    raise AssertionError(f'trace {trace_id} missing spans; services={services}, operations={operations}')

# Query data must be scrubbed before export.
request=urllib.request.Request(BASE+'/api/home?trace_secret='+uuid.uuid4().hex,headers={'Authorization':TOKEN})
with urllib.request.urlopen(request,timeout=10) as response:
    query_trace=response.headers['X-Trace-ID']
spans,encoded=wait_for_trace(query_trace,{'homesentinel-api'},{'GET /api/home'})
assert 'trace_secret' not in encoded and 'url.query' not in encoded and 'url.full' not in encoded
assert not any(tag.get('key') in {'http.target','url.query','url.full'} for _,_,tags in spans for tag in tags)

for path,services in [
    ('/api/home/events',{'homesentinel-api','homesentinel-worker'}),
    ('/api/gateway/events',{'homesentinel-api','homesentinel-gateway','homesentinel-worker'}),
]:
    event={'eventId':str(uuid.uuid4()),'cameraId':'front','type':'heartbeat',
           'occurredAt':datetime.now(timezone.utc).isoformat(),'durationSeconds':0,'plate':None}
    request=urllib.request.Request(BASE+path,json.dumps(event).encode(),
        {'Content-Type':'application/json','Authorization':TOKEN},method='POST')
    with urllib.request.urlopen(request,timeout=15) as response:
        assert response.status==202
        trace_id=response.headers['X-Trace-ID']
    spans,_=wait_for_trace(trace_id,services,{'homesentinel.event.publish','homesentinel.event.process'})
    assert any(service=='homesentinel-worker' and operation=='homesentinel.event.process' for service,operation,_ in spans)
    print(f'PASS {path}: trace crosses {", ".join(sorted(services))}')

print('PASS: query strings are absent from exported spans')
