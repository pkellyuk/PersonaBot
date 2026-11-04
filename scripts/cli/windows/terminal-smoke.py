#!/usr/bin/env python3
"""Native Windows package/ConPTY acceptance; isolated mock provider and profile.

VT cell assertions are not physical Windows Terminal/clipboard visual acceptance.
Uses explicit hash-pinned test wheels without installing Python packages.
"""
import argparse
import hashlib
import http.server
import json
import os
import pathlib
import platform
import queue
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import zipfile
import xml.etree.ElementTree as ET

from conpty import ConPty

parser = argparse.ArgumentParser()
parser.add_argument('--archive', required=True)
parser.add_argument('--sha256', required=True)
parser.add_argument('--wheels', required=True)
parser.add_argument('--results', required=True)
parser.add_argument('--theme-palette', help='Desktop palette resource: verify every named theme through ConPTY')
parser.add_argument('--pages', action='store_true', help='Traverse workspace pages and their Actions dialogs using Tab/arrows/Enter')
parser.add_argument('--pointer-actions', action='store_true', help='Exercise SGR mouse input, modal ownership and visible controls through ConPTY')
parser.add_argument('--composer-editing', action='store_true', help='Exercise native multiline drafts, select-all replacement and exact explicit submission')
parser.add_argument('--terminal-paste', action='store_true', help='Exercise emulator-style multiline paste according to the app advertised bracketed mode')
parser.add_argument('--widgets', action='store_true', help='Create/edit/update/query/remove runtime widgets through real loopback tool calls')
parser.add_argument('--workspace-actions', action='store_true', help='Exercise visible project/chat management menus against a disposable workspace')
parser.add_argument('--model-selection', action='store_true', help='Select/cancel/restart local chat models and verify actual request routing and default preservation')
parser.add_argument('--master-routing', action='store_true', help='Pair two synthetic peers with the real CLI master and check exact relay/cancel/error routing')
parser.add_argument('--peer-memory', action='store_true', help='Exercise bounded peer search/history, exact resume and malformed/legacy refusal')
parser.add_argument('--peer-create', action='store_true', help='Create/cancel a chat through the selected synthetic peer project and open its confirmed result')
parser.add_argument('--attachments-ui', action='store_true', help='Exercise Files dialog validation/add/remove/clear and actual send-time file contents')
parser.add_argument('--goal-actions', action='store_true', help='Exercise visible goal/task/proof/journal/completion actions in a disposable project')
parser.add_argument('--calendar-actions', action='store_true', help='Exercise schedule editing/run delivery and inbox actions against a loopback model')
parser.add_argument('--search-actions', action='store_true', help='Exercise saved search filters, history paging and exact chat resume')
parser.add_argument('--goal-review', action='store_true', help='Exercise model goal handoff and human return/accept review menus')
parser.add_argument('--calendar-controls', action='store_true', help='Exercise recurrence completion, periodic observation and active Run stop')
parser.add_argument('--diagnostic-launcher', help='Private wrapper; disables package-apphost acceptance designation')
args = parser.parse_args()
if args.peer_memory and args.peer_create:
    parser.error('Run peer memory and creation as separate isolated phases')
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

results = pathlib.Path(args.results).resolve()
results.mkdir(parents=True, exist_ok=False)
archive = pathlib.Path(args.archive).resolve()
assert hashlib.sha256(archive.read_bytes()).hexdigest() == args.sha256.lower(), 'Archive checksum mismatch'
checks = []
summary = {'status': 'running', 'checks': checks, 'packageSha256': args.sha256, 'windows': platform.version(),
           'transport': 'native Windows ConPTY', 'packageApphostAcceptance': not bool(args.diagnostic_launcher),
           'diagnosticLauncher': args.diagnostic_launcher, 'pages': args.pages, 'pointerActions': args.pointer_actions, 'widgets': args.widgets, 'workspaceActions': args.workspace_actions, 'modelSelection': args.model_selection, 'masterRouting': args.master_routing, 'goalActions': args.goal_actions,
           'calendarActions': args.calendar_actions, 'searchActions': args.search_actions, 'goalReview': args.goal_review,
           'calendarControls': args.calendar_controls, 'peerMemory': args.peer_memory, 'peerCreate': args.peer_create, 'attachmentsUi': args.attachments_ui, 'composerEditing': args.composer_editing, 'terminalPaste': args.terminal_paste,
           'scope': 'Isolated local profile and loopback synthetic provider; no real model/peer, physical terminal, clipboard or SSH certification.'}


def check(name, value=True):
    assert value, name
    checks.append(name)
    print('PASS ' + name, flush=True)


class Provider(http.server.BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        if args.master_routing and self.path == '/mcp':
            self.server.hosted_master_scenario.handle_mcp(self)
            return
        assert self.path == '/v1/chat/completions'
        size = int(self.headers['Content-Length'])
        assert 0 < size <= 1024 * 1024
        request = json.loads(self.rfile.read(size))
        self.server.requests.append(request)
        if args.master_routing and self.server.hosted_master_scenario.stream_if_requested(self, request):
            return
        if args.calendar_controls and self.server.calendar_controls_scenario.stream_if_requested(self, request):
            return
        text = '## Windows acceptance\n\n**Formatted** `code` with Unicode α 😀.\n\nWindows fixture complete.'
        if args.model_selection:
            text += ' Model request ' + str(len(self.server.requests)) + ' complete.'
        if args.composer_editing:
            text += ' Composer request ' + str(len(self.server.requests)) + ' complete.'
        if args.terminal_paste:
            text += ' Paste request ' + str(len(self.server.requests)) + ' complete.'
        scripted = self.server.widget_scenario.reply(request) if args.widgets else None
        if scripted is None and args.master_routing:
            scripted = self.server.hosted_master_scenario.reply(request)
        if scripted is None and args.goal_review:
            scripted = self.server.goal_review_scenario.reply(request)
        if scripted is None and args.calendar_controls:
            scripted = self.server.calendar_controls_scenario.reply(request)
        if isinstance(scripted, str):
            text = scripted
        self.send_response(200)
        self.send_header('Content-Type', 'text/event-stream')
        self.send_header('Connection', 'close')
        self.end_headers()
        if isinstance(scripted, list):
            calls = [dict(call, index=index) for index, call in enumerate(scripted)]
            event = {'choices': [{'delta': {'role': 'assistant', 'tool_calls': calls}, 'finish_reason': None}]}
            self.wfile.write(('data: ' + json.dumps(event) + '\n\n').encode())
            self.wfile.write(b'data: {"choices":[{"delta":{},"finish_reason":"tool_calls"}]}\n\ndata: [DONE]\n\n')
            self.wfile.flush()
            return
        for start in range(0, len(text), 12):
            event = {'choices': [{'delta': {'content': text[start:start + 12]}, 'finish_reason': None}]}
            self.wfile.write(('data: ' + json.dumps(event) + '\n\n').encode())
            self.wfile.flush()
            time.sleep(.02)
        self.wfile.write(b'data: {"choices":[{"delta":{},"finish_reason":"stop"}]}\n\ndata: [DONE]\n\n')
        self.wfile.flush()


class Terminal:
    def __init__(self, command, cwd, env):
        self.transport = ConPty(command, cwd, env)
        self.raw = bytearray()
        terminal = self

        class Screen(CellDisplay, pyte.Screen):
            def write_process_input(self, data):
                terminal.send(data)

        self.screen = Screen(120, 36)
        self.stream = pyte.ByteStream(self.screen)

    def send(self, data):
        self.transport.send(data.encode('utf-8') if isinstance(data, str) else data)

    def read(self, timeout=.05):
        if self.transport.error:
            raise self.transport.error
        try:
            data = self.transport.output_queue.get(timeout=timeout)
            if data:
                self.raw.extend(data)
                self.stream.feed(data)
        except queue.Empty:
            pass

    def settle(self, seconds=.3):
        end = time.monotonic() + seconds
        while time.monotonic() < end or not self.transport.output_queue.empty():
            self.read()
            if time.monotonic() > end + 10:
                raise TimeoutError('ConPTY redraw did not settle')

    def text(self):
        return '\n'.join(self.screen.display)

    def until(self, predicate, label, seconds=30):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            self.read()
            if predicate():
                self.settle(.1)
                return
            if self.transport.poll() is not None:
                raise AssertionError('CLI exited before ' + label)
        raise TimeoutError(label)

    def wait_for(self, text):
        self.until(lambda: text in self.text(), text)

    def capture(self, name):
        (results / (name + '.vt')).write_bytes(self.raw)
        (results / (name + '.txt')).write_text(self.text(), encoding='utf-8')
        (results / (name + '.json')).write_text(json.dumps({
            'columns': self.screen.columns, 'rows': self.screen.lines,
            'cursor': {'x': self.screen.cursor.x, 'y': self.screen.cursor.y, 'hidden': self.screen.cursor.hidden},
            'cells': [[{'text': self.screen.buffer[y][x].data, 'bg': self.screen.buffer[y][x].bg,
                       'fg': self.screen.buffer[y][x].fg} for x in range(self.screen.columns)] for y in range(self.screen.lines)]
        }, ensure_ascii=False), encoding='utf-8')

    def focus_search(self):
        row = next(y for y, text in enumerate(self.screen.display) if 'Find:' in text)
        left = self.screen.display[row].index('Find:') + 5
        right = self.screen.display[row].index('│', left)
        for _ in range(40):
            self.settle()
            # The explicit label indicator follows focus; the input fill does not.
            if all(self.screen.buffer[row][x].bg == '7c3aed' for x in range(left - 5, left)):
                return
            self.send(b'\t')
        raise AssertionError('Search not reachable using Tab')

    def search(self):
        row = next(text for text in self.screen.display if 'Find:' in text)
        left = row.index('Find:') + 5
        return row[left:row.index('│', left)].strip()

    def focus_button(self, label):
        pattern = re.compile(r'\[\s*[<◦]?\s*' + re.escape(label) + r'\s*[>◦]?\s*\]')
        matches = [(y, match.start() + match.group().index(label)) for y, row in enumerate(self.screen.display)
                   for match in pattern.finditer(row)]
        assert len(matches) == 1, 'Expected one visible ' + label + ' button'
        y, x = matches[0]
        for _ in range(40):
            self.settle(.15)
            if self.screen.buffer[y][x].bg == '7c3aed':
                return
            self.send(b'\t')
        raise AssertionError(label + ' button not reachable using Tab')

    def navigate(self, index, expected):
        self.focus_button('Menu')
        self.send(b'\r')
        self.wait_for('Automaton — Menu')
        self.send(b'\x1b[B' * index)
        self.settle(.2)
        self.send(b'\r')
        self.wait_for(expected)
        self.until(lambda: 'Automaton — Menu' not in self.text(), 'Navigation menu closes')

    def ready_composer(self):
        self.focus_button('Send')
        self.send(b'\x1b[Z')
        self.settle()
        if any(re.search(r'\[\s*Files(?: \(\d+\))?\s*\]', row) for row in self.screen.display):
            self.send(b'\x1b[Z'); self.settle()

    def focus_checkbox(self, label):
        matches = [(y, row.index(label)) for y, row in enumerate(self.screen.display) if label in row]
        assert len(matches) == 1, 'Expected one visible widget checkbox'
        y, x = matches[0]
        for _ in range(50):
            self.settle(.15)
            if self.screen.buffer[y][x - 2].bg == '7c3aed':
                return
            self.send(b'\t')
        raise AssertionError('Widget checkbox not reachable using Tab')

    def close(self):
        try:
            if self.transport.poll() is None:
                self.send(b'\x11')
                end = time.monotonic() + 10
                while self.transport.poll() is None and time.monotonic() < end:
                    self.read()
            return self.transport.poll()
        finally:
            self.transport.close()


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
terminal = None
memory_relay = None
started = time.monotonic()
sandbox = tempfile.TemporaryDirectory(prefix="automaton-cli-conpty-")
try:
    # Windows runner TEMP may pass through a junction or a short-path alias.
    # Compare physical candidates with a physical root, keeping traversal checks.
    root = pathlib.Path(sandbox.name).resolve()
    summary['temporaryRoot'] = sandbox.name
    summary['fixtureRoot'] = str(root)
    payload = root / 'package'
    with zipfile.ZipFile(archive) as package:
        for name in package.namelist():
            assert (payload / name).resolve().is_relative_to(payload), 'Archive path escapes fixture: ' + repr(name)
        package.extractall(payload)
    manifest = json.loads((payload / 'cli-package.json').read_text(encoding='utf-8-sig'))
    summary['packageVersion'] = manifest['version']
    assert manifest['runtime'] == 'win-x64' and manifest['selfContained']
    for asset in manifest['assets']:
        file = payload / asset['path']
        assert file.resolve().is_relative_to(payload)
        assert file.stat().st_size == asset['bytes'] and hashlib.sha256(file.read_bytes()).hexdigest().upper() == asset['sha256'].upper()
    check('Windows package payload hashes match')
    exe = str(payload / manifest['entryPoint'])
    env = dict(os.environ, AUTOMATON_CLI_HOME=str(root / 'profile'), AUTOMATON_CONNECTION_MODE='None',
               DOTNET_ROOT=str(root / 'missing-runtime'), DOTNET_MULTILEVEL_LOOKUP='0', TERM='xterm-256color', COLORTERM='truecolor', AUTOMATON_CLI_COLOR='truecolor')
    env.pop('NO_COLOR', None)  # This fixture explicitly asserts RGB surfaces.
    if args.diagnostic_launcher:
        env['AUTOMATON_DIAGNOSTIC_STATE'] = str(results / 'fault-state.jsonl')
    def ui_command():
        return ([str(pathlib.Path(args.diagnostic_launcher).resolve()), exe, 'chat']
                if args.diagnostic_launcher else [exe, 'chat'])
    workspace = root / 'workspace α 😀'
    workspace.mkdir()
    definition = root / 'providers.json'
    definition.write_text(json.dumps({'providers': {'fixture': {'type': 'openai-compatible', 'enabled': True,
        'baseUrl': f'http://127.0.0.1:{server.server_port}/v1', 'defaultModel': 'conpty-model', 'apiKey': 'synthetic-fixture'}}}), encoding='utf-8')
    for words in [('config', 'import-providers', '--file', str(definition), '--provider', 'fixture'),
                  ('models', 'set', '--provider', 'fixture', '--model', 'conpty-model'), ('config', 'set', 'theme', 'Grape')]:
        proc = subprocess.run([exe, *words], cwd=workspace, env=env, capture_output=True, timeout=45)
        assert proc.returncode == 0, (words, proc.returncode, proc.stdout, proc.stderr)
    terminal = Terminal(ui_command(), workspace, env)
    summary['ownedChildPid'] = terminal.transport.pid
    terminal.wait_for('Model: fixture')
    terminal.settle()
    check('ConPTY starts the configured real CLI chat')
    backgrounds = {cell.bg for row in terminal.screen.buffer.values() for cell in row.values()}
    check('ConPTY Grape uses desktop tinted canvas and input backgrounds', {'140f1f', '1d1430', '120c1b'}.issubset(backgrounds))
    terminal.capture('startup')
    draft = 'Windows native message α 😀'
    terminal.send(draft)
    terminal.wait_for(draft)
    check('ConPTY accepts a complete bulk Unicode draft')
    terminal.send(b'\r')
    terminal.wait_for('Windows fixture complete.')
    terminal.settle(1)
    check('ConPTY streams a reply through the loopback provider', len(server.requests) == 1)
    check('ConPTY preserves exact Unicode submitted content', any(draft in str(m.get('content')) for m in server.requests[0]['messages']))
    check('ConPTY retains Unicode reply text', 'Unicode α 😀' in terminal.text())
    terminal.capture('streamed-chat')
    for index in range(3):
        terminal.focus_search()
        terminal.send('beta')
        terminal.until(lambda: terminal.search() == 'beta', 'Search draft')
        terminal.send(b'\x1b[H')
        terminal.settle()
        terminal.send(b'\x1b[3~')
        terminal.until(lambda: terminal.search() == 'eta', 'Search Home/Delete')
        terminal.send(b'\x1b')
        terminal.until(lambda: terminal.search() == '', 'Search Escape clear')
    check('ConPTY Tab/search/Home/Delete/Escape remains usable across repeated focus changes')
    terminal.capture('tree-search')
    terminal.transport.resize(90, 28)
    terminal.screen.resize(lines=28, columns=90)
    terminal.settle(2)
    terminal.wait_for('Windows fixture complete.')
    check('ConPTY native resize preserves the conversation')
    terminal.capture('narrow-chat')
    terminal.focus_search()
    terminal.send(b'\t')
    terminal.settle()
    check('Navigation makes no extra model request', len(server.requests) == 1)
    if args.pointer_actions:
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from pointer_fixture import exercise_pointer
        exercise_pointer(terminal, server, check)
    if args.composer_editing:
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from composer_fixture import exercise_composer
        exercise_composer(terminal, server, check)
    if args.terminal_paste:
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from terminal_paste_fixture import exercise_terminal_paste
        exercise_terminal_paste(terminal, server, check)
    if args.pages:
        for index, title in [(1, 'Workers'), (2, 'Inbox'), (3, 'Local calendar'), (4, 'Models'),
                             (5, 'Projects'), (6, 'Devices'), (7, 'Settings'), (8, 'Chats'),
                             (9, 'Search chats'), (10, 'Local goals'), (11, 'Local MCP servers'),
                             (12, 'Tools and diagnostics'), (13, 'Review changes')]:
            # List pages do not render their internal Title as a heading. The
            # page-specific Actions dialog below proves the selected destination.
            terminal.navigate(index, 'General' if index == 7 else '[ Actions ]')
            terminal.capture('page-' + str(index))
            check('ConPTY menu opens ' + title + ' using Tab/arrows/Enter')
            if index == 7:
                terminal.focus_button('Close')
                terminal.send(b'\r')
                terminal.wait_for('Windows fixture complete.')
                check('ConPTY Settings Close returns to the chat without saving')
            else:
                terminal.focus_button('Actions')
                terminal.send(b'\r')
                terminal.wait_for(title + ' — Actions')
                terminal.capture('page-' + str(index) + '-actions')
                terminal.send(b'\x1b')
                terminal.until(lambda: title + ' — Actions' not in terminal.text(), title + ' Actions close')
                check('ConPTY ' + title + ' Actions dialog opens and dismisses with keyboard focus')
        terminal.navigate(0, 'Windows fixture complete.')
        check('ConPTY page traversal preserves chat and makes no model request',
              'Windows fixture complete.' in terminal.text() and len(server.requests) == 1)
    check('ConPTY Quit exits normally and releases its owned process', terminal.close() == 0)
    if args.terminal_paste:
        terminal.settle()
        check('ConPTY bracketed paste mode is disabled on normal exit', terminal.raw.rfind(b'\x1b[?2004l') > terminal.raw.rfind(b'\x1b[?2004h'))
    summary['ownedChildExited'] = True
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
        for name in ['Default', 'Dark', 'Grape', 'Forest', 'Ocean', 'Ember', 'Slate', 'Midnight', 'Light', 'Sunshine', 'Rose', 'Mint', 'Sakura']:
            proc = subprocess.run([exe, 'config', 'set', 'theme', name], cwd=workspace, env=env, capture_output=True, timeout=45)
            assert proc.returncode == 0, (name, proc.stderr)
            terminal = Terminal(ui_command(), workspace, env)
            terminal.wait_for('Model: fixture')
            terminal.settle()
            terminal.capture('theme-' + name.lower())
            backgrounds = {cell.bg for row in terminal.screen.buffer.values() for cell in row.values()}
            expected = palettes['Dark' if name == 'Default' else name]
            required = {expected[token].lstrip('#').lower() for token in
                        ['BackgroundPrimary', 'BackgroundSecondary', 'BackgroundInput', 'BackgroundDialog']}
            check('ConPTY ' + name + ' uses desktop canvas, panel, input and dialog backgrounds', required.issubset(backgrounds))
            check('ConPTY ' + name + ' exits normally', terminal.close() == 0)
            terminal = None
        check('ConPTY all-theme startup sends no extra model request', len(server.requests) == 1)
    if args.widgets:
        from widget_fixture import exercise_widgets
        proc = subprocess.run([exe, 'config', 'set', 'theme', 'Grape'], cwd=workspace, env=env, capture_output=True, timeout=45)
        assert proc.returncode == 0, proc.stderr
        terminal = Terminal(ui_command(), workspace, env)
        exercise_widgets(terminal, server, check)
        terminal = None
    if args.workspace_actions:
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from workspace_fixture import exercise_workspace
        proc = subprocess.run([exe, 'config', 'set', 'theme', 'Grape'], cwd=workspace, env=env, capture_output=True, timeout=45)
        assert proc.returncode == 0, proc.stderr
        terminal = Terminal(ui_command(), workspace, env)
        exercise_workspace(terminal, server, check, root / 'profile', workspace)
        terminal = None
    if args.model_selection:
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from model_fixture import exercise_models
        definitions = json.loads(definition.read_text(encoding='utf-8'))
        definitions['providers']['zfixture'] = dict(definitions['providers']['fixture'], defaultModel='alternate-model')
        definition.write_text(json.dumps(definitions), encoding='utf-8')
        proc = subprocess.run([exe, 'config', 'import-providers', '--file', str(definition), '--provider', 'zfixture'], cwd=workspace, env=env, capture_output=True, timeout=45)
        assert proc.returncode == 0, proc.stderr
        exercise_models(lambda: Terminal(ui_command(), workspace, env), server, check, root / 'profile')
    if args.goal_actions:
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from goal_fixture import exercise_goals
        terminal = Terminal(ui_command(), workspace, env)
        exercise_goals(terminal, server, check, root / 'profile', workspace)
        terminal = None
    if args.calendar_actions:
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from calendar_fixture import exercise_calendar
        calendar_profile = root / 'calendar-action-profile'
        prior_profile = env['AUTOMATON_CLI_HOME']
        env['AUTOMATON_CLI_HOME'] = str(calendar_profile)
        # Keep calendar defaults separate from earlier model/default checks.
        sources = json.loads(definition.read_text(encoding='utf-8'))
        calendar_definition = root / 'calendar-providers.json'
        calendar_definition.write_text(json.dumps({'providers': {
            'fixture': dict(sources['providers']['fixture']),
            'calendar-source': dict(sources['providers']['fixture'])}}), encoding='utf-8')
        for words in [('config', 'import-providers', '--file', str(calendar_definition), '--provider', 'fixture', '--provider', 'calendar-source'),
                      ('models', 'set', '--provider', 'fixture', '--model', 'conpty-model'),
                      ('config', 'set', 'theme', 'Grape'),
                      ('config', 'set', 'llm.provider', 'fixture'),
                      ('config', 'set', 'llm.model', 'calendar-fallback-model')]:
            proc = subprocess.run([exe, *words], cwd=workspace, env=env, capture_output=True, timeout=45)
            assert proc.returncode == 0, (words, proc.stderr)
        terminal = Terminal(ui_command(), workspace, env)
        exercise_calendar(terminal, server, check, calendar_profile, workspace)
        terminal = None
        env['AUTOMATON_CLI_HOME'] = prior_profile
    if args.search_actions:
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from search_fixture import exercise_search
        search_profile = root / 'search-action-profile'
        prior_profile = env['AUTOMATON_CLI_HOME']
        env['AUTOMATON_CLI_HOME'] = str(search_profile)
        for words in [('config', 'import-providers', '--file', str(definition), '--provider', 'fixture'),
                      ('models', 'set', '--provider', 'fixture', '--model', 'conpty-model'),
                      ('config', 'set', 'theme', 'Grape')]:
            proc = subprocess.run([exe, *words], cwd=workspace, env=env, capture_output=True, timeout=45)
            assert proc.returncode == 0, (words, proc.stderr)
        terminal = Terminal(ui_command(), workspace, env)
        exercise_search(terminal, server, check, search_profile, workspace)
        terminal = None
        env['AUTOMATON_CLI_HOME'] = prior_profile
    if args.goal_review:
        from goal_review_fixture import exercise_goal_review
        review_profile = root / 'goal-review-profile'
        prior_profile = env['AUTOMATON_CLI_HOME']
        env['AUTOMATON_CLI_HOME'] = str(review_profile)
        for words in [('config', 'import-providers', '--file', str(definition), '--provider', 'fixture'),
                      ('models', 'set', '--provider', 'fixture', '--model', 'conpty-model'),
                      ('config', 'set', 'theme', 'Grape')]:
            proc = subprocess.run([exe, *words], cwd=workspace, env=env, capture_output=True, timeout=45)
            assert proc.returncode == 0, (words, proc.stderr)
        terminal = Terminal(ui_command(), workspace, env)
        exercise_goal_review(terminal, server, check, review_profile, workspace)
        terminal = None
        env['AUTOMATON_CLI_HOME'] = prior_profile
    if args.calendar_controls:
        from calendar_controls_fixture import exercise_calendar_controls
        controls_profile = root / 'calendar-controls-profile'
        prior_profile = env['AUTOMATON_CLI_HOME']
        env['AUTOMATON_CLI_HOME'] = str(controls_profile)
        for words in [('config', 'import-providers', '--file', str(definition), '--provider', 'fixture'),
                      ('models', 'set', '--provider', 'fixture', '--model', 'conpty-model'),
                      ('config', 'set', 'theme', 'Grape')]:
            proc = subprocess.run([exe, *words], cwd=workspace, env=env, capture_output=True, timeout=45)
            assert proc.returncode == 0, (words, proc.stderr)
        terminal = Terminal(ui_command(), workspace, env)
        exercise_calendar_controls(terminal, server, check, controls_profile, workspace)
        terminal = None
        env['AUTOMATON_CLI_HOME'] = prior_profile
    if args.attachments_ui:
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from attachment_ui_fixture import exercise_attachment_ui
        terminal = Terminal(ui_command(), workspace, env)
        exercise_attachment_ui(terminal, server, check, workspace, 'Windows fixture complete.')
        check('native attachment UI exits normally', terminal.close() == 0)
        terminal = None
    if args.peer_memory or args.peer_create:
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'linux'))
        from peer_memory_fixture import exercise_peer_memory
        from peer_creation_fixture import exercise_peer_creation, exercise_pending_creation_quit
        from peer_relay_fixture import PeerRelay
        memory_profile = root / 'peer-memory-profile'
        env['AUTOMATON_CLI_HOME'] = str(memory_profile)
        env['AUTOMATON_CONNECTION_MODE'] = 'None'
        for words in [('config', 'import-providers', '--file', str(definition), '--provider', 'fixture'),
                      ('models', 'set', '--provider', 'fixture', '--model', 'conpty-model'),
                      ('config', 'set', 'theme', 'Grape')]:
            proc = subprocess.run([exe, *words], cwd=workspace, env=env, capture_output=True, timeout=45)
            assert proc.returncode == 0, (words, proc.stdout, proc.stderr)
        openssl = shutil.which('openssl') or str(pathlib.Path(os.environ.get('ProgramFiles', 'C:/Program Files')) / 'Git/usr/bin/openssl.exe')
        assert pathlib.Path(openssl).is_file(), 'Peer-memory TLS fixture requires OpenSSL (PATH or Git for Windows)'
        memory_root = root / 'peer-memory-relay'; memory_root.mkdir()
        memory_relay = PeerRelay(memory_root, memory_pages=args.peer_memory, chat_creation=args.peer_create, openssl=openssl)
        memory_relay.configure(memory_profile)
        env['AUTOMATON_CONNECTION_MODE'] = 'Slave'
        terminal = Terminal([exe, 'devices', 'connect', memory_relay.peer, '--chat', memory_relay.state, '--timeout', '20'], workspace, env)
        if args.peer_create:
            exercise_peer_creation(terminal, server, memory_relay, check, results)
            memory_relay.allowed_creations += 1; memory_relay.hold_created_fetches = True
            terminal = Terminal([exe, 'devices', 'connect', memory_relay.peer, '--chat', memory_relay.state, '--timeout', '20'], workspace, env)
            exercise_pending_creation_quit(terminal, server, memory_relay, check, results)
        else:
            exercise_peer_memory(terminal, server, memory_relay, check)
        terminal = None
        env['AUTOMATON_CLI_HOME'] = str(root / 'profile')
    if args.master_routing:
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from master_fixture import configure_master, exercise_master
        hosted_folder = workspace / 'Hosted master project α 😀'
        hosted_folder.mkdir()
        (hosted_folder / 'keep.txt').write_text('Hosted RPC preserves this project.', encoding='utf-8')
        def hosted_command(*words):
            proc = subprocess.run([exe, *words, '--format', 'json'], cwd=workspace, env=env, capture_output=True, timeout=45)
            assert proc.returncode == 0, 'Hosted fixture setup command failed: ' + (proc.stdout + proc.stderr).decode(errors='replace')
            return json.loads(proc.stdout)['data']
        def try_hosted_policy(value):
            proc = subprocess.run([exe, 'config', 'set', 'permissionOverride', value, '--format', 'json'], cwd=workspace, env=env, capture_output=True, timeout=45)
            return proc.returncode, (proc.stdout + proc.stderr).decode(errors='replace')
        hosted_project = hosted_command('project', 'add', str(hosted_folder), '--name', 'Hosted master project')
        hosted_chat = hosted_command('chat', 'create', '--project', hosted_project['id'], '--name', 'Hosted RPC chat')
        mcp_definition = root / 'hosted-mcp.json'
        mcp_definition.write_text(json.dumps({'name': 'hosted', 'transport': 'http',
                                  'url': f'http://127.0.0.1:{server.server_port}/mcp', 'enabled': True, 'toolTimeoutSeconds': 5}), encoding='utf-8')
        hosted_command('mcp', 'set', '--file', str(mcp_definition))
        hosted_command('config', 'set', 'permissionOverride', 'all')
        port, key = configure_master(root / 'profile')
        env.pop('AUTOMATON_CONNECTION_MODE', None)  # Use this disposable profile's stored Master mode.
        terminal = Terminal(ui_command() + ['--mcp', 'hosted'], workspace, env)
        exercise_master(terminal, server, check, root / 'profile', port, key,
                        {'state': hosted_chat['stateId'], 'project': hosted_project['id'], 'folder': str(hosted_folder),
                         'try_policy': try_hosted_policy})
        terminal = None
    summary['status'] = 'passed'
except BaseException as error:
    summary.update(status='failed', error=type(error).__name__ + ': ' + str(error))
    if terminal:
        summary['childExitCodeAtFailure'] = terminal.transport.poll()
        terminal.capture('failure')
        terminal.close()
        terminal = None
    raise
finally:
    if memory_relay is not None:
        memory_relay.close()
        if memory_relay.memory is not None:
            (results / 'peer-memory-requests.json').write_text(json.dumps(memory_relay.memory.requests, indent=2, ensure_ascii=False), encoding='utf-8')
        if args.peer_create:
            (results / 'peer-create-requests.json').write_text(json.dumps(memory_relay.messages, indent=2, ensure_ascii=False), encoding='utf-8')
        (results / 'peer-memory-relay.json').write_text(json.dumps({'failures': memory_relay.failures, 'turns': len(memory_relay.turns)}, indent=2), encoding='utf-8')
    server.shutdown()
    server.server_close()
    if args.widgets:
        (results / 'widget-provider-requests.json').write_text(json.dumps(server.requests, indent=2, ensure_ascii=False), encoding='utf-8')
    if args.attachments_ui:
        (results / 'attachment-ui-provider-requests.json').write_text(json.dumps(server.requests, indent=2, ensure_ascii=False), encoding='utf-8')
    if args.calendar_actions:
        (results / 'calendar-provider-requests.json').write_text(json.dumps(server.requests, indent=2, ensure_ascii=False), encoding='utf-8')
    if args.goal_review:
        (results / 'goal-review-provider-requests.json').write_text(json.dumps(server.requests, indent=2, ensure_ascii=False), encoding='utf-8')
    if args.calendar_controls:
        (results / 'calendar-controls-readback.json').write_text(json.dumps(server.calendar_controls_scenario.readback, indent=2, ensure_ascii=False), encoding='utf-8')
        (results / 'calendar-controls-provider-requests.json').write_text(json.dumps(server.requests, indent=2, ensure_ascii=False), encoding='utf-8')
    try:
        sandbox.cleanup()
        summary["sandboxRemoved"] = True
    except OSError as cleanup_error:
        summary.update(status="failed", cleanupError=str(cleanup_error))
    summary['elapsedSeconds'] = round(time.monotonic() - started, 3)
    (results / 'terminal-smoke.json').write_text(json.dumps(summary, indent=2), encoding='utf-8')
    if summary['status'] != 'passed' and sys.exc_info()[0] is None:
        raise RuntimeError('Windows terminal acceptance cleanup failed; see terminal-smoke.json')
