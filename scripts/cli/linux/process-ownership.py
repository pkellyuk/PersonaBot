#!/usr/bin/env python3
"""Native packaged shell ownership: a detached child must not outlive its tool.

Uses a disposable profile, loopback model and uniquely identified sleeper. The
fixture verifies the sleeper's identity before rescue cleanup on a failed run.
"""
import argparse
import contextlib
import hashlib
import http.server
import json
import os
import pathlib
import shlex
import signal
import subprocess
import tempfile
import threading
import time
import zipfile
import sys

parser = argparse.ArgumentParser()
parser.add_argument('--archive', required=True)
parser.add_argument('--sha256', required=True)
parser.add_argument('--results', required=True)
parser.add_argument('--mode', choices=['completed', 'cancel', 'hard-kill'], default='completed')
args = parser.parse_args()
assert os.name == 'posix' and pathlib.Path('/proc/self/stat').exists(), 'Linux fixture required'
archive = pathlib.Path(args.archive).resolve()
assert hashlib.sha256(archive.read_bytes()).hexdigest().lower() == args.sha256.lower(), 'Package checksum mismatch'
results = pathlib.Path(args.results).resolve(); results.mkdir(parents=True, exist_ok=False)
root = pathlib.Path(tempfile.mkdtemp(prefix='automaton-cli-owned-process-'))
workspace = root / 'workspace'; workspace.mkdir()
payload = root / 'package'
with zipfile.ZipFile(archive) as package:
    assert all((payload / name).resolve().is_relative_to(payload) for name in package.namelist())
    package.extractall(payload)
manifest = json.loads((payload / 'cli-package.json').read_text(encoding='utf-8-sig'))
assert manifest['runtime'] == 'linux-x64' and manifest['selfContained']
for asset in manifest['assets']:
    file = payload / asset['path']
    assert file.resolve().is_relative_to(payload) and file.stat().st_size == asset['bytes']
    assert hashlib.sha256(file.read_bytes()).hexdigest().upper() == asset['sha256'].upper()
for name in ['automaton', 'Automaton.Cli']:
    (payload / name).chmod(0o755)
exe = str(payload / manifest['entryPoint'])
env = dict(os.environ, AUTOMATON_CLI_HOME=str(root / 'profile'), AUTOMATON_CONNECTION_MODE='None',
           DOTNET_ROOT=str(root / 'missing-dotnet'), DOTNET_MULTILEVEL_LOOKUP='0')
record = workspace / 'owned-child.json'
marker = str(workspace / 'unique-sleeper-marker')
helper = workspace / 'detach.py'
helper.write_text('''import json,pathlib,subprocess,sys,os,time
p=subprocess.Popen([sys.executable,'-c','import time; time.sleep(120)',sys.argv[2]],
    start_new_session=True,stdin=subprocess.DEVNULL,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
stat=pathlib.Path('/proc/'+str(p.pid)+'/stat').read_text().rsplit(')',1)[1].split()
root=pathlib.Path('/proc/self/stat').read_text().rsplit(')',1)[1].split()
temporary=pathlib.Path(sys.argv[1]+'.tmp')
temporary.write_text(json.dumps({'pid':p.pid,'startTicks':stat[19],'rootPid':os.getpid(),'rootStartTicks':root[19]}))
temporary.replace(sys.argv[1])
if len(sys.argv)>3: time.sleep(120)
''', encoding='utf-8')
requests = []


class Provider(http.server.BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        assert self.path == '/v1/chat/completions' and len(requests) < 2, 'Unexpected model request'
        request = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
        requests.append(request)
        if len(requests) == 1:
            words = ['python3', str(helper), str(record), marker] + ([] if args.mode == 'completed' else ['hold'])
            arguments = {'command': shlex.join(words),
                         'description': 'Controlled detached process ownership probe', 'timeout': 10000}
            delta = {'tool_calls': [{'index': 0, 'id': 'owned-shell-call', 'type': 'function',
                     'function': {'name': 'shell', 'arguments': json.dumps(arguments)}}]}
            finish = 'tool_calls'
        else:
            delta = {'content': 'Ownership probe complete.'}; finish = 'stop'
        data = ('data: ' + json.dumps({'choices': [{'delta': delta, 'finish_reason': finish}]}) + '\n\ndata: [DONE]\n\n').encode()
        self.send_response(200); self.send_header('Content-Type', 'text/event-stream')
        self.send_header('Content-Length', str(len(data))); self.end_headers(); self.wfile.write(data)


server = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Provider)
threading.Thread(target=server.serve_forever, daemon=True).start()
report = {'status': 'running', 'version': manifest['version'], 'packageSha256': args.sha256,
          'fixtureRoot': str(root), 'mode': args.mode, 'realProviderCalls': 0, 'peerCalls': 0}
sentinel = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(120)', marker + '-unrelated'],
                            stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def run(*words, interrupted=False):
    process = subprocess.Popen([exe, *words], cwd=workspace, env=env, stdin=subprocess.DEVNULL,
                               stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, start_new_session=True)
    try:
        if interrupted:
            deadline = time.monotonic() + 60
            while not record.exists() and process.poll() is None and time.monotonic() < deadline:
                time.sleep(.05)
            assert record.exists(), 'Shell did not record its controlled child before interruption'
            process.send_signal(signal.SIGTERM if args.mode == 'cancel' else signal.SIGKILL)
        out, err = process.communicate(timeout=90)
    except BaseException:
        with contextlib.suppress(ProcessLookupError):
            os.killpg(process.pid, signal.SIGKILL)
        process.communicate(); raise
    expected = 130 if interrupted and args.mode == 'cancel' else -9 if interrupted else 0
    assert process.returncode == expected, f'CLI failed: {process.returncode}: {out[-1600:]} {err[-1600:]}'
    if interrupted:
        report['cliExitCode'] = process.returncode
    return out


def owned_child(root_process=False):
    if not record.exists():
        return None
    identity = json.loads(record.read_text()); pid = identity['rootPid' if root_process else 'pid']
    expected = identity['rootStartTicks' if root_process else 'startTicks']; folder = pathlib.Path('/proc') / str(pid)
    try:
        fields = (folder / 'stat').read_text().rsplit(')', 1)[1].split()
        command = (folder / 'cmdline').read_bytes().split(b'\0')
    except FileNotFoundError:
        return None
    if fields[0] == 'Z':
        return None
    assert fields[19] == expected and marker.encode() in command, 'Refusing cleanup: process identity changed'
    return pid


try:
    definition = root / 'providers.json'
    definition.write_text(json.dumps({'providers': {'fixture': {'type': 'openai-compatible',
        'baseUrl': f'http://127.0.0.1:{server.server_port}/v1', 'defaultModel': 'ownership-fixture', 'apiKey': 'synthetic'}}}))
    run('config', 'import-providers', '--file', str(definition), '--provider', 'fixture')
    run('models', 'set', '--provider', 'fixture', '--model', 'ownership-fixture')
    out = run('run', 'Check native process ownership', '--cwd', str(workspace), '--allow-tool', 'shell', '--timeout', '30', '--format', 'json',
              interrupted=args.mode != 'completed')
    (results / 'cli-result.json').write_text(out, encoding='utf-8')
    if args.mode != 'hard-kill':
        result = json.loads(out)
        assert result['exitCode'] == (130 if args.mode == 'cancel' else 0), 'Unexpected final run status'
    assert len(requests) == (2 if args.mode == 'completed' else 1) and record.exists(), 'The actual shell probe did not complete'
    report['modelRequests'] = len(requests)
    deadline = time.monotonic() + 8
    while (owned_child() is not None or owned_child(True) is not None) and time.monotonic() < deadline:
        time.sleep(.05)
    report['detachedChildStillAlive'] = owned_child() is not None
    report['rootStillAlive'] = owned_child(True) is not None
    report['unrelatedProcessPreserved'] = sentinel.poll() is None
    assert not report['detachedChildStillAlive'], 'Detached shell child outlived the completed CLI tool and application'
    assert not report['rootStillAlive'] and report['unrelatedProcessPreserved'], 'Root cleanup or unrelated-process preservation failed'
    report['status'] = 'passed'
except BaseException as error:
    report.update(status='failed', error=type(error).__name__ + ': ' + str(error)); raise
finally:
    for root_process in [False, True]:
        child = owned_child(root_process)
        if child is not None:
            try:
                descriptor = os.pidfd_open(child)
                try:
                    if owned_child(root_process) == child:
                        signal.pidfd_send_signal(descriptor, signal.SIGKILL); report.setdefault('rescueCleanupPids', []).append(child)
                finally:
                    os.close(descriptor)
            except ProcessLookupError:
                pass
    if sentinel.poll() is None:
        sentinel.kill()
    sentinel.wait(timeout=5)
    server.shutdown(); server.server_close()
    (results / 'process-ownership.json').write_text(json.dumps(report, indent=2), encoding='utf-8')
