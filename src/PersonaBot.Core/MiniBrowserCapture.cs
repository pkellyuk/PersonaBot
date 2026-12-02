namespace PersonaBot;

/// <summary>Reads only the active Firefox window, never the desktop framebuffer.</summary>
public static class MiniBrowserCapture
{
    public sealed record WindowFrame(string Window, int Pid, byte[] Png);
    private const string FrameMarker = "PB_BROWSER_PNG ";
    private const int MaximumBase64Length = 59000;

    public static Task<WindowFrame?> ReadAsync(IGuestShell shell, GuestAccount account, WindowFrame? pinned) =>
        ReadAsync(shell, account.User, pinned, account.Display,
            account.Display is { } display ? account.DisplayAuthority(display) : null);

    internal static async Task<WindowFrame?> ReadAsync(IGuestShell shell, string user, WindowFrame? pinned,
        int? display = null, string? authority = null)
    {
        // The serial shell serializes commands and caps total output at 64,000 characters.
        var xAuthority = authority == null ? "" : $"XAUTHORITY={GuestShellText.Quote(authority)} ";
        var output = await shell.ExecuteAsync(
            $"timeout -s KILL 4s env DISPLAY=:{display ?? 0} {xAuthority}python3 -I - {GuestShellText.Quote(user)} " +
            $"{GuestShellText.Quote(pinned?.Window ?? "")} {pinned?.Pid ?? 0} <<'PB_BROWSER_END'\n" +
            Script + "\nPB_BROWSER_END", CancellationToken.None);
        return ParseFrame(output, pinned);
    }

    public static WindowFrame? ParseFrame(string output, WindowFrame? pinned = null)
    {
        var line = output.Split('\n').FirstOrDefault(line => line.StartsWith(FrameMarker, StringComparison.Ordinal));
        if (line == null) return null;
        var parts = line[FrameMarker.Length..].Trim().Split(' ', 3);
        if (parts.Length != 3 || parts[2].Length > MaximumBase64Length ||
            !parts[0].StartsWith("0x", StringComparison.Ordinal) || parts[0].Length is < 3 or > 10 ||
            !uint.TryParse(parts[0].AsSpan(2), System.Globalization.NumberStyles.AllowHexSpecifier, null, out var xid) || xid == 0 ||
            !int.TryParse(parts[1], out var pid) || pid <= 0 ||
            (pinned != null && (pinned.Window != parts[0] || pinned.Pid != pid))) return null;
        try
        {
            var bytes = Convert.FromBase64String(parts[2]);
            return bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ? new(parts[0], pid, bytes) : null;
        }
        catch (FormatException) { return null; }
    }

    // XComposite returns this window's backing pixmap, not a rectangular crop of the shared
    // screen. Other apps, notifications and menus from other windows must never appear here.
    private const string Script = """
import base64, ctypes as c, os, pwd, re, struct, subprocess, sys, zlib

def prop(*args):
    return subprocess.check_output(['xprop', *args], text=True, stderr=subprocess.DEVNULL)

window = sys.argv[2]
if not window:
    match = re.search(r'_NET_ACTIVE_WINDOW[^\n]*?(0x[0-9a-fA-F]+)', prop('-root', '_NET_ACTIVE_WINDOW'))
    if not match or int(match[1], 16) == 0:
        sys.exit(0)
    window = match[1]
info = prop('-id', window, 'WM_CLASS', '_NET_WM_PID')
kind = re.search(r'WM_CLASS[^\n]*=\s*"[^"]*",\s*"(firefox(?:-esr)?)"', info, re.I)
pid = re.search(r'_NET_WM_PID\(CARDINAL\) = (\d+)', info)
if not kind or not pid:
    sys.exit(0)
if int(sys.argv[3]) and int(sys.argv[3]) != int(pid[1]):
    sys.exit(0)
proc = '/proc/' + pid[1]
if os.stat(proc).st_uid != pwd.getpwnam(sys.argv[1]).pw_uid:
    sys.exit(0)
if os.path.basename(os.readlink(proc + '/exe')).lower() not in ('firefox', 'firefox-esr', 'firefox-bin'):
    sys.exit(0)

class Image(c.Structure):
    _fields_ = [('width', c.c_int), ('height', c.c_int), ('xoffset', c.c_int), ('format', c.c_int),
        ('data', c.c_void_p), ('byte_order', c.c_int), ('bitmap_unit', c.c_int), ('bitmap_bit_order', c.c_int),
        ('bitmap_pad', c.c_int), ('depth', c.c_int), ('stride', c.c_int), ('bits', c.c_int),
        ('red', c.c_ulong), ('green', c.c_ulong), ('blue', c.c_ulong)]

x, comp = c.CDLL('libX11.so.6'), c.CDLL('libXcomposite.so.1')
def bind(lib, name, result, *args):
    fn = getattr(lib, name)
    fn.restype, fn.argtypes = result, args
    return fn
P, U, I, N = c.c_void_p, c.c_ulong, c.c_int, c.c_uint
display = bind(x, 'XOpenDisplay', P, c.c_char_p)(None)
if not display:
    sys.exit(0)
w = int(window, 16)
# Automatic redirection is released when this connection exits.
bind(comp, 'XCompositeRedirectWindow', None, P, U, I)(display, w, 0)
pix = bind(comp, 'XCompositeNameWindowPixmap', U, P, U)(display, w)
root, left, top, width, height, border, depth = U(), I(), I(), N(), N(), N(), N()
addr = c.byref
geometry = bind(x, 'XGetGeometry', I, P, U, c.POINTER(U), c.POINTER(I), c.POINTER(I),
    c.POINTER(N), c.POINTER(N), c.POINTER(N), c.POINTER(N))
if not geometry(display, pix, *map(addr, (root, left, top, width, height, border, depth))):
    sys.exit(0)
if not (1 <= width.value and 1 <= height.value and width.value * height.value <= 16_777_216):
    sys.exit(0)
image = bind(x, 'XGetImage', c.POINTER(Image), P, U, I, I, N, N, U, I)(
    display, pix, 0, 0, width.value, height.value, U(-1).value, 2)
if not image:
    sys.exit(0)
try:
    f = image.contents
    # XGetImage on a pixmap can omit the visual's RGB masks. The guest's standard
    # depth-24/32, little-endian format is BGRA; reject known different formats.
    if f.depth not in (24, 32) or f.bits != 32 or f.byte_order != 0 or (
            f.red, f.green, f.blue) not in ((0, 0, 0), (0xff0000, 0xff00, 0xff)):
        sys.exit(0)
    raw = c.string_at(f.data, f.stride * f.height)
    def chunk(kind, data):
        return struct.pack('>I', len(data)) + kind + data + struct.pack('>I', zlib.crc32(kind + data))
    for max_width, max_height in [(520, 310), (400, 240), (300, 180), (220, 132), (160, 96)]:
        scale = min(1, max_width / f.width, max_height / f.height)
        dw, dh = max(1, round(f.width * scale)), max(1, round(f.height * scale))
        offsets = [4 * min(f.width - 1, i * f.width // dw) for i in range(dw)]
        scan = bytearray()
        for j in range(dh):
            scan.append(0)
            start = (j * f.height // dh) * f.stride
            for i in offsets:
                b, g, r = raw[start+i:start+i+3]
                scan.extend((r, g, b))
        png = b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', dw, dh, 8, 2, 0, 0, 0))
        png += chunk(b'IDAT', zlib.compress(scan, 5)) + chunk(b'IEND', b'')
        encoded = base64.b64encode(png)
        if len(encoded) <= 59000:
            print('PB_BROWSER_PNG ' + window + ' ' + pid[1] + ' ' + encoded.decode('ascii'))
            break
finally:
    bind(x, 'XDestroyImage', I, c.POINTER(Image))(image)
    bind(x, 'XFreePixmap', I, P, U)(display, pix)
    bind(x, 'XCloseDisplay', I, P)(display)
""";
}
