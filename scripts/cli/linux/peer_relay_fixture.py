"""Synthetic loopback TLS/HMAC relay for native CLI acceptance, never a product server.

The bounded WebSocket subset follows RFC 6455 sections 4.2 and 5.2
(https://www.rfc-editor.org/rfc/rfc6455). It accepts
only native fixture traffic and records admission/routing rather than executing
commands, tools or models. Its private certificate is pinned only in the test profile.
"""
import base64
import datetime
import hashlib
import hmac
import http.server
import json
import pathlib
import re
import secrets
import socket
import sqlite3
import ssl
import struct
import subprocess
import threading
import uuid


class PeerRelay:
    peer = 'fixture-peer'
    other = 'fixture-other'
    master = 'fixture-relay'
    key = 'native-pty-fixture-pairing-key'
    project = 'native-peer-project'
    state = 'native-peer-state'
    second_state = 'native-peer-state-b'

    def __init__(self, root, memory_pages=False, openssl='openssl', chat_creation=False):
        self.messages = []
        self.connections = []
        self.failures = []
        self.turns = []
        self.injected_disconnects = []
        self.question_answers = []
        self.question_cancellations = []
        self.mode = 'online'
        self.chat_creation = chat_creation
        self.created_chats = []
        self.allowed_creations = 1
        self.hold_created_fetches = False
        self.held_created_fetches = []
        self.tree_revision = 1
        if chat_creation:
            self.project = str(uuid.uuid4())
        self.memory = None
        if memory_pages:
            from peer_memory_fixture import PeerMemoryScenario
            self.memory = PeerMemoryScenario(self)
        self.chats = {
            self.state: {'name': 'Peer alpha', 'model': 'peer-fixture-model', 'folder': '/peer/project/subfolder', 'revision': 1,
                'messages': [{'id': 'initial-a', 'role': 'assistant', 'content': 'Native peer transcript ready.'}]},
            self.second_state: {'name': 'Peer beta', 'model': 'peer-secondary-model', 'folder': '/peer/project/secondary', 'revision': 1,
                'messages': [{'id': 'initial-b', 'role': 'assistant', 'content': 'Secondary peer transcript ready.'}]},
        }
        cert, key = pathlib.Path(root) / 'relay.crt', pathlib.Path(root) / 'relay.key'
        subprocess.run([openssl, 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-keyout', str(key),
            '-out', str(cert), '-days', '1', '-subj', '/CN=localhost'], check=True, capture_output=True, timeout=30)
        key.chmod(0o600)
        self.pin = hashlib.sha256(ssl.PEM_cert_to_DER_cert(cert.read_text())).hexdigest().upper()
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.minimum_version = ssl.TLSVersion.TLSv1_2
        context.load_cert_chain(cert, key)
        owner = self

        class Handler(http.server.BaseHTTPRequestHandler):
            protocol_version = 'HTTP/1.1'

            def log_message(self, *_):
                pass

            def do_GET(self):
                assert self.path == '/ws'
                assert self.headers.get('Upgrade', '').lower() == 'websocket'
                assert self.headers.get('Sec-WebSocket-Version') == '13'
                accept = base64.b64encode(hashlib.sha1((self.headers['Sec-WebSocket-Key'] + '258EAFA5-E914-47DA-95CA-C5AB0DC85B11').encode()).digest()).decode()
                self.send_response(101)
                self.send_header('Upgrade', 'websocket')
                self.send_header('Connection', 'Upgrade')
                self.send_header('Sec-WebSocket-Accept', accept)
                self.end_headers()
                self.close_connection = True
                self.connection.settimeout(120)

                def send_frame(opcode, data):
                    prefix = bytes([0x80 | opcode])
                    length = len(data)
                    prefix += bytes([length]) if length < 126 else b'\x7e' + struct.pack('!H', length) if length <= 65535 else b'\x7f' + struct.pack('!Q', length)
                    self.wfile.write(prefix + data)
                    self.wfile.flush()

                def exact(count):
                    data = self.rfile.read(count)
                    if len(data) != count:
                        raise EOFError()
                    return data

                def read():
                    collected = bytearray()
                    first = True
                    while True:
                        a, b = exact(2)
                        assert not a & 0x70, 'Unexpected WebSocket extension'
                        final, opcode = bool(a & 0x80), a & 15
                        assert b & 0x80, 'Client frame was not masked'
                        length = b & 127
                        if length == 126:
                            length = struct.unpack('!H', exact(2))[0]
                        elif length == 127:
                            length = struct.unpack('!Q', exact(8))[0]
                        assert length <= 1024 * 1024 and len(collected) + length <= 1024 * 1024
                        mask = exact(4)
                        data = bytes(value ^ mask[i % 4] for i, value in enumerate(exact(length)))
                        if opcode == 8:
                            send_frame(8, data)
                            return None
                        if opcode == 9:
                            send_frame(10, data)
                            continue
                        if opcode == 10:
                            continue
                        assert opcode == (1 if first else 0), 'Only text fixture requests are permitted'
                        collected.extend(data)
                        first = False
                        if final:
                            message = json.loads(collected)
                            assert message['v'] == 1
                            assert len(owner.messages) < 4096, 'Fixture request allowance exceeded'
                            owner.messages.append(message)
                            return message

                def send(kind, body, client, source=None, reply=None):
                    envelope = {'v': 1, 'id': str(uuid.uuid4()), 'type': kind, 'sourceDeviceId': source or owner.master,
                        'targetDeviceId': client, 'body': body, 'crc': 0}
                    if reply is not None:
                        envelope['replyTo'] = reply
                    send_frame(1, json.dumps(envelope, ensure_ascii=False, separators=(',', ':')).encode())

                def transcript_reply(state, client, query):
                    chat = owner.chats[state]
                    transcript = {'stateId': state, 'sessionId': state, 'displayName': chat['name'],
                        'directory': chat['folder'], 'worktree': '/peer/project', 'revision': chat['revision'],
                        'resolvedModelId': chat['model'], 'messages': chat['messages']}
                    send('session_event', {'kind': 'status', 'chunk': json.dumps(transcript, ensure_ascii=False)}, client, source=owner.peer, reply=query)

                record = {'client': None, 'authenticated': False, 'closed': False, 'hello': None}
                pending_turn = None
                pending_question = None
                closed_questions = set()
                owner.connections.append(record)
                try:
                    hello = read()
                    assert hello is not None and hello['type'] == 'register_hello'
                    client = hello['sourceDeviceId']
                    record.update(client=client, hello=hello['body'])
                    nonce = base64.b64encode(secrets.token_bytes(32)).decode()
                    send('auth_challenge', {'nonce': nonce, 'algorithm': 'HMACSHA256'}, client, reply=hello['id'])
                    auth = read()
                    assert auth is not None and auth['type'] == 'auth_response' and auth['sourceDeviceId'] == client
                    timestamp = auth['body']['timestampUtc']
                    match = re.fullmatch(r'(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(?:\.(\d{1,7}))?Z', timestamp)
                    assert match, 'Expected UTC DateTime wire format'
                    roundtrip = match[1] + '.' + (match[2] or '').ljust(7, '0') + 'Z'
                    when = datetime.datetime.fromisoformat(timestamp.replace('Z', '+00:00'))
                    assert abs((datetime.datetime.now(datetime.timezone.utc) - when).total_seconds()) <= 60
                    expected = base64.b64encode(hmac.new(owner.key.encode(), f'v1|{nonce}|{client}|{roundtrip}'.encode(), hashlib.sha256).digest()).decode()
                    assert hmac.compare_digest(expected, auth['body']['signature']), 'Native pairing proof did not verify'
                    record['authenticated'] = True
                    send('register_ack', {'masterDeviceId': owner.master}, client, reply=auth['id'])
                    devices = [{'deviceId': device, 'deviceName': name, 'role': role, 'platform': 'fixture',
                        'status': 'offline' if device == owner.peer and owner.mode == 'offline' else 'online', 'capabilities': ['topology']}
                        for device, name, role in [(owner.master, 'Fixture relay', 'master'), (client, 'Native client', 'slave'),
                            (owner.peer, 'Selected peer', 'slave'), (owner.other, 'Unselected peer', 'slave')]]
                    send('topology_snapshot', {'masterDeviceId': owner.master, 'devices': devices}, client)
                    # Valid but forbidden inbound hosting requests. Neither should
                    # produce a response or invoke the local model/command host.
                    send('get_tree', {'ifRevisionGreaterThan': 0}, client, source=owner.other)
                    send('session_input', {'kind': 'text', 'text': '__native_no_hosting_probe__'}, client, source=owner.peer)
                    while True:
                        message = read()
                        if message is None:
                            break
                        kind = message['type']
                        assert message['sourceDeviceId'] == client
                        if kind == 'ping':
                            send('pong', {'ok': True}, client, reply=message['id'])
                            continue
                        assert message.get('targetDeviceId') == owner.peer, 'Native client contacted an unselected destination or published local state'
                        assert kind in ['get_tree', 'session_input', 'session_cancel', 'session_close', 'session_event', 'remember_search', 'remember_get'], 'Native client served or published unexpected traffic'
                        if kind in ['remember_search', 'remember_get']:
                            assert owner.memory is not None, 'Unexpected bounded memory request'
                            send(kind + '_response', owner.memory.reply(kind, message['body']), client, source=owner.peer, reply=message['id'])
                        elif kind == 'get_tree':
                            snapshot = {'projects': [{'id': owner.project, 'name': 'Remote project', 'path': '/peer/project', 'threadCount': len(owner.chats)}],
                                'threads': [{'id': state, 'name': chat['name'], 'projectId': owner.project,
                                    'projectName': 'Remote project', 'projectPath': '/peer/project'} for state, chat in owner.chats.items()]}
                            send('tree_response', {'revision': owner.tree_revision, 'sessionId': 'native-peer-session', 'isEmpty': False, 'snapshot': snapshot}, client, source=owner.peer, reply=message['id'])
                        elif kind == 'session_cancel':
                            if pending_turn is not None:
                                assert message['body']['requestId'] == pending_turn, 'Cancelled the wrong active peer turn'
                                if pending_question is not None:
                                    owner.question_cancellations.append(pending_turn)
                                    closed_questions.add(pending_question['id'])
                                    pending_question = None
                                pending_turn = None
                        elif kind == 'session_event':
                            event = message['body']
                            assert event['kind'] == 'question_response' and event['stream'] == 'question_response'
                            answer = json.loads(event['chunk'])
                            assert message.get('replyTo') == answer['requestId']
                            if answer['requestId'] in closed_questions:
                                assert answer['response'].get('timedOut'), 'A cancelled question received a late confirmed answer'
                                continue
                            assert pending_question is not None and answer['requestId'] == pending_question['id']
                            if pending_question['cancel'] and answer['response'].get('timedOut'):
                                continue  # Legacy unanswered reply may precede the whole-turn cancellation control.
                            expected = [] if pending_question['free'] else ['Linux', 'Windows'] if pending_question['multiple'] else ['Windows']
                            assert not answer['response'].get('timedOut') and answer['response']['selectedOptions'] == expected, 'Unexpected fixture question answer: ' + json.dumps(answer, ensure_ascii=False)
                            if pending_question['free']:
                                assert answer['response']['answer'] == 'Native answer α 😀'
                            owner.question_answers.append(answer['response'])
                            chat = owner.chats[pending_question['state']]
                            chat['revision'] += 1
                            chat['messages'].append({'id': str(uuid.uuid4()), 'role': 'assistant',
                                'content': 'Native text answer complete.' if pending_question['free'] else 'Native multiple-choice answer complete.' if pending_question['multiple'] else 'Native single-choice answer complete.'})
                            transcript_reply(pending_question['state'], client, pending_turn)
                            closed_questions.add(pending_question['id'])
                            pending_question = None
                            pending_turn = None
                        elif kind == 'session_input':
                            body = message['body']
                            if body.get('kind') == 'text' and owner.chat_creation:
                                assert body.get('text') == f'thread new {owner.project} --json', 'Wrong project or unexpected remote command'
                                assert len(owner.created_chats) < owner.allowed_creations, 'Remote creation was replayed'
                                state = str(uuid.uuid4())
                                owner.chats[state] = {'name': 'Native created chat', 'model': 'peer-fixture-model',
                                    'folder': '/peer/project', 'revision': 1, 'messages': []}
                                owner.created_chats.append(state)
                                owner.tree_revision += 1
                                descriptor = {'Id': state, 'Name': 'Native created chat', 'ProjectId': owner.project,
                                    'ProjectName': 'Remote project', 'ProjectPath': '/peer/project', 'AutomationEnabled': False}
                                send('session_event', {'kind': 'status', 'chunk': json.dumps(descriptor)}, client, source=owner.peer, reply=message['id'])
                                continue
                            assert body['stateId'] in owner.chats, 'Wrong native peer chat'
                            if body['kind'] == 'conversation_get' and owner.hold_created_fetches and body['stateId'] in owner.created_chats:
                                owner.held_created_fetches.append(body['stateId'])
                                continue  # Deliberately leave the correlated read pending until the client quits.
                            chat = owner.chats[body['stateId']]
                            if body['kind'] == 'conversation_suggest_reply':
                                send('session_event', {'kind': 'status', 'chunk': json.dumps({'suggestion': None, 'skippedReason': 'No fixture predictor'})},
                                    client, source=owner.peer, reply=message['id'])
                                continue
                            if body['kind'] == 'conversation_send_streaming':
                                assert pending_turn is None, 'New peer turn started before cancellation'
                                owner.turns.append(body)
                                chat['revision'] += 1
                                if body['userMessage'] in ['Native single-choice question', 'Native multiple-choice question', 'Native free-text question', 'Native cancel-question probe']:
                                    multiple = body['userMessage'] == 'Native multiple-choice question'
                                    free = body['userMessage'] == 'Native free-text question'
                                    pending_turn = message['id']
                                    pending_question = {'id': str(uuid.uuid4()), 'state': body['stateId'], 'multiple': multiple, 'free': free,
                                        'cancel': body['userMessage'] == 'Native cancel-question probe'}
                                    chat['messages'].append({'id': str(uuid.uuid4()), 'role': 'user', 'content': body['userMessage']})
                                    request = {'requestId': pending_question['id'], 'request': {
                                        'question': 'Native enter a text answer' if free else 'Native choose multiple targets' if multiple else 'Native choose one target',
                                        'options': [] if free else [{'label': 'Linux'}, {'label': 'Windows'}], 'multiSelect': multiple}}
                                    send('session_event', {'kind': 'output', 'stream': 'question_request', 'chunk': json.dumps(request)},
                                        client, source=owner.peer, reply=pending_turn)
                                    continue
                                held = body['userMessage'] == 'Native cancellation probe'
                                reply_text = ('Native peer waiting for cancellation.' if held else
                                    'Native peer resumed after cancellation.' if body['userMessage'] == 'Native peer follow-up after cancellation' else
                                    'Native peer text before disconnect.' if body['userMessage'] == 'Native disconnect probe' else
                                    'Native peer resumed after reconnect.' if body['userMessage'] == 'Native follow-up after reconnect' else
                                    'Native question flow resumed.' if body['userMessage'] == 'Native question flow follow-up' else
                                    'Secondary peer turn complete.' if body['stateId'] == owner.second_state else
                                    'Native peer turn complete α 😀.')
                                chat['messages'].extend([
                                    {'id': str(uuid.uuid4()), 'role': 'user', 'content': body['userMessage']},
                                    {'id': str(uuid.uuid4()), 'role': 'assistant', 'content': reply_text}])
                                chunk = base64.b64encode(reply_text.encode('utf-8')).decode('ascii')
                                send('session_event', {'kind': 'output', 'stream': 'text', 'textSeq': 1, 'chunk': chunk}, client, source=owner.peer, reply=message['id'])
                                if body['userMessage'] == 'Native disconnect probe':
                                    owner.injected_disconnects.append(message['id'])
                                    record['injectedDisconnect'] = True
                                    # Input was accepted but no final transcript is
                                    # acknowledged before this relay interruption.
                                    send_frame(8, struct.pack('!H', 1011) + b'Native relay interruption')
                                    break
                                if held:
                                    pending_turn = message['id']
                                    continue
                            else:
                                assert body['kind'] == 'conversation_get', 'Unexpected native peer command'
                            transcript_reply(body['stateId'], client, message['id'])
                except (EOFError, BrokenPipeError, ConnectionResetError, socket.timeout, ssl.SSLError):
                    pass
                except BaseException as error:
                    owner.failures.append(type(error).__name__ + ': ' + str(error))
                finally:
                    record['closed'] = True

        self.server = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Handler)
        self.server.daemon_threads = True
        self.server.socket = context.wrap_socket(self.server.socket, server_side=True)
        self.port = self.server.server_port
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def configure(self, profile):
        with sqlite3.connect(pathlib.Path(profile) / 'configcli.db') as database:
            config = {'mode': 'Slave', 'auth': {'sharedKey': self.key}, 'slave': {'server': '127.0.0.1', 'port': self.port}, 'master': {}}
            database.execute("INSERT INTO Config(Key,Value,UpdatedAt) VALUES('connection_config',?,'fixture') ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value", [json.dumps(config)])
            database.execute("INSERT INTO Settings(Key,Value,UpdatedAt) VALUES(?,?,'fixture') ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value", [f'cli_relay_certificate_pin:wss://127.0.0.1:{self.port}', self.pin])

    def close(self):
        self.server.shutdown()
        self.server.server_close()
