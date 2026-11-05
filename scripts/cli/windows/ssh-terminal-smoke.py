#!/usr/bin/env python3
"""Actual CLI through OpenSSH -tt and ConPTY, against the owned local Linux VM.

No real model or Automaton peer: the guest addresses this fixture's loopback
provider through QEMU's host alias. Credentials are existing private fixture
key files; strict host-key checking and a private profile are mandatory.
"""
import argparse
import hashlib
import http.server
import json
import os
import pathlib
import queue
import re
import shlex
import subprocess
import sys
import threading
import time
import uuid
from conpty import ConPty

parser = argparse.ArgumentParser()
parser.add_argument('--vm-root', required=True)
parser.add_argument('--archive-name', required=True)
parser.add_argument('--sha256', required=True)
parser.add_argument('--wheels', required=True)
parser.add_argument('--results', required=True)
parser.add_argument('--composer-editing', action='store_true', help='Also exercise native multiline and selection replacement over SSH')
parser.add_argument('--terminal-paste', action='store_true', help='Exercise emulator-style bracketed multiline paste over SSH')
args = parser.parse_args()
vm = pathlib.Path(args.vm_root).resolve()
state = json.loads((vm / 'vm-running.json').read_text(encoding='utf-8-sig'))
assert state['privateFixture'] and pathlib.Path(state['root']).resolve() == vm
assert pathlib.PurePosixPath(args.archive_name).name == args.archive_name
for filename, checksum in [('pyte-0.8.2-py3-none-any.whl', '85db42a35798a5aafa96ac4d8da78b090b2c933248819157fc0e6f78876a0135'),
                           ('wcwidth-0.2.13-py2.py3-none-any.whl', '3da69048e4540d84af32131829ff948f1e022c1c6bdb8d6102117aac784f6859')]:
    wheel = pathlib.Path(args.wheels) / filename
    assert hashlib.sha256(wheel.read_bytes()).hexdigest() == checksum
    sys.path.insert(0, str(wheel))
import pyte

results = pathlib.Path(args.results).resolve(); results.mkdir(parents=True, exist_ok=False)
ssh = str(pathlib.Path(os.environ['WINDIR']) / 'System32/OpenSSH/ssh.exe')
base = [ssh, '-F', str(vm / 'empty-ssh-config'), '-i', str(vm / 'client-key'), '-p', str(state['sshPort']),
        '-o', 'BatchMode=yes', '-o', 'IdentitiesOnly=yes', '-o', 'IdentityAgent=none', '-o', 'StrictHostKeyChecking=yes',
        '-o', 'UserKnownHostsFile=' + str(vm / 'known-hosts'), '-o', 'GlobalKnownHostsFile=NUL', '-o', 'ConnectTimeout=10']
target = 'cli-test@127.0.0.1'
remote_root = '/home/cli-test/ssh-cli-fixture-' + uuid.uuid4().hex
requests = []
checks = []


class Provider(http.server.BaseHTTPRequestHandler):
    def log_message(self, *_): pass

    def do_POST(self):
        assert self.path == '/v1/chat/completions' and len(requests) < 1 + int(args.composer_editing) + int(args.terminal_paste) + 1
        requests.append(json.loads(self.rfile.read(int(self.headers['Content-Length']))))
        reply = 'SSH fixture reply α 😀'
        if args.composer_editing: reply += ' Composer request ' + str(len(requests)) + ' complete.'
        if args.terminal_paste: reply += ' Paste request ' + str(len(requests)) + ' complete.'
        body = ('data: ' + json.dumps({'choices': [{'delta': {'content': reply}, 'finish_reason': 'stop'}]}, ensure_ascii=False)
                + '\n\ndata: [DONE]\n\n').encode()
        self.send_response(200); self.send_header('Content-Type', 'text/event-stream'); self.send_header('Content-Length', str(len(body)))
        self.end_headers(); self.wfile.write(body)


def check(name, condition=True):
    assert condition, name
    checks.append(name); print('PASS ' + name, flush=True)


class Session:
    def __init__(self, command):
        self.transport = ConPty(command, str(results), dict(os.environ))
        self.raw = bytearray(); owner = self
        class Screen(pyte.Screen):
            def write_process_input(self, value): owner.send(value)
        self.screen = Screen(120, 36); self.stream = pyte.ByteStream(self.screen)

    def send(self, value): self.transport.send(value if isinstance(value, bytes) else value.encode())
    def text(self): return '\n'.join(self.screen.display)
    def read(self, timeout=.05):
        if self.transport.error: raise self.transport.error
        try:
            data = self.transport.output_queue.get(timeout=timeout)
            if data: self.raw.extend(data); self.stream.feed(data)
        except queue.Empty: pass

    def settle(self, seconds=.2):
        end = time.monotonic() + seconds
        while time.monotonic() < end or not self.transport.output_queue.empty():
            self.read()
            if time.monotonic() > end + 10: raise TimeoutError('SSH redraw did not settle')

    def until(self, predicate, label, seconds=90):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            self.read()
            if predicate():
                self.settle()
                if predicate(): return
            assert self.transport.poll() is None, 'SSH session exited before ' + label
        raise TimeoutError(label)

    def wait(self, text): self.until(lambda: text in self.text(), text)
    def signature(self):
        selected = tuple((y, x) for y in range(self.screen.lines) for x in range(self.screen.columns)
                         if self.screen.buffer[y][x].bg == '7c3aed')
        caret = None if self.screen.cursor.hidden else (self.screen.cursor.x, self.screen.cursor.y)
        return selected, caret

    def move(self, key=b'\t'):
        before = self.signature(); self.send(key)
        self.until(lambda: self.signature() != before, 'SSH navigation receives a visible focus acknowledgement')

    def button(self, label):
        self.settle()
        pattern = re.compile(r'\[\s*[<◦]?\s*' + re.escape(label) + r'\s*[>◦]?\s*\]')
        if label == 'Send' and self.editor_has_caret():
            # A global signature can change for an unrelated cursor/redraw.
            # Starting in the editor, acknowledge each known next control;
            # never send another Tab merely because a stale frame lacks Send.
            for next_label in ('Files', 'Send'):
                self.send(b'\t')
                def focused():
                    matches = [(y, row.index(next_label)) for y, row in enumerate(self.screen.display)
                               if ('[ ' + next_label + ' ]') in row or ('[◦ ' + next_label + ' ◦]') in row]
                    return len(matches) == 1 and self.screen.buffer[matches[0][0]][matches[0][1]].bg == '7c3aed'
                self.until(focused, 'SSH ' + next_label + ' positively acknowledges focus')
            self.capture('ssh-send-focused')
            return
        for _ in range(60):
            matches = [(y, match.start() + match.group().index(label)) for y, row in enumerate(self.screen.display) for match in pattern.finditer(row)]
            assert len(matches) == 1, 'Expected one SSH terminal ' + label + ' button'
            y, x = matches[0]
            if self.screen.buffer[y][x].bg == '7c3aed': return
            self.move()
        raise AssertionError('SSH button was not reachable: ' + label)

    def composer_ready(self):
        self.button('Send'); self.move(b'\x1b[Z'); self.move(b'\x1b[Z')
        self.until(self.editor_has_caret, 'SSH caret is inside the message editor')
        self.capture('ssh-composer-ready')

    def editor_has_caret(self):
        rows = self.screen.display
        model = next((y for y, row in enumerate(rows) if 'Model:' in row), -1)
        buttons = next((y for y, row in enumerate(rows) if '[ Files ]' in row and '[ Send ]' in row), -1)
        cursor = self.screen.cursor
        return not cursor.hidden and 0 <= model < cursor.y < buttons and cursor.x > 28

    ready_composer = composer_ready
    focus_button = button
    wait_for = wait

    def capture(self, name):
        (results / (name + '.vt')).write_bytes(self.raw)
        (results / (name + '.txt')).write_text(self.text(), encoding='utf-8')
        cells = [[{'text': self.screen.buffer[y][x].data, 'fg': self.screen.buffer[y][x].fg, 'bg': self.screen.buffer[y][x].bg,
                   'reverse': self.screen.buffer[y][x].reverse} for x in range(self.screen.columns)] for y in range(self.screen.lines)]
        (results / (name + '.json')).write_text(json.dumps({'columns': self.screen.columns, 'rows': self.screen.lines, 'cells': cells,
            'cursor': {'x': self.screen.cursor.x, 'y': self.screen.cursor.y, 'hidden': self.screen.cursor.hidden}}), encoding='utf-8')

    def quit(self):
        self.send(b'\x11'); self.until(lambda: self.transport.poll() is not None, 'SSH native CLI exits', seconds=20)
        self.settle()
        if args.terminal_paste:
            check('SSH bracketed paste mode is disabled on normal exit', self.raw.rfind(b'\x1b[?2004l') > self.raw.rfind(b'\x1b[?2004h'))
        code = self.transport.poll(); self.transport.close(); return code


server = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Provider)
server.requests = requests
threading.Thread(target=server.serve_forever, daemon=True).start()
session = None
summary = {'status': 'running', 'checks': checks, 'packageSha256': args.sha256, 'remoteRoot': remote_root,
           'scope': 'Native Linux CLI over owned loopback OpenSSH -tt and Windows ConPTY; synthetic provider. Not physical emulator/clipboard or real-peer acceptance.'}
setup = '''import json,pathlib,os,sys,zipfile,hashlib,subprocess
d=json.load(sys.stdin);root=pathlib.Path(d['root']);assert root.parent==pathlib.Path('/home/cli-test') and root.name.startswith('ssh-cli-fixture-')
root.mkdir(mode=0o700);payload=root/'package';archive=root.parent/d['archive'];assert hashlib.sha256(archive.read_bytes()).hexdigest().lower()==d['sha'].lower()
with zipfile.ZipFile(archive) as z:
 assert all((payload/n).resolve().is_relative_to(payload) for n in z.namelist());z.extractall(payload)
m=json.loads((payload/'cli-package.json').read_text(encoding='utf-8-sig'));assert m['runtime']=='linux-x64'
for item in m['assets']:
 p=payload/item['path'];assert p.resolve().is_relative_to(payload) and hashlib.sha256(p.read_bytes()).hexdigest().upper()==item['sha256'].upper()
for name in ['automaton','Automaton.Cli']:(payload/name).chmod(0o755)
work=root/'workspace';work.mkdir();exe=str(payload/m['entryPoint']);env=dict(os.environ,AUTOMATON_CLI_HOME=str(root/'profile'),AUTOMATON_CONNECTION_MODE='None')
definition=root/'providers.json';definition.write_text(json.dumps({'providers':{'fixture':{'type':'openai-compatible','baseUrl':d['url'],'defaultModel':'ssh-fixture-model','apiKey':'synthetic'}}}))
def run(*words):
 p=subprocess.run([exe,*words],cwd=work,env=env,capture_output=True,text=True,timeout=90);assert p.returncode==0,p.stderr;return p.stdout
run('config','import-providers','--file',str(definition),'--provider','fixture');run('models','set','--provider','fixture','--model','ssh-fixture-model');run('config','set','theme','Grape')
project=json.loads(run('project','add',str(work),'--name','SSH fixture','--format','json'))['data']
chat=json.loads(run('chat','create','--project',project['id'],'--name','SSH terminal chat','--format','json'))['data']
print(json.dumps({'root':str(root),'exe':exe,'workspace':str(work),'profile':str(root/'profile'),'chat':chat['stateId'],'version':m['version']}))
'''
try:
    config = {'root': remote_root, 'archive': args.archive_name, 'sha': args.sha256, 'url': f'http://10.0.2.2:{server.server_port}/v1'}
    prepared = subprocess.run(base + [target, 'python3 -c ' + shlex.quote(setup)], input=json.dumps(config), capture_output=True, text=True, timeout=180)
    (results / 'setup.stderr').write_text(prepared.stderr, encoding='utf-8')
    assert prepared.returncode == 0, 'SSH fixture setup failed: ' + prepared.stderr[-2000:]
    receipt = json.loads(prepared.stdout); summary['version'] = receipt['version']
    (results / 'setup.json').write_text(json.dumps(receipt, indent=2), encoding='utf-8')
    remote = shlex.join(['env', 'AUTOMATON_CLI_HOME=' + receipt['profile'], 'AUTOMATON_CONNECTION_MODE=None',
                        'TERM=xterm-256color', 'COLORTERM=truecolor', 'AUTOMATON_CLI_COLOR=truecolor',
                        receipt['exe'], 'chat', '--resume', receipt['chat']])
    command = base + ['-tt', target, remote]

    def terminal_size():
        probe = '''import pathlib,json,os,fcntl,termios,struct,sys
root=sys.argv[1];chat=sys.argv[2];found=[]
for p in pathlib.Path('/proc').iterdir():
 if not p.name.isdigit():continue
 try:
  argv=(p/'cmdline').read_bytes().decode().split('\\0')
  if chat not in argv or not any(a.startswith(root+'/package/') for a in argv):continue
  tty=os.readlink(p/'fd/0');assert tty.startswith('/dev/pts/')
  fd=os.open(p/'fd/0',os.O_RDONLY|os.O_NONBLOCK)
  try:rows,columns,_,_=struct.unpack('HHHH',fcntl.ioctl(fd,termios.TIOCGWINSZ,b'\\0'*8))
  finally:os.close(fd)
  found.append({'pid':int(p.name),'tty':tty,'columns':columns,'rows':rows})
 except (FileNotFoundError,ProcessLookupError,PermissionError):continue
assert len(found)==1,found
print(json.dumps(found[0]))
'''
        result = subprocess.run(base + [target, shlex.join(['python3', '-c', probe, remote_root, receipt['chat']])],
                                capture_output=True, text=True, timeout=30)
        assert result.returncode == 0, result.stderr
        return json.loads(result.stdout)

    session = Session(command); session.wait('ssh-fixture-model'); session.wait('[ Send ]')
    check('SSH PTY starts the exact saved CLI chat without a local model request', not requests and 'SSH terminal chat' in session.text())
    summary['initialTerminal'] = terminal_size()
    check('SSH guest PTY receives the initial 120 by 36 window',
          (summary['initialTerminal']['columns'], summary['initialTerminal']['rows']) == (120, 36))
    session.composer_ready()
    message = 'SSH terminal message α 😀'; session.send(message); session.wait(message)
    session.button('Send'); session.send(b'\r'); session.wait('SSH fixture reply α 😀'); session.capture('ssh-reply')
    check('SSH typed Unicode reaches the configured model exactly once', len(requests) == 1 and requests[0]['model'] == 'ssh-fixture-model'
          and any(item.get('role') == 'user' and item.get('content') == message for item in requests[0]['messages']))
    if args.composer_editing:
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from composer_fixture import exercise_composer
        exercise_composer(session, server, check)
    if args.terminal_paste:
        sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
        from terminal_paste_fixture import exercise_terminal_paste
        exercise_terminal_paste(session, server, check)
    expected_requests = 1 + int(args.composer_editing) + int(args.terminal_paste)
    session.screen.resize(lines=28, columns=90); session.transport.resize(90, 28)
    session.until(lambda: any(row.endswith('┐') for row in session.screen.display) and 'SSH fixture reply α 😀' in session.text(), 'SSH window-change redraws the frame at column 90 and retains the reply')
    summary['resizedTerminal'] = terminal_size()
    check('SSH guest PTY receives the 90 by 28 window-change',
          (summary['resizedTerminal']['columns'], summary['resizedTerminal']['rows']) == (90, 28))
    session.capture('ssh-resized')
    session.button('Menu'); session.send(b'\r'); session.wait('Automaton — Menu')
    session.send(b'\x1b[H\x1b[B\x1b[B')
    session.until(lambda: any('Inbox' in row and session.screen.buffer[y][row.index('Inbox')].bg == '7c3aed' for y, row in enumerate(session.screen.display)), 'Inbox is selected over SSH')
    session.send(b'\r'); session.wait('[ Actions ]'); session.capture('ssh-inbox')
    check('SSH Tab/arrows/Enter navigate after native resize', len(requests) == expected_requests)
    check('SSH Quit exits normally', session.quit() == 0); session = None
    session = Session(command); session.wait('SSH fixture reply α 😀'); session.wait('[ Send ]'); session.capture('ssh-restored')
    check('SSH restart restores the exact saved Unicode conversation without replay', message in session.text() and len(requests) == expected_requests)
    check('SSH restored chat quits normally', session.quit() == 0); session = None
    summary['status'] = 'passed'
except BaseException as error:
    summary.update(status='failed', error=type(error).__name__ + ': ' + str(error))
    if session is not None: session.capture('failure')
    raise
finally:
    if session is not None: session.transport.close()
    server.shutdown(); server.server_close()
    (results / 'provider-requests.json').write_text(json.dumps(requests, indent=2, ensure_ascii=False), encoding='utf-8')
    (results / 'ssh-terminal.json').write_text(json.dumps(summary, indent=2), encoding='utf-8')
