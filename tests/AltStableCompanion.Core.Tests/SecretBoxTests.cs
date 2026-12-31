using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace AltStableCompanion.Core.Tests;

public class SecretBoxTests
{
    // Every test but one: a key of the run's own, never the Keychain's.
    [ModuleInitializer]
    internal static void OwnKey()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        SecretBox.MacKey = _ => key;
    }

    [Fact]
    public void A_box_opens_with_its_key_and_purpose_only()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32), plain = "a secret"u8.ToArray();
        var box = SecretBox.Seal(plain, "one"u8.ToArray(), key);
        Assert.Equal(plain, SecretBox.Open(box, "one"u8.ToArray(), key));
        Assert.NotEqual(box, SecretBox.Seal(plain, "one"u8.ToArray(), key));      // a nonce of its own
        Assert.ThrowsAny<CryptographicException>(() => SecretBox.Open(box, "two"u8.ToArray(), key));
        Assert.ThrowsAny<CryptographicException>(() => SecretBox.Open(box, "one"u8.ToArray(), RandomNumberGenerator.GetBytes(32)));
        box[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => SecretBox.Open(box, "one"u8.ToArray(), key));
        Assert.ThrowsAny<CryptographicException>(() => SecretBox.Open([1, 2, 3], "one"u8.ToArray(), key));
    }

    [Fact]
    public void The_keychain_makes_one_key_and_gives_it_back()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var service = "AltStable Companion test " + Guid.NewGuid().ToString("N");
        Assert.Null(MacKeychain.Key(service, create: false));
        try
        {
            var key = MacKeychain.Key(service, create: true);
            Assert.Equal(32, key!.Length);
            Assert.Equal(key, MacKeychain.Key(service, create: true));
            Assert.Equal(key, MacKeychain.Key(service, create: false));
        }
        finally
        {
            using var p = Process.Start(new ProcessStartInfo("/usr/bin/security", ["delete-generic-password", "-s", service])
            { RedirectStandardOutput = true, RedirectStandardError = true });
            p!.WaitForExit();
        }
    }
}
