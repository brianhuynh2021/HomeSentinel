#!/usr/bin/env python3
"""Probe the bounded cache admission script on a dedicated local Redis instance.

Uses logical DB 15 and unique synthetic keys. Never run against a shared Redis instance.
Requires only Python's standard library. Set TEST_REDIS_PORT to the isolated server port.
"""
import concurrent.futures, json, math, os, re, socket, sys, time, uuid
from pathlib import Path
port=int(os.environ.get('TEST_REDIS_PORT','0'))
if not 1024 <= port <= 65535: raise SystemExit('Set TEST_REDIS_PORT to an isolated local Redis instance.')
source=Path(__file__).resolve().parent.parent.joinpath('VehicleEnrichment.cs').read_text()
script=re.search(r'const string StoreScript="""\s*(.*?)\s*""";',source,re.S).group(1)
index='homesentinel:vehicle:{cache-v1}:index'
prefix='homesentinel:vehicle:{cache-v1}:bench-'+uuid.uuid4().hex+'-'
class Client:
 def __init__(self):
  self.socket=socket.create_connection(('127.0.0.1',port),timeout=5);self.file=self.socket.makefile('rb');self.command('SELECT','15')
 def command(self,*args):
  parts=[str(a).encode() for a in args];self.socket.sendall(b'*%d\r\n'%len(parts)+b''.join(b'$%d\r\n'%len(x)+x+b'\r\n' for x in parts))
  line=self.file.readline()
  if not line:raise ConnectionError('Redis closed connection')
  if line[:1]==b'-':raise RuntimeError(line.decode().strip())
  if line[:1]==b':':return int(line[1:])
  if line[:1]==b'+':return line[1:-2].decode()
  if line[:1]==b'$':
   n=int(line[1:]);return None if n<0 else self.file.read(n+2)[:-2].decode()
  raise RuntimeError('Unexpected Redis response')
 def close(self):self.file.close();self.socket.close()
client=Client()
if client.command('EXISTS',index):client.close();raise SystemExit('DB 15 has an existing cache index; refusing to alter it.')
keys=[prefix+str(i) for i in range(512)]
def sample(i):
 c=Client()
 try:
  times=[];accepted=0
  for n in range(i,2048,8):
   start=time.perf_counter();result=c.command('EVAL',script,2,index,keys[n%len(keys)],'synthetic',256,60000);times.append((time.perf_counter()-start)*1000);accepted+=result
  return times,accepted
 finally:c.close()
started=time.perf_counter()
try:
 with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:result=list(pool.map(sample,range(8)))
 elapsed=time.perf_counter()-started;times=sorted(t for group,_ in result for t in group)
 def pct(p):return round(times[math.ceil(len(times)*p)-1],3)
 print(json.dumps({'requests':len(times),'concurrency':8,'distinctKeys':len(keys),'accepted':sum(x for _,x in result),'indexSize':client.command('ZCARD',index),'elapsedSeconds':round(elapsed,3),'requestsPerSecond':round(len(times)/elapsed,1),'latencyMs':{'p50':pct(.5),'p95':pct(.95),'p99':pct(.99)},'note':'Local Redis only; client and Lua overhead, not API or database performance.'},indent=2))
finally:
 client.command('DEL',*keys)
 client.command('ZREM',index,*keys)
 client.close()
