using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PersonaBot.Mac;

internal interface IKeychainBackend
{
    void Add(string account, byte[] value);
    byte[] Read(string account);
    void Delete(string account);
}

/// <summary>Settings contain an opaque reference, never the secret. No subprocess receives it.</summary>
public sealed class KeychainKeyStore : IKeyStore
{
    private const string Prefix = "keychain:PersonaBot:";
    private readonly IKeychainBackend _backend;
    private readonly object _gate = new();
    // Keep successful unlocks in memory for this process, just like provider credentials.
    private readonly Dictionary<string, string> _unlocked = new(StringComparer.Ordinal);

    public KeychainKeyStore() : this(new NativeKeychain()) { }

    internal KeychainKeyStore(IKeychainBackend backend)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
    }

    public string Protect(string plain)
    {
        ArgumentException.ThrowIfNullOrEmpty(plain);
        MacLog.Write("KeychainKeyStore.Protect enter");
        var account = Guid.NewGuid().ToString("N");
        var bytes = Encoding.UTF8.GetBytes(plain);
        try
        {
            _backend.Add(account, bytes);
            MacLog.Write("KeychainKeyStore.Protect exit: stored in Keychain");
            var reference = Prefix + account;
            lock (_gate) _unlocked[reference] = plain;
            return reference;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public string Unprotect(string protectedValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedValue);
        if (!protectedValue.StartsWith(Prefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(protectedValue[Prefix.Length..], "N", out _))
        {
            throw new ArgumentException("Invalid PersonaBot Keychain reference.", nameof(protectedValue));
        }
        // Serialize reads so concurrent callers cannot open duplicate authorization dialogs.
        lock (_gate)
        {
            if (_unlocked.TryGetValue(protectedValue, out var cached)) return cached;
            MacLog.Write("KeychainKeyStore.Unprotect enter");
            var bytes = _backend.Read(protectedValue[Prefix.Length..]);
            try
            {
                var value = Encoding.UTF8.GetString(bytes);
                _unlocked[protectedValue] = value;
                MacLog.Write("KeychainKeyStore.Unprotect exit");
                return value;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
    }
}

/// <summary>Security.framework calls keep API keys out of process arguments and shell parsers.</summary>
internal sealed class NativeKeychain : IKeychainBackend
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string Core = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private static readonly nint SecurityHandle = NativeLibrary.Load(Security);
    private static readonly nint CoreHandle = NativeLibrary.Load(Core);

    private static nint Constant(nint library, string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(library, name));

    public void Add(string account, byte[] value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        ArgumentNullException.ThrowIfNull(value);
        MacLog.Write("NativeKeychain.Add enter");
        using var query = new Query(account);
        query.Data(value);
        Check(SecItemAdd(query.Dictionary(), 0), "save");
        MacLog.Write("NativeKeychain.Add exit");
    }

    public byte[] Read(string account)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        MacLog.Write("NativeKeychain.Read enter");
        using var query = new Query(account);
        query.Pair("kSecReturnData", Constant(CoreHandle, "kCFBooleanTrue"));
        Check(SecItemCopyMatching(query.Dictionary(), out var data), "read");
        try
        {
            var length = checked((int)CFDataGetLength(data));
            if (length is < 0 or > 1048576)
            {
                throw new IOException("Unexpected Keychain item size.");
            }
            var bytes = new byte[length];
            Marshal.Copy(CFDataGetBytePtr(data), bytes, 0, length);
            MacLog.Write("NativeKeychain.Read exit");
            return bytes;
        }
        finally
        {
            CFRelease(data);
        }
    }

    public void Delete(string account)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        MacLog.Write("NativeKeychain.Delete enter");
        using var query = new Query(account);
        Check(SecItemDelete(query.Dictionary()), "delete");
        MacLog.Write("NativeKeychain.Delete exit");
    }

    private static void Check(int status, string operation)
    {
        if (status != 0)
        {
            throw new IOException(Loc.Format("Keychain {0} failed (OSStatus {1}). Check app/session permissions and that your login Keychain is unlocked. The key was not saved to settings.", operation, status));
        }
    }

    private sealed class Query : IDisposable
    {
        private readonly List<nint> _owned = [];
        private readonly List<nint> _keys = [];
        private readonly List<nint> _values = [];

        public Query(string account)
        {
            Pair("kSecClass", Constant(SecurityHandle, "kSecClassGenericPassword"));
            Pair("kSecAttrService", Text("PersonaBot"));
            Pair("kSecAttrAccount", Text(account));
        }

        private nint Own(nint pointer)
        {
            if (pointer == 0)
            {
                throw new IOException("Could not allocate a Keychain query.");
            }
            _owned.Add(pointer);
            return pointer;
        }

        private nint Text(string text) => Own(CFStringCreateWithCString(0, text, 0x08000100));

        public void Pair(string key, nint value)
        {
            _keys.Add(Constant(SecurityHandle, key));
            _values.Add(value);
        }

        public void Data(byte[] data) => Pair("kSecValueData", Own(CFDataCreate(0, data, data.Length)));

        public nint Dictionary() => Own(CFDictionaryCreate(0, _keys.ToArray(), _values.ToArray(), _keys.Count, 0, 0));

        public void Dispose()
        {
            for (var i = _owned.Count - 1; i >= 0; i--)
            {
                CFRelease(_owned[i]);
            }
        }
    }

    [DllImport(Security)] private static extern int SecItemAdd(nint attributes, nint result);
    [DllImport(Security)] private static extern int SecItemCopyMatching(nint query, out nint result);
    [DllImport(Security)] private static extern int SecItemDelete(nint query);
    [DllImport(Core)] private static extern nint CFStringCreateWithCString(nint allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, uint encoding);
    [DllImport(Core)] private static extern nint CFDataCreate(nint allocator, byte[] bytes, nint length);
    [DllImport(Core)] private static extern nint CFDataGetLength(nint data);
    [DllImport(Core)] private static extern nint CFDataGetBytePtr(nint data);
    [DllImport(Core)] private static extern nint CFDictionaryCreate(nint allocator, nint[] keys, nint[] values, nint count, nint keyCallbacks, nint valueCallbacks);
    [DllImport(Core)] private static extern void CFRelease(nint value);
}
