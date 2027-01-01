import http.server, sys, time
start = time.time()
class H(http.server.SimpleHTTPRequestHandler):
    def do_POST(self):
        body = self.rfile.read(int(self.headers.get('Content-Length') or 0)).decode('utf-8', 'replace').lstrip('\ufeff')
        for line in body.splitlines():
            if line.strip(): print(f'VM {int(time.time() - start) // 60:>3} min | {line}', flush=True)
        if self.path == '/done': open('/tmp/done', 'w').close()
        self.send_response(200); self.send_header('Content-Length', '0'); self.end_headers()
    def log_message(self, *a): pass
http.server.ThreadingHTTPServer(('0.0.0.0', 8000), H).serve_forever()
