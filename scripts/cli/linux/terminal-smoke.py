#!/usr/bin/env python3
"""Native Linux PTY acceptance; synthetic profiles/provider, no real peers.

The application and terminal I/O are real. pyte decodes the VT stream for cell
assertions; this does not certify a particular terminal emulator's visual output.
Test wheels are supplied explicitly, verified and zip-imported without installing.
"""
import argparse
import fcntl
import hashlib
import http.server
import json
import os
import pathlib
import platform
import pty
import queue
import re
import select
import signal
import sqlite3
import struct
import subprocess
import sys
import tempfile
import termios
import threading
import time
import zipfile
import xml.etree.ElementTree as ET

parser = argparse.ArgumentParser()
parser.add_argument('--archive', required=True)
parser.add_argument('--sha256', required=True)
parser.add_argument('--wheels', required=True)
parser.add_argument('--results', required=True)
parser.add_argument('--theme-palette', help='Optional desktop ColorPalette.axaml: check/capture every theme through the native package')
parser.add_argument('--peer-reconnect', action='store_true', help='Interrupt an active peer turn, verify no replay and same-chat recovery')
parser.add_argument('--questions', action='store_true', help='Exercise native single/multiple question choices and Cancel using Tab/arrows/Enter')
parser.add_argument('--question-repeats', type=int, choices=range(1, 21), default=1, help='Repeat the multiple-choice flow to diagnose intermittent focus/input failures')
parser.add_argument('--settings-edit', action='store_true', help='Edit, discard, save and reload Unicode multiline prompt/provider settings')
parser.add_argument('--widgets', action='store_true', help='Create/edit/update/query/remove runtime widgets through real loopback tool calls')
parser.add_argument('--workspace-actions', action='store_true', help='Exercise visible project/chat management menus against a disposable workspace')
parser.add_argument('--model-selection', action='store_true', help='Select/cancel/restart local chat models and verify actual request routing and default preservation')
parser.add_argument('--goal-actions', action='store_true', help='Exercise visible goal/task/proof/check/journal/completion actions in a disposable project')
parser.add_argument('--calendar-actions', action='store_true', help='Exercise schedule editing/run delivery and inbox actions against a loopback model')
parser.add_argument('--search-actions', action='store_true', help='Exercise saved search filters, history paging and exact chat resume')
parser.add_argument('--goal-review', action='store_true', help='Exercise model goal handoff and human return/accept review menus')
parser.add_argument('--calendar-controls', action='store_true', help='Exercise recurrence completion, periodic observation and active Run stop')
parser.add_argument('--master-routing', action='store_true', help='Exercise paired-peer routing and hosted model/attachment/MCP permission flows against the real CLI master')
parser.add_argument('--peer-memory', action='store_true', help='Exercise bounded peer search/history, exact resume and malformed/legacy refusal')
parser.add_argument('--peer-create', action='store_true', help='Create/cancel a chat through the selected synthetic peer project and open its confirmed result')
parser.add_argument('--attachments-ui', action='store_true', help='Exercise Files dialog validation/add/remove/clear and actual send-time file contents')
parser.add_argument('--diagnostic-launcher', help='Private diagnostic wrapper; results are not package-apphost acceptance')
parser.add_argument('--peer-browser', action='store_true', help='Exercise bare scoped startup, native tree search and A/B/A remote switching')
parser.add_argument('--bulk-input', action='store_true', help='Probe bulk draft injection without focus warm-up (separate paste acceptance gate)')
parser.add_argument('--terminal-paste', action='store_true', help='Verify literal multiline emulator paste and explicit submission in a separate phase')
parser.add_argument('--decoder-url', help='Optional loopback host decoder for software-emulated guests')
parser.add_argument('--decoder-token-file')
args = parser.parse_args()
if args.terminal_paste and any(getattr(args, name) for name in (
        'settings_edit', 'widgets', 'workspace_actions', 'model_selection', 'goal_actions',
        'calendar_actions', 'search_actions', 'goal_review', 'calendar_controls',
        'master_routing', 'peer_memory', 'peer_create', 'attachments_ui',
        'peer_browser', 'peer_reconnect', 'questions', 'theme_palette')):
    parser.error('Run terminal paste as a separate isolated phase')
if args.peer_memory and args.peer_create:
    parser.error('Run peer memory and creation as separate isolated phases')
if args.question_repeats > 1 and not args.questions:
    parser.error('--question-repeats requires --questions')
assert bool(args.decoder_url) == bool(args.decoder_token_file), 'Supply both decoder options together'
assert platform.system() == 'Linux', 'Run this harness on a Linux kernel'
for filename, digest in [
    ('pyte-0.8.2-py3-none-any.whl', '85db42a35798a5aafa96ac4d8da78b090b2c933248819157fc0e6f78876a0135'),
    ('wcwidth-0.2.13-py2.py3-none-any.whl', '3da69048e4540d84af32131829ff948f1e022c1c6bdb8d6102117aac784f6859'),
]:
    wheel = pathlib.Path(args.wheels).resolve() / filename
    assert hashlib.sha256(wheel.read_bytes()).hexdigest() == digest, 'Test wheel checksum mismatch'
    sys.path.insert(0, str(wheel))
import pyte
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
from vt_screen import CellDisplay
from peer_relay_fixture import PeerRelay

results = pathlib.Path(args.results).resolve()
results.mkdir(parents=True, exist_ok=True)
root = pathlib.Path(tempfile.mkdtemp(prefix='automaton-cli-pty-'))
payload = root / 'package'
payload.mkdir()
archive = pathlib.Path(args.archive).resolve()
assert hashlib.sha256(archive.read_bytes()).hexdigest() == args.sha256.lower(), 'Archive checksum mismatch'
with zipfile.ZipFile(archive) as package:
    assert all((payload / name).resolve().is_relative_to(payload) for name in package.namelist())
    package.extractall(payload)
manifest = json.loads((payload / 'cli-package.json').read_text(encoding='utf-8-sig'))
assert manifest['runtime'] == 'linux-x64' and manifest['selfContained']
for asset in manifest['assets']:
    path = payload / asset['path']
    assert path.resolve().is_relative_to(payload)
    assert path.stat().st_size == asset['bytes'] and hashlib.sha256(path.read_bytes()).hexdigest().upper() == asset['sha256'].upper()
for filename in ['automaton', 'Automaton.Cli']:
    (payload / filename).chmod(0o755)
exe = str(payload / manifest['entryPoint'])
def cli_command(words):
    return ([str(pathlib.Path(args.diagnostic_launcher).resolve()), exe] if args.diagnostic_launcher else [exe]) + list(words)
profile = root / 'profile'
workspace = root / 'workspace α 😀'
workspace.mkdir()
env = os.environ.copy()
env.update(AUTOMATON_CLI_HOME=str(profile), AUTOMATON_CONNECTION_MODE='None',
           DOTNET_ROOT=str(root / 'no-dotnet'), DOTNET_MULTILEVEL_LOOKUP='0',
           TERM='xterm-256color', COLORTERM='truecolor', LANG='C.UTF-8', LC_ALL='C.UTF-8')
if args.diagnostic_launcher:
    env['AUTOMATON_DIAGNOSTIC_STATE'] = str(results / 'driver-state.jsonl')
checks = []
started = time.monotonic()


def check(name, condition=True):
    assert condition, name
    checks.append(name)
    print('PASS ' + name, flush=True)


class Terminal:
    def __init__(self, words, columns=120, rows=36):
        self.status = None
        self._closed = False
        self.shutdown_signals = []
        self.raw = bytearray()
        self.pid, self.fd = pty.fork()
        if self.pid == 0:
            os.chdir(workspace)
            command = cli_command(words)
            os.execvpe(command[0], command, env)
        os.set_blocking(self.fd, False)
        self._output = queue.Queue()
        self._stop_reader = threading.Event()
        self._reader_error = None
        fd = self.fd
        owner = self

        class Screen(CellDisplay, pyte.Screen):
            def write_process_input(self, data):
                owner.send(data)

        if args.decoder_url:
            from vt_decoder_client import RemoteScreen
            self.screen = RemoteScreen(args.decoder_url, args.decoder_token_file, columns, rows,
                self.send)
            self.stream = self.screen
        else:
            self.screen = Screen(columns, rows)
            self.stream = pyte.ByteStream(self.screen)
        self.resize(columns, rows)
        self._reader = threading.Thread(target=self._drain_output, daemon=True)
        self._reader.start()

    def _drain_output(self):
        # A real terminal drains the PTY independently of application input.
        # Keep decoding/render assertions off this reader: pure Python VT
        # decoding under software emulation can otherwise backpressure the CLI.
        try:
            while not self._stop_reader.is_set():
                if not select.select([self.fd], [], [], .05)[0]:
                    continue
                try:
                    data = os.read(self.fd, 65536)
                except OSError:
                    break
                if not data:
                    break
                self.raw.extend(data)
                if len(self.raw) > 32 * 1024 * 1024:
                    raise AssertionError('Terminal output allowance exceeded')
                self._output.put(data)
        except BaseException as error:
            self._reader_error = error

    def resize(self, columns, rows):
        fcntl.ioctl(self.fd, termios.TIOCSWINSZ, struct.pack('HHHH', rows, columns, 0, 0))
        self.screen.resize(lines=rows, columns=columns)
        os.kill(self.pid, signal.SIGWINCH)

    def poll(self):
        if self.status is None:
            pid, status = os.waitpid(self.pid, os.WNOHANG)
            if pid:
                self.status = os.waitstatus_to_exitcode(status)
        return self.status

    def read(self, seconds=.05):
        if self._reader_error is not None:
            raise self._reader_error
        try:
            data = self._output.get(timeout=seconds)
        except queue.Empty:
            data = b''
        if data:
            chunks = [data]
            size = len(data)
            while size < 256 * 1024:
                try:
                    chunk = self._output.get_nowait()
                    chunks.append(chunk)
                    size += len(chunk)
                except queue.Empty:
                    break
            data = b''.join(chunks)
            self.stream.feed(data)
        self.poll()

    def text(self):
        return '\n'.join(self.screen.display)

    def wait_for(self, value, seconds=90):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            self.read()
            if value in self.text():
                return
            if self.poll() is not None:
                self.settle(.15)  # Drain final output before judging a fast failure.
                if value in self.text():
                    return
                raise AssertionError(f'CLI exited {self.status} before displaying {value!r}: {self.text()}')
        raise TimeoutError('Terminal did not display ' + repr(value))

    def send(self, data):
        data = data if isinstance(data, bytes) else data.encode('utf-8')
        if args.diagnostic_launcher:
            # Test-only wire timing; redact printable drafts. Navigation and
            # generated terminal replies are needed to distinguish queued keys
            # from application callbacks. Never enabled in native acceptance.
            control = bool(data) and (data[0] < 32 or data[0] == 127)
            with (results / 'wire-input.jsonl').open('a', encoding='utf-8') as trace:
                trace.write(json.dumps({'time': time.time(), 'pid': self.pid,
                    'navigationHex': data.hex() if control else None, 'bytes': len(data)}) + '\n')
        offset = 0
        deadline = time.monotonic() + 15
        while offset < len(data):
            try:
                written = os.write(self.fd, data[offset:])
                if written <= 0:
                    raise BrokenPipeError('Native PTY stopped accepting input')
                offset += written
            except BlockingIOError:
                if time.monotonic() >= deadline:
                    raise TimeoutError('Native PTY accepted only ' + str(offset) + ' of ' + str(len(data)) + ' input bytes')
                select.select([], [self.fd], [], .05)

    def draft(self):
        rows = self.screen.display
        top = next((y for y, row in enumerate(rows) if '┌ Message ' in row), None)
        assert top is not None, 'Composer frame is not visible'
        bottom = next((y for y in range(top + 2, len(rows)) if '[ Send ]' in rows[y]), len(rows) - 2)
        return '\n'.join(rows[top + 2:bottom])

    def type_draft(self, text):
        # Routing/cancellation/theme acceptance must also be runnable separately
        # from paste acceptance. Never mistake matching transcript text for a
        # draft acknowledgement; inspect only the composer's visible rows.
        chunks = [text] if args.bulk_input else list(text)
        prefix = ''
        for chunk in chunks:
            self.send(chunk)
            prefix += chunk
            end = time.monotonic() + 90
            while time.monotonic() < end:
                self.read()
                if prefix in self.draft():
                    break
                if self.poll() is not None:
                    raise AssertionError('CLI exited while entering a draft')
            else:
                raise TimeoutError('Composer did not acknowledge the complete draft prefix')

    def wait_for_absent(self, value, seconds=90):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            self.read()
            if value not in self.text():
                return
            if self.poll() is not None:
                raise AssertionError('CLI exited before clearing ' + repr(value))
        raise TimeoutError('Terminal did not clear ' + repr(value))

    def until(self, predicate, label, seconds=90):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            self.read()
            if predicate():
                return
            if self.poll() is not None:
                raise AssertionError('CLI exited before ' + label)
        raise TimeoutError(label)

    def settle(self, seconds=.5):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            self.read()
        # A decoded highlight can lag behind the actual focus when the native
        # application has already queued several redraws. Never send the next
        # Tab/Enter against an older frame. Drain to the reader's current end;
        # retain a bound so a redraw storm is a failure, not an infinite wait.
        deadline = time.monotonic() + 15
        while not self._output.empty():
            if time.monotonic() >= deadline:
                raise TimeoutError('VT decoder did not catch up with native output')
            self.read(0)

    def focus_signature(self):
        # Text fields can retain their focus fill while inactive. Include the
        # caret position and all visible selection surfaces rather than using
        # elapsed time as acknowledgement that a navigation key was processed.
        cells = self.screen.snapshot() if args.decoder_url else self.screen.buffer
        selected = tuple((y, x) for y in range(self.screen.lines) for x in range(self.screen.columns)
                         if cells[y][x].bg == '7c3aed')
        cursor = None if self.screen.cursor.hidden else (self.screen.cursor.x, self.screen.cursor.y)
        return cursor, selected

    def navigate_once(self, key=b'\t'):
        self.settle(.1)
        before = self.focus_signature()
        self.send(key)
        def acknowledged():
            cursor, selected = self.focus_signature()
            # Entering/leaving a text field may change only caret visibility:
            # some controls retain their fill when focus moves away.
            return selected != before[1] or cursor != before[0]
        try:
            self.until(acknowledged, 'Native navigation key receives a visible focus acknowledgement')
        except TimeoutError:
            after = self.focus_signature()
            (results / 'navigation-timeout.json').write_text(json.dumps({
                'keyHex': key.hex(), 'beforeCursor': before[0], 'afterCursor': after[0],
                'beforeSelectionCells': len(before[1]), 'afterSelectionCells': len(after[1]),
                'selectionChanged': before[1] != after[1]}, indent=2), encoding='utf-8')
            raise
        self.settle(.1)

    def capture(self, name):
        # Retain the wire evidence even if a decoder/snapshot assertion fails.
        (results / (name + '.vt')).write_bytes(bytes(self.raw))
        if args.decoder_url:
            self.screen.snapshot()
        (results / (name + '.txt')).write_text(self.text(), encoding='utf-8')
        cells = [[{'text': cell.data, 'fg': cell.fg, 'bg': cell.bg, 'bold': cell.bold, 'reverse': cell.reverse}
                  for x in range(self.screen.columns) for cell in [self.screen.buffer[y][x]]]
                 for y in range(self.screen.lines)]
        (results / (name + '.json')).write_text(json.dumps({'columns': self.screen.columns, 'rows': self.screen.lines,
            'cursor': {'x': self.screen.cursor.x, 'y': self.screen.cursor.y, 'hidden': self.screen.cursor.hidden}, 'cells': cells}, ensure_ascii=False), encoding='utf-8')
        (results / (name + '.vt')).write_bytes(bytes(self.raw))

    def focus_menu(self):
        self.focus_button('Menu')

    def close(self):
        if self._closed:
            return
        try:
            if self.poll() is None:
                self.send(b'\x11')  # The UI's Quit action, Ctrl+Q.
                self.settle(10)  # Match the Windows harness's normal-Quit allowance.
            if self.poll() is None:
                self.shutdown_signals.append('SIGTERM')
                os.kill(self.pid, signal.SIGTERM)
                self.settle(5)
        finally:
            if self.poll() is None:
                self.shutdown_signals.append('SIGKILL')
                os.kill(self.pid, signal.SIGKILL)
                _, status = os.waitpid(self.pid, 0)
                self.status = os.waitstatus_to_exitcode(status)
            self._stop_reader.set()
            self._reader.join(timeout=1)
            os.close(self.fd)
            self._closed = True
            if args.decoder_url:
                self.screen.close()

    def focus_button(self, label):
        self.settle(.2)
        pattern = re.compile(r'\[\s*[<◦]?\s*' + re.escape(label) + r'\s*[>◦]?\s*\]')
        matches = [(y, match.start() + match.group().index(label)) for y, row in enumerate(self.screen.display)
                   for match in pattern.finditer(row)]
        assert len(matches) == 1, 'Expected one visible ' + label + ' button'
        y, x = matches[0]
        for _ in range(40):
            if self.screen.buffer[y][x].bg == '7c3aed':
                # A queued redraw can briefly show the preceding focus. Check
                # the requested button again after draining, before Enter is
                # allowed to activate it. Never retry a dismissed operation.
                self.settle(.2)
                current = [(row_index, match.start() + match.group().index(label))
                           for row_index, row in enumerate(self.screen.display) for match in pattern.finditer(row)]
                stable = len(current) == 1 and self.screen.buffer[current[0][0]][current[0][1]].bg == '7c3aed'
                with (results / 'button-focus.jsonl').open('a', encoding='utf-8') as trace:
                    trace.write(json.dumps({'button': label, 'stable': stable,
                        'cursor': {'x': self.screen.cursor.x, 'y': self.screen.cursor.y, 'hidden': self.screen.cursor.hidden}}) + '\n')
                if stable:
                    return
                if len(current) == 1:
                    y, x = current[0]
                continue
            self.navigate_once()
        raise AssertionError(label + ' button was not reachable with Tab')

    def focus_checkbox(self, label):
        self.settle(.2)
        self.focus_question_choice(label)

    def focus_question_choice(self, label, radio=False):
        matches = [(y, row.index(label)) for y, row in enumerate(self.screen.display) if label in row]
        assert len(matches) == 1, 'Expected one question choice: ' + label
        y, x = matches[0]
        for _ in range(40):
            if radio:
                # An unselected radio group starts before its first item.
                # Its indicator receives the focus surface while label text
                # can keep its normal attribute. Do not mistake that label
                # background for the actual native selection highlight.
                self.navigate_once(b'\x1b[B')
            if any(self.screen.buffer[y][column].bg == '7c3aed' for column in range(max(0, x - 3), x + 1)):
                return
            self.navigate_once()
        raise AssertionError('Question choice was not reachable with Tab/arrows: ' + label)

    def focus_tree_search(self):
        row = next(y for y, text in enumerate(self.screen.display) if 'Find:' in text)
        left = self.screen.display[row].index('Find:') + len('Find:')
        right = self.screen.display[row].index('│', left)
        for _ in range(40):
            self.settle(.2)
            # The CLI label explicitly follows search focus. gui.cs paints the
            # text field with its focus fill even when unfocused; cursor state
            # can also be stale. This phase uses the Grape selection surface.
            if all(self.screen.buffer[row][x].bg == '7c3aed' for x in range(left - 5, left)):
                return
            self.navigate_once()
        raise AssertionError('Tree search was not reachable with Tab')

    def toggle_question_choice(self, label):
        self.focus_question_choice(label)
        self.capture('question-before-toggle-' + label.lower())
        self.send(b'\r')
        deadline = time.monotonic() + 15
        while time.monotonic() < deadline:
            self.read()
            matches = [row for row in self.screen.display if label in row]
            if len(matches) == 1 and '√' in matches[0][:matches[0].index(label)]:
                self.settle(.3)
                return
        raise AssertionError('Enter did not visibly check the focused ' + label + ' option')

    def tree_filter(self):
        row = next(text for text in self.screen.display if 'Find:' in text)
        left = row.index('Find:') + len('Find:')
        return row[left:row.index('│', left)].strip()

    def filter_tree(self, query):
        self.focus_tree_search()
        previous = self.tree_filter()
        self.send(b'\x1b[H')
        self.settle(.3)
        for index in range(len(previous)):
            self.send(b'\x1b[3~')
            expected = previous[index + 1:]
            end = time.monotonic() + 15
            while time.monotonic() < end:
                self.read()
                if self.tree_filter() == expected:
                    break
            else:
                raise AssertionError('Native tree Delete expected ' + repr(expected) + ', saw ' + repr(self.tree_filter()))
        assert self.tree_filter() == '', 'Native tree search did not clear'
        self.send(query)
        end = time.monotonic() + 30
        while time.monotonic() < end:
            self.read()
            if self.tree_filter() == query:
                self.settle(.3)
                return
        raise AssertionError('Native tree search did not retain its complete query')

    def open_filtered_chat(self, query, label):
        self.filter_tree(query)
        self.wait_for(label)
        self.send(b'\r')  # Search Enter transfers focus to the native tree.
        self.settle(.3)
        self.send(b'\x1b[H')
        self.settle(.3)
        row = next(y for y, text in enumerate(self.screen.display) if label in text[:28])
        column = self.screen.display[row].index(label)
        normal = self.screen.buffer[row][column].bg
        for _ in range(32):
            self.send(b'\x1b[B')
            self.settle(.3)
            if self.screen.buffer[row][column].bg != normal:
                self.send(b'\r')
                return
        raise AssertionError('Filtered chat was not reachable with arrow keys')

    def ready_composer(self):
        # A rendered startup frame can precede NetDriver's input-pump startup
        # under software emulation. Confirm an actual UI key/focus round trip
        # before injecting a bulk draft. This does not certify cold-start paste.
        self.focus_button('Send')
        self.navigate_once(b'\x1b[Z')
        if any(re.search(r'\[\s*Files(?: \(\d+\))?\s*\]', row) for row in self.screen.display):
            self.navigate_once(b'\x1b[Z')  # Files is between the editor and Send.

    def navigate(self, index, expected):
        self.focus_button('Menu'); self.send(b'\r')
        self.wait_for('Automaton — Menu')
        self.send(b'\x1b[B' * index); self.settle(.2); self.send(b'\r')
        self.wait_for(expected)
        self.until(lambda: 'Automaton — Menu' not in self.text(), 'Navigation menu closes')


class Provider(http.server.BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        if args.master_routing and self.path == '/mcp':
            return self.server.hosted_master_scenario.handle_mcp(self)
        assert self.path == '/v1/chat/completions'
        request = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
        self.server.requests.append(request)
        if args.master_routing and self.server.hosted_master_scenario.stream_if_requested(self, request):
            return
        if args.calendar_controls and self.server.calendar_controls_scenario.stream_if_requested(self, request):
            return
        text = '## Terminal acceptance\n\nA **bold** result with `inline code` and Unicode α 😀.\n\n| Check | Result |\n| --- | --- |\n| PTY | Working |\n\n```csharp\nConsole.WriteLine("native terminal");\n```\n\n> A readable quotation.\n\nTerminal fixture complete.'
        if args.settings_edit:
            text += ' Request ' + str(len(self.server.requests)) + '.'
        if args.model_selection:
            text += ' Model request ' + str(len(self.server.requests)) + ' complete.'
        if args.terminal_paste:
            text += ' Paste request ' + str(len(self.server.requests)) + ' complete.'
        scripted = self.server.widget_scenario.reply(request) if args.widgets else None
        if scripted is None and args.goal_review:
            scripted = self.server.goal_review_scenario.reply(request)
        if scripted is None and args.calendar_controls:
            scripted = self.server.calendar_controls_scenario.reply(request)
        if scripted is None and args.master_routing:
            scripted = self.server.hosted_master_scenario.reply(request)
        if isinstance(scripted, str):
            text = scripted
        self.send_response(200)
        self.send_header('Content-Type', 'text/event-stream')
        self.send_header('Connection', 'close')
        self.end_headers()
        try:
            if isinstance(scripted, list):
                calls = [dict(index=index, **call) for index, call in enumerate(scripted)]
                event = {'choices': [{'delta': {'tool_calls': calls}, 'finish_reason': None}]}
                self.wfile.write(('data: ' + json.dumps(event, ensure_ascii=False) + '\n\n').encode('utf-8'))
                self.wfile.write(b'data: {"choices":[{"delta":{},"finish_reason":"tool_calls"}]}\n\ndata: [DONE]\n\n')
                self.wfile.flush()
                return
            for offset in range(0, len(text), 16):
                event = {'choices': [{'delta': {'content': text[offset:offset + 16]}, 'finish_reason': None}]}
                self.wfile.write(('data: ' + json.dumps(event, ensure_ascii=False) + '\n\n').encode('utf-8'))
                self.wfile.flush()
                time.sleep(.02)
            self.wfile.write(b'data: {"choices":[{"delta":{},"finish_reason":"stop"}]}\n\ndata: [DONE]\n\n')
            self.wfile.flush()
        except (BrokenPipeError, ConnectionResetError):
            pass


server = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Provider)
server.requests = []
if args.master_routing:
    sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
    from master_fixture import HostedMasterScenario
    server.hosted_master_scenario = HostedMasterScenario()
if args.calendar_controls:
    sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
    from calendar_controls_fixture import CalendarControlsScenario
    server.calendar_controls_scenario = CalendarControlsScenario()
if args.goal_review:
    sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
    from goal_review_fixture import GoalReviewScenario
    server.goal_review_scenario = GoalReviewScenario()
if args.widgets:
    sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
    from widget_fixture import WidgetScenario
    server.widget_scenario = WidgetScenario()
threading.Thread(target=server.serve_forever, daemon=True).start()


def run(*words):
    proc = subprocess.run(cli_command(words), cwd=workspace, env=env, text=True, capture_output=True, timeout=45)
    assert proc.returncode == 0, (words, proc.returncode, proc.stdout, proc.stderr)
    print('PREPARED ' + ' '.join(words[:2]), flush=True)
    return proc.stdout


summary = {'schemaVersion': 1, 'kernel': platform.release(), 'machine': platform.machine(),
           'decoderLocation': 'external loopback host' if args.decoder_url else 'same native Linux process',
           'peerBrowser': args.peer_browser, 'peerReconnect': args.peer_reconnect, 'questions': args.questions, 'questionRepeats': args.question_repeats,
           'settingsEdit': args.settings_edit, 'widgets': args.widgets, 'workspaceActions': args.workspace_actions, 'modelSelection': args.model_selection, 'goalActions': args.goal_actions,
           'calendarActions': args.calendar_actions, 'searchActions': args.search_actions, 'goalReview': args.goal_review,
           'calendarControls': args.calendar_controls, 'masterRouting': args.master_routing, 'peerMemory': args.peer_memory, 'peerCreate': args.peer_create, 'attachmentsUi': args.attachments_ui,
           'terminalPaste': args.terminal_paste,
           'diagnosticLauncher': args.diagnostic_launcher, 'packageApphostAcceptance': not bool(args.diagnostic_launcher),
           'inputMode': 'bulk draft injection without focus warm-up' if args.bulk_input else 'paced keys with composer acknowledgement',
    'packageVersion': manifest['version'], 'packageSha256': args.sha256, 'fixtureRoot': str(root),
    'scope': 'Native Linux kernel and PTY; VT-decoded cells, synthetic loopback model and paired TLS relay/peer. No Windows/emulator visual or real peer certification.',
    'checks': checks, 'status': 'running'}
terminal = None
relay = None
try:
    terminal = Terminal(['devices', 'connect', 'fixture-peer', '--timeout', '1'])
    terminal.wait_for('requires a configured Slave relay')
    terminal.settle(1)
    terminal.capture('disabled-peer')
    check('real PTY passes terminal detection and refuses unconfigured relay', terminal.poll() == 2 and 'requires a terminal' not in terminal.text())
    terminal.close()
    terminal = None
    definition = root / 'providers.json'
    definition.write_text(json.dumps({'providers': {'fixture': {'type': 'openai-compatible',
        'baseUrl': f'http://127.0.0.1:{server.server_port}/v1', 'defaultModel': 'pty-model', 'apiKey': 'synthetic-fixture'}}}))
    run('config', 'import-providers', '--file', str(definition), '--provider', 'fixture')
    run('models', 'set', '--provider', 'fixture', '--model', 'pty-model')
    run('config', 'set', 'theme', 'Grape')
    terminal = Terminal(['chat'])
    terminal.wait_for('Model: fixture')
    terminal.settle(1)
    terminal.capture('initial-chat')
    check('real terminal starts configured chat without onboarding')
    backgrounds = {cell.bg for row in terminal.screen.buffer.values() for cell in row.values()}
    check('native Grape uses desktop plum canvas, panel and input backgrounds', {'140f1f', '1d1430', '120c1b'}.issubset(backgrounds))
    if not args.bulk_input:
        terminal.ready_composer()
    terminal.type_draft('Native terminal message α 😀')
    terminal.capture('composer-draft')
    terminal.send(b'\r')
    terminal.wait_for('Terminal fixture complete.', 60)
    terminal.settle(1)
    terminal.capture('streamed-chat')
    check('real composer submits to loopback provider and renders streamed reply', len(server.requests) == 1)
    check('UTF-8 user message survives real terminal input', any('Native terminal message α 😀' in str(m.get('content')) for m in server.requests[0]['messages']))
    check('native VT output retains Unicode model text', 'Unicode α 😀' in terminal.text())
    headers = {}
    for y, row in enumerate(terminal.screen.display):
        for role in ['System ·', 'You', 'Assistant']:
            x = row.find(' ' + role + ' ')
            if x >= 0:
                headers[role] = terminal.screen.buffer[y][x + 1].bg
    check('native user, assistant and system headers have distinct block colours', len(headers) == 3 and len(set(headers.values())) == 3)
    terminal.resize(90, 28)
    terminal.settle(2)
    terminal.wait_for('Terminal fixture complete.', 15)
    terminal.capture('narrow-chat')
    check('native resize keeps chat content', 'Terminal fixture complete.' in terminal.text())
    if args.terminal_paste:
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from terminal_paste_fixture import exercise_terminal_paste
        exercise_terminal_paste(terminal, server, check)
    terminal.focus_menu()
    terminal.capture('tab-focused-menu')
    terminal.send(b'\r')
    terminal.wait_for('Automaton — Menu')
    terminal.capture('navigation-menu')
    check('Tab and Enter open the native navigation menu')
    terminal.send(b'\x1b[B' * 7)
    terminal.settle(1)
    terminal.capture('settings-menu-selection')
    terminal.send(b'\r')
    terminal.wait_for('Theme')
    terminal.settle(1)
    terminal.capture('settings-page')
    check('arrow keys and Enter open the native settings page')
    check('UI navigation sends no additional model request', len(server.requests) == 1 + int(args.terminal_paste))
    if args.settings_edit:
        def prompt_row():
            with sqlite3.connect(profile / 'configcli.db') as database:
                return database.execute("SELECT Value FROM Settings WHERE Key='system_prompt_template'").fetchone()

        def reopen_settings():
            terminal.focus_menu(); terminal.send(b'\r'); terminal.wait_for('Automaton — Menu')
            terminal.send(b'\x1b[B' * 7); terminal.settle(.5); terminal.send(b'\r')
            terminal.wait_for('Theme'); terminal.settle(.5)

        def open_prompt():
            terminal.send(b'\x1b[C' * 4)
            terminal.wait_for('Assistant system instructions.'); terminal.settle(.5)
            terminal.send(b'\t'); terminal.settle(.5)

        def enter_prompt():
            terminal.send('Native instructions α 😀'); terminal.send(b'\r'); terminal.send('Use clear answers.')
            terminal.wait_for('Native instructions α 😀'); terminal.wait_for('Use clear answers.')

        def select_fixture_provider():
            terminal.send(b'\x1b[C' * 2)
            terminal.wait_for('LLM Providers'); terminal.settle(.5)
            terminal.send(b'\t'); terminal.settle(.5)
            for _ in range(12):
                rows = [(y, row.index('fixture *')) for y, row in enumerate(terminal.screen.display) if 'fixture *' in row]
                if len(rows) == 1:
                    y, x = rows[0]
                    if terminal.screen.buffer[y][x].bg == '7c3aed':
                        break
                terminal.send(b'\x1b[B'); terminal.settle(.3)
            else:
                raise AssertionError('The fixture provider was not reachable in Providers')
            terminal.send(b'\x1b[Z'); terminal.settle(.3)  # Back to the tab header.
            terminal.send(b'\x1b[C'); terminal.wait_for('Request parameters (JSON object):')

        prompt = 'Native instructions α 😀\nUse clear answers.'
        original_prompt = prompt_row()
        open_prompt(); enter_prompt(); terminal.capture('settings-prompt-draft')
        check('native multiline prompt accepts Unicode and Enter without saving', prompt_row() == original_prompt
            and len(server.requests) == 1)
        terminal.focus_button('Close'); terminal.send(b'\r')
        terminal.wait_for_absent('Assistant system instructions.')
        check('native settings Close discards the Unicode prompt draft', prompt_row() == original_prompt)
        reopen_settings(); open_prompt(); enter_prompt()
        terminal.focus_button('Save'); terminal.send(b'\r')
        terminal.wait_for_absent('Assistant system instructions.')
        check('native settings Save persists the complete Unicode multiline prompt', prompt_row() == (prompt,))
        terminal.type_draft('Native saved prompt probe'); terminal.send(b'\r')
        terminal.wait_for('Terminal fixture complete. Request 2.', 60)
        terminal.wait_for_absent('Turn running'); terminal.settle(.5)
        check('native saved instructions reach the next local model request', len(server.requests) == 2
            and any(m.get('role') == 'system' and prompt in str(m.get('content')) for m in server.requests[-1]['messages']))
        reopen_settings(); open_prompt()
        terminal.wait_for('Native instructions α 😀'); terminal.wait_for('Use clear answers.')
        terminal.resize(80, 24); terminal.settle(.5); terminal.capture('settings-prompt-reloaded')
        check('native saved prompt reloads and remains editable after resize', 'Use clear answers.' in terminal.text())
        terminal.focus_button('Close'); terminal.send(b'\r')
        terminal.wait_for_absent('Assistant system instructions.')
        reopen_settings(); select_fixture_provider(); terminal.settle(.5)
        terminal.send(b'\t' * 5); terminal.settle(.5)
        terminal.send(b'\x1b[H\x1b[3~\x1b[3~')  # The fixture's initial request parameters are {}.
        terminal.send('{'); terminal.send(b'\r'); terminal.send('  "native_marker": "α 😀"')
        terminal.send(b'\r'); terminal.send('}')
        terminal.wait_for('native_marker'); terminal.wait_for('α 😀'); terminal.capture('settings-provider-json')
        terminal.focus_button('Save'); terminal.send(b'\r')
        terminal.wait_for_absent('Request parameters (JSON object):')
        terminal.type_draft('Native saved parameters probe'); terminal.send(b'\r')
        terminal.wait_for('Terminal fixture complete. Request 3.', 60)
        terminal.wait_for_absent('Turn running'); terminal.settle(.5)
        check('native Unicode provider JSON survives Save and reaches the request', len(server.requests) == 3
            and server.requests[-1].get('native_marker') == 'α 😀' and prompt_row() == (prompt,))
    terminal.close()
    check('UI quit exits normally', terminal.status == 0)
    if args.terminal_paste:
        check('native bracketed paste mode is disabled on normal exit',
              terminal.raw.rfind(b'\x1b[?2004l') > terminal.raw.rfind(b'\x1b[?2004h'))
    terminal = None
    relay = PeerRelay(root)
    relay.configure(profile)
    env['AUTOMATON_CONNECTION_MODE'] = 'Slave'
    with sqlite3.connect(profile / 'configcli.db') as database:
        stored_identity = database.execute("SELECT Value FROM Config WHERE Key='device_identity'").fetchone()
        local_state = database.execute("SELECT State FROM ConversationState WHERE Id='desktop_default'").fetchone()
    local_requests = len(server.requests)
    terminal = Terminal(['devices', 'connect', relay.peer, '--chat', relay.state, '--timeout', '20'])
    terminal.wait_for('Native peer transcript ready.', 60)
    terminal.settle(1)
    terminal.capture('peer-chat-startup')
    check('native scoped startup opens the exact advertised peer transcript', 'Terminal fixture complete.' not in terminal.text())
    check('older native peer without choices shows its model ownership', 'peer-fixture-model (managed on peer)' in terminal.text()
        and 'No models configured' not in terminal.text())
    if not args.bulk_input:
        terminal.ready_composer()
    terminal.type_draft('Native selected peer message α 😀')
    terminal.send(b'\r')
    terminal.wait_for('Native peer turn complete α 😀.', 30)
    terminal.wait_for_absent('Turn running')
    terminal.capture('peer-chat-turn')
    check('native scoped chat sends a Unicode turn only to its selected peer', len(relay.turns) == 1 and relay.turns[0]['userMessage'] == 'Native selected peer message α 😀')
    terminal.type_draft('Native cancellation probe')
    terminal.send(b'\r')
    terminal.wait_for('Native peer waiting for cancellation.', 30)
    terminal.wait_for('Turn running')
    terminal.settle(1)
    busy_bytes = len(terminal.raw)
    terminal.settle(2)
    check('native busy animation avoids a full-screen redraw flood', len(terminal.raw) - busy_bytes < 128 * 1024)
    terminal.focus_button('Cancel')
    terminal.send(b'\r')
    terminal.wait_for_absent('Turn running')
    terminal.settle(1)
    cancelled_ids = {item['id'] for item in relay.messages if item['type'] == 'session_input'
        and item['body'].get('kind') == 'conversation_send_streaming' and item['body'].get('userMessage') == 'Native cancellation probe'}
    check('native Tab and Enter Cancel stops exactly the active remote turn', len(cancelled_ids) == 1 and sum(item['type'] == 'session_cancel'
        and item.get('body', {}).get('requestId') in cancelled_ids for item in relay.messages) == 1)
    terminal.capture('peer-chat-cancelled')
    terminal.type_draft('Native peer follow-up after cancellation')
    terminal.send(b'\r')
    terminal.wait_for('Native peer resumed after cancellation.', 30)
    terminal.wait_for_absent('Turn running')
    terminal.settle(1)
    check('native remote conversation accepts a new turn after cancellation', len(relay.turns) == 3
        and relay.turns[-1]['userMessage'] == 'Native peer follow-up after cancellation')
    terminal.close()
    check('native scoped chat quits normally', terminal.status == 0)
    turn_ids = {item['id'] for item in relay.messages if item['type'] == 'session_input' and item['body'].get('kind') == 'conversation_send_streaming'} - cancelled_ids
    check('completed native peer turn is not cancelled when quitting', len(turn_ids) == 2 and not any(item['type'] == 'session_cancel'
        and item.get('body', {}).get('requestId') in turn_ids for item in relay.messages))
    terminal = None
    with sqlite3.connect(profile / 'configcli.db') as database:
        check('scoped native client preserves the stored device identity', stored_identity is not None and stored_identity == database.execute("SELECT Value FROM Config WHERE Key='device_identity'").fetchone())
        check('native peer turn never overwrites local saved history', local_state is not None and local_state == database.execute("SELECT State FROM ConversationState WHERE Id='desktop_default'").fetchone())
    check('scoped native startup and chat never call the local model', len(server.requests) == local_requests)
    check('native relay receives a paired ephemeral non-serving identity', len(relay.connections) == 1 and relay.connections[0]['authenticated']
        and relay.connections[0]['client'].startswith('cli-client-') and relay.connections[0]['hello']['capabilities'] == ['topology'])
    check('scoped native transport refuses hosting and unrelated peer traffic', not relay.failures)
    if args.peer_browser:
        browser_requests = len(server.requests)
        browser_turns = len(relay.turns)
        browser_message_start = len(relay.messages)
        terminal = Terminal(['devices', 'connect', relay.peer, '--timeout', '20'])
        terminal.wait_for('Choose a peer chat', 60)
        terminal.wait_for('Selected peer')
        terminal.settle(1)
        terminal.capture('peer-browser-startup')
        check('bare native peer startup waits for tree selection without fetching a conversation',
            len(relay.turns) == browser_turns and 'Native peer transcript ready.' not in terminal.text()
            and not any(item['type'] == 'session_input' and item['body'].get('kind') == 'conversation_get' for item in relay.messages[browser_message_start:]))
        terminal.open_filtered_chat('beta', 'Peer beta')
        terminal.wait_for('Secondary peer transcript ready.', 30)
        terminal.wait_for('peer-secondary-model')
        check('native tree search and Enter open the secondary peer transcript', 'Native peer transcript ready.' not in terminal.text())
        terminal.capture('peer-browser-secondary')
        terminal.ready_composer()
        terminal.type_draft('Native secondary routing probe')
        terminal.send(b'\r')
        terminal.wait_for('Secondary peer turn complete.', 30)
        terminal.wait_for_absent('Turn running')
        check('native tree-opened chat sends to its own state and folder',
            relay.turns[-1]['stateId'] == relay.second_state and relay.turns[-1].get('fallbackWorkingDirectory') == '/peer/project/secondary')
        terminal.open_filtered_chat('alpha', 'Peer alpha')
        terminal.wait_for('Native peer transcript ready.', 30)
        terminal.wait_for('peer-fixture-model')
        check('native B to A switching restores A history and model', 'Secondary peer transcript ready.' not in terminal.text()
            and 'Secondary peer turn complete.' not in terminal.text())
        terminal.open_filtered_chat('beta', 'Peer beta')
        terminal.wait_for('Secondary peer turn complete.', 30)
        terminal.wait_for('peer-secondary-model')
        check('native A to B switching restores B saved reply and model', 'Native peer transcript ready.' not in terminal.text())
        terminal.filter_tree('')
        terminal.wait_for('Settings')
        check('native clearing tree search restores scoped peer destinations', terminal.tree_filter() == ''
              and 'Selected peer' in terminal.text() and 'Settings' in terminal.text()
              and 'Peer-only chats' in terminal.text() and 'Inbox' not in terminal.text())
        terminal.capture('peer-browser-restored')
        terminal.close()
        check('native bare peer browser quits normally', terminal.status == 0)
        terminal = None
        check('native tree switching never calls the local model or unselected peers', len(server.requests) == browser_requests and not relay.failures
            and len(relay.turns) == browser_turns + 1)
    if args.peer_reconnect:
        reconnect_requests = len(server.requests)
        reconnect_turns = len(relay.turns)
        reconnect_connections = len(relay.connections)
        terminal = Terminal(['devices', 'connect', relay.peer, '--chat', relay.second_state, '--timeout', '20'])
        terminal.wait_for('Secondary peer transcript ready.', 60)
        terminal.wait_for('peer-secondary-model')
        terminal.settle(1)
        reconnect_client = relay.connections[-1]['client']
        terminal.type_draft('Native disconnect probe')
        terminal.send(b'\r')
        terminal.wait_for('disconnected', 60)
        terminal.wait_for_absent('Turn running')
        terminal.settle(.5)
        visible = ' '.join(terminal.text().split())
        check('native interrupted turn reports unknown outcome and refuses replay', 'unknown outcome' in visible and 'not replayed' in visible)
        terminal.capture('peer-reconnect-error')
        until = time.monotonic() + 60
        while not any(item['authenticated'] and item['client'] == reconnect_client for item in relay.connections[reconnect_connections + 1:]):
            terminal.read()
            if terminal.poll() is not None or time.monotonic() >= until:
                raise AssertionError('Native selected-peer client did not authenticate again after transport loss')
        check('native reconnect reuses its ephemeral scoped identity', reconnect_client.startswith('cli-client-'))
        terminal.settle(1)
        check('native reconnect does not replay the interrupted input or call a local model',
            len(relay.turns) == reconnect_turns + 1 and len(relay.injected_disconnects) == 1 and len(server.requests) == reconnect_requests)
        terminal.type_draft('Native follow-up after reconnect')
        terminal.send(b'\r')
        terminal.wait_for('Native peer resumed after reconnect.', 30)
        terminal.wait_for_absent('Turn running')
        terminal.wait_for('peer-secondary-model')
        terminal.settle(.5)
        check('native new turn after reconnect keeps the exact peer chat and folder',
            len(relay.turns) == reconnect_turns + 2 and relay.turns[-1]['stateId'] == relay.second_state
            and relay.turns[-1].get('fallbackWorkingDirectory') == '/peer/project/secondary'
            and 'Native peer transcript ready.' not in terminal.text())
        terminal.capture('peer-reconnect-resumed')
        terminal.close()
        check('native recovered peer chat quits normally without hosting or local fallback',
            terminal.status == 0 and not relay.failures and len(server.requests) == reconnect_requests)
        terminal = None
        with sqlite3.connect(profile / 'configcli.db') as database:
            check('native reconnect preserves stored identity and local saved history',
                stored_identity == database.execute("SELECT Value FROM Config WHERE Key='device_identity'").fetchone()
                and local_state == database.execute("SELECT State FROM ConversationState WHERE Id='desktop_default'").fetchone())
    if args.questions:
        question_requests = len(server.requests)
        question_turns = len(relay.turns)
        terminal = Terminal(['devices', 'connect', relay.peer, '--chat', relay.second_state, '--timeout', '20'])
        terminal.wait_for('Secondary peer transcript ready.', 60)
        terminal.settle(1)
        terminal.type_draft('Native single-choice question')
        terminal.send(b'\r')
        terminal.wait_for('Native choose one target')
        terminal.settle(.5)
        terminal.capture('question-single')
        title_row = next(y for y, row in enumerate(terminal.screen.display) if ' Question ' in row)
        corner = terminal.screen.display[title_row].index('┌', 1)
        check('native question dialog has a distinct desktop Grape surface', terminal.screen.buffer[title_row][corner].bg == '221736')
        terminal.focus_question_choice('Linux', radio=True)
        terminal.send(b'\x1b[B'); terminal.settle(.2); terminal.send(b'\r'); terminal.settle(.5)
        check('native radio choice accepts arrows and Enter without submitting', not relay.question_answers and 'Cancel question' in terminal.text())
        terminal.focus_button('Submit'); terminal.send(b'\r')
        terminal.wait_for('Native single-choice answer complete.')
        terminal.wait_for_absent('Turn running')
        check('native single-choice answer returns its exact selected label', relay.question_answers[-1]['selectedOptions'] == ['Windows'])
        terminal.type_draft('Native multiple-choice question'); terminal.send(b'\r')
        terminal.wait_for('Native choose multiple targets'); terminal.settle(.5)
        terminal.toggle_question_choice('Linux')
        terminal.toggle_question_choice('Windows')
        check('native checkboxes toggle with Enter before explicit Submit', len(relay.question_answers) == 1 and 'Cancel question' in terminal.text())
        terminal.capture('question-multiple-selected')
        terminal.focus_button('Submit'); terminal.send(b'\r')
        terminal.wait_for('Native multiple-choice answer complete.')
        terminal.wait_for_absent('Turn running')
        check('native multiple-choice answer preserves both selected labels', relay.question_answers[-1]['selectedOptions'] == ['Linux', 'Windows'])
        for repeat in range(1, args.question_repeats):
            terminal.type_draft('Native multiple-choice question'); terminal.send(b'\r')
            terminal.wait_for('Native choose multiple targets'); terminal.settle(.5)
            terminal.toggle_question_choice('Linux'); terminal.toggle_question_choice('Windows')
            terminal.capture('question-multiple-repeat-' + str(repeat + 1))
            terminal.focus_button('Submit'); terminal.send(b'\r')
            terminal.until(lambda: len(relay.question_answers) == repeat + 2, 'Repeated multiple-choice answer arrives')
            terminal.wait_for_absent('Turn running')
            check('native repeated multiple-choice answer ' + str(repeat + 1) + ' preserves both choices', relay.question_answers[-1]['selectedOptions'] == ['Linux', 'Windows'])
        terminal.type_draft('Native free-text question'); terminal.send(b'\r')
        terminal.wait_for('Native enter a text answer'); terminal.settle(.5)
        terminal.send('Native answer α 😀'); terminal.wait_for('Native answer α 😀')
        terminal.capture('question-free-text-unicode')
        terminal.send(b'\r'); terminal.wait_for('Native text answer complete.')
        terminal.wait_for_absent('Turn running')
        check('native free-text question accepts Unicode and Enter', relay.question_answers[-1]['answer'] == 'Native answer α 😀')
        terminal.type_draft('Native cancel-question probe'); terminal.send(b'\r')
        terminal.wait_for('Native choose one target'); terminal.settle(.5)
        terminal.focus_button('Cancel question'); terminal.send(b'\r')
        terminal.wait_for_absent('Cancel question'); terminal.wait_for_absent('Turn running')
        cancelled = {item['id'] for item in relay.messages if item['type'] == 'session_input'
            and item['body'].get('userMessage') == 'Native cancel-question probe'}
        check('native Cancel question dismisses the modal and stops exactly its turn', len(cancelled) == 1
            and relay.question_cancellations == list(cancelled) and len(relay.question_answers) == args.question_repeats + 2)
        terminal.type_draft('Native question flow follow-up'); terminal.send(b'\r')
        terminal.wait_for('Native question flow resumed.'); terminal.wait_for_absent('Turn running')
        check('native question completion and cancellation return focus to a usable composer', len(relay.turns) == question_turns + args.question_repeats + 4
            and relay.turns[-1]['stateId'] == relay.second_state and len(server.requests) == question_requests)
        terminal.close()
        check('native question flow exits normally without serving other peers', terminal.status == 0 and not relay.failures)
        terminal = None
    if args.theme_palette:
        palette_path = pathlib.Path(args.theme_palette).resolve()
        summary['themePaletteSha256'] = hashlib.sha256(palette_path.read_bytes()).hexdigest()
        xkey = '{http://schemas.microsoft.com/winfx/2006/xaml}Key'
        palettes = {}
        for element in ET.parse(palette_path).iter():
            if element.tag.rsplit('}', 1)[-1] != 'ResourceDictionary':
                continue
            values = {child.attrib[xkey]: child.text.strip() for child in element
                if child.tag.rsplit('}', 1)[-1] == 'Color' and xkey in child.attrib}
            if 'BackgroundPrimary' in values:
                name = element.attrib[xkey].removeprefix('{x:Static ui:ThemeColors.').removesuffix('}')
                palettes[name] = values
        names = ['Default', 'Dark', 'Grape', 'Forest', 'Ocean', 'Ember', 'Slate', 'Midnight', 'Light', 'Sunshine', 'Rose', 'Mint', 'Sakura']
        env['AUTOMATON_CONNECTION_MODE'] = 'None'
        theme_requests = len(server.requests)
        theme_connections = len(relay.connections)
        for name in names:
            expected = palettes['Dark' if name == 'Default' else name]
            run('config', 'set', 'theme', name)
            terminal = Terminal(['chat'])
            terminal.wait_for('Model: fixture')
            terminal.settle(1)
            terminal.capture('theme-' + name.lower())
            backgrounds = {cell.bg for row in terminal.screen.buffer.values() for cell in row.values()}
            required = {expected[token].lstrip('#').lower() for token in
                ['BackgroundPrimary', 'BackgroundSecondary', 'BackgroundInput', 'BackgroundDialog']}
            check('native ' + name + ' uses its desktop canvas, panel, input and dialog colours', required.issubset(backgrounds))
            terminal.close()
            check('native ' + name + ' exits normally', terminal.status == 0)
            terminal = None
        check('all-theme native startup causes no model requests or peer connections', len(server.requests) == theme_requests and len(relay.connections) == theme_connections)
    if args.widgets:
        env['AUTOMATON_CONNECTION_MODE'] = 'None'
        run('config', 'set', 'theme', 'Grape')
        from widget_fixture import exercise_widgets
        terminal = Terminal(['chat'])
        exercise_widgets(terminal, server, check)
        terminal = None
    if args.workspace_actions:
        # The peer fixture owns catalogue rows in the original profile. Give
        # action mutations a separate, empty catalogue and a local-only host.
        action_profile = root / 'workspace-action-profile'
        env['AUTOMATON_CLI_HOME'] = str(action_profile)
        env['AUTOMATON_CONNECTION_MODE'] = 'None'
        run('config', 'import-providers', '--file', str(definition), '--provider', 'fixture')
        run('models', 'set', '--provider', 'fixture', '--model', 'pty-model')
        run('config', 'set', 'theme', 'Grape')
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from workspace_fixture import exercise_workspace
        terminal = Terminal(['chat'])
        exercise_workspace(terminal, server, check, action_profile, workspace)
        terminal = None
    if args.model_selection:
        env['AUTOMATON_CONNECTION_MODE'] = 'None'
        run('config', 'set', 'theme', 'Grape')
        definitions = json.loads(definition.read_text(encoding='utf-8'))
        definitions['providers']['zfixture'] = dict(definitions['providers']['fixture'], defaultModel='alternate-model')
        definition.write_text(json.dumps(definitions), encoding='utf-8')
        run('config', 'import-providers', '--file', str(definition), '--provider', 'zfixture')
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from model_fixture import exercise_models
        exercise_models(lambda: Terminal(['chat']), server, check, pathlib.Path(env['AUTOMATON_CLI_HOME']), 'pty-model')
    if args.goal_actions:
        goal_profile = root / 'goal-action-profile'
        env['AUTOMATON_CLI_HOME'] = str(goal_profile)
        env['AUTOMATON_CONNECTION_MODE'] = 'None'
        run('config', 'import-providers', '--file', str(definition), '--provider', 'fixture')
        run('models', 'set', '--provider', 'fixture', '--model', 'pty-model')
        run('config', 'set', 'theme', 'Grape')
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from goal_fixture import exercise_goals
        terminal = Terminal(['chat'])
        exercise_goals(terminal, server, check, goal_profile, workspace)
        terminal = None
    if args.calendar_actions:
        calendar_profile = root / 'calendar-action-profile'
        env['AUTOMATON_CLI_HOME'] = str(calendar_profile)
        env['AUTOMATON_CONNECTION_MODE'] = 'None'
        sources = json.loads(definition.read_text(encoding='utf-8'))
        calendar_definition = root / 'calendar-providers.json'
        calendar_definition.write_text(json.dumps({'providers': {
            'fixture': dict(sources['providers']['fixture']),
            'calendar-source': dict(sources['providers']['fixture'])}}), encoding='utf-8')
        run('config', 'import-providers', '--file', str(calendar_definition), '--provider', 'fixture', '--provider', 'calendar-source')
        run('models', 'set', '--provider', 'fixture', '--model', 'pty-model')
        run('config', 'set', 'theme', 'Grape')
        run('config', 'set', 'llm.provider', 'fixture')
        run('config', 'set', 'llm.model', 'calendar-fallback-model')
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from calendar_fixture import exercise_calendar
        terminal = Terminal(['chat'])
        exercise_calendar(terminal, server, check, calendar_profile, workspace, 'pty-model')
        terminal = None
    if args.search_actions:
        search_profile = root / 'search-action-profile'
        env['AUTOMATON_CLI_HOME'] = str(search_profile)
        env['AUTOMATON_CONNECTION_MODE'] = 'None'
        run('config', 'import-providers', '--file', str(definition), '--provider', 'fixture')
        run('models', 'set', '--provider', 'fixture', '--model', 'pty-model')
        run('config', 'set', 'theme', 'Grape')
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from search_fixture import exercise_search
        terminal = Terminal(['chat'])
        exercise_search(terminal, server, check, search_profile, workspace, 'Terminal fixture complete.')
        terminal = None
    if args.goal_review:
        review_profile = root / 'goal-review-profile'
        env['AUTOMATON_CLI_HOME'] = str(review_profile)
        env['AUTOMATON_CONNECTION_MODE'] = 'None'
        run('config', 'import-providers', '--file', str(definition), '--provider', 'fixture')
        run('models', 'set', '--provider', 'fixture', '--model', 'pty-model')
        run('config', 'set', 'theme', 'Grape')
        from goal_review_fixture import exercise_goal_review
        terminal = Terminal(['chat'])
        exercise_goal_review(terminal, server, check, review_profile, workspace)
        terminal = None
    if args.calendar_controls:
        controls_profile = root / 'calendar-controls-profile'
        env['AUTOMATON_CLI_HOME'] = str(controls_profile)
        env['AUTOMATON_CONNECTION_MODE'] = 'None'
        run('config', 'import-providers', '--file', str(definition), '--provider', 'fixture')
        run('models', 'set', '--provider', 'fixture', '--model', 'pty-model')
        run('config', 'set', 'theme', 'Grape')
        from calendar_controls_fixture import exercise_calendar_controls
        terminal = Terminal(['chat'])
        exercise_calendar_controls(terminal, server, check, controls_profile, workspace, 'Terminal fixture complete.')
        terminal = None
    if args.attachments_ui:
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from attachment_ui_fixture import exercise_attachment_ui
        env['AUTOMATON_CLI_HOME'] = str(profile)
        env['AUTOMATON_CONNECTION_MODE'] = 'None'
        terminal = Terminal(['chat'])
        exercise_attachment_ui(terminal, server, check, workspace, 'Terminal fixture complete.')
        terminal.close(); check('native attachment UI exits normally', terminal.status == 0)
        terminal = None
    if args.peer_memory or args.peer_create:
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from peer_memory_fixture import exercise_peer_memory
        from peer_creation_fixture import exercise_peer_creation, exercise_pending_creation_quit
        memory_profile = root / 'peer-memory-profile'
        env['AUTOMATON_CLI_HOME'] = str(memory_profile)
        env['AUTOMATON_CONNECTION_MODE'] = 'None'
        run('config', 'import-providers', '--file', str(definition), '--provider', 'fixture')
        run('models', 'set', '--provider', 'fixture', '--model', 'pty-model')
        run('config', 'set', 'theme', 'Grape')
        relay.close()
        memory_root = root / 'peer-memory-relay'; memory_root.mkdir()
        relay = PeerRelay(memory_root, memory_pages=args.peer_memory, chat_creation=args.peer_create); relay.configure(memory_profile)
        env['AUTOMATON_CONNECTION_MODE'] = 'Slave'
        terminal = Terminal(['devices', 'connect', relay.peer, '--chat', relay.state, '--timeout', '20'])
        if args.peer_create:
            exercise_peer_creation(terminal, server, relay, check, results)
            relay.allowed_creations += 1; relay.hold_created_fetches = True
            terminal = Terminal(['devices', 'connect', relay.peer, '--chat', relay.state, '--timeout', '20'])
            exercise_pending_creation_quit(terminal, server, relay, check, results)
        else:
            exercise_peer_memory(terminal, server, relay, check)
            (results / 'peer-memory-requests.json').write_text(json.dumps(relay.memory.requests, indent=2, ensure_ascii=False), encoding='utf-8')
        terminal = None
    if args.master_routing:
        from master_fixture import configure_master, exercise_master
        # Keep hosting separate from earlier page fixtures, including their
        # permission overrides and connection environment.
        master_profile = root / 'master-profile'
        env['AUTOMATON_CLI_HOME'] = str(master_profile)
        env['AUTOMATON_CONNECTION_MODE'] = 'None'
        run('config', 'import-providers', '--file', str(definition), '--provider', 'fixture')
        run('models', 'set', '--provider', 'fixture', '--model', 'pty-model')
        run('config', 'set', 'theme', 'Grape')
        hosted_folder = workspace / 'Hosted master project α 😀'
        hosted_folder.mkdir()
        (hosted_folder / 'keep.txt').write_text('Hosted RPC preserves this project.', encoding='utf-8')
        def hosted_command(*words):
            return json.loads(run(*words, '--format', 'json'))['data']
        def try_hosted_policy(value):
            proc = subprocess.run(cli_command(['config', 'set', 'permissionOverride', value, '--format', 'json']),
                                  cwd=workspace, env=env, capture_output=True, timeout=45)
            return proc.returncode, (proc.stdout + proc.stderr).decode(errors='replace')
        hosted_project = hosted_command('project', 'add', str(hosted_folder), '--name', 'Hosted master project')
        hosted_chat = hosted_command('chat', 'create', '--project', hosted_project['id'], '--name', 'Hosted RPC chat')
        mcp_definition = root / 'hosted-mcp.json'
        mcp_definition.write_text(json.dumps({'name': 'hosted', 'transport': 'http',
                                  'url': f'http://127.0.0.1:{server.server_port}/mcp', 'enabled': True, 'toolTimeoutSeconds': 5}), encoding='utf-8')
        hosted_command('mcp', 'set', '--file', str(mcp_definition))
        hosted_command('config', 'set', 'permissionOverride', 'all')
        port, key = configure_master(master_profile)
        env.pop('AUTOMATON_CONNECTION_MODE', None)
        terminal = Terminal(['chat', '--mcp', 'hosted'])
        exercise_master(terminal, server, check, master_profile, port, key,
                        {'state': hosted_chat['stateId'], 'project': hosted_project['id'], 'folder': str(hosted_folder),
                         'model': 'pty-model', 'try_policy': try_hosted_policy})
        terminal = None
    summary['status'] = 'passed'
except BaseException as error:
    summary.update(status='failed', error=type(error).__name__ + ': ' + str(error))
    if terminal is not None and not terminal._closed:
        terminal.capture('failure')
    raise
finally:
    cleanup_errors = []
    if terminal is not None:
        try:
            terminal.close()
        except BaseException as error:
            cleanup_errors.append(type(error).__name__ + ': ' + str(error))
    if relay is not None:
        try:
            relay.close()
        except BaseException as error:
            cleanup_errors.append(type(error).__name__ + ': ' + str(error))
        if relay.memory is not None:
            (results / 'peer-memory-requests.json').write_text(json.dumps(relay.memory.requests, indent=2, ensure_ascii=False), encoding='utf-8')
            (results / 'peer-memory-relay.json').write_text(json.dumps({'failures': relay.failures, 'turns': len(relay.turns)}, indent=2), encoding='utf-8')
        (results / 'peer-relay.json').write_text(json.dumps({'connections': relay.connections, 'failures': relay.failures,
            'turns': len(relay.turns), 'injectedDisconnects': relay.injected_disconnects,
            'questionAnswers': relay.question_answers, 'questionCancellations': relay.question_cancellations,
            'messages': [{'id': item['id'], 'type': item['type'], 'source': item.get('sourceDeviceId'),
                'target': item.get('targetDeviceId'), 'kind': item.get('body', {}).get('kind'),
                'requestId': item.get('body', {}).get('requestId'),
                'state': item.get('body', {}).get('stateId')} for item in relay.messages]}, indent=2), encoding='utf-8')
    try:
        server.shutdown()
    except BaseException as error:
        cleanup_errors.append(type(error).__name__ + ': ' + str(error))
    if args.terminal_paste or args.settings_edit or args.widgets or args.model_selection or args.calendar_actions or args.search_actions or args.goal_review or args.calendar_controls or args.master_routing or args.attachments_ui:
        (results / 'provider-requests.json').write_text(json.dumps(server.requests, indent=2, ensure_ascii=False), encoding='utf-8')
    if args.master_routing:
        (results / 'hosted-mcp-requests.json').write_text(json.dumps(server.hosted_master_scenario.mcp_requests, indent=2, ensure_ascii=False), encoding='utf-8')
    if args.calendar_controls:
        (results / 'calendar-controls-readback.json').write_text(json.dumps(server.calendar_controls_scenario.readback, indent=2, ensure_ascii=False), encoding='utf-8')
    if cleanup_errors:
        summary['cleanupErrors'] = cleanup_errors
        summary['status'] = 'failed'
    summary['elapsedSeconds'] = round(time.monotonic() - started, 3)
    (results / 'terminal-smoke.json').write_text(json.dumps(summary, indent=2, ensure_ascii=False), encoding='utf-8')
    if cleanup_errors and sys.exc_info()[0] is None:
        raise RuntimeError('Native acceptance cleanup failed; see terminal-smoke.json')
