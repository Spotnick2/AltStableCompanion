using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AltStableCompanion.Core;

/// <summary>A forget or an unforget of one character, and when (AltStable's <c>==FORGOT1==</c> decisions).</summary>
public sealed record SheetDecision(bool Forget, long Stamp)
{
    /// <summary>
    /// Whether this one beats <paramref name="other"/>: the newer stamp, and a forget on an equal
    /// one - two PCs must reach the same answer whichever exported first, and a tie that hides a
    /// character is the safe one (Codex on #99).
    /// </summary>
    public bool Beats(SheetDecision? other) =>
        other is null || Stamp > other.Stamp || (Stamp == other.Stamp && Forget && !other.Forget);
}

/// <summary>The hidden characters, as one whole list, and AltStable's stamp for it (<c>prefsStamps.characters</c>).</summary>
public sealed record SheetHiddenList(long Stamp, IReadOnlySet<string> Guids)
{
    public static readonly SheetHiddenList None = new(0, new HashSet<string>(StringComparer.Ordinal));
}

/// <summary>The Data tab could not be read: nothing is written, so nothing of the other PC's is lost.</summary>
public sealed class SheetDataException(string message, bool newer = false) : Exception(message)
{
    /// <summary>Written by a newer version of the app, in a format this one does not know.</summary>
    public bool Newer { get; } = newer;
}

/// <summary>
/// The spreadsheet's hidden Data tab (#99): where two PCs' exports meet. Each export reads it,
/// merges it with this PC's saved files (<see cref="RosterMerge"/>), and writes it back with the
/// tabs. It holds what the tabs draw and nothing else:
/// <list type="bullet">
/// <item>row 1, <see cref="Header"/> and a note;</item>
/// <item><c>char</c>, GUID, <c>lastUpdate</c>, the record's <see cref="SheetExport.DrawnFields"/> as JSON - never a hidden character's;</item>
/// <item><c>forget</c> or <c>unforget</c>, GUID, stamp - never a name, and no cap: a decision
///   dropped lets an offline PC's stale copy back (Codex on #99);</item>
/// <item><c>hidden</c>, the list's stamp, its GUIDs as a JSON array - exactly once.</item>
/// </list>
/// Read all or nothing: a tab with anything in it must be whole, or the export stops. A tab
/// half read would drop the other PC's characters, or miss the hidden list (Codex on #99).
/// </summary>
public sealed partial record SheetData(IReadOnlyDictionary<string, Dictionary<object, object?>> Characters,
    IReadOnlyDictionary<string, SheetDecision> Decisions, SheetHiddenList Hidden)
{
    public const string Title = "Data";
    public const int Version = 1;
    public static readonly string Header = "altstable-data/" + Version.ToString(CultureInfo.InvariantCulture);

    /// <summary>Google's limit for one cell, in characters.</summary>
    public const int CellLimit = 50_000;

    public const string CharKind = "char", ForgetKind = "forget", UnforgetKind = "unforget", HiddenKind = "hidden";

    /// <summary>No Data tab, or an empty one: the first export to this spreadsheet.</summary>
    public static readonly SheetData Empty = new(new Dictionary<string, Dictionary<object, object?>>(StringComparer.Ordinal),
        new Dictionary<string, SheetDecision>(StringComparer.Ordinal), SheetHiddenList.None);

    private const string Note = "Written by AltStable Companion and read back by every export, from each PC: "
        + "how two PCs share one sheet. Do not edit it. To start over from one PC's characters, delete this tab.";

    // A cell is not HTML: an accented name is its letters, not six characters each, as the
    // default encoder writes them (measured: 64 e-acutes became 384 characters). Quotes,
    // backslashes and control characters are still escaped.
    private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [GeneratedRegex(@"^altstable-data/(\d{1,9})$")]
    private static partial Regex HeaderPattern();

    /// <summary>The tab: hidden, its columns a fixed width (fitting a long JSON cell is no use).</summary>
    public SheetTable ToTable()
    {
        var rows = new List<IReadOnlyList<SheetCell>> { Row(Header, null, null, Note) };
        foreach (var (guid, c) in Characters.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            rows.Add(Row(CharKind, guid, Stamp(c), RecordJson(c)));
        foreach (var (guid, d) in Decisions.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            rows.Add(Row(d.Forget ? ForgetKind : UnforgetKind, guid, d.Stamp, null));
        rows.Add(Row(HiddenKind, null, Hidden.Stamp,
            new JsonArray([.. Hidden.Guids.Order(StringComparer.Ordinal).Select(g => (JsonNode)g)]).ToJsonString(Plain)));
        return new SheetTable(Title, rows, FrozenColumns: 0, FrozenRows: 1, ColumnWidths: [120, 200, 100, 600], Hidden: true);
    }

    private static List<SheetCell> Row(string kind, string? guid, double? stamp, string? json)
    {
        if (json is { Length: > CellLimit })
            throw new SheetDataException($"{kind} {guid}: {json.Length} characters, over Google's {CellLimit} for one cell");
        return [new(kind), new(guid), new(stamp), new(json)];
    }

    private static double Stamp(Dictionary<object, object?> c) => c.TryGetValue("lastUpdate", out var v) && v is double d ? d : 0;

    /// <summary>A record's drawn fields as one JSON object: numbers, strings and booleans.</summary>
    internal static string RecordJson(Dictionary<object, object?> c)
    {
        var o = new JsonObject();
        foreach (var key in SheetExport.DrawnFields)
        {
            if (!c.TryGetValue(key, out var v)) continue;
            JsonNode? node = v switch
            {
                double d when double.IsFinite(d) => d,
                string s => s,
                bool b => b,
                _ => null,
            };
            if (node is not null) o[key] = node;
        }
        return o.ToJsonString(Plain);
    }

    /// <summary>
    /// The tab's values as the Sheets API gives them (rows of cells, <c>UNFORMATTED_VALUE</c>):
    /// none at all is <see cref="Empty"/>; anything else must be the whole tab, or it throws
    /// <see cref="SheetDataException"/>, naming the row.
    /// </summary>
    public static SheetData Parse(JsonArray? values)
    {
        var rows = (values ?? []).Select(r => r as JsonArray ?? []).ToList();
        if (rows.All(Blank)) return Empty;
        var header = Cell(rows[0], 0) is JsonValue h && h.TryGetValue(out string? text) ? HeaderPattern().Match(text) : null;
        if (header is not { Success: true })
            throw new SheetDataException("its first row is not the app's");
        var version = int.Parse(header.Groups[1].Value, CultureInfo.InvariantCulture);
        if (version > Version)
            throw new SheetDataException($"it was written by a newer AltStable Companion (format {version})", newer: true);
        if (version < Version) throw new SheetDataException($"its format {version} is not one this app wrote");

        var chars = new Dictionary<string, Dictionary<object, object?>>(StringComparer.Ordinal);
        var decisions = new Dictionary<string, SheetDecision>(StringComparer.Ordinal);
        SheetHiddenList? hidden = null;
        for (var i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            if (Blank(row)) continue;
            SheetDataException Bad(string why) => new($"row {i + 1}: {why}");
            var kind = Text(Cell(row, 0));
            var guid = Text(Cell(row, 1));
            var stamp = Number(Cell(row, 2));
            var json = Text(Cell(row, 3));
            switch (kind)
            {
                case CharKind:
                    if (!ManifestWriter.IsSafeKey(guid)) throw Bad("not a character's GUID");
                    if (stamp is not { } updated || updated < 0) throw Bad("no time it was last played");
                    if (chars.ContainsKey(guid!)) throw Bad("a second row for " + guid);
                    chars[guid!] = ParseRecord(json, guid!, updated) ?? throw Bad("not a character's record");
                    break;
                case ForgetKind or UnforgetKind:
                    if (!ManifestWriter.IsSafeKey(guid)) throw Bad("not a character's GUID");
                    if (stamp is not { } at || at <= 0 || at != Math.Floor(at)) throw Bad("no time it was decided");
                    if (decisions.ContainsKey(guid!)) throw Bad("a second decision for " + guid);
                    decisions[guid!] = new SheetDecision(kind == ForgetKind, (long)at);
                    break;
                case HiddenKind:
                    if (hidden is not null) throw Bad("a second hidden list");
                    if (stamp is not { } hs || hs < 0 || hs != Math.Floor(hs)) throw Bad("no time the hidden list was set");
                    hidden = new SheetHiddenList((long)hs, ParseGuids(json) ?? throw Bad("not a list of GUIDs"));
                    break;
                default:
                    throw Bad("not a row the app writes");
            }
        }
        return new SheetData(chars, decisions, hidden ?? throw new SheetDataException("it has no hidden list"));
    }

    private static Dictionary<object, object?>? ParseRecord(string? json, string guid, double lastUpdate)
    {
        if (json is null) return null;
        JsonObject? o;
        try { o = JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
        if (o is null) return null;
        var record = new Dictionary<object, object?>();
        foreach (var (key, node) in o)
        {
            if (node is not JsonValue v) return null;
            object? value = v.GetValueKind() switch
            {
                JsonValueKind.Number => v.GetValue<double>(),
                JsonValueKind.String => v.GetValue<string>(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            };
            if (value is null) return null;
            record[key] = value;
        }
        if (!record.TryGetValue("name", out var name) || name is not string { Length: > 0 }) return null;
        record["guid"] = guid;
        record["lastUpdate"] = lastUpdate;     // the row's stamp is the one the merge compares
        return record;
    }

    private static HashSet<string>? ParseGuids(string? json)
    {
        if (json is null) return null;
        try
        {
            if (JsonNode.Parse(json) is not JsonArray a) return null;
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var n in a)
            {
                if (n is not JsonValue v || !v.TryGetValue(out string? g) || !ManifestWriter.IsSafeKey(g)) return null;
                set.Add(g);
            }
            return set;
        }
        catch (JsonException) { return null; }
    }

    private static JsonNode? Cell(JsonArray row, int i) => i < row.Count ? row[i] : null;

    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) && s.Length > 0 ? s : null;

    private static double? Number(JsonNode? n) => n is JsonValue v && v.TryGetValue(out double d) && double.IsFinite(d) ? d : null;

    private static bool Blank(JsonArray row) => row.All(n => n is null || (n is JsonValue v && v.TryGetValue(out string? s) && s.Length == 0));
}
