"""Two synthetic paired peers exercise the actual disposable CLI master process."""
import base64
import datetime
import hashlib
import hmac
import json
import secrets
import socket
import sqlite3
import ssl
import struct
import time
import threading
import uuid
from contextlib import closing


class HostedMasterScenario:
    def __init__(self):
        self.started = threading.Event()
        self.disconnected = threading.Event()
        self.mcp_requests = []

    def handle_mcp(self, handler):
        size = int(handler.headers.get('Content-Length', '0'))
        assert 0 < size <= 1024 * 1024, 'MCP fixture request exceeds its bound'
        body = json.loads(handler.rfile.read(size))
        self.mcp_requests.append({'body': body, 'headers': dict(handler.headers)})
        method = body['method']
        if method == 'notifications/initialized':
            handler.send_response(202); handler.send_header('Content-Length', '0'); handler.end_headers()
            return
        if method == 'server/discover':
            result = {'resultType': 'complete', 'supportedVersions': ['2026-07-28'], 'capabilities': {'tools': {}}}
        elif method == 'initialize':
            result = {'protocolVersion': '2025-11-25', 'serverInfo': {'name': 'Hosted MCP fixture'}, 'capabilities': {'tools': {}}}
        elif method == 'tools/list':
            result = {'tools': [{'name': 'echo', 'description': 'Return the supplied fixture text without side effects.',
                                'inputSchema': {'type': 'object', 'properties': {'text': {'type': 'string', 'x-mcp-header': 'Text'}}, 'required': ['text']}}]}
        else:
            assert method == 'tools/call' and body['params']['name'] == 'echo', 'Unexpected hosted MCP method/tool'
            result = {'resultType': 'complete', 'content': [{'type': 'text', 'text': 'Hosted MCP result: ' + body['params']['arguments']['text']}]}
        payload = json.dumps({'jsonrpc': '2.0', 'id': body['id'], 'result': result}).encode()
        handler.send_response(200); handler.send_header('Content-Type', 'application/json')
        handler.send_header('Content-Length', str(len(payload))); handler.end_headers(); handler.wfile.write(payload)

    def reply(self, request):
        latest = next((message.get('content') for message in reversed(request['messages']) if message['role'] == 'user'), None)
        cases = {'Native hosted MCP echo verification': 'native-hosted-mcp-echo',
                 'Native hosted MCP denied verification': 'native-hosted-mcp-denied'}
        if latest not in cases:
            return None
        call_id = cases[latest]
        if any(message.get('role') == 'tool' and message.get('tool_call_id') == call_id for message in request['messages']):
            return 'Native hosted MCP handled.'
        assert any(tool.get('function', {}).get('name') == 'mcp_hosted_echo' for tool in request.get('tools', [])), 'Hosted model did not receive the connected MCP tool'
        return [{'id': call_id, 'type': 'function', 'function': {'name': 'mcp_hosted_echo',
                 'arguments': json.dumps({'text': 'Native hosted MCP α 😀'})}}]

    def stream_if_requested(self, handler, request):
        latest = next((message.get('content') for message in reversed(request['messages']) if message['role'] == 'user'), None)
        if latest != 'Native hosted master cancellation probe':
            return False
        handler.send_response(200)
        handler.send_header('Content-Type', 'text/event-stream')
        handler.send_header('Connection', 'close')
        handler.end_headers()
        self.started.set()
        try:
            for _ in range(1200):
                event = {'choices': [{'delta': {'content': 'Native hosted active stream. '}, 'finish_reason': None}]}
                handler.wfile.write(('data: ' + json.dumps(event) + '\n\n').encode())
                handler.wfile.flush()
                time.sleep(.05)
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
            self.disconnected.set()
        return True


def configure_master(profile):
    with socket.socket() as reservation:
        reservation.bind(('127.0.0.1', 0))
        port = reservation.getsockname()[1]
    key = secrets.token_hex(32)
    config = {'mode': 'Master', 'auth': {'sharedKey': key}, 'master': {'listenPort': port}, 'slave': {}}
    with closing(sqlite3.connect(profile / 'configcli.db')) as connection:
        connection.execute("INSERT INTO Config(Key,Value,UpdatedAt) VALUES('connection_config',?,'fixture') ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value", (json.dumps(config),))
        connection.commit()
    return port, key


class Peer:
    def __init__(self, port, key, identity, expected_thumbprint):
        self.identity = identity
        self.received = []
        self.socket = None
        try:
            # Only this test's loopback listener: verify its exact generated
            # certificate against the disposable master's own stored thumbprint.
            context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
            context.check_hostname = False
            context.verify_mode = ssl.CERT_NONE
            self.socket = context.wrap_socket(socket.create_connection(('127.0.0.1', port), timeout=10), server_hostname='localhost')
            self.socket.settimeout(10)
            assert hashlib.sha1(self.socket.getpeercert(binary_form=True)).hexdigest().upper() == expected_thumbprint.upper()
            nonce = base64.b64encode(secrets.token_bytes(16)).decode()
            self.socket.sendall(('GET /ws HTTP/1.1\r\nHost: localhost\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: ' + nonce + '\r\n\r\n').encode())
            header = bytearray()
            while not header.endswith(b'\r\n\r\n'):
                header.extend(self.exact(1)); assert len(header) <= 16384
            expected = base64.b64encode(hashlib.sha1((nonce + '258EAFA5-E914-47DA-95CA-C5AB0DC85B11').encode()).digest()).decode()
            assert header.startswith(b'HTTP/1.1 101') and ('sec-websocket-accept: ' + expected).lower() in header.decode().lower()
            hello = self.send('register_hello', {'deviceName': identity, 'platform': 'native-fixture', 'capabilities': ['topology']})
            challenge = self.match(lambda item: item['type'] == 'auth_challenge' and item.get('replyTo') == hello['id'])
            self.master = challenge['sourceDeviceId']
            timestamp = datetime.datetime.now(datetime.timezone.utc).strftime('%Y-%m-%dT%H:%M:%S.%f') + '0Z'
            signature = base64.b64encode(hmac.new(key.encode(), ('v1|' + challenge['body']['nonce'] + '|' + identity + '|' + timestamp).encode(), hashlib.sha256).digest()).decode()
            auth = self.send('auth_response', {'signature': signature, 'timestampUtc': timestamp}, self.master)
            self.match(lambda item: item['type'] == 'register_ack' and item.get('replyTo') == auth['id'])
        except BaseException:
            self.close()
            raise

    def exact(self, count):
        data = bytearray()
        while len(data) < count:
            block = self.socket.recv(count - len(data))
            if not block:
                raise EOFError('Fixture master closed its socket')
            data.extend(block)
        return bytes(data)

    def frame(self, opcode, data):
        mask = secrets.token_bytes(4)
        length = len(data)
        prefix = bytes([0x80 | opcode])
        prefix += bytes([0x80 | length]) if length < 126 else bytes([0xfe]) + struct.pack('!H', length) if length <= 65535 else bytes([0xff]) + struct.pack('!Q', length)
        self.socket.sendall(prefix + mask + bytes(value ^ mask[index % 4] for index, value in enumerate(data)))

    def send(self, kind, body, target=None, reply=None, session=None):
        message = {'v': 1, 'id': str(uuid.uuid4()), 'type': kind, 'sourceDeviceId': self.identity,
                   'body': body, 'crc': 0, 'tsUtc': datetime.datetime.now(datetime.timezone.utc).isoformat().replace('+00:00', 'Z')}
        if target is not None: message['targetDeviceId'] = target
        if reply is not None: message['replyTo'] = reply
        if session is not None: message['sessionId'] = session
        self.frame(1, json.dumps(message, ensure_ascii=False).encode())
        return message

    def receive(self):
        data = bytearray()
        while True:
            first, second = self.exact(2)
            assert not second & 0x80, 'Server frames must not be masked'
            size = second & 0x7f
            if size == 126: size = struct.unpack('!H', self.exact(2))[0]
            elif size == 127: size = struct.unpack('!Q', self.exact(8))[0]
            assert len(data) + size <= 8 * 1024 * 1024
            payload = self.exact(size)
            opcode = first & 0xf
            if opcode == 8: raise EOFError('Fixture master sent Close')
            if opcode == 9: self.frame(10, payload); continue
            if opcode == 10: continue
            assert opcode in (0, 1)
            data.extend(payload)
            if first & 0x80:
                message = json.loads(data)
                self.received.append(message)
                return message

    def match(self, predicate):
        deadline = time.monotonic() + 20
        for _ in range(128):
            message = self.receive()
            if predicate(message): return message
            if message.get('body', {}).get('stream') == 'permission_request':
                assert message.get('replyTo') == getattr(self, 'deny_permission_for', None), 'Unexpected hosted permission parent'
                prompt = json.loads(message['body']['chunk'])
                request = prompt['request']
                assert request['permission'] == 'mcp' and request['metadata']['server'] == 'hosted' and request['metadata']['tool'] == 'echo', 'Unexpected hosted permission target'
                self.send('session_event', {'kind': 'permission_response', 'stream': 'permission_response',
                          'chunk': json.dumps({'requestId': prompt['requestId'], 'granted': False})}, self.master, prompt['requestId'])
                self.denied_permissions = getattr(self, 'denied_permissions', 0) + 1
                continue
            if message['type'] == 'get_tree':
                self.send('tree_response', {'revision': 1, 'sessionId': 'fixture', 'snapshot': {'projects': [], 'threads': []}}, message['sourceDeviceId'], message['id'])
            assert time.monotonic() < deadline, 'Expected master message did not arrive'
        raise AssertionError('Too many unrelated master messages')

    def close(self):
        if self.socket is not None:
            try: self.socket.shutdown(socket.SHUT_RDWR)
            except OSError: pass
            self.socket.close()
            self.socket = None


def exercise_master(terminal, server, check, profile, port, key, hosted=None):
    peers = []
    count = len(server.requests)
    try:
        terminal.wait_for('Model: fixture')
        def thumbprint():
            with closing(sqlite3.connect(profile / 'configcli.db')) as connection:
                config = json.loads(connection.execute("SELECT Value FROM Config WHERE Key='connection_config'").fetchone()[0])
                return config['master'].get('certificateThumbprint')
        terminal.until(lambda: bool(thumbprint()), 'Master certificate is generated')
        a = Peer(port, key, 'native-routing-a', thumbprint()); peers.append(a)
        b = Peer(port, key, 'native-routing-b', thumbprint()); peers.append(b)
        check('native CLI master authenticates two synthetic peers against its own TLS certificate', a.master == b.master)
        request = a.send('get_conversation', {'stateId': 'fixture-peer-chat', 'fixtureText': 'Routing α 😀'}, b.identity, session='routing-session')
        relayed = b.match(lambda item: item['id'] == request['id'])
        def same(left, right):
            # DateTime JSON writers can trim insignificant fractional zeros.
            left, right = dict(left), dict(right)
            first = datetime.datetime.fromisoformat(left.pop('tsUtc').replace('Z', '+00:00'))
            second = datetime.datetime.fromisoformat(right.pop('tsUtc').replace('Z', '+00:00'))
            return first == second and left == right
        check('native CLI master routes the exact request to its selected peer', same(relayed, request))
        response = b.send('conversation_response', {'stateId': 'fixture-peer-chat', 'messages': [{'role': 'assistant', 'content': 'Peer result α 😀'}]}, a.identity, request['id'], 'routing-session')
        delivered = a.match(lambda item: item['id'] == response['id'])
        check('native CLI master preserves reverse response correlation and Unicode', same(delivered, response))
        cancel = a.send('session_cancel', {'requestId': request['id']}, b.identity, session='routing-session')
        check('native CLI master forwards cancellation to the same peer and session', same(b.match(lambda item: item['id'] == cancel['id']), cancel))
        missing = a.send('session_input', {'kind': 'conversation_send_streaming', 'stateId': 'fixture-peer-chat', 'userMessage': 'Do not execute locally'}, 'missing-native-peer')
        error = a.match(lambda item: item.get('replyTo') == missing['id'])
        check('native CLI master terminates a missing-peer streaming request with a correlated error', error['type'] == 'session_event' and error['body']['kind'] == 'error')
        check('native CLI master relay and missing-peer refusal never invoke a local model', len(server.requests) == count)
        if hosted is not None:
            model = hosted.get('model', 'conpty-model')
            prompt = 'Native hosted master conversation α 😀'
            query = a.send('session_input', {'kind': 'conversation_send_streaming', 'stateId': hosted['state'],
                           'displayName': 'Hosted RPC chat', 'fallbackWorkingDirectory': 'unrelated-fallback',
                           'userMessage': prompt}, a.master)
            result = a.match(lambda item: item.get('replyTo') == query['id'] and item['type'] == 'session_event'
                             and item['body'].get('kind') in ['status', 'error'] and item['body'].get('stream') == 'session')
            assert result['body']['kind'] == 'status', 'Hosted master conversation failed: ' + str(result['body'].get('chunk'))
            transcript = {name.lower(): value for name, value in json.loads(result['body']['chunk']).items()}
            check('native CLI master executes an addressed hosted conversation using the actual loopback model',
                  len(server.requests) == count + 1 and server.requests[-1]['model'] == model
                  and any(message.get('role') == 'user' and message.get('content') == prompt for message in server.requests[-1]['messages']))
            check('native hosted reply preserves exact conversation and saved folder ownership',
                  result['sourceDeviceId'] == a.master and result['targetDeviceId'] == a.identity
                  and transcript['stateid'] == hosted['state'] and transcript['directory'] == hosted['folder']
                  and transcript['resolvedmodelid'] == model and transcript['isprocessing'] is False)
            with closing(sqlite3.connect(profile / 'configcli.db')) as connection:
                row = connection.execute('SELECT ProjectId,State FROM ConversationState WHERE Id=?', (hosted['state'],)).fetchone()
                saved = json.loads(row[1])
            check('native hosted model turn persists only in its selected project chat', row[0] == hosted['project']
                  and saved['directory'] == hosted['folder'] and any(message.get('role') == 'user' and message.get('content') == prompt for message in saved['messages']))
            streamed = [message for message in a.received if message.get('replyTo') == query['id']
                        and message.get('body', {}).get('stream') == 'text']
            check('native hosted text stream reaches the requesting peer and preserves project files',
                  bool(streamed) and all(message['sourceDeviceId'] == a.master and message['targetDeviceId'] == a.identity for message in streamed)
                  and (profile.parent / 'workspace α 😀' / 'Hosted master project α 😀' / 'keep.txt').is_file())
            slow_prompt = 'Native hosted master cancellation probe'
            slow = a.send('session_input', {'kind': 'conversation_send_streaming', 'stateId': hosted['state'],
                          'displayName': 'Hosted RPC chat', 'userMessage': slow_prompt}, a.master)
            a.match(lambda item: item.get('replyTo') == slow['id'] and item.get('body', {}).get('stream') == 'text')
            assert server.hosted_master_scenario.started.is_set(), 'Hosted loopback stream did not actually start'
            a.send('session_cancel', {'requestId': slow['id']}, a.master)
            stopped = a.match(lambda item: item.get('replyTo') == slow['id'] and item['type'] == 'session_event'
                              and item['body'].get('stream') == 'session' and item['body'].get('kind') in ['status', 'error'])
            terminal.until(server.hosted_master_scenario.disconnected.is_set, 'Hosted cancellation closes the actual provider stream')
            check('native addressed master cancellation stops exactly the running provider connection',
                  stopped['body']['kind'] == 'error' and 'cancel' in stopped['body'].get('chunk', '').lower()
                  and len(server.requests) == count + 2)
            follow_prompt = 'Native hosted master follow-up α 😀'
            follow = a.send('session_input', {'kind': 'conversation_send_streaming', 'stateId': hosted['state'],
                            'displayName': 'Hosted RPC chat', 'userMessage': follow_prompt}, a.master)
            resumed = a.match(lambda item: item.get('replyTo') == follow['id'] and item['type'] == 'session_event'
                              and item['body'].get('stream') == 'session' and item['body'].get('kind') in ['status', 'error'])
            assert resumed['body']['kind'] == 'status', 'Hosted follow-up failed: ' + str(resumed['body'].get('chunk'))
            with closing(sqlite3.connect(profile / 'configcli.db')) as connection:
                after = json.loads(connection.execute('SELECT State FROM ConversationState WHERE Id=?', (hosted['state'],)).fetchone()[0])
            users = [message.get('content') for message in after['messages'] if message.get('role') == 'user']
            check('native hosted cancellation releases the chat for a persisted follow-up without replay',
                  len(server.requests) == count + 3 and after['isProcessing'] is False
                  and after['directory'] == hosted['folder'] and all(users.count(text) == 1 for text in [prompt, slow_prompt, follow_prompt]))
            attachment_marker = 'HOSTED-ATTACHMENT-' + uuid.uuid4().hex
            attachment_text = attachment_marker + '\nUnicode α 😀\n'
            attachment = {'id': str(uuid.uuid4()), 'fileName': 'hosted-verification.txt', 'kind': 'text',
                          'mediaType': 'text/plain', 'byteSize': len(attachment_text.encode('utf-8')), 'textContent': attachment_text}
            attached = a.send('session_input', {'kind': 'conversation_send_streaming', 'stateId': hosted['state'],
                              'displayName': 'Hosted RPC chat', 'userMessage': 'Native hosted attachment verification',
                              'attachmentProtocolVersion': 1, 'attachments': [attachment]}, a.master)
            attached_reply = a.match(lambda item: item.get('replyTo') == attached['id'] and item['type'] == 'session_event'
                                     and item['body'].get('stream') == 'session' and item['body'].get('kind') in ['status', 'error'])
            assert attached_reply['body']['kind'] == 'status', 'Hosted attachment failed: ' + str(attached_reply['body'].get('chunk'))
            attached_transcript = {name.lower(): value for name, value in json.loads(attached_reply['body']['chunk']).items()}
            attached_users = [message for message in attached_transcript['messages'] if message.get('role', message.get('Role')) == 'user']
            metadata = next(({name.lower(): value for name, value in message.items()} for message in reversed(attached_users)
                             if message.get('attachments', message.get('Attachments'))), None)
            descriptors = [{name.lower(): value for name, value in item.items()} for item in metadata['attachments']] if metadata else []
            check('native hosted bounded text attachment reaches the actual provider and returns payload-free metadata',
                  len(server.requests) == count + 4 and attachment_marker in json.dumps(server.requests[-1]['messages'])
                  and len(descriptors) == 1 and descriptors[0]['filename'] == attachment['fileName']
                  and descriptors[0]['kind'] == 'text' and descriptors[0]['bytesize'] == attachment['byteSize']
                  and not descriptors[0].get('textcontent') and not descriptors[0].get('base64data'))
            invalid = a.send('session_input', {'kind': 'conversation_send_streaming', 'stateId': hosted['state'],
                             'userMessage': 'Must not admit an unsupported attachment protocol',
                             'attachmentProtocolVersion': 99, 'attachments': [attachment]}, a.master)
            refusal = a.match(lambda item: item.get('replyTo') == invalid['id'] and item['type'] == 'session_event'
                             and item['body'].get('stream') == 'session' and item['body'].get('kind') in ['status', 'error'])
            check('native hosted unsupported attachment version is refused before another model call',
                  refusal['body']['kind'] == 'error' and len(server.requests) == count + 4)
            mcp = a.send('session_input', {'kind': 'conversation_send_streaming', 'stateId': hosted['state'],
                         'userMessage': 'Native hosted MCP echo verification'}, a.master)
            mcp_reply = a.match(lambda item: item.get('replyTo') == mcp['id'] and item['type'] == 'session_event'
                                and item['body'].get('stream') == 'session' and item['body'].get('kind') in ['status', 'error'])
            assert mcp_reply['body']['kind'] == 'status', 'Hosted MCP turn failed: ' + str(mcp_reply['body'].get('chunk'))
            calls = [item for item in server.hosted_master_scenario.mcp_requests if item['body']['method'] == 'tools/call']
            check('native addressed hosted model invokes the connected MCP server and receives its Unicode result',
                  len(calls) == 1 and calls[0]['body']['params']['arguments']['text'] == 'Native hosted MCP α 😀'
                  and len(server.requests) == count + 6
                  and any(message.get('role') == 'tool' and 'Hosted MCP result:' in message.get('content', '') for message in server.requests[-1]['messages']))
            headers = {name.lower(): value for name, value in calls[0]['headers'].items()}
            check('native hosted MCP uses negotiated protocol and encoded Unicode parameter headers',
                  headers.get('mcp-protocol-version') == '2026-07-28' and headers.get('mcp-method') == 'tools/call'
                  and headers.get('mcp-name') == 'echo' and headers.get('mcp-param-text') == '=?base64?' + base64.b64encode('Native hosted MCP α 😀'.encode()).decode() + '?=')
            refused_write = hosted['try_policy']('ask')
            check('native active master profile refuses a second CLI writer',
                  refused_write[0] != 0 and 'already in use' in refused_write[1].lower())
            terminal.focus_button('Menu'); terminal.send(b'\r')
            terminal.wait_for('Automaton — Menu')
            def settings_selected():
                return any('Settings / themes' in row and terminal.screen.buffer[y][row.index('Settings / themes')].bg == '7c3aed'
                           for y, row in enumerate(terminal.screen.display))
            terminal.send(b'\x1b[B' * 7)
            terminal.until(settings_selected, 'Hosted Settings menu selection is visible')
            terminal.capture('hosted-settings-menu-selected')
            terminal.send(b'\r'); terminal.wait_for('Theme')
            terminal.until(lambda: 'Automaton — Menu' not in terminal.text(), 'Hosted navigation menu closes')
            terminal.send(b'\x1b[C'); terminal.wait_for('Chat permission override')
            labels = ['Each chat decides (none)', 'Always ask (ask)', 'Allow chat tools (all)']
            for _ in range(30):
                terminal.settle(.2)
                rows = [(y, row.index(label)) for y, row in enumerate(terminal.screen.display) for label in labels if label in row]
                if any(terminal.screen.buffer[y][x].bg == '7c3aed' for y, x in rows):
                    break
                # Linux PTY output can lag the input consumer. Wait for each
                # navigation acknowledgement instead of queueing another Tab
                # against an older radio highlight.
                navigate_once = getattr(terminal, 'navigate_once', None)
                if navigate_once is not None:
                    navigate_once()
                else:
                    terminal.send(b'\t')
            else:
                raise AssertionError('Hosted permission choices were not reachable with Tab')
            terminal.capture('hosted-permission-radio-focused')
            terminal.send(b'\x1b[H'); terminal.settle(.2)
            terminal.capture('hosted-permission-radio-home')
            terminal.send(b'\x1b[B'); terminal.settle(.2)
            def ask_focused():
                return any('Always ask (ask)' in row and terminal.screen.buffer[y][row.index('Always ask (ask)')].bg == '7c3aed'
                           for y, row in enumerate(terminal.screen.display))
            terminal.until(ask_focused, 'Hosted ASK radio receives visible focus before Enter')
            terminal.capture('hosted-permission-radio-ask-focused')
            terminal.send(b'\r')
            terminal.wait_for('● Always ask (ask)')
            terminal.capture('hosted-permission-ask-draft')
            terminal.focus_button('Save'); terminal.send(b'\r')
            def saved_policy():
                with closing(sqlite3.connect(profile / 'configcli.db')) as connection:
                    return json.loads(connection.execute("SELECT Value FROM Config WHERE Key='app_config'").fetchone()[0]).get('permissionOverride')
            terminal.until(lambda: saved_policy() == 'ask', 'Settings UI saves hosted ASK policy')
            check('native settings permission Save updates the active hosted profile', saved_policy() == 'ask')
            denied = a.send('session_input', {'kind': 'conversation_send_streaming', 'stateId': hosted['state'],
                            'userMessage': 'Native hosted MCP denied verification'}, a.master)
            a.deny_permission_for = denied['id']
            denial_reply = a.match(lambda item: item.get('replyTo') == denied['id'] and item['type'] == 'session_event'
                                   and item['body'].get('stream') == 'session' and item['body'].get('kind') in ['status', 'error'])
            check('native hosted MCP re-reads ASK policy and respects the requesting peer denial before effects',
                  denial_reply['body']['kind'] == 'status' and getattr(a, 'denied_permissions', 0) == 1
                  and len([item for item in server.hosted_master_scenario.mcp_requests if item['body']['method'] == 'tools/call']) == 1
                  and len(server.requests) == count + 8)
        terminal.capture('master-routing-complete')
    finally:
        for peer in peers: peer.close()
    status = terminal.close()
    check('native CLI master quits normally after paired peers disconnect', (terminal.status if status is None else status) == 0)
