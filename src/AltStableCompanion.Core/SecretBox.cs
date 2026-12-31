using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AltStableCompanion.Core;

/// <summary>
/// Encrypts the player's own secrets (API clients, the Google sign-in) for this user of this
/// computer. The files stay the app's; only what opens them belongs to the system: DPAPI on
/// Windows, a random key in the login Keychain on a Mac (#115). <c>purpose</c> ties a file to
/// what it holds, so one renamed over another doesn't open. Everything that can go wrong is a
/// <see cref="CryptographicException"/>, or a <see cref="PlatformNotSupportedException"/> on a
/// system with neither.
/// </summary>
internal static class SecretBox
{
    private const int NonceSize = 12, TagSize = 16;

    /// <summary>The Mac's key, made when asked to. The tests give their own: a test run must not touch the Keychain.</summary>
    internal static Func<bool, byte[]?> MacKey { get; set; } = MacKeychain.AppKey;

    public static byte[] Protect(byte[] plain, byte[] purpose)
    {
        if (OperatingSystem.IsWindows()) return ProtectedData.Protect(plain, purpose, DataProtectionScope.CurrentUser);
        RequireMac();
        return Seal(plain, purpose, MacKey(true) ?? throw new CryptographicException("no key in the Keychain"));
    }

    public static byte[] Unprotect(byte[] box, byte[] purpose)
    {
        if (OperatingSystem.IsWindows()) return ProtectedData.Unprotect(box, purpose, DataProtectionScope.CurrentUser);
        RequireMac();
        return Open(box, purpose, MacKey(false) ?? throw new CryptographicException("no key in the Keychain"));
    }

    private static void RequireMac()
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("secrets are kept with Windows' DPAPI or a Mac's Keychain");
    }

    /// <summary>nonce, tag, ciphertext (AES-256-GCM).</summary>
    internal static byte[] Seal(byte[] plain, byte[] purpose, byte[] key)
    {
        var box = new byte[NonceSize + TagSize + plain.Length];
        RandomNumberGenerator.Fill(box.AsSpan(0, NonceSize));
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(box.AsSpan(0, NonceSize), plain, box.AsSpan(NonceSize + TagSize), box.AsSpan(NonceSize, TagSize), purpose);
        return box;
    }

    internal static byte[] Open(byte[] box, byte[] purpose, byte[] key)
    {
        if (box.Length < NonceSize + TagSize) throw new CryptographicException("too short to be a saved secret");
        var plain = new byte[box.Length - NonceSize - TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(box.AsSpan(0, NonceSize), box.AsSpan(NonceSize + TagSize), box.AsSpan(NonceSize, TagSize), plain, purpose);
        return plain;
    }
}

/// <summary>
/// One 256-bit key in the login Keychain, by the plain C functions: deprecated but present, and
/// they need no CoreFoundation dictionaries. macOS asks the player before another program, or a
/// build signed differently, may read it.
/// </summary>
internal static class MacKeychain
{
    internal const string Service = "AltStable Companion";
    private const string Account = "key";
    private const int KeySize = 32, NotFound = -25300, Duplicate = -25299;
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";

    private static readonly Lock Gate = new();
    private static byte[]? _key;

    /// <summary>The app's key, read once a run; null when there is none and <paramref name="create"/> is false.</summary>
    public static byte[]? AppKey(bool create)
    {
        lock (Gate) return _key ??= Key(Service, create);
    }

    internal static byte[]? Key(string service, bool create)
    {
        if (Find(service) is { } found) return found;
        if (!create) return null;
        var key = RandomNumberGenerator.GetBytes(KeySize);
        byte[] s = Encoding.UTF8.GetBytes(service), a = Encoding.UTF8.GetBytes(Account);
        var status = SecKeychainAddGenericPassword(0, (uint)s.Length, s, (uint)a.Length, a, (uint)key.Length, key, 0);
        if (status == 0) return key;
        // Another copy of the app made it first: that one is the key.
        if (status == Duplicate && Find(service) is { } theirs) return theirs;
        throw new CryptographicException($"the Keychain did not take the key (status {status})");
    }

    private static byte[]? Find(string service)
    {
        byte[] s = Encoding.UTF8.GetBytes(service), a = Encoding.UTF8.GetBytes(Account);
        var status = SecKeychainFindGenericPassword(0, (uint)s.Length, s, (uint)a.Length, a, out var length, out var data, 0);
        if (status == NotFound) return null;
        // Refused by the player, or a locked Keychain: not "none", or a new key would be made over it.
        if (status != 0) throw new CryptographicException($"the Keychain did not give the key (status {status})");
        try
        {
            if (length != KeySize) throw new CryptographicException("the Keychain's key has another size");
            var key = new byte[length];
            Marshal.Copy(data, key, 0, key.Length);
            return key;
        }
        finally
        {
            _ = SecKeychainItemFreeContent(0, data);
        }
    }

    [DllImport(Security)]
    private static extern int SecKeychainAddGenericPassword(nint keychain, uint serviceLength, byte[] service,
        uint accountLength, byte[] account, uint passwordLength, byte[] password, nint item);

    [DllImport(Security)]
    private static extern int SecKeychainFindGenericPassword(nint keychain, uint serviceLength, byte[] service,
        uint accountLength, byte[] account, out uint passwordLength, out nint password, nint item);

    [DllImport(Security)]
    private static extern int SecKeychainItemFreeContent(nint attributes, nint data);
}
