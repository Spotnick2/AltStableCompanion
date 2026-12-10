using System.Text.Json;
using System.Text.Json.Serialization;

namespace AltStableCompanion.Core;

/// <summary>A character found by name: its Warcraft Logs id, and the region, slug and name it was found under.</summary>
public sealed record LogsLookup(long WclId, string Region, string Slug, string Name);

/// <summary>
/// The per-alt override (#109): the Warcraft Logs character to use instead, by id or by name,
/// and the name Warcraft Logs gave it once asked.
/// </summary>
public sealed record LogsOverride(LogsTarget Target, string? Name = null, long? WclId = null);

/// <summary>
/// What the Companion keeps of Warcraft Logs, in <c>warcraftlogs.json</c> in its data folder:
/// each alt's lookup, override and last good entry, keyed by GUID. The real answers stay here and
/// in the generated addon, on this PC: never in a log or diagnostics. A file that cannot be read
/// starts over empty: everything in it is asked for again.
/// </summary>
public sealed class WarcraftLogsCache
{
    public const string FileName = "warcraftlogs.json";

    public Dictionary<string, LogsLookup> Lookups { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, LogsOverride> Overrides { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, LogsEntry> Entries { get; init; } = new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string PathIn(string dataDir) => Path.Combine(dataDir, FileName);

    /// <summary>The cache, or an empty one with <paramref name="problem"/> set when the file is there but unreadable.</summary>
    public static WarcraftLogsCache Load(string dataDir, out string? problem)
    {
        problem = null;
        var path = PathIn(dataDir);
        try
        {
            if (!File.Exists(path)) return new WarcraftLogsCache();
            var cache = JsonSerializer.Deserialize<WarcraftLogsCache>(File.ReadAllBytes(path), Options);
            if (cache is null) throw new JsonException();
            // Keys are GUIDs: the file the game runs is written from them.
            return new WarcraftLogsCache
            {
                Lookups = Safe(cache.Lookups),
                Overrides = Safe(cache.Overrides),
                Entries = Safe(cache.Entries),
            };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            problem = ex.GetType().Name;
            return new WarcraftLogsCache();
        }
    }

    private static Dictionary<string, T> Safe<T>(Dictionary<string, T>? d) where T : class =>
        new((d ?? []).Where(kv => ManifestWriter.IsSafeKey(kv.Key) && kv.Value is not null), StringComparer.Ordinal);

    public void Save(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var path = PathIn(dataDir);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(this, Options));
        File.Move(tmp, path, overwrite: true);
    }
}
