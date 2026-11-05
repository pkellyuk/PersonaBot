"""Test-only screen proxy. The CLI and PTY remain native in the Linux guest."""
import base64
import http.client
import json
import pathlib
import types
import urllib.parse

def cell(value):
    return types.SimpleNamespace(data=value['text'], fg=value['fg'], bg=value['bg'], bold=value['bold'], reverse=value['reverse'])

class RemoteScreen:
    def __init__(self, url, token_file, columns, rows, write_input):
        endpoint = urllib.parse.urlsplit(url)
        assert endpoint.scheme == 'http' and endpoint.hostname in ['127.0.0.1', 'localhost', '10.0.2.2']
        assert not endpoint.username and not endpoint.password and not endpoint.query and not endpoint.fragment and endpoint.path in ['', '/']
        self.connection = http.client.HTTPConnection(endpoint.hostname, endpoint.port, timeout=20)
        self.token = pathlib.Path(token_file).read_text(encoding='ascii').strip()
        self.write_input = write_input
        self.identity = None
        self._cells = None
        self.columns, self.lines = columns, rows
        self.display = [' ' * columns] * rows
        self.cursor = types.SimpleNamespace(x=0, y=0, hidden=False)
        self.identity = self.request('new', columns=columns, rows=rows)['screen']
        self.buffer = Buffer(self)

    def request(self, operation, **values):
        values.update(operation=operation, screen=self.identity)
        self.connection.request('POST', '/v1', json.dumps(values).encode('utf-8'),
            {'Authorization': 'Bearer ' + self.token, 'Content-Type': 'application/json'})
        response = self.connection.getresponse()
        data = response.read(4 * 1024 * 1024 + 1)
        assert response.status == 200 and len(data) <= 4 * 1024 * 1024, 'VT decoder request failed'
        result = json.loads(data)
        if 'display' in result:
            self.columns, self.lines = result['columns'], result['rows']
            self.display = result['display']
            self.cursor = types.SimpleNamespace(**result['cursor'])
            for reply in result.get('replies', []):
                self.write_input(reply)
        return result

    def feed(self, data):
        self._cells = None
        self.request('feed', data=base64.b64encode(data).decode('ascii'))

    def resize(self, *, lines, columns):
        self._cells = None
        self.request('resize', rows=lines, columns=columns)

    def snapshot(self):
        if self._cells is None:
            data = self.request('snapshot')
            self._cells = {y: {x: cell(value) for x, value in enumerate(row)} for y, row in enumerate(data['cells'])}
        return self._cells

    def close(self):
        try:
            self.request('delete')
        finally:
            self.connection.close()

class Buffer:
    def __init__(self, screen):
        self.screen = screen

    def __getitem__(self, y):
        return Row(self.screen, y)

    def values(self):
        return self.screen.snapshot().values()

class Row:
    def __init__(self, screen, y):
        self.screen, self.y = screen, y

    def __getitem__(self, x):
        if self.screen._cells is not None:
            return self.screen._cells[self.y][x]
        return cell(self.screen.request('cell', x=x, y=self.y)['cell'])
