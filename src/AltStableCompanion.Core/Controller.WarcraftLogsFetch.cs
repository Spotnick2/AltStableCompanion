using System.Globalization;

namespace AltStableCompanion.Core;

/// <summary>Where the rankings fetch stands: running, and what the last one came to (null: nothing yet).</summary>
public sealed record LogsFetchState(bool Running = false, string? Note = null, bool Problem = false);

/// <summary>
/// The rankings step of #109: each alt's Warcraft Logs character, its rankings in the live zones,
/// and the generated <c>AltStableLogs</c> addon the Raids plugin reads. Sent only with a saved
/// client, and only when the player asks (Fetch rankings now) or once after the game closes
/// (owner, 2026-12-10). One fetch at a time. Per alt:
/// <list type="bullet">
/// <item>the override when set (borrowed: another player's character, for a test), else the
///   character found by its name, ruleset slug and the region in Config.wtf, kept per GUID with
///   the region, slug and name it was found under (about 1 point a lookup);</item>
/// <item>then one query for its three role tables in each live zone (about 45 points), merged
///   with the last good copy (<see cref="WarcraftLogsRankings.Merge"/>).</item>
/// </list>
/// A refusal, an opt-in, a spent hour or a failure stops the fetch: what was fetched is kept and
/// written. Nothing about another player goes to the log or to diagnostics: counts only.
/// </summary>
public sealed partial class Controller
{
    private readonly Lock _logsCacheLock = new();
    private WarcraftLogsCache _logsCache = new();       // under _logsCacheLock
    private bool _logsFetching;                         // under _gate
    private Task? _logsFetch;
    private Timer? _logsTimer;
    private bool _logsGameSeen;                         // under _gate: the game ran since the last fetch after it closed

    /// <summary>Whether the install's game is running: the fetch after it closes waits for it. Tests replace it.</summary>
    internal Func<WowInstall, bool> LogsGameRunning { get; set; } = WowProcess.Running;

    /// <summary>How often the game is looked for. Tests tick by hand.</summary>
    internal TimeSpan LogsTick { get; set; } = TimeSpan.FromSeconds(30);

    private void StartWarcraftLogsCache()
    {
        var cache = WarcraftLogsCache.Load(_dataDir, out var problem);
        if (problem is not null) _log?.Write($"warcraft logs: {WarcraftLogsCache.FileName} could not be read ({problem}); its rankings are asked for again");
        lock (_logsCacheLock) _logsCache = cache;
        PublishLogsRows();
        _logsTimer = new Timer(_ => LogsTickOnce(), null, LogsTick, LogsTick);
    }

    private void StopWarcraftLogs() => _logsTimer?.Dispose();

    /// <summary>One look at the game: a fetch once it has closed after being seen. Tests call it.</summary>
    internal void LogsTickOnce()
    {
        try
        {
            WowInstall install;
            lock (_gate)
            {
                if (_stopping || _current.Shell.Install is not { } i) return;
                install = i;
            }
            bool running;
            try { running = LogsGameRunning(install); }
            catch (Exception) { running = true; }
            lock (_gate)
            {
                if (running) { _logsGameSeen = true; return; }
                if (!_logsGameSeen) return;
                if (_logsClient is null || _logsRefused || _current.Shell.Paused || _logsFetching) return;
                _logsGameSeen = false;
            }
            _log?.Write("warcraft logs: fetching the rankings on its own, the game has closed");
            _ = FetchRankingsAsync();
        }
        catch (Exception ex)
        {
            _log?.Write($"warcraft logs: the look at the game failed: {ex.GetType().Name}");
        }
    }

    /// <summary>"Fetch rankings now", and the fetch after the game closes. The fetch's task (done at once when one is running or none can start).</summary>
    public Task FetchRankingsAsync()
    {
        WarcraftLogsClient client;
        int revision;
        WowInstall install;
        lock (_gate)
        {
            if (_logsFetching || _logs is null || _logsClient is null || _stopping || _current.Shell.Install is null) return Task.CompletedTask;
            (client, revision, install) = (_logsClient, _logsRevision, _current.Shell.Install);
            _logsFetching = true;
            _current = _current with { WarcraftLogsFetch = _current.WarcraftLogsFetch with { Running = true } };
        }
        Changed?.Invoke();
        var task = Task.Run(async () =>
        {
            LogsFetchState done;
            try
            {
                done = await FetchAsync(client, revision, install);
            }
            catch (Exception ex)
            {
                _log?.Write($"warcraft logs: the fetch failed: {ex.GetType().Name}");
                done = new LogsFetchState(Note: "The rankings could not be fetched.", Problem: true);
            }
            lock (_gate)
            {
                _logsFetching = false;
                _current = _current with { WarcraftLogsFetch = done };
            }
            PublishLogsRows();
            Changed?.Invoke();
        });
        _logsFetch = task;
        return task;
    }

    // Counts only, in the log and the note: never a name or an id of a character.
    private async Task<LogsFetchState> FetchAsync(WarcraftLogsClient client, int revision, WowInstall install)
    {
        bool Current()
        {
            lock (_gate) return revision == _logsRevision && !_stopping;
        }
        var snapshot = SavedVariablesReader.Snapshot(install.AccountsDir);
        var chars = LogsCharacters(snapshot);
        var whole = snapshot.Skipped.Count == 0 && snapshot.Rosters.All(r => r.Problem is null);
        var region = Armory.RegionOf(install)?.ToLowerInvariant();
        var fetched = new DateTimeOffset(_clock().ToUniversalTime(), TimeSpan.Zero).ToUnixTimeSeconds();
        int found = 0, borrowed = 0, missing = 0, unknown = 0;
        WarcraftLogsAnswer? stopped = null;

        foreach (var (guid, c) in chars.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            LogsOverride? over;
            LogsLookup? known;
            lock (_logsCacheLock)
            {
                over = _logsCache.Overrides.GetValueOrDefault(guid);
                known = _logsCache.Lookups.GetValueOrDefault(guid);
            }
            long id;
            if (over is not null)
            {
                if (over.Target.Id is { } given) id = given;
                else if (over.WclId is { } resolved) id = resolved;
                else
                {
                    var (look, answer) = await LookupAsync(client, over.Target.Name!, over.Target.Slug!, over.Target.Region!, Current);
                    if (answer is not null) { stopped = answer; break; }
                    if (look is not { } l) { missing++; DropEntry(guid); continue; }
                    id = l.Id;
                    lock (_logsCacheLock) _logsCache.Overrides[guid] = over with { WclId = id, Name = l.Name };
                }
            }
            else
            {
                var slug = WarcraftLogsRankings.Slug(c.Ruleset);
                // No region, or a ruleset with no slug: not looked up, and what was is kept.
                if (region is null || slug is null) { unknown++; continue; }
                if (known is not null && known.Region == region && known.Slug == slug && known.Name == c.Name) id = known.WclId;
                else
                {
                    var (look, answer) = await LookupAsync(client, c.Name, slug, region, Current);
                    if (answer is not null) { stopped = answer; break; }
                    if (look is not { } l)
                    {
                        missing++;
                        lock (_logsCacheLock) _logsCache.Lookups.Remove(guid);
                        DropEntry(guid);
                        continue;
                    }
                    id = l.Id;
                    lock (_logsCacheLock) _logsCache.Lookups[guid] = new LogsLookup(id, region, slug, c.Name);
                }
            }

            var rankings = await _logs!.QueryAsync(client, WarcraftLogsRankings.RankingsQuery(), Current, CancellationToken.None,
                new Dictionary<string, object?> { ["id"] = id });
            if (rankings.Status != WarcraftLogsStatus.Ok) { stopped = rankings; break; }
            var data = rankings.Data!.Value;
            if (WarcraftLogsRankings.CharacterOf(data) is not { } who)
            {
                // The id answers no character: none, whatever was kept.
                missing++;
                DropEntry(guid);
                continue;
            }
            var names = WarcraftLogsRankings.LiveZones.ToDictionary(z => z, z => WarcraftLogsRankings.ZoneName(data, z));
            var answers = new Dictionary<(long, string), LogsTableAnswer>();
            foreach (var z in WarcraftLogsRankings.LiveZones)
                foreach (var r in WarcraftLogsRankings.Roles)
                    answers[(z, r.Key)] = WarcraftLogsRankings.Table(data, z, r.Key, fetched, rankings.FieldErrors);
            lock (_logsCacheLock)
            {
                var entry = WarcraftLogsRankings.Merge(_logsCache.Entries.GetValueOrDefault(guid), who.Id, who.Canonical, over is not null, names, answers);
                if (entry.Zones.Count > 0) _logsCache.Entries[guid] = entry;
                else _logsCache.Entries.Remove(guid);
                if (over is not null) _logsCache.Overrides[guid] = (_logsCache.Overrides.GetValueOrDefault(guid) ?? over) with { WclId = who.Id, Name = who.Name };
            }
            if (over is not null) borrowed++; else found++;
        }

        // A whole roster: the alts it no longer has, or hides, are not written (and not kept).
        if (whole && stopped is null)
        {
            lock (_logsCacheLock)
            {
                foreach (var guid in _logsCache.Entries.Keys.Concat(_logsCache.Lookups.Keys).Concat(_logsCache.Overrides.Keys).Where(g => !chars.ContainsKey(g)).ToList())
                {
                    _logsCache.Entries.Remove(guid);
                    _logsCache.Lookups.Remove(guid);
                    _logsCache.Overrides.Remove(guid);
                }
            }
        }
        var created = WriteLogs(install);

        if (stopped is not null && stopped.Status == WarcraftLogsStatus.Refused)
        {
            lock (_gate)
            {
                if (revision == _logsRevision) _logsRefused = true;
                PublishWarcraftLogsState();
            }
        }
        var counts = string.Create(CultureInfo.InvariantCulture, $"{found} found, {borrowed} borrowed, {missing} not on Warcraft Logs, {unknown} not looked up");
        _log?.Write("warcraft logs: rankings fetched: " + counts
            + (stopped is null ? "" : $"; stopped: {stopped.Problem ?? stopped.Status.ToString()}")
            + (created ? "; the AltStableLogs addon was created" : ""));
        var when = _clock().ToString("HH:mm", CultureInfo.InvariantCulture);
        var note = stopped is null
            ? $"Rankings fetched at {when}: {counts}."
            : $"Rankings fetched at {when} until it stopped: {counts}. " + StopText(stopped);
        if (unknown > 0 && region is null) note += " The game's region is not in Config.wtf, so characters are not looked up; an override still works.";
        if (created) note += " " + PassText.LogsAddonCreated;
        return new LogsFetchState(Note: note, Problem: stopped is not null);
    }

    private static string StopText(WarcraftLogsAnswer a) => a.Status switch
    {
        WarcraftLogsStatus.Refused => "Warcraft Logs refused the client.",
        WarcraftLogsStatus.NotOptedIn => "The client is not opted into the new rate limits: see Test.",
        WarcraftLogsStatus.Spent => "This hour's points are spent; the rest comes with the next fetch.",
        WarcraftLogsStatus.NotAsked => "The client changed meanwhile.",
        _ => "Warcraft Logs could not be asked: " + a.Problem + ".",
    };

    // A lookup by name: the character, none (not on Warcraft Logs), or the answer that stops the fetch.
    private async Task<((long Id, string? Name)? Found, WarcraftLogsAnswer? Stop)> LookupAsync(WarcraftLogsClient client, string name, string slug, string region, Func<bool> current)
    {
        var answer = await _logs!.QueryAsync(client, WarcraftLogsRankings.LookupQuery, current, CancellationToken.None,
            new Dictionary<string, object?> { ["name"] = name, ["slug"] = slug, ["region"] = region });
        if (answer.Status != WarcraftLogsStatus.Ok) return (null, answer);
        // The character's field failed: not "none", a failure.
        if (answer.FieldErrors?.Contains("character") == true) return (null, answer with { Status = WarcraftLogsStatus.Failed, Problem = "the lookup failed" });
        return WarcraftLogsRankings.CharacterOf(answer.Data!.Value) is { } c ? ((c.Id, c.Name), null) : (null, null);
    }

    private void DropEntry(string guid)
    {
        lock (_logsCacheLock) _logsCache.Entries.Remove(guid);
    }

    // Every alt not hidden, from every account: the newest record of a GUID wins; hidden anywhere is hidden.
    private static Dictionary<string, RosterCharacter> LogsCharacters(SavedVariablesSnapshot snapshot)
    {
        var hidden = snapshot.Rosters.SelectMany(r => r.Hidden).ToHashSet(StringComparer.Ordinal);
        var chars = new Dictionary<string, RosterCharacter>(StringComparer.Ordinal);
        foreach (var c in snapshot.Rosters.SelectMany(r => r.Characters))
        {
            if (hidden.Contains(c.Guid)) continue;
            if (!chars.TryGetValue(c.Guid, out var had) || c.Updated > had.Updated) chars[c.Guid] = c;
        }
        return chars;
    }

    // The cache saved, then the addon written from it. True when the addon's folder was created:
    // the game finds a new addon only at its next start.
    private bool WriteLogs(WowInstall install)
    {
        Dictionary<string, LogsEntry> entries;
        lock (_logsCacheLock)
        {
            try
            {
                _logsCache.Save(_dataDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log?.Write($"warcraft logs: {WarcraftLogsCache.FileName} could not be saved: {ex.GetType().Name}");
            }
            entries = new Dictionary<string, LogsEntry>(_logsCache.Entries, StringComparer.Ordinal);
        }
        // Nothing to write, and no folder yet: none is made for nothing.
        var folder = new LogsFolder(install.AddOnsDir);
        if (entries.Count == 0 && !File.Exists(folder.TocPath)) return false;
        try
        {
            var created = folder.EnsureToc();
            folder.Write(entries, new DateTimeOffset(_clock().ToUniversalTime(), TimeSpan.Zero));
            return created;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Write($"warcraft logs: the AltStableLogs addon could not be written: {ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>
    /// The per-alt override: a Warcraft Logs character address or id pasted on the alt's row.
    /// Null when set, else why not. Its rankings, and any kept for the alt, go at once: they are
    /// the old character's. Sends nothing: the next fetch asks.
    /// </summary>
    public string? SetLogsOverride(string guid, string text)
    {
        if (!ManifestWriter.IsSafeKey(guid)) return "That character cannot be given one.";
        if (WarcraftLogsRankings.ParseOverride(text) is not { } target) return PassText.LogsOverrideHelp;
        lock (_logsCacheLock)
        {
            _logsCache.Overrides[guid] = new LogsOverride(target);
            _logsCache.Entries.Remove(guid);
        }
        AfterOverride("set");
        return null;
    }

    /// <summary>The override cleared: the alt's borrowed rankings go from the addon at once.</summary>
    public void ClearLogsOverride(string guid)
    {
        lock (_logsCacheLock)
        {
            if (!_logsCache.Overrides.Remove(guid)) return;
            _logsCache.Entries.Remove(guid);
        }
        AfterOverride("cleared");
    }

    private void AfterOverride(string what)
    {
        _log?.Write($"warcraft logs: an override was {what}");
        WowInstall? install;
        lock (_gate) install = _current.Shell.Install;
        if (install is not null) WriteLogs(install);
        else
        {
            lock (_logsCacheLock)
            {
                try { _logsCache.Save(_dataDir); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log?.Write($"warcraft logs: {WarcraftLogsCache.FileName} could not be saved: {ex.GetType().Name}"); }
            }
        }
        PublishLogsRows();
        Changed?.Invoke();
    }

    private void PublishLogsRows()
    {
        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        lock (_logsCacheLock)
        {
            foreach (var (guid, over) in _logsCache.Overrides)
                rows[guid] = PassText.LogsBorrowed(over.Name ?? (over.Target.Id is { } id ? "id " + id.ToString(CultureInfo.InvariantCulture) : over.Target.Name ?? "?"));
            foreach (var guid in _logsCache.Lookups.Keys)
                rows.TryAdd(guid, PassText.LogsFound(_logsCache.Entries.TryGetValue(guid, out var e) ? e.Zones.Count : 0));
        }
        lock (_gate) _current = _current with { WarcraftLogsRows = rows };
    }

    /// <summary>The cache as it stands: tests.</summary>
    internal WarcraftLogsCache LogsCacheForTest
    {
        get { lock (_logsCacheLock) return _logsCache; }
    }
}
