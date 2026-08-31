"""Minimal raw-X11 XTEST client: move the pointer and click, no xdotool needed."""
import socket, struct, sys

def pad(n): return (4 - n % 4) % 4

class X:
    def __init__(self, display_num):
        self.s = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        self.s.connect(f"/tmp/.X11-unix/X{display_num}")
        self.seq = 0
        self._setup()

    def _recv(self, n):
        buf = b""
        while len(buf) < n:
            chunk = self.s.recv(n - len(buf))
            if not chunk:
                raise RuntimeError("X server closed the connection")
            buf += chunk
        return buf

    def _setup(self):
        # Connection setup: little-endian, protocol 11.0, no auth.
        self.s.sendall(struct.pack("<BxHHHHxx", 0x6c, 11, 0, 0, 0))
        head = self._recv(8)
        success, _, major, minor, length = struct.unpack("<BBHHH", head)
        body = self._recv(length * 4)
        if success != 1:
            raise RuntimeError(f"X setup refused: {body[:head[1]]!r}")

        (release, self.rid_base, self.rid_mask, motion_buf, vendor_len,
         max_req, num_screens, num_formats) = struct.unpack("<IIIIHHBB", body[:22])
        # The fixed part of the setup reply is 32 bytes; the vendor string and
        # the pixmap FORMATs sit between it and the first SCREEN.
        off = 32 + vendor_len + pad(vendor_len) + 8 * num_formats
        self.root = struct.unpack("<I", body[off:off + 4])[0]
        self.seq = 1

    def query_extension(self, name):
        raw = name.encode()
        n = len(raw)
        req = struct.pack("<BxHHxx", 98, 2 + (n + pad(n)) // 4, n) + raw + b"\0" * pad(n)
        self.s.sendall(req)
        self.seq += 1
        reply = self._recv(32)
        present, major_opcode = reply[8], reply[9]
        if not present:
            raise RuntimeError(f"X extension {name} is not present")
        return major_opcode

    def fake_input(self, xtest_opcode, evt_type, detail, x=0, y=0, delay=0):
        # XTestFakeInput: minor opcode 2, 9-word request.
        req = struct.pack("<BBHBBxxIIxxxxxxxxhhxxxxxxxx",
                          xtest_opcode, 2, 9, evt_type, detail, delay, self.root, x, y)
        assert len(req) == 36, len(req)
        self.s.sendall(req)
        self.seq += 1

    def sync(self):
        # GetInputFocus round-trips, flushing everything queued before it.
        self.s.sendall(struct.pack("<BxH", 43, 1))
        self.seq += 1
        self._recv(32)


MOTION, PRESS, RELEASE = 6, 4, 5

if __name__ == "__main__":
    disp, x, y = sys.argv[1], int(sys.argv[2]), int(sys.argv[3])
    conn = X(disp)
    xtest = conn.query_extension("XTEST")
    conn.fake_input(xtest, MOTION, 0, x, y)
    conn.sync()
    conn.fake_input(xtest, PRESS, 1)
    conn.sync()
    conn.fake_input(xtest, RELEASE, 1)
    conn.sync()
    print(f"clicked ({x}, {y}) on :{disp}")
