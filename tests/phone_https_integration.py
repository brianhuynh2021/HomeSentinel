#!/usr/bin/env python3
"""Validate LAN proxy TLS and authentication via loopback; no phone or camera required."""
import base64, os, pathlib, socket, ssl, subprocess, sys, tempfile, time, urllib.error, urllib.request
root=pathlib.Path(__file__).resolve().parent.parent
password='integration-test-'+os.urandom(12).hex()
with socket.socket() as sock:
    sock.bind(('127.0.0.1',0));port=sock.getsockname()[1]
with tempfile.TemporaryDirectory(prefix='homesentinel-phone-') as state:
    env={**os.environ,'HOMESENTINEL_PHONE_PASSWORD':password}
    proc=subprocess.Popen([sys.executable,str(root/'scripts/phone_https.py'),'--host','127.0.0.1','--port',str(port),'--state-dir',state],env=env,stdout=subprocess.DEVNULL,stderr=subprocess.PIPE)
    try:
        cert=pathlib.Path(state)/'127.0.0.1'/'root.crt';deadline=time.monotonic()+30;last_error='certificate not created'
        while time.monotonic()<deadline:
            if proc.poll() is not None: raise AssertionError(proc.stderr.read().decode())
            if cert.exists():
                try:
                    context=ssl.create_default_context(cafile=str(cert))
                    urllib.request.build_opener(urllib.request.ProxyHandler({}),urllib.request.HTTPSHandler(context=context)).open(f'https://127.0.0.1:{port}/api/health',timeout=1)
                except urllib.error.HTTPError as error:
                    if error.code==401:break
                    last_error=repr(error)
                except (OSError,ssl.SSLError) as error:last_error=repr(error)
            time.sleep(.2)
        else: raise AssertionError('HTTPS proxy did not start: '+last_error)
        token=base64.b64encode(('viewer:'+password).encode()).decode()
        request=urllib.request.Request(f'https://127.0.0.1:{port}/api/health',headers={'Authorization':'Basic '+token})
        with urllib.request.build_opener(urllib.request.ProxyHandler({}),urllib.request.HTTPSHandler(context=context)).open(request,timeout=5) as response:
            assert response.status==200 and b'"status":"ok"' in response.read()
        print('PASS: local CA TLS, unauthorized 401 and authenticated API proxy')
    finally:
        proc.terminate()
        try:proc.wait(timeout=5)
        except subprocess.TimeoutExpired:proc.kill();proc.wait()
