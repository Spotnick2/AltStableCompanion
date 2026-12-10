namespace AltStableCompanion.Core;

/// <summary>
/// Warcraft Logs (#109): the player's own API client, saved, tested and removed. Nothing is sent
/// until the player presses Test: saving a client sends nothing, and neither does a start.
/// </summary>
public sealed partial class Controller
{
    private WarcraftLogsApi? _logs;
    private WarcraftLogsClient? _logsClient;      // under _gate
    private bool _logsUnreadable;                 // under _gate
    private bool _logsRefused;                    // under _gate: this run, until another client or a Test that passes
    private bool _logsNotDeleted;                 // under _gate: removed, but its file is still there
    private int _logsRevision;                    // under _gate: a client removed or replaced drops answers in flight

    private void StartWarcraftLogs()
    {
        if (logsHttp is null) return;
        _logs = new WarcraftLogsApi(logsHttp, update?.Version ?? AppVersion.Informational, ArmoryNow);
        bool removed;
        lock (_gate) removed = _settings.WarcraftLogsRemoved;
        WarcraftLogsClient? client = null;
        var unreadable = false;
        var notDeleted = false;
        // Removed before, its file not deleted: never used again. Deleted now, if it can be.
        if (removed)
        {
            notDeleted = !DeleteWarcraftLogsClient();
            if (!notDeleted) Save(s => s with { WarcraftLogsRemoved = false }, quiet: true);
        }
        else
        {
            client = WarcraftLogsClientStore.Load(_dataDir, out unreadable);
        }
        lock (_gate)
        {
            _logsClient = client;
            _logsUnreadable = unreadable;
            _logsNotDeleted = notDeleted;
            PublishWarcraftLogsState();
        }
        if (unreadable) _log?.Write("warcraft logs: the saved API client cannot be read by this Windows user; enter it again");
        StartWarcraftLogsCache();
    }

    // Under _gate.
    private void PublishWarcraftLogsState()
    {
        var state = _logsClient is null
            ? (_logsNotDeleted ? ApiClientState.NotDeleted : _logsUnreadable ? ApiClientState.Unreadable : ApiClientState.None)
            : _logsRefused ? ApiClientState.Refused : ApiClientState.Saved;
        _current = _current with { WarcraftLogsClient = state };
    }

    /// <summary>
    /// Saves the player's own Warcraft Logs client (DPAPI, this Windows user). Null when it went
    /// well, else why not. The id and secret are never shown again. Nothing is sent.
    /// </summary>
    public string? SetWarcraftLogsClient(string id, string secret)
    {
        if (_logs is null) return "Warcraft Logs is not available in this run.";
        id = id.Trim();
        secret = secret.Trim();
        if (id.Length == 0 || secret.Length == 0) return "Enter both the client ID and the client secret.";
        var client = new WarcraftLogsClient(id, secret);
        try
        {
            WarcraftLogsClientStore.Save(_dataDir, client);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or PlatformNotSupportedException)
        {
            _log?.Write($"warcraft logs: the API client could not be saved: {ex.GetType().Name}");
            return "The client could not be saved.";
        }
        bool removed;
        lock (_gate)
        {
            // In memory, or still on disk after a write that failed: either is cleared.
            removed = _settings.WarcraftLogsRemoved || _written.WarcraftLogsRemoved;
            _logsClient = client;
            _logsUnreadable = false;
            _logsNotDeleted = false;
            _logsRefused = false;
            _logsRevision++;
            PublishWarcraftLogsState();
        }
        _logs.Forget();
        var unsaved = false;
        if (removed)
        {
            Save(s => s with { WarcraftLogsRemoved = false }, quiet: true);
            lock (_gate) unsaved = _written.WarcraftLogsRemoved;
        }
        _log?.Write("warcraft logs: an API client was saved");
        Changed?.Invoke();
        // The settings on disk still say the old client is removed: the next start would delete
        // this one, until they are written (each pass tries again). Said, not taken for success.
        return unsaved ? PassText.ApiClientNotKept : null;
    }

    /// <summary>
    /// "Remove": the file, the token and any answer in flight. Null when the file is gone, else
    /// why not: the client is not used either way, and the settings say so, so a file that would
    /// not be deleted is not taken back at the next start.
    /// </summary>
    public string? RemoveWarcraftLogsClient()
    {
        var deleted = DeleteWarcraftLogsClient();
        bool removed, written;
        lock (_gate) (removed, written) = (_settings.WarcraftLogsRemoved, _written.WarcraftLogsRemoved);
        // The marker as it should be, in memory and on disk (a write that failed left it behind).
        if (removed == deleted || written == deleted) Save(s => s with { WarcraftLogsRemoved = !deleted }, quiet: true);
        bool unsaved;
        lock (_gate)
        {
            unsaved = !_written.WarcraftLogsRemoved;
            _logsClient = null;
            _logsUnreadable = false;
            _logsNotDeleted = !deleted;
            _logsRefused = false;
            _logsRevision++;
            PublishWarcraftLogsState();
        }
        _logs?.Forget();
        _log?.Write(deleted ? "warcraft logs: the API client was removed" : "warcraft logs: the API client is no longer used; its file is still there");
        Changed?.Invoke();
        // Neither the file deleted nor the settings saved: nothing stops the next start using it.
        return deleted ? null : unsaved ? PassText.ApiClientNotRemoved(WarcraftLogsClientStore.FileName) : PassText.WarcraftLogsState(ApiClientState.NotDeleted);
    }

    private bool DeleteWarcraftLogsClient()
    {
        try
        {
            WarcraftLogsClientStore.Remove(_dataDir);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Write($"warcraft logs: the API client file could not be deleted: {ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>
    /// "Test": a new token with the saved client, then one query for the hour's points and the
    /// zones the API lists. What to say under the button.
    /// </summary>
    public async Task<string> TestWarcraftLogsClientAsync()
    {
        WarcraftLogsClient? client;
        int revision;
        lock (_gate) { client = _logsClient; revision = _logsRevision; }
        if (client is null || _logs is null) return "No client is saved.";
        bool Current()
        {
            lock (_gate) return revision == _logsRevision;
        }
        var test = await _logs.TestAsync(client, Current, CancellationToken.None);
        lock (_gate)
        {
            if (revision != _logsRevision) return WarcraftLogsApi.TestText(test with { Status = WarcraftLogsStatus.NotAsked });
            // Not opted in: the token was granted, so the client itself is not refused.
            if (test.Status is WarcraftLogsStatus.Ok or WarcraftLogsStatus.NotOptedIn) _logsRefused = false;
            else if (test.Status == WarcraftLogsStatus.Refused) _logsRefused = true;
            PublishWarcraftLogsState();
        }
        if (test.Status == WarcraftLogsStatus.Ok)
        {
            var zones = test.Zones ?? [];
            _log?.Write($"warcraft logs: the API client was tested: accepted; {zones.Count} zones listed"
                + (test.Rate is { } r ? $"; {r.SpentThisHour:0.#} of {r.LimitPerHour} points spent this hour" : ""));
            // What the API calls the zones, for when a raid is listed under another name.
            _log?.Write("warcraft logs: zones not frozen: " + string.Join(", ", zones.Where(z => !z.Frozen).Select(z => $"{z.Name} ({z.Id})")));
            foreach (var (_, names) in WarcraftLogsApi.ForeverRaids)
            {
                foreach (var z in WarcraftLogsApi.ZonesNamed(zones, names))
                {
                    _log?.Write($"warcraft logs: {z.Name}: zone {z.Id}{(z.Expansion is { } x ? ", " + x : "")}; encounters "
                        + string.Join(", ", z.Encounters.Select(e => $"{e.Name} ({e.Id})")));
                }
            }
        }
        else
        {
            // The app's own words only: what the API said (test.Said) is not logged, so it is
            // never in diagnostics.
            _log?.Write("warcraft logs: the API client was tested: " + (test.Problem ?? test.Status.ToString()));
        }
        Changed?.Invoke();
        return WarcraftLogsApi.TestText(test);
    }
}
