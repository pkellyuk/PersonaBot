"""Diagnose byte forwarding through owned OpenSSH/ConPTY, without the CLI."""
import argparse
import base64
import json
import os
import pathlib
import queue
import re
import shlex
import time
from conpty import ConPty

p = argparse.ArgumentParser()
p.add_argument('--vm-root', required=True)
p.add_argument('--results', required=True)
p.add_argument('--console-probe-exe', help='Optional owned guest Console.ReadKey diagnostic executable')
args = p.parse_args()
vm = pathlib.Path(args.vm_root).resolve()
state = json.loads((vm / 'vm-running.json').read_text(encoding='utf-8-sig'))
assert state['privateFixture'] and pathlib.Path(state['root']).resolve() == vm
results = pathlib.Path(args.results).resolve(); results.mkdir(parents=True, exist_ok=False)
parts = [b'\x01', 'Native multiline first α 😀'.encode(), b'\x0a',
         b'Second line with navigation letters n s q'] * 20
expected = b''.join(parts)
if args.console_probe_exe:
    assert args.console_probe_exe.startswith('/home/cli-test/') and '..' not in pathlib.PurePosixPath(args.console_probe_exe).parts
    parts = [b'x', b'\x0a', b'y', b'\x01', b'\x0a', b'z', b'Z']
remote = '''import os,tty,time,select,json,base64,sys
expected=base64.b64decode(sys.argv[1]);tty.setraw(0)
os.write(1,b'\\r\\nFORWARDING-READY\\r\\n');received=b'';deadline=time.monotonic()+30
while len(received)<len(expected) and time.monotonic()<deadline:
 if select.select([0],[],[],.2)[0]:
  chunk=os.read(0,len(expected)-len(received))
  if not chunk:break
  received+=chunk
result={'status':'passed' if received==expected else 'failed','expectedBytes':len(expected),'actualBytes':len(received),'linefeeds':received.count(b'\\n'),'expectedLinefeeds':expected.count(b'\\n'),'actualBase64':base64.b64encode(received).decode()}
os.write(1,('\\r\\nFORWARDING-RESULT '+json.dumps(result)+'\\r\\n').encode());sys.exit(0 if received==expected else 1)
'''
ssh = str(pathlib.Path(os.environ['WINDIR']) / 'System32/OpenSSH/ssh.exe')
command = [ssh, '-F', str(vm / 'empty-ssh-config'), '-i', str(vm / 'client-key'), '-p', str(state['sshPort']),
           '-o', 'BatchMode=yes', '-o', 'IdentitiesOnly=yes', '-o', 'IdentityAgent=none', '-o', 'StrictHostKeyChecking=yes',
           '-o', 'UserKnownHostsFile=' + str(vm / 'known-hosts'), '-o', 'GlobalKnownHostsFile=NUL', '-o', 'ConnectTimeout=10',
           '-tt', 'cli-test@127.0.0.1', shlex.join([args.console_probe_exe] if args.console_probe_exe else
                                               ['python3', '-c', remote, base64.b64encode(expected).decode()])]
transport = None; raw = bytearray(); replies = 0
summary = {'status': 'running', 'scope': 'Owned ConPTY/OpenSSH to raw guest PTY bytes; no CLI/model/peer/clipboard. Not Console.ReadKey or terminal UI acceptance.'}
if args.console_probe_exe:
    summary['scope'] = 'Owned ConPTY/OpenSSH to native guest Console.ReadKey probe; no CLI/model/peer/clipboard.'


def read():
    global replies
    if transport.error: raise transport.error
    try:
        data = transport.output_queue.get(timeout=.1)
        if data: raw.extend(data)
    except queue.Empty: pass
    queries = raw.count(b'\x1b[6n')
    while replies < queries:
        transport.send(b'\x1b[1;1R'); replies += 1


def until(predicate, label, seconds=60):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        read()
        if predicate(): return
        assert transport.poll() is None, label + ': SSH exited early'
    raise TimeoutError(label)


try:
    transport = ConPty(command, str(results), dict(os.environ))
    until(lambda: b'FORWARDING-READY\r\n' in raw, 'Raw guest ready')
    for part in parts: transport.send(part)
    until(lambda: re.search(rb'FORWARDING-RESULT (\{[^\r\n]+\})\r\n', raw), 'Raw guest result')
    result = json.loads(re.search(rb'FORWARDING-RESULT (\{[^\r\n]+\})\r\n', raw)[1])
    summary.update(result)
    until(lambda: transport.poll() is not None, 'Normal SSH exit', seconds=20)
    summary['sshExitCode'] = transport.poll()
    assert result['status'] == 'passed' and transport.poll() == 0
    print(json.dumps({key: value for key, value in summary.items() if key != 'actualBase64'}), flush=True)
except BaseException as error:
    summary.update(status='failed', error=type(error).__name__ + ': ' + str(error)); raise
finally:
    if transport is not None: transport.close()
    (results / 'forwarding.vt').write_bytes(raw)
    (results / 'forwarding.json').write_text(json.dumps(summary, indent=2), encoding='utf-8')
