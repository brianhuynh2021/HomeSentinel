"""Shared test helper for owner bearer credentials."""
import json, os, pathlib, subprocess, urllib.request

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
    keys=subprocess.run(['docker','compose','exec','-T','redis','redis-cli','--scan','--pattern','homesentinel:quota:v1:login-*'],check=True,capture_output=True,text=True).stdout.splitlines()
    if keys:
        subprocess.run(['docker','compose','exec','-T','redis','redis-cli','DEL',*keys],check=True,stdout=subprocess.DEVNULL)
