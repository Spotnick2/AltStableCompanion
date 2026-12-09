using System.Security.Cryptography;
using System.Text.Json;

namespace AltStableCompanion.Core;

/// <summary>Where a player's own API client stands, never the client itself.</summary>
public enum ApiClientState
{
    None,
    /// <summary>Saved, and not refused this run.</summary>
    Saved,
    /// <summary>A file this Windows user cannot decrypt: enter the client again.</summary>
    Unreadable,
    /// <summary>Refused this run; the app carries on without it.</summary>
    Refused,
    /// <summary>Removed, but its file could not be deleted: not used, now or at the next start.</summary>
    NotDeleted,
}

/// <summary>
/// A player's own API client (an id and a secret), kept with DPAPI for this Windows user in one
/// file of the data folder: the Battle.net client (#63) and the Warcraft Logs client (#109).
/// Never shown again once saved, never logged, never in diagnostics. A file this user cannot
/// decrypt (a data folder copied from another Windows account) reads as unreadable.
/// </summary>
internal static class ApiClientFile
{
    /// <summary>The id and secret, or null: none saved, or <paramref name="unreadable"/>.</summary>
    public static (string Id, string Secret)? Load(string path, byte[] entropy, out bool unreadable)
    {
        unreadable = false;
        try
        {
            if (!File.Exists(path)) return null;
            if (!OperatingSystem.IsWindows()) { unreadable = true; return null; }
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), entropy, DataProtectionScope.CurrentUser);
            var saved = JsonSerializer.Deserialize<Saved>(plain);
            if (saved is { Id: { Length: > 0 } id, Secret: { Length: > 0 } secret }) return (id, secret);
            unreadable = true;
            return null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or IOException or UnauthorizedAccessException)
        {
            unreadable = true;
            return null;
        }
    }

    public static void Save(string path, byte[] entropy, string id, string secret)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("the client is kept with Windows' DPAPI");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var plain = JsonSerializer.SerializeToUtf8Bytes(new Saved(id, secret));
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, ProtectedData.Protect(plain, entropy, DataProtectionScope.CurrentUser));
        File.Move(tmp, path, overwrite: true);
    }

    public static void Remove(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }

    private sealed record Saved(string Id, string Secret);
}
