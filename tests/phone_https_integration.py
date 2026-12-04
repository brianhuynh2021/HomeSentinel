#!/usr/bin/env python3
"""Validate LAN proxy TLS and authentication via loopback; no phone or camera required."""
import os, pathlib, socket, ssl, subprocess, sys, tempfile, time, urllib.error, urllib.request, urllib.parse
from auth_client import BASE, owner_authorization
upstream=urllib.parse.urlsplit(BASE)
if upstream.scheme != "http" or upstream.hostname not in ("localhost","127.0.0.1") or upstream.path: raise SystemExit("Phone proxy test requires a local HTTP API URL.")
upstream_port=upstream.port or 80
root=pathlib.Path(__file__).resolve().parent.parent
with socket.socket() as sock:
    sock.bind(('127.0.0.1',0));port=sock.getsockname()[1]
with tempfile.TemporaryDirectory(prefix='homesentinel-phone-') as state:
    proc=subprocess.Popen([sys.executable,str(root/'scripts/phone_https.py'),'--host','127.0.0.1','--port',str(port),'--upstream-port',str(upstream_port),'--state-dir',state],stdout=subprocess.DEVNULL,stderr=subprocess.PIPE)
    try:
        cert=pathlib.Path(state)/'127.0.0.1'/'root.crt';deadline=time.monotonic()+30;last_error='certificate not created'
        while time.monotonic()<deadline:
            if proc.poll() is not None: raise AssertionError(proc.stderr.read().decode())
            if cert.exists():
                try:
                    context=ssl.create_default_context(cafile=str(cert))
                    urllib.request.build_opener(urllib.request.ProxyHandler({}),urllib.request.HTTPSHandler(context=context)).open(f'https://127.0.0.1:{port}/api/home',timeout=1)
                except urllib.error.HTTPError as error:
                    if error.code==401:break
                    last_error=repr(error)
                except (OSError,ssl.SSLError) as error:last_error=repr(error)
            time.sleep(.2)
        else: raise AssertionError('HTTPS proxy did not start: '+last_error)
        opener=urllib.request.build_opener(urllib.request.ProxyHandler({}),urllib.request.HTTPSHandler(context=context))
        try: opener.open(f'https://127.0.0.1:{port}/api/home',timeout=5);raise AssertionError('API allowed an unauthenticated request')
        except urllib.error.HTTPError as error: assert error.code==401
        request=urllib.request.Request(f'https://127.0.0.1:{port}/api/home',headers={'Authorization':owner_authorization()})
        with opener.open(request,timeout=5) as response:
            assert response.status==200 and b'"cameras"' in response.read()
        print('PASS: local CA TLS, unauthenticated API denied, HomeSentinel bearer auth passes through')
    finally:
        proc.terminate()
        try:proc.wait(timeout=5)
        except subprocess.TimeoutExpired:proc.kill();proc.wait()
