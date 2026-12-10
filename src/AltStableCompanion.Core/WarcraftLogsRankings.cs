using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AltStableCompanion.Core;

/// <summary>An all-stars entry: the points, and the rank when Warcraft Logs gives it as a number (it can be "-").</summary>
public sealed record LogsAllStars(double Points, long? Rank);

/// <summary>One boss of a role table. With no kill there is no best, median, amount, fastest or spec.</summary>
public sealed record LogsBoss(long Id, string Name, int Kills, double? Best = null, double? Median = null, double? Amount = null,
    long? Fastest = null, string? Spec = null, LogsAllStars? AllStars = null);

/// <summary>One role's rankings in one zone (AltStable's <c>docs/LOGS-CONTRACT.md</c>, section 2). Never one with no kills.</summary>
public sealed record LogsTable(long Fetched, int Kills, IReadOnlyList<LogsBoss> Bosses, double? BestAvg = null, double? MedianAvg = null,
    LogsAllStars? AllStars = null);

/// <summary>A zone of one character: what Warcraft Logs said of it, and its three role tables, each absent with no kills.</summary>
public sealed record LogsZone(long Id, string? Name = null, int? Difficulty = null, int? Size = null, int? Partition = null,
    LogsTable? Dps = null, LogsTable? Hps = null, LogsTable? Tank = null)
{
    /// <summary>The table with the most kills: "Automatic" shows it. Null on a tie or with no kills.</summary>
    public string? Auto
    {
        get
        {
            var tables = new[] { ("dps", Dps), ("hps", Hps), ("tank", Tank) }.Where(t => t.Item2 is { Kills: > 0 }).ToList();
            if (tables.Count == 0) return null;
            var most = tables.Max(t => t.Item2!.Kills);
            var top = tables.Where(t => t.Item2!.Kills == most).ToList();
            return top.Count == 1 ? top[0].Item1 : null;
        }
    }

    public bool Empty => Dps is null && Hps is null && Tank is null;
}

/// <summary>
/// What the file says of one character: its Warcraft Logs character and zones. <see cref="Borrowed"/>:
/// the per-alt override points at it, someone else's for a test.
/// </summary>
public sealed record LogsEntry(long WclId, long? CanonicalId, bool Borrowed, IReadOnlyDictionary<long, LogsZone> Zones);

/// <summary>One role table's answer: none asked or the field failed (keep what was), no kills (no table), or a table.</summary>
public sealed record LogsTableAnswer(bool Answered, LogsTable? Table, int? Difficulty = null, int? Size = null, int? Partition = null)
{
    public static readonly LogsTableAnswer NotAnswered = new(false, null);
}

/// <summary>Where to look a character up: by its Warcraft Logs id, or by name, ruleset slug and region.</summary>
public sealed record LogsTarget(long? Id, string? Name = null, string? Slug = null, string? Region = null);

/// <summary>
/// The rankings step of #109: what to ask Warcraft Logs for each alt, and how its answer becomes
/// the file's entry. Contract: AltStable's <c>docs/LOGS-CONTRACT.md</c>, version 1.
/// </summary>
public static class WarcraftLogsRankings
{
    /// <summary>
    /// Forever's live raid zones, measured on the first night's reports (2026-12-09, #109):
    /// 3001 Onyxia's Lair, 3002 Hyjal Summit, 3003 Barrow Deeps. 3004-3006 carry the same names
    /// and answer "Unable to load rankings data".
    /// </summary>
    public static readonly IReadOnlyList<long> LiveZones = [3001, 3002, 3003];

    /// <summary>The three tables: their key in the file, then the metric and role asked.</summary>
    public static readonly IReadOnlyList<(string Key, string Metric, string Role)> Roles =
    [
        ("dps", "dps", "DPS"),
        ("hps", "hps", "Healer"),
        ("tank", "dps", "Tank"),
    ];

    /// <summary>
    /// The server slug Warcraft Logs lists a Forever character under: its ruleset, as AltStable
    /// records it (<c>C_GameRules</c>). Null for one it has no slug for (Hardcore, unknown).
    /// </summary>
    public static string? Slug(string? ruleset) => ruleset switch
    {
        "Normal" => "normal",
        "PvP" => "pvp",
        "RP" => "roleplay",
        "RPPvP" => "roleplay-pvp",
        _ => null,
    };

    /// <summary>A character by name (about 1 point; measured 2026-12-10), with GraphQL variables.</summary>
    public const string LookupQuery =
        "query($name: String, $slug: String, $region: String) { characterData { character(name: $name, serverSlug: $slug, serverRegion: $region) "
        + "{ id canonicalID name } } }";

    /// <summary>
    /// One character's three tables in each live zone (about 5 points each; measured
    /// 2026-12-10), and the zones' names. Aliases <c>z{zone}{key}</c> and <c>n{zone}</c>.
    /// </summary>
    public static string RankingsQuery()
    {
        var fields = string.Join(" ", LiveZones.SelectMany(z => Roles.Select(r =>
            string.Create(CultureInfo.InvariantCulture, $"z{z}{r.Key}: zoneRankings(zoneID: {z}, metric: {r.Metric}, role: {r.Role})"))));
        var names = string.Join(" ", LiveZones.Select(z => string.Create(CultureInfo.InvariantCulture, $"n{z}: zone(id: {z}) {{ name }}")));
        return "query($id: Int) { characterData { character(id: $id) { id canonicalID name " + fields + " } } worldData { " + names + " } }";
    }

    /// <summary>
    /// The override a player pastes: a Warcraft Logs character id, a <c>/character/id/&lt;n&gt;</c>
    /// address, or a <c>/character/&lt;region&gt;/&lt;server&gt;/&lt;name&gt;</c> one. Null when it is none of these.
    /// </summary>
    public static LogsTarget? ParseOverride(string text)
    {
        text = text.Trim();
        if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0) return new LogsTarget(id);
        var byId = Regex.Match(text, @"/character/id/(\d{1,18})(?:[/?#]|$)", RegexOptions.IgnoreCase);
        if (byId.Success && long.TryParse(byId.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0) return new LogsTarget(id);
        var byName = Regex.Match(text, @"/character/([a-z]{2})/([a-z-]+)/([^/?#]+)", RegexOptions.IgnoreCase);
        if (byName.Success)
        {
            var name = Uri.UnescapeDataString(byName.Groups[3].Value).Trim();
            if (name.Length is > 0 and <= 64) return new LogsTarget(null, name, byName.Groups[2].Value.ToLowerInvariant(), byName.Groups[1].Value.ToLowerInvariant());
        }
        return null;
    }

    /// <summary>The character in a query's <c>characterData</c>: its id, canonical id and name, or null.</summary>
    public static (long Id, long? Canonical, string? Name)? CharacterOf(JsonElement data)
    {
        if (!data.TryGetProperty("characterData", out var cd) || cd.ValueKind != JsonValueKind.Object
            || !cd.TryGetProperty("character", out var c) || c.ValueKind != JsonValueKind.Object) return null;
        if (Long(c, "id") is not { } id || id <= 0) return null;
        return (id, Long(c, "canonicalID"), Text(c, "name"));
    }

    /// <summary>
    /// Whether the answer says plainly that there is no such character: <c>characterData.character</c>
    /// is null. Only that removes what was kept; a character of another shape is not a "no".
    /// </summary>
    public static bool NoCharacter(JsonElement data) =>
        data.TryGetProperty("characterData", out var cd) && cd.ValueKind == JsonValueKind.Object
        && cd.TryGetProperty("character", out var c) && c.ValueKind == JsonValueKind.Null;

    /// <summary>Whether a field error is on <paramref name="path"/> or anything under it.</summary>
    public static bool Failed(IReadOnlySet<string>? fieldErrors, string path) =>
        fieldErrors is not null && fieldErrors.Any(f => f == path || f.StartsWith(path + ".", StringComparison.Ordinal));

    /// <summary>
    /// Whether the character itself failed: an error on <c>characterData</c> or its <c>character</c>,
    /// not on a field under it. Its null is then a failure, not a "no" (Codex on #112).
    /// </summary>
    public static bool CharacterFailed(IReadOnlySet<string>? fieldErrors) =>
        fieldErrors is not null && fieldErrors.Any(f => f is "characterData" or "characterData.character");

    /// <summary>A zone's name from a rankings answer's <c>worldData.n{zone}</c>, or null.</summary>
    public static string? ZoneName(JsonElement data, long zone) =>
        data.TryGetProperty("worldData", out var w) && w.ValueKind == JsonValueKind.Object
        && w.TryGetProperty(string.Create(CultureInfo.InvariantCulture, $"n{zone}"), out var z) && z.ValueKind == JsonValueKind.Object
            ? Text(z, "name") : null;

    /// <summary>
    /// One role table from a rankings answer: <c>characterData.character.z{zone}{key}</c>. Not
    /// answered when the field, or anything under it, failed, is missing, or is not the shape
    /// measured: the table there is kept. "No kills" has to be said by every boss, each with an
    /// encounter and a number of kills; a row that cannot say it keeps the table (Codex on #112).
    /// </summary>
    public static LogsTableAnswer Table(JsonElement data, long zone, string key, long fetched, IReadOnlySet<string>? fieldErrors)
    {
        var alias = string.Create(CultureInfo.InvariantCulture, $"z{zone}{key}");
        if (Failed(fieldErrors, "characterData.character." + alias)) return LogsTableAnswer.NotAnswered;
        if (!data.TryGetProperty("characterData", out var cd) || cd.ValueKind != JsonValueKind.Object
            || !cd.TryGetProperty("character", out var c) || c.ValueKind != JsonValueKind.Object
            || !c.TryGetProperty(alias, out var z) || z.ValueKind != JsonValueKind.Object
            || !z.TryGetProperty("rankings", out var rankings) || rankings.ValueKind != JsonValueKind.Array
            || rankings.GetArrayLength() == 0)
        {
            return LogsTableAnswer.NotAnswered;
        }
        var bosses = new List<LogsBoss>();
        foreach (var r in rankings.EnumerateArray())
        {
            if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("encounter", out var e) || e.ValueKind != JsonValueKind.Object
                || Long(e, "id") is not { } id || Text(e, "name") is not { } name
                || Long(r, "totalKills") is not { } count || count < 0)
            {
                return LogsTableAnswer.NotAnswered;
            }
            var kills = (int)Math.Min(count, int.MaxValue);
            bosses.Add(kills == 0
                ? new LogsBoss(id, name, 0)
                : new LogsBoss(id, name, kills, Number(r, "rankPercent"), Number(r, "medianPercent"), Number(r, "bestAmount"),
                    Long(r, "fastestKill"), Text(r, "spec"), AllStarsOf(r.TryGetProperty("allStars", out var a) ? a : default)));
        }
        var total = bosses.Sum(b => b.Kills);
        int? Int(string name) => Long(z, name) is { } v && v is >= int.MinValue and <= int.MaxValue ? (int)v : null;
        // A successful answer with no kills: no table (a role the character did not play lists
        // every boss with totalKills 0, measured 2026-12-10).
        if (total == 0) return new LogsTableAnswer(true, null, Int("difficulty"), Int("size"), Int("partition"));
        LogsAllStars? zoneStars = null;
        if (z.TryGetProperty("allStars", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            // No spec asked for: the entry with the most points.
            zoneStars = list.EnumerateArray().Select(AllStarsOf).Where(s => s is not null).MaxBy(s => s!.Points);
        }
        return new LogsTableAnswer(true, new LogsTable(fetched, total, bosses, Number(z, "bestPerformanceAverage"), Number(z, "medianPerformanceAverage"), zoneStars),
            Int("difficulty"), Int("size"), Int("partition"));
    }

    private static LogsAllStars? AllStarsOf(JsonElement a) =>
        a.ValueKind == JsonValueKind.Object && Number(a, "points") is { } points ? new LogsAllStars(points, Long(a, "rank")) : null;

    /// <summary>
    /// The entry after an answer (contract section 2). The zones kept are the previous entry's
    /// only while it is the same Warcraft Logs character: a changed <paramref name="wclId"/>
    /// drops them all. Then each table answered replaces its copy (no kills: none), and one not
    /// answered keeps it. A zone with no table left has no entry.
    /// </summary>
    public static LogsEntry Merge(LogsEntry? previous, long wclId, long? canonical, bool borrowed,
        IReadOnlyDictionary<long, string?> zoneNames, IReadOnlyDictionary<(long Zone, string Key), LogsTableAnswer> answers)
    {
        var kept = previous is not null && previous.WclId == wclId ? previous.Zones : new Dictionary<long, LogsZone>();
        // Only the live set is written: a zone that left it is not kept.
        var zones = new Dictionary<long, LogsZone>();
        foreach (var id in LiveZones)
        {
            var zone = kept.TryGetValue(id, out var was) ? was : new LogsZone(id);
            LogsTable? Next(string key, LogsTable? before) =>
                answers.TryGetValue((id, key), out var a) && a.Answered ? a.Table : before;
            var said = Roles.Select(r => answers.TryGetValue((id, r.Key), out var a) && a.Answered ? a : null).FirstOrDefault(a => a is not null);
            zone = zone with
            {
                Name = zoneNames.TryGetValue(id, out var n) && n is not null ? n : zone.Name,
                Difficulty = said?.Difficulty ?? zone.Difficulty,
                Size = said?.Size ?? zone.Size,
                Partition = said?.Partition ?? zone.Partition,
                Dps = Next("dps", zone.Dps),
                Hps = Next("hps", zone.Hps),
                Tank = Next("tank", zone.Tank),
            };
            if (!zone.Empty) zones[id] = zone;
        }
        return new LogsEntry(wclId, canonical is { } c && c != wclId ? c : null, borrowed, zones);
    }

    private static double? Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;

    private static long? Long(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d)
            && d == Math.Floor(d) && Math.Abs(d) < 9e15 ? (long)d : null;

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
}
