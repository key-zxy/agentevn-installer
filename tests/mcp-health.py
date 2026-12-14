"""End-to-end health checks against mock local MCPs; never contacts production."""
import http.server
import json
import subprocess
import sys
import tempfile
import threading
from pathlib import Path


def reply(msg):
    method = msg['method']
    if method == 'initialize':
        return {'protocolVersion': '2025-06-18', 'capabilities': {'tools': {}},
                'serverInfo': {'name': 'fixture', 'version': '1'}}
    if method == 'tools/list':
        if msg.get('params', {}).get('cursor') == 'end':
            return {'tools': [{'name': 'second_tool'}]}
        return {'tools': [{'name': 'first_tool'}], 'nextCursor': 'end'}
    if method != 'notifications/initialized':
        raise ValueError('Unexpected method')


def envelope(msg):
    return json.dumps({'jsonrpc': '2.0', 'id': msg['id'], 'result': reply(msg)})


def stdio():
    for line in sys.stdin:
        msg = json.loads(line)
        if 'id' in msg:
            print(envelope(msg), flush=True)
        else:
            reply(msg)


class HttpFixture(http.server.BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        msg = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
        if self.path == '/denied':
            self.send_error(401, 'not for display')
            return
        if msg['method'] == 'initialize':
            self.send_response(200)
            self.send_header('Content-Type', 'application/json')
            self.send_header('Mcp-Session-Id', 'fixture-session')
            self.end_headers()
            self.wfile.write(envelope(msg).encode())
            return
        if (self.headers.get('Mcp-Session-Id'), self.headers.get('MCP-Protocol-Version')) != (
                'fixture-session', '2025-06-18'):
            self.send_error(400)
            return
        if 'id' not in msg:
            reply(msg)
            self.send_response(202)
            self.end_headers()
            return
        self.send_response(200)
        self.send_header('Content-Type', 'text/event-stream')
        self.end_headers()
        self.wfile.write(('data: ' + envelope(msg) + '\n\n').encode())


def test(cli):
    with tempfile.TemporaryDirectory(prefix='agentenv-health-test-') as tmp, \
            http.server.ThreadingHTTPServer(('127.0.0.1', 0), HttpFixture) as httpd:
        threading.Thread(target=httpd.serve_forever, daemon=True).start()
        root = Path(tmp)
        config = root / 'agentenv'
        base = config / 'env-common'
        role = config / 'env-test'
        for directory, name in ((base, 'common'), (role, 'test')):
            directory.mkdir(parents=True)
            (directory / 'env.json').write_text(json.dumps(
                dict(schema=1, id=name, label=name, version='0.1.0')), encoding='utf8')

        def add(parent, name, spec):
            dest = parent / name
            dest.mkdir(parents=True, exist_ok=True)
            (dest / 'mcp.json').write_text(json.dumps(spec), encoding='utf8')

        local = dict(transport='stdio', command=sys.executable,
                     args=[str(Path(__file__).resolve()), '--fixture'],
                     expectedTools=['second_tool'])
        add(role / 'mcp', 'local', local)
        add(role / 'mcp', 'http', dict(transport='http',
             url=f'http://127.0.0.1:{httpd.server_port}/mcp'))
        add(role / 'optional-mcp', 'denied', dict(transport='http',
             url=f'http://127.0.0.1:{httpd.server_port}/denied'))
        before = {p: p.read_bytes() for p in config.rglob('*.json')}

        def run(*args):
            result = subprocess.run([str(cli), 'mcp-check', '--root', str(root),
                                    '--role', 'test', '--json', *args],
                                    capture_output=True, encoding='utf-8', timeout=30)
            obj = json.loads(result.stdout)
            rows = {s['id']: s for s in obj['report']['servers']}
            return result.returncode, rows

        try:
            rc, rows = run()
            assert rc == 0 and set(rows) == {'local', 'http'} and all(
                row['ok'] and row['toolCount'] == 2 for row in rows.values()), rows
            assert {p: p.read_bytes() for p in config.rglob('*.json')} == before
            local['expectedTools'] = ['absent_tool']
            add(role / 'mcp', 'local', local)
            rc, rows = run('--mcp', 'denied')
            assert rc == 1 and rows['http']['ok'] and not rows['local']['ok']
            assert 'absent_tool' in rows['local']['detail'] and '401' in rows['denied']['detail']
            assert 'not for display' not in str(rows)
            print('PASS: stdio, HTTP JSON + SSE, session negotiation, pagination, expected tools, auth error, opt-in optional, read-only config')
        finally:
            httpd.shutdown()


if __name__ == '__main__':
    if sys.argv[1] == '--fixture':
        stdio()
    else:
        test(Path(sys.argv[1]).resolve())
