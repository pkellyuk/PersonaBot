using System.Text;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;

namespace PersonaBot.Android;

/// <summary>
/// The provider API key, encrypted with an AES-GCM key that lives in Android Keystore and never
/// leaves it. The stored value is base64 of the 12-byte IV followed by the ciphertext.
/// </summary>
public sealed class AndroidKeyStore : IKeyStore
{
    private const string Provider = "AndroidKeyStore";
    private const string Alias = "personabot-api-key";
    private const string Transformation = "AES/GCM/NoPadding";

    public string Protect(string plain)
    {
        ArgumentNullException.ThrowIfNull(plain);
        var cipher = Cipher.GetInstance(Transformation) ?? throw new InvalidOperationException("AES-GCM is unavailable.");
        cipher.Init(CipherMode.EncryptMode, Key());
        var iv = cipher.GetIV() ?? throw new InvalidOperationException("The cipher produced no IV.");
        var sealedBytes = cipher.DoFinal(Encoding.UTF8.GetBytes(plain)) ?? [];
        return Convert.ToBase64String([.. iv, .. sealedBytes]);
    }

    public string Unprotect(string protectedValue)
    {
        ArgumentException.ThrowIfNullOrEmpty(protectedValue);
        var all = Convert.FromBase64String(protectedValue);
        if (all.Length <= 12)
        {
            throw new ArgumentException("The protected API key is damaged.", nameof(protectedValue));
        }
        var cipher = Cipher.GetInstance(Transformation) ?? throw new InvalidOperationException("AES-GCM is unavailable.");
        cipher.Init(CipherMode.DecryptMode, Key(), new GCMParameterSpec(128, all[..12]));
        return Encoding.UTF8.GetString(cipher.DoFinal(all[12..]) ?? []);
    }

    private static IKey Key()
    {
        var store = KeyStore.GetInstance(Provider) ?? throw new InvalidOperationException("Android Keystore is unavailable.");
        store.Load(null);
        if (store.GetKey(Alias, null) is IKey existing)
        {
            return existing;
        }
        global::Android.Util.Log.Info("PersonaBot", "Creating the credential encryption key.");
        var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, Provider) ?? throw new InvalidOperationException("No AES key generator.");
        generator.Init(new KeyGenParameterSpec.Builder(Alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
            .SetKeySize(256)
            .Build());
        return generator.GenerateKey() ?? throw new InvalidOperationException("Android Keystore did not create a key.");
    }
}
