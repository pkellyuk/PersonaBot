#!/usr/bin/env python3
"""Optional loopback VT decoder for an owned, software-emulated Linux guest.

No product process or terminal is controlled here: only authenticated VT bytes
are decoded using the same hash-pinned test wheels as terminal-smoke.py.
"""
import argparse
import base64
import hashlib
import hmac
import http.server
import json
import pathlib
import secrets
import sys
import threading

parser = argparse.ArgumentParser()
parser.add_argument('--wheels', required=True)
parser.add_argument('--state', required=True)
parser.add_argument('--token-file', required=True)
parser.add_argument('--max-seconds', type=int, default=1200)
args = parser.parse_args()
for name, digest in [
    ('pyte-0.8.2-py3-none-any.whl', '85db42a35798a5aafa96ac4d8da78b090b2c933248819157fc0e6f78876a0135'),
    ('wcwidth-0.2.13-py2.py3-none-any.whl', '3da69048e4540d84af32131829ff948f1e022c1c6bdb8d6102117aac784f6859'),
]:
    wheel = pathlib.Path(args.wheels) / name
    assert hashlib.sha256(wheel.read_bytes()).hexdigest() == digest
    sys.path.insert(0, str(wheel))
import pyte
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
from vt_screen import CellDisplay

token = secrets.token_hex(32)
pathlib.Path(args.token_file).write_text(token, encoding='ascii')
screens = {}
gate = threading.Lock()

class Screen(CellDisplay, pyte.Screen):
    def __init__(self, columns, rows):
        self.replies = []
        super().__init__(columns, rows)

    def write_process_input(self, data):
        self.replies.append(data)

def cell_data(cell):
    return dict(text=cell.data, fg=cell.fg, bg=cell.bg, bold=cell.bold, reverse=cell.reverse)

class Handler(http.server.BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'
    disable_nagle_algorithm = True

    def log_message(self, *_):
        pass

    def reply(self, status, value):
        data = json.dumps(value, ensure_ascii=False).encode('utf-8')
        self.send_response(status)
        self.send_header('Content-Type', 'application/json')
        self.send_header('Content-Length', str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_POST(self):
        if not hmac.compare_digest(self.headers.get('Authorization', ''), 'Bearer ' + token):
            self.close_connection = True
            self.reply(403, {'error': 'refused'})
            return
        try:
            assert self.path == '/v1'
            size = int(self.headers.get('Content-Length', '0'))
            assert 0 < size <= 1024 * 1024
            request = json.loads(self.rfile.read(size))
            with gate:
                operation = request['operation']
                if operation == 'new':
                    assert len(screens) < 4
                    columns, rows = request['columns'], request['rows']
                    assert 1 <= columns <= 300 and 1 <= rows <= 100
                    identity = secrets.token_hex(16)
                    screen = Screen(columns, rows)
                    screens[identity] = (screen, pyte.ByteStream(screen))
                    result = {'screen': identity}
                elif operation == 'shutdown':
                    result = {'closed': True}
                    threading.Thread(target=self.server.shutdown, daemon=True).start()
                else:
                    screen, stream = screens[request['screen']]
                    if operation == 'feed':
                        stream.feed(base64.b64decode(request['data'], validate=True))
                    elif operation == 'resize':
                        columns, rows = request['columns'], request['rows']
                        assert 1 <= columns <= 300 and 1 <= rows <= 100
                        screen.resize(lines=rows, columns=columns)
                    elif operation == 'delete':
                        del screens[request['screen']]
                    elif operation not in ['snapshot', 'cell']:
                        raise ValueError('Unknown operation')
                    result = {'columns': screen.columns, 'rows': screen.lines,
                        'display': screen.display, 'cursor': {'x': screen.cursor.x, 'y': screen.cursor.y, 'hidden': screen.cursor.hidden},
                        'replies': screen.replies}
                    screen.replies = []
                    if operation == 'snapshot':
                        result['cells'] = [[cell_data(screen.buffer[y][x]) for x in range(screen.columns)] for y in range(screen.lines)]
                    if operation == 'cell':
                        x, y = request['x'], request['y']
                        assert 0 <= x < screen.columns and 0 <= y < screen.lines
                        result['cell'] = cell_data(screen.buffer[y][x])
            self.reply(200, result)
        except (AssertionError, KeyError, ValueError, TypeError):
            self.reply(400, {'error': 'invalid decoder request'})

server = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Handler)
server.daemon_threads = True
pathlib.Path(args.state).write_text(json.dumps({'port': server.server_port, 'scope': 'loopback VT decoding only'}), encoding='utf-8')
timer = threading.Timer(args.max_seconds, server.shutdown)
timer.daemon = True
timer.start()
try:
    server.serve_forever()
finally:
    timer.cancel()
    server.server_close()
