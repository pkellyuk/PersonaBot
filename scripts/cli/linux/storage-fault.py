"""Native Linux ENOSPC acceptance on an isolated 8 MiB tmpfs profile.

Requires a non-root caller with sudo mount/umount permission. The explicit
--allow-private-tmpfs flag authorizes only the newly created private mount.
The CLI itself runs unprivileged and uses a synthetic loopback provider.
"""
import argparse
import errno
import hashlib
import http.server
import json
import os
import pathlib
import platform
import shutil
import signal
import sqlite3
import subprocess
import tempfile
import threading
import time
import zipfile

p = argparse.ArgumentParser()
p.add_argument('--archive', required=True)
p.add_argument('--sha256', required=True)
p.add_argument('--results', required=True)
p.add_argument('--allow-private-tmpfs', action='store_true')
args = p.parse_args()
assert platform.system() == 'Linux' and os.geteuid() != 0 and args.allow_private_tmpfs
results = pathlib.Path(args.results).resolve()
results.mkdir(parents=True, exist_ok=False)
root = pathlib.Path(tempfile.mkdtemp(prefix='automaton-cli-enospc-')).resolve()
assert root.parent == pathlib.Path('/tmp') and not root.is_symlink()
volume = root / 'volume'
volume.mkdir(mode=0o700)
workspace = root / 'workspace'
workspace.mkdir()
(workspace / 'keep.txt').write_text('Preserve workspace sentinel.', encoding='utf-8')
payload = root / 'package'
payload.mkdir()
archive = pathlib.Path(args.archive).resolve()
assert hashlib.sha256(archive.read_bytes()).hexdigest() == args.sha256.lower()
with zipfile.ZipFile(archive) as z:
    assert all((payload / f).resolve().is_relative_to(payload) for f in z.namelist())
    z.extractall(payload)
manifest = json.loads((payload / 'cli-package.json').read_text(encoding='utf-8-sig'))
assert manifest['runtime'] == 'linux-x64' and manifest['selfContained']
for asset in manifest['assets']:
    file = payload / asset['path']
    assert file.resolve().is_relative_to(payload)
    assert hashlib.sha256(file.read_bytes()).hexdigest().upper() == asset['sha256'].upper()
for name in ['automaton', 'Automaton.Cli']:
    (payload / name).chmod(0o755)
exe = str(payload / manifest['entryPoint'])
fill = volume / 'owned-fill.bin'
state = {'requests': 0, 'enospc': False, 'freeAtFailure': None, 'providerError': None}
checks = []
mounted = False
server = None
started = time.monotonic()
env = dict(os.environ)
env.update(AUTOMATON_CLI_HOME=str(volume / 'profile'), AUTOMATON_CONNECTION_MODE='None',
           DOTNET_ROOT=str(root / 'missing-runtime'), DOTNET_MULTILEVEL_LOOKUP='0')


def check(name, valid):
    assert valid, name
    checks.append(name)
    print('PASS ' + name, flush=True)


def invoke(label, *words):
    child = subprocess.Popen([exe, *words], cwd=workspace, env=env, stdin=subprocess.DEVNULL,
                             stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, start_new_session=True)
    try:
        out, err = child.communicate(timeout=90)
    except BaseException:
        try:
            os.killpg(child.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
        child.communicate()
        raise
    (results / (label + '.stdout')).write_text(out, encoding='utf-8')
    (results / (label + '.stderr')).write_text(err, encoding='utf-8')
    return child.returncode, out, err


class Provider(http.server.BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'

    def log_message(self, *_):
        pass

    def do_POST(self):
        try:
            assert self.path == '/v1/chat/completions'
            size = int(self.headers['Content-Length'])
            assert size < 2 * 1024 * 1024
            request = json.loads(self.rfile.read(size))
            state['requests'] += 1
            assert state['requests'] == 1 and request['model'] == 'enospc-model'
            try:
                with fill.open('wb', buffering=0) as output:
                    while True:
                        output.write(b'x' * 65536)
            except OSError as error:
                if error.errno != errno.ENOSPC:
                    raise
                state['enospc'] = True
                state['freeAtFailure'] = shutil.disk_usage(volume).free
            answer = 'SYNTHETIC_ENOSPC_REPLY ' + 'x' * 32768
            frames = [
                {'choices': [{'index': 0, 'delta': {'role': 'assistant', 'content': answer}, 'finish_reason': None}]},
                {'choices': [{'index': 0, 'delta': {}, 'finish_reason': 'stop'}]},
            ]
            body = ''.join('data: ' + json.dumps(frame) + '\n\n' for frame in frames).encode() + b'data: [DONE]\n\n'
            self.send_response(200)
            self.send_header('Content-Type', 'text/event-stream')
            self.send_header('Content-Length', str(len(body)))
            self.send_header('Connection', 'close')
            self.end_headers()
            self.wfile.write(body)
            self.wfile.flush()
        except BaseException as error:
            state['providerError'] = type(error).__name__ + ': ' + str(error)
            raise


report = {'status': 'running', 'checks': checks, 'fixtureRoot': str(root), 'packageSha256': args.sha256,
          'scope': 'Native Linux; kernel ENOSPC on an isolated 8 MiB tmpfs profile. Synthetic provider only; not physical power-loss certification.'}
try:
    subprocess.run(['sudo', 'mount', '-t', 'tmpfs', '-o',
                    f'size=8m,mode=0700,uid={os.getuid()},gid={os.getgid()}', 'tmpfs', str(volume)], check=True)
    mounted = True
    check('private profile volume has a bounded capacity independent of the system disk',
          os.path.ismount(volume) and shutil.disk_usage(volume).total == 8 * 1024 * 1024)
    server = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Provider)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    definition = root / 'providers.json'
    definition.write_text(json.dumps({'providers': {'fixture': {'type': 'openai-compatible',
        'baseUrl': f'http://127.0.0.1:{server.server_port}/v1', 'defaultModel': 'enospc-model',
        'apiKey': 'synthetic-private-key'}}}), encoding='utf-8')
    for label, words in [
        ('import', ['config', 'import-providers', '--file', str(definition), '--provider', 'fixture', '--format', 'json']),
        ('select', ['models', 'set', '--provider', 'fixture', '--model', 'enospc-model', '--format', 'json']),
    ]:
        code, _, _ = invoke(label, *words)
        check('native profile setup succeeds: ' + label, code == 0)
    code, out, err = invoke('full-run', 'run', 'Reply using no tools.', '--cwd', str(workspace),
                            '--timeout', '60', '--format', 'json')
    result = json.loads(out)
    report['run'] = {key: value for key, value in result.items() if key != 'answer'}
    check('synthetic response is delivered only after kernel ENOSPC',
          state['requests'] == 1 and state['enospc'] and state['freeAtFailure'] == 0 and state['providerError'] is None)
    check('native run reports persistence failure instead of successful completion',
          code == 1 and result['exitCode'] == 1 and result['status'] == 'failed'
          and result.get('error', '').startswith('Work could not be saved:'))
    check('storage failure never retries the logical model input', state['requests'] == 1)
    fill.unlink()
    code, out, _ = invoke('after-space', 'config', 'set', 'theme', 'Forest', '--format', 'json')
    check('a fresh CLI writer succeeds after capacity is restored', code == 0)
    connection = sqlite3.connect(volume / 'profile/configcli.db')
    try:
        integrity = connection.execute('PRAGMA integrity_check').fetchall()
    finally:
        connection.close()
    check('profile database remains intact after real ENOSPC', integrity == [('ok',)])
    code, out, _ = invoke('recovery', 'chat', 'recovery', result['runId'], '--format', 'json')
    report['recoveryExitCode'] = code
    report['recovery'] = json.loads(out)
    recovery = report['recovery'].get('data', {})
    check('recovery inspection retains a persisted snapshot without replaying a model turn',
          code == 0 and recovery.get('snapshot') is not None and state['requests'] == 1)
    code, out, _ = invoke('restore-copy', 'chat', 'recover', result['runId'], '--resolution', 'keep-both',
                          '--review', recovery['token'], '--yes', '--name', 'Recovered ENOSPC fixture', '--format', 'json')
    report['keepBothRefusal'] = json.loads(out)
    check('keep-both refuses a missing saved counterpart without replaying the model',
          code == 2 and report['keepBothRefusal'].get('error', '').startswith('No saved version exists to keep.')
          and state['requests'] == 1)
    code, out, _ = invoke('recovery-after-refusal', 'chat', 'recovery', result['runId'], '--format', 'json')
    after_refusal = json.loads(out)
    check('refused keep-both preserves the exact checkpoint review',
          code == 0 and after_refusal['data']['token'] == recovery['token'])
    code, out, _ = invoke('recover', 'chat', 'recover', result['runId'], '--format', 'json')
    report['recovered'] = json.loads(out)
    check('ordinary first-turn recovery restores its checkpoint without model replay', code == 0 and state['requests'] == 1)
    connection = sqlite3.connect(volume / 'profile/configcli.db')
    try:
        copies = connection.execute('SELECT Id,State FROM ConversationState WHERE Id=?', (result['runId'],)).fetchall()
        after_integrity = connection.execute('PRAGMA integrity_check').fetchall()
    finally:
        connection.close()
    check('recovered original state preserves one exact input and database integrity', len(copies) == 1 and after_integrity == [('ok',)]
          and sum(1 for message in json.loads(copies[0][1]).get('Messages', json.loads(copies[0][1]).get('messages', []))
                  if message.get('Role', message.get('role')) == 'user'
                  and message.get('Content', message.get('content')) == 'Reply using no tools.') == 1)
    check('storage fault preserves unrelated workspace files',
          (workspace / 'keep.txt').read_text(encoding='utf-8') == 'Preserve workspace sentinel.')
    shutil.copytree(volume / 'profile', results / 'profile-after-enospc')
    report['status'] = 'passed'
except BaseException as error:
    report.update(status='failed', error=type(error).__name__ + ': ' + str(error))
    raise
finally:
    cleanup_errors = []
    if server:
        try:
            server.shutdown()
            server.server_close()
        except Exception as error:
            cleanup_errors.append('Provider shutdown: ' + str(error))
    try:
        if fill.exists():
            fill.unlink()
    except Exception as error:
        cleanup_errors.append('Private filler cleanup: ' + str(error))
    if mounted:
        try:
            unmount = subprocess.run(['sudo', 'umount', str(volume)], capture_output=True, text=True)
            report['privateMountRemoved'] = unmount.returncode == 0 and not os.path.ismount(volume)
            if not report['privateMountRemoved']:
                cleanup_errors.append('Private tmpfs unmount failed: ' + unmount.stderr.strip())
        except Exception as error:
            cleanup_errors.append('Private tmpfs unmount: ' + str(error))
    if cleanup_errors:
        report.update(status='failed', cleanupErrors=cleanup_errors)
    report['provider'] = state
    report['elapsedSeconds'] = round(time.monotonic() - started, 3)
    (results / 'enospc-result.json').write_text(json.dumps(report, indent=2), encoding='utf-8')
    if cleanup_errors:
        raise RuntimeError('; '.join(cleanup_errors))
