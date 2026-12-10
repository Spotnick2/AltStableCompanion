using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AltStableCompanion.Core;

/// <summary>The player's own Warcraft Logs API client (#109). A shipped app cannot hold a secret.</summary>
public sealed record WarcraftLogsClient(string Id, string Secret);

/// <summary>The client, kept like the Battle.net one (<see cref="ApiClientFile"/>), in its own file.</summary>
public static class WarcraftLogsClientStore
{
    public const string FileName = "warcraftlogs-client.bin";
    private static readonly byte[] Entropy = "AltStableCompanion/WarcraftLogsClient/1"u8.ToArray();

    public static string PathIn(string dataDir) => Path.Combine(dataDir, FileName);

    /// <summary>The client, or null: none saved, or <paramref name="unreadable"/>.</summary>
    public static WarcraftLogsClient? Load(string dataDir, out bool unreadable) =>
        ApiClientFile.Load(PathIn(dataDir), Entropy, out unreadable) is { } c ? new WarcraftLogsClient(c.Id, c.Secret) : null;

    public static void Save(string dataDir, WarcraftLogsClient client) => ApiClientFile.Save(PathIn(dataDir), Entropy, client.Id, client.Secret);

    public static void Remove(string dataDir) => ApiClientFile.Remove(PathIn(dataDir));
}

public enum WarcraftLogsStatus
{
    Ok,
    /// <summary>The token endpoint refused the client, or the API refused a new token: not used again this run.</summary>
    Refused,
    /// <summary>
    /// The API answered 401 saying the client is not opted into the new rate limits: the token
    /// is granted, every query is refused, until the player opts in on their profile (measured
    /// 2026-12-09). Not a refused client: Test again once it is done.
    /// </summary>
    NotOptedIn,
    /// <summary>429: the hour's points are spent. Asked again after the reset, not before.</summary>
    Spent,
    /// <summary>A 5xx: asked again later.</summary>
    Busy,
    /// <summary>Anything else: the network, an answer that cannot be read, a GraphQL error.</summary>
    Failed,
    /// <summary>Not sent: by then the client had been removed or replaced.</summary>
    NotAsked,
}

/// <summary>The API's <c>rateLimitData</c>: the hour's points, and seconds until they reset.</summary>
public sealed record WarcraftLogsRate(int LimitPerHour, double SpentThisHour, int ResetInSeconds);

/// <param name="Data">The GraphQL answer's <c>data</c>, when Ok.</param>
/// <param name="Problem">The app's own words: what the log may say.</param>
/// <param name="Said">
/// The API's own words for a GraphQL error, with the client's id, secret and token taken out:
/// shown under the button, never logged, so never in diagnostics (Codex on #111).
/// </param>
/// <param name="FieldErrors">
/// An Ok answer whose <c>data</c> came with errors: each error's path, joined by dots
/// (<c>characterData.character.z3004dps</c> for a zone that is "Unable to load rankings data",
/// measured 2026-12-09). The rest of the answer stands.
/// </param>
public sealed record WarcraftLogsAnswer(WarcraftLogsStatus Status, JsonElement? Data = null, TimeSpan? RetryAfter = null, string? Problem = null,
    string? Said = null, IReadOnlySet<string>? FieldErrors = null);

public sealed record WarcraftLogsEncounter(int Id, string Name);

public sealed record WarcraftLogsZone(int Id, string Name, bool Frozen, string? Expansion, IReadOnlyList<WarcraftLogsEncounter> Encounters);

/// <summary>What "Test" found: the points left, and the zones the API lists.</summary>
public sealed record WarcraftLogsTest(WarcraftLogsStatus Status, WarcraftLogsRate? Rate = null, IReadOnlyList<WarcraftLogsZone>? Zones = null,
    TimeSpan? RetryAfter = null, string? Problem = null, string? Said = null);

/// <summary>
/// The Warcraft Logs v2 API with the player's own client (#109). Forever is on
/// <c>forever.warcraftlogs.com</c> (measured 2026-12-09: <c>www.</c> has retail only, whatever
/// the docs say): a client-credentials token from
/// <c>/oauth/token</c>, kept in memory until it expires, then GraphQL POSTs to the public API
/// <c>/api/v2/client</c>. Rankings are public data, so a user login would gain nothing. The id
/// and secret go only to the token endpoint and the token only to the API; neither is ever in a
/// problem text. No redirects, 30 seconds, 2 MB.
/// </summary>
public sealed class WarcraftLogsApi(Func<HttpMessageHandler> handler, string version, Func<DateTimeOffset> now)
{
    public const string Host = "forever.warcraftlogs.com";

    /// <summary>Where the player opts their client into the new rate limits ("Use New Limits", in the Web API section).</summary>
    public const string ProfileUrl = "https://" + Host + "/profile";
    public const string TokenUrl = "https://" + Host + "/oauth/token";
    public const string ApiUrl = "https://" + Host + "/api/v2/client";
    public const int MaxBytes = 2 * 1024 * 1024;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Forever's raids, by the names the game gives them, and the names the API lists their
    /// zones under (measured 2026-12-09: "Onyxia"). Several zones carry each name: the live raids
    /// are 3001-3003 (the first night's reports, #109); 3004-3006 answer "Unable to load rankings
    /// data", and there are "Complete Raid" ones. The ids are read from the API, never hard-coded.
    /// </summary>
    public static readonly IReadOnlyList<(string Raid, string[] Zones)> ForeverRaids =
    [
        ("Barrow Deeps", ["Barrow Deeps"]),
        ("Hyjal Summit", ["Hyjal Summit"]),
        ("Onyxia's Lair", ["Onyxia's Lair", "Onyxia"]),
    ];

    /// <summary>
    /// "Test": the hour's points and every zone of every expansion, with its encounters. Through
    /// <c>expansions</c>: <c>worldData.zones</c> with no argument lists only 3001-3003, not the
    /// 3004-3006 set nor the "Complete Raid" zones (measured 2026-12-09). The reader takes what it
    /// knows and skips the rest.
    /// </summary>
    public const string TestQuery =
        "query { rateLimitData { limitPerHour pointsSpentThisHour pointsResetIn } "
        + "worldData { expansions { id name zones { id name frozen encounters { id name } } } } }";

    private readonly Lock _lock = new();
    private string? _token;
    private DateTimeOffset _expires;
    private WarcraftLogsClient? _tokenFor;
    private int _epoch;              // under _lock: a Forget while a token is asked for drops that token

    /// <summary>Drops the token: a client removed or replaced.</summary>
    public void Forget()
    {
        lock (_lock) { _token = null; _tokenFor = null; _epoch++; }
    }

    /// <summary>"Test": a new token for this client, then <see cref="TestQuery"/>.</summary>
    public async Task<WarcraftLogsTest> TestAsync(WarcraftLogsClient client, Func<bool> current, CancellationToken ct)
    {
        Forget();
        var answer = await QueryAsync(client, TestQuery, current, ct);
        if (answer.Status != WarcraftLogsStatus.Ok) return new WarcraftLogsTest(answer.Status, RetryAfter: answer.RetryAfter, Problem: answer.Problem, Said: answer.Said);
        var data = answer.Data!.Value;
        return new WarcraftLogsTest(WarcraftLogsStatus.Ok, Rate(data), Zones(data));
    }

    /// <summary>
    /// One GraphQL query. A 401 gets one new token and one more try; a second 401 is a refusal.
    /// <paramref name="current"/> (this is still the player's client) is asked before each token
    /// request and each query: false, and nothing more is sent.
    /// </summary>
    public async Task<WarcraftLogsAnswer> QueryAsync(WarcraftLogsClient client, string query, Func<bool> current, CancellationToken ct,
        IReadOnlyDictionary<string, object?>? variables = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (!current()) return new WarcraftLogsAnswer(WarcraftLogsStatus.NotAsked);
            var (token, failed) = await TokenAsync(client, ct);
            if (token is null) return failed!;
            if (!current()) return new WarcraftLogsAnswer(WarcraftLogsStatus.NotAsked);
            using var request = new HttpRequestMessage(HttpMethod.Post, ApiUrl)
            {
                // A name goes in as a variable, never into the query's text.
                Content = new StringContent(variables is null ? JsonSerializer.Serialize(new { query }) : JsonSerializer.Serialize(new { query, variables }),
                    Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            // Only a 401's body is read: the opt-in is told apart by what it says.
            var (code, body, retry, problem) = await SendAsync(request, ct, errorBodyOn: 401);
            if (problem is not null) return new WarcraftLogsAnswer(WarcraftLogsStatus.Failed, Problem: problem);
            if (code == 401 && OptInAsked(body))
            {
                return new WarcraftLogsAnswer(WarcraftLogsStatus.NotOptedIn, Problem: "the client is not opted into the new API rate limits");
            }
            if (code == 401)
            {
                Forget();
                if (attempt == 0) continue;
                return new WarcraftLogsAnswer(WarcraftLogsStatus.Refused, Problem: "the API refused the client's token");
            }
            if (code == 429) return new WarcraftLogsAnswer(WarcraftLogsStatus.Spent, RetryAfter: retry, Problem: "the hour's points are spent");
            if (code >= 500) return new WarcraftLogsAnswer(WarcraftLogsStatus.Busy, RetryAfter: retry, Problem: $"the API answered {code}");
            if (code != 200) return new WarcraftLogsAnswer(WarcraftLogsStatus.Failed, Problem: $"the API answered {code}");
            return Parse(body!, client.Id, client.Secret, token);
        }
    }

    // The 401 of a client not opted in: {"status":401,"error":"To use the WoW Forever API, the API
    // key must be opted into the new API rate limits. See https://forever.warcraftlogs.com/profile
    // for opt-in."} (measured 2026-12-09). Recognised by its words, not by the whole sentence.
    internal static bool OptInAsked(byte[]? body)
    {
        if (body is null) return false;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String
                && e.GetString() is { } said
                && said.Contains("opted into", StringComparison.OrdinalIgnoreCase)
                && said.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // GraphQL answers 200 with "errors" for a query it will not run: that is a failure, said
    // under the button with the API's own first message (a schema change shows here, not as a
    // parse error), the client's own values taken out. The log gets only the app's words.
    private static WarcraftLogsAnswer Parse(byte[] body, params string[] hidden)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
            var hasData = root.TryGetProperty("data", out var answered) && answered.ValueKind == JsonValueKind.Object;
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0
                && hasData && FieldsOf(errors) is { } fields)
            {
                // Errors on some fields only: the rest of the answer stands.
                return new WarcraftLogsAnswer(WarcraftLogsStatus.Ok, answered.Clone(), FieldErrors: fields);
            }
            if (root.TryGetProperty("errors", out errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            {
                var first = errors[0].ValueKind == JsonValueKind.Object && errors[0].TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString() : null;
                return new WarcraftLogsAnswer(WarcraftLogsStatus.Failed, Problem: "the API answered with an error",
                    Said: Short(Hide(first ?? "an error, with no message", hidden)));
            }
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) throw new JsonException();
            return new WarcraftLogsAnswer(WarcraftLogsStatus.Ok, data.Clone());
        }
        catch (JsonException)
        {
            return new WarcraftLogsAnswer(WarcraftLogsStatus.Failed, Problem: "the API's answer could not be read");
        }
    }

    // Each error's field: its whole path, names and indexes joined by dots
    // ("characterData.character.z3001dps"), so a caller tells the character's own error from one
    // under a field of it (Codex on #112). Null when an error has no path, which is not one
    // field's error but the query's.
    private static HashSet<string>? FieldsOf(JsonElement errors)
    {
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in errors.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.Array) return null;
            var parts = new List<string>();
            foreach (var p in path.EnumerateArray())
            {
                if (p.ValueKind == JsonValueKind.String) parts.Add(p.GetString()!);
                else if (p.ValueKind == JsonValueKind.Number) parts.Add(p.GetRawText());
                else return null;
            }
            if (parts.Count == 0) return null;
            fields.Add(string.Join('.', parts));
        }
        return fields;
    }

    // Before Short, so no part of a value is left by the cut.
    private static string Hide(string text, string[] hidden)
    {
        foreach (var value in hidden)
        {
            if (value.Length > 0) text = text.Replace(value, "[hidden]", StringComparison.Ordinal);
        }
        return text;
    }

    // One line, at most 200 characters: it goes to the window.
    private static string Short(string text)
    {
        var line = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return line.Length <= 200 ? line : line[..200] + "...";
    }

    /// <summary>The <c>rateLimitData</c> in a query's data, or null.</summary>
    public static WarcraftLogsRate? Rate(JsonElement data)
    {
        if (!data.TryGetProperty("rateLimitData", out var r) || r.ValueKind != JsonValueKind.Object) return null;
        if (Number(r, "limitPerHour") is not { } limit) return null;
        return new WarcraftLogsRate((int)limit, Number(r, "pointsSpentThisHour") ?? 0, (int)(Number(r, "pointsResetIn") ?? 0));
    }

    /// <summary>The zones in a query's <c>worldData.expansions[].zones</c>: those with an id and a name, each encounter likewise.</summary>
    public static IReadOnlyList<WarcraftLogsZone> Zones(JsonElement data)
    {
        if (!data.TryGetProperty("worldData", out var world) || world.ValueKind != JsonValueKind.Object
            || !world.TryGetProperty("expansions", out var expansions) || expansions.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        var list = new List<WarcraftLogsZone>();
        foreach (var x in expansions.EnumerateArray())
        {
            if (x.ValueKind != JsonValueKind.Object || !x.TryGetProperty("zones", out var zones) || zones.ValueKind != JsonValueKind.Array) continue;
            ZonesOf(zones, Text(x, "name"), list);
        }
        return list;
    }

    private static void ZonesOf(JsonElement zones, string? expansion, List<WarcraftLogsZone> list)
    {
        foreach (var z in zones.EnumerateArray())
        {
            if (z.ValueKind != JsonValueKind.Object || Number(z, "id") is not { } id || Text(z, "name") is not { } name) continue;
            var encounters = new List<WarcraftLogsEncounter>();
            if (z.TryGetProperty("encounters", out var es) && es.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in es.EnumerateArray())
                {
                    if (e.ValueKind == JsonValueKind.Object && Number(e, "id") is { } eid && Text(e, "name") is { } en) encounters.Add(new((int)eid, en));
                }
            }
            var frozen = z.TryGetProperty("frozen", out var f) && f.ValueKind == JsonValueKind.True;
            list.Add(new WarcraftLogsZone((int)id, name, frozen, expansion, encounters));
        }
    }

    /// <summary>The zones under any of these names: case, spacing and the apostrophe's form aside.</summary>
    public static IReadOnlyList<WarcraftLogsZone> ZonesNamed(IEnumerable<WarcraftLogsZone> zones, params string[] names) =>
        [.. zones.Where(z => names.Any(n => Fold(z.Name) == Fold(n)))];

    private static string Fold(string name) =>
        string.Join(' ', name.Replace('\u2019', '\'').Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    private static double? Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d)
            && d is >= int.MinValue and <= int.MaxValue ? d : null;

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    // A token for this client: the one held, or a new one.
    private async Task<(string? Token, WarcraftLogsAnswer? Failed)> TokenAsync(WarcraftLogsClient client, CancellationToken ct)
    {
        int epoch;
        lock (_lock)
        {
            if (_token is not null && _tokenFor == client && now() < _expires) return (_token, null);
            epoch = _epoch;
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl)
        {
            Content = new FormUrlEncodedContent([new("grant_type", "client_credentials")]),
        };
        // HTTP basic auth, as the API's docs show it (curl -u id:secret): the two as they are.
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(client.Id + ":" + client.Secret)));
        var (code, body, retry, problem) = await SendAsync(request, ct);
        if (problem is not null) return (null, new WarcraftLogsAnswer(WarcraftLogsStatus.Failed, Problem: problem));
        if (code is 400 or 401 or 403) return (null, new WarcraftLogsAnswer(WarcraftLogsStatus.Refused, Problem: "Warcraft Logs refused the client ID or secret"));
        if (code == 429) return (null, new WarcraftLogsAnswer(WarcraftLogsStatus.Spent, RetryAfter: retry, Problem: "Warcraft Logs asked to wait"));
        if (code >= 500) return (null, new WarcraftLogsAnswer(WarcraftLogsStatus.Busy, RetryAfter: retry, Problem: $"Warcraft Logs answered {code}"));
        if (code != 200) return (null, new WarcraftLogsAnswer(WarcraftLogsStatus.Failed, Problem: $"Warcraft Logs answered {code}"));
        try
        {
            using var doc = JsonDocument.Parse(body!);
            var token = doc.RootElement.GetProperty("access_token").GetString();
            var seconds = doc.RootElement.TryGetProperty("expires_in", out var e) && e.TryGetInt64(out var s) ? s : 0;
            if (string.IsNullOrEmpty(token)) throw new JsonException();
            lock (_lock)
            {
                // The client was removed or replaced while this was asked for: not its token.
                if (epoch != _epoch) return (null, new WarcraftLogsAnswer(WarcraftLogsStatus.NotAsked, Problem: "the client changed meanwhile"));
                _token = token;
                _tokenFor = client;
                // A minute early: a token that expires in flight is a 401 and a second token.
                _expires = now() + TimeSpan.FromSeconds(Math.Clamp(seconds - 60, 0, (long)TimeSpan.FromDays(365).TotalSeconds));
            }
            return (token, null);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return (null, new WarcraftLogsAnswer(WarcraftLogsStatus.Failed, Problem: "Warcraft Logs' answer could not be read"));
        }
    }

    // Each URL is one of the two constants: nothing else can be asked.
    private Task<(int Code, byte[]? Body, TimeSpan? RetryAfter, string? Problem)> SendAsync(HttpRequestMessage request, CancellationToken ct,
        int? errorBodyOn = null) =>
        ApiHttp.SendAsync(handler, version, request, MaxBytes, Timeout, ct, errorBodyOn);

    /// <summary>What "Test" says under its button: the points, then each of Forever's raids.</summary>
    public static string TestText(WarcraftLogsTest test)
    {
        var sb = new StringBuilder();
        switch (test.Status)
        {
            case WarcraftLogsStatus.Ok:
                sb.Append("Warcraft Logs accepted the client.");
                break;
            case WarcraftLogsStatus.Refused:
                return "Warcraft Logs refused this client ID or secret.";
            case WarcraftLogsStatus.NotOptedIn:
                return "Warcraft Logs accepted the client, but the Forever API needs it opted into the new rate limits: "
                    + "on your Warcraft Logs Forever profile (" + ProfileUrl + "), Web API section, click \"Use New Limits\", then Test again.";
            case WarcraftLogsStatus.Spent:
                return "Warcraft Logs says this client's points for the hour are spent"
                    + (test.RetryAfter is { } wait ? $"; try again in {Minutes(wait)}." : "; try again within the hour.");
            case WarcraftLogsStatus.NotAsked:
                return "The client changed meanwhile: test it again.";
            default:
                return "Warcraft Logs could not be asked: " + test.Problem + (test.Said is { } said ? ". It said: " + said : "");
        }
        if (test.Rate is { } r)
        {
            sb.Append(CultureInfo.InvariantCulture, $" Points this hour: {Math.Ceiling(r.SpentThisHour):0} of {r.LimitPerHour} spent, reset in {Minutes(TimeSpan.FromSeconds(r.ResetInSeconds))}.");
        }
        var zones = test.Zones ?? [];
        foreach (var (raid, names) in ForeverRaids)
        {
            var named = ZonesNamed(zones, names);
            sb.Append(' ').Append(raid).Append(": ");
            if (named.Count == 0)
            {
                sb.Append("not listed yet.");
                continue;
            }
            sb.Append(string.Join("; ", named.Select(z =>
                string.Create(CultureInfo.InvariantCulture, $"zone {z.Id}, {z.Encounters.Count} {(z.Encounters.Count == 1 ? "boss" : "bosses")}")
                + (z.Frozen ? " (frozen)" : ""))));
            sb.Append('.');
        }
        return sb.ToString();
    }

    private static string Minutes(TimeSpan span)
    {
        var minutes = Math.Max(1, (int)Math.Ceiling(span.TotalMinutes));
        return minutes == 1 ? "1 minute" : $"{minutes} minutes";
    }
}
