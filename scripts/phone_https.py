#!/usr/bin/env python3
"""Optional HTTPS proxy for a private LAN demo; API bearer auth remains the identity gate."""
import argparse, http.client, ipaddress, os, pathlib, socketserver, ssl, subprocess
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

parser=argparse.ArgumentParser(description='Serve HomeSentinel on a private LAN using a locally trusted CA.')
parser.add_argument('--host', required=True, help='Private LAN address of this machine (or 127.0.0.1 for testing)')
parser.add_argument('--port', type=int, default=8443)
parser.add_argument('--upstream-port', type=int, default=8080, help='Loopback API port (default: 8080)')
parser.add_argument('--state-dir', type=pathlib.Path, default=pathlib.Path(__file__).resolve().parent.parent / '.phone-dev', help='Private certificate storage directory')
args=parser.parse_args()
ip=ipaddress.ip_address(args.host)
if ip.version != 4 or not (ip.is_private or ip.is_loopback) or not 1024 <= args.port <= 65535 or not 1 <= args.upstream_port <= 65535:
    parser.error('Use a private or loopback IPv4 address, a listening port between 1024 and 65535, and a valid upstream port.')
folder=args.state_dir / ip.compressed.replace(':','_')
folder.mkdir(mode=0o700,parents=True,exist_ok=True);os.chmod(folder,0o700)
ca,ca_key,cert,key=(folder/x for x in ('root.crt','root.key','server.crt','server.key'))
def openssl(*args): subprocess.run(['openssl',*args],check=True,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
if not all(p.exists() for p in (ca,ca_key,cert,key)):
    openssl('req','-x509','-newkey','rsa:2048','-nodes','-keyout',str(ca_key),'-out',str(ca),'-subj','/CN=HomeSentinel Local Demo CA','-days','30','-sha256','-addext','basicConstraints=critical,CA:TRUE','-addext','keyUsage=critical,keyCertSign,cRLSign','-addext','subjectKeyIdentifier=hash')
    openssl('req','-new','-newkey','rsa:2048','-nodes','-keyout',str(key),'-out',str(folder/'server.csr'),'-subj','/CN=HomeSentinel Local Demo')
    ext=folder/'server.ext';ext.write_text(f'basicConstraints=CA:FALSE\nsubjectAltName=IP:{ip.compressed}\nextendedKeyUsage=serverAuth\nkeyUsage=digitalSignature,keyEncipherment\n')
    openssl('x509','-req','-in',str(folder/'server.csr'),'-CA',str(ca),'-CAkey',str(ca_key),'-CAcreateserial','-out',str(cert),'-days','7','-sha256','-extfile',str(ext))
    os.chmod(ca_key,0o600);os.chmod(key,0o600)
class Proxy(BaseHTTPRequestHandler):
    protocol_version='HTTP/1.1'
    def respond(self):
        try:
            if self.headers.get('Transfer-Encoding'): raise ValueError('chunked request unsupported')
            size=int(self.headers.get('Content-Length','0'))
            if size<0 or size>1_000_000: raise ValueError('request too large')
            body=self.rfile.read(size) if size else None
            upstream=http.client.HTTPConnection('127.0.0.1',args.upstream_port,timeout=15)
            blocked={'host','connection','transfer-encoding','content-length'}
            headers={k:v for k,v in self.headers.items() if k.lower() not in blocked}
            headers['Host']=f'{args.host}:{args.port}'
            upstream.request(self.command,self.path,body,headers)
            response=upstream.getresponse();data=response.read();self.send_response(response.status)
            for name,value in response.getheaders():
                if name.lower() not in {'connection','transfer-encoding','content-length'}:self.send_header(name,value)
            self.send_header('Content-Length',str(len(data)));self.end_headers();self.wfile.write(data);upstream.close()
        except (OSError,ValueError,http.client.HTTPException):
            self.send_error(502,'Không thể kết nối ứng dụng cục bộ')
    do_GET=respond;do_POST=respond;do_PUT=respond
    def log_message(self,format,*args): pass  # Do not log event data or credentials.
class LocalServer(ThreadingHTTPServer):
    def server_bind(self):
        # HTTPServer performs a reverse-DNS lookup here; LAN IPs may stall on it.
        socketserver.TCPServer.server_bind(self)
        self.server_name,self.server_port=self.server_address[:2]
server=LocalServer((args.host,args.port),Proxy)
context=ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER);context.minimum_version=ssl.TLSVersion.TLSv1_2;context.load_cert_chain(cert,key)
server.socket=context.wrap_socket(server.socket,server_side=True)
print(f'HTTPS: https://{args.host}:{args.port} — sign in with the HomeSentinel account',flush=True)
print(f'Chuyển CHỈ chứng chỉ CA này sang điện thoại: {ca}',flush=True)
print('Dừng proxy: Ctrl+C. Gỡ chứng chỉ tin cậy trên điện thoại sau khi thử.',flush=True)
try: server.serve_forever()
except KeyboardInterrupt: pass
finally: server.server_close()
