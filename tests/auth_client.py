"""Shared test helper for owner bearer credentials."""
import hashlib, json, os, pathlib, subprocess, urllib.request

BASE=os.environ.get('HOMESENTINEL_URL','http://localhost:8080').rstrip('/')
_authorization=None
_env_file=pathlib.Path(__file__).resolve().parent.parent/'.env'
_local={}
if _env_file.exists():
    for line in _env_file.read_text().splitlines():
        if line.strip() and not line.lstrip().startswith('#') and '=' in line:
            key,value=line.split('=',1);_local[key.strip()]=value.strip().strip('"').strip("'")

def setting(name,default=''):
    return os.environ.get(name,_local.get(name,default))

def owner_authorization():
    global _authorization
    if _authorization is None:
        username=setting('HOMESENTINEL_USER','demo')
        password=setting('HOMESENTINEL_PASSWORD','local-demo-change-me')
        request=urllib.request.Request(BASE+'/api/auth/login',json.dumps({'username':username,'password':password}).encode(),{'Content-Type':'application/json'},method='POST')
        with urllib.request.urlopen(request,timeout=15) as response:
            _authorization='Bearer '+json.load(response)['accessToken']
    return _authorization

def clear_login_quotas():
    """Isolate local auth integration tests from prior attempts; only login quota keys are removed."""
    port=os.environ.get('TEST_REDIS_PORT')
    if port:
        if not port.isdecimal() or not 1024<=int(port)<=65535: raise ValueError('Invalid isolated Redis port')
        command=['redis-cli','-h','127.0.0.1','-p',port]
    else:
        command=['docker','compose','exec','-T','redis','redis-cli']
    keys=subprocess.run(command+['--scan','--pattern','homesentinel:quota:v1:login-*'],check=True,capture_output=True,text=True).stdout.splitlines()
    if keys:
        subprocess.run(command+['DEL',*keys],check=True,stdout=subprocess.DEVNULL)

def clear_tenant_request_quota(tenant_id):
    """Clear only one local household's request-quota buckets for an isolated test."""
    if not tenant_id or any(char not in 'abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_' for char in tenant_id):
        raise ValueError('Invalid tenant ID')
    partition=hashlib.sha256(tenant_id.encode()).hexdigest()
    command=['docker','compose','exec','-T','redis','redis-cli']
    keys=subprocess.run(command+['--scan','--pattern',f'homesentinel:quota:v1:api-tenant:{partition}:*'],check=True,capture_output=True,text=True).stdout.splitlines()
    if keys:
        subprocess.run(command+['DEL',*keys],check=True,stdout=subprocess.DEVNULL)
