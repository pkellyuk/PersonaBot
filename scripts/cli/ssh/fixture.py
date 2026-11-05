"""Loopback-only SSH compatibility fixture. Commands are canned; no shell runs."""
import base64
import hashlib
import json
import pathlib
import socket
import sys
import threading
import time

sys.path.insert(0, sys.argv[1])
import paramiko

root = pathlib.Path(sys.argv[2])
host_key = paramiko.RSAKey.generate(2048)
client_key = paramiko.RSAKey.generate(2048)
client_key.write_private_key_file(str(root / "client-key"))
fingerprint = base64.b64encode(hashlib.sha256(host_key.asbytes()).digest()).decode().rstrip("=")
records_lock = threading.Lock()
records = []


class Server(paramiko.ServerInterface):
    def __init__(self):
        self.ready = threading.Event()
        self.command = None

    def get_allowed_auths(self, username):
        return "password,publickey"

    def check_auth_password(self, username, password):
        return paramiko.AUTH_SUCCESSFUL if username == "fixture" and password == "fixture-only" else paramiko.AUTH_FAILED

    def check_auth_publickey(self, username, key):
        return paramiko.AUTH_SUCCESSFUL if username == "fixture" and key.asbytes() == client_key.asbytes() else paramiko.AUTH_FAILED

    def check_channel_request(self, kind, channel_id):
        return paramiko.OPEN_SUCCEEDED if kind == "session" else paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED

    def check_channel_exec_request(self, channel, command):
        self.command = command.decode("utf-8", errors="strict")
        with records_lock:
            records.append(self.command)
            (root / "commands.json").write_text(json.dumps(records), encoding="utf-8")
        self.ready.set()
        return True


def serve(client):
    transport = paramiko.Transport(client)
    try:
        transport.add_server_key(host_key)
        server = Server()
        transport.start_server(server=server)
        channel = transport.accept(4)
        if channel is None or not server.ready.wait(4):
            return
        if server.command == "fixture-wait":
            while transport.is_active():
                time.sleep(0.05)
            return
        if server.command not in ("fixture-ok", "fixture-exit7"):
            channel.send_exit_status(127)
        else:
            channel.sendall(b"fixture stdout: unicode \xce\xb1\n")
            channel.sendall_stderr(b"fixture stderr\n")
            channel.send_exit_status(7 if server.command == "fixture-exit7" else 0)
        channel.shutdown_write()
        channel.close()
    except (EOFError, OSError, paramiko.SSHException):
        pass  # Expected when testing pin/auth rejection and timeout/disconnect.
    finally:
        transport.close()
        client.close()


listener = socket.socket()
listener.bind(("127.0.0.1", 0))
listener.listen(8)
listener.settimeout(1)
(root / "ready.json").write_text(json.dumps({"port": listener.getsockname()[1], "fingerprint": fingerprint}), encoding="utf-8")
deadline = time.monotonic() + 120
while time.monotonic() < deadline:
    try:
        client, _ = listener.accept()
    except socket.timeout:
        continue
    threading.Thread(target=serve, args=(client,), daemon=True).start()
listener.close()
