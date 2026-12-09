namespace AltStableCompanion.Core;

/// <summary>
/// How the controller reaches Codex: replaceable as a whole for the tests, which hand in a
/// shim, and there is no path from a shim back to the real one. <see cref="Generate"/> is
/// handed the job and the job folder (with the reference in it) and returns the picture or
/// why not; <see cref="CodexFound"/> says whether the CLI is there, and how it is signed in.
/// </summary>
public sealed record EnhanceHooks(
    Func<CodexJob, string, CancellationToken, Task<CodexResult>> Generate,
    Func<CancellationToken, Task<string?>> CodexFound,
    Func<CancellationToken, Task<CodexModelList?>>? CodexModels = null)
{
    /// <summary>
    /// The real thing: the CLI on PATH, its own home, its login status - looked for at each
    /// call, since the player may install Codex, or remove it, while the app runs.
    /// </summary>
    public static EnhanceHooks Real() => new(
        (job, dir, ct) => CodexImageGen.Find() is { } exe
            ? new CodexImageGen(exe, CodexImageGen.DefaultHome()).GenerateAsync(job, dir, ct)
            : Task.FromResult(new CodexResult(null, "codex is not on PATH", "")),
        async ct => CodexImageGen.Find() is { } exe ? await CodexImageGen.LoginStatusAsync(exe, ct) ?? CodexImageGen.InstalledNotSignedIn : null,
        async ct => CodexImageGen.Find() is { } exe ? await CodexImageGen.ListModelsAsync(exe, ct) : null);
}

/// <summary>
/// What turning enhanced portraits on would do now, counted the way the worker launches:
/// <see cref="Launch"/> pictures made at once (one Codex request each), <see cref="Held"/>
/// made before with other settings and kept until asked, <see cref="Done"/> already attempted
/// for these settings. <see cref="Refused"/> says why nothing would be made at all right now.
/// </summary>
public sealed record EnhancePlan(int Launch, int Held, int Done, string? Refused = null)
{
    /// <summary>The <see cref="Refused"/> of a count asked for before the Codex CLI was looked for: ask again once it has been.</summary>
    public const string CodexNotLookedFor = "the Codex CLI has not been looked for yet";

    public bool WaitingForCodex => Refused == CodexNotLookedFor;
}

public sealed partial class Controller
{
    /// <summary>A generation ended - written, refused, failed or cancelled - on whatever thread it ended on.</summary>
    public event Action<EnhanceResult>? EnhanceCompleted;

    private readonly SemaphoreSlim _enhanceWake = new(0, 1);
    // The generation in flight, if any. Never disposed: whoever cancels it (the window, quit,
    // Browse) does so outside the gate, after the worker may have let go of it.
    private CancellationTokenSource? _jobCts;
    // Under _gate: bumped by every change of the enhancement settings. A job knows the run it
    // was prepared in, and a failure of the account's turns off only that run (#102).
    private int _enhanceRun;
    private Task? _enhanceLoop;
    private string? _codexStatus;                            // null: not found; else how it is signed in
    private bool _codexProbed;
    private DateTime _codexProbedAt;                         // UTC; looked for again after ProbeAgain, or when asked
    private bool _reprobeCodex;
    // #105: the account's models are read on a task of their own, never behind a picture in
    // flight; asked again while it runs, it runs once more. Under _gate.
    private bool _listing, _listAgain, _listProbe;
    private Task? _listTask;
    // Cancelled at Quit: a Codex call the enhancer made on its own is killed with the app.
    private readonly CancellationTokenSource _enhanceStop = new();
    private int _sweptGeneration = -1;                      // the install whose open records were closed
    private string? _enhanceRefused;                         // why nobody is eligible right now, logged once
    // The pictures the player asked for again: the SIGNATURES that were held at the click - a
    // character, a capture, a combination - and nothing else. Kept in the data dir, so a batch
    // the app did not live to finish goes on after a restart; a signature leaves the set once
    // it is in the history. No settings change can widen it: another combination is another
    // signature, held until asked.
    private readonly HashSet<string> _remakeAllowed = new(StringComparer.Ordinal);
    private IReadOnlyList<(string Name, string Signature, bool Armory)> _held = [];   // what the window offers, as of the last look
    private Placement? _batch;                                           // this wake's placement, reused across its launches

    /// <summary>One wake's placement of the candidates: who is to launch, under which settings.</summary>
    private sealed record Placement((string Style, string Model, string Effort, int Level) Settings, int Generation,
        List<(EnhanceCandidate C, Primary P, string Signature)> Launch, int Done)
    {
        public int Launched;
    }

    private string RemakePath => Path.Combine(_dataDir, "remake.json");

    private void LoadRemake()
    {
        try
        {
            if (!File.Exists(RemakePath)) return;
            var list = System.Text.Json.JsonSerializer.Deserialize<List<string>>(File.ReadAllText(RemakePath));
            lock (_gate) { foreach (var sig in list ?? []) if (!string.IsNullOrWhiteSpace(sig)) _remakeAllowed.Add(sig); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _log?.Write($"enhance: {RemakePath} could not be read: {ex.Message}");
        }
    }

    // Under _gate.
    private void SaveRemake()
    {
        try
        {
            if (_remakeAllowed.Count == 0) { if (File.Exists(RemakePath)) File.Delete(RemakePath); return; }
            Directory.CreateDirectory(_dataDir);
            File.WriteAllText(RemakePath, System.Text.Json.JsonSerializer.Serialize(_remakeAllowed.Order(StringComparer.Ordinal).ToList()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Write($"enhance: {RemakePath} could not be written: {ex.Message}");
        }
    }

    /// <summary>How long the CLI's presence and sign-in are taken on trust while enhancing.</summary>
    public static readonly TimeSpan ProbeAgain = TimeSpan.FromMinutes(5);

    /// <summary>What one launch carries from its preparation to its publication.</summary>
    private sealed record EnhanceJob(string Guid, string Base, string Name, string Signature, string SourceHash,
        CutoutMeta PrimaryMeta, string Style, string Dir, CodexJob Codex, int Generation, string InstallDir, string PrimaryPath,
        string AccountsDir, int Run);

    /// <summary>The worker is nudged: something that decides who is eligible changed.</summary>
    private void WakeEnhancer()
    {
        try { _enhanceWake.Release(); } catch (SemaphoreFullException) { }
    }

    private void StartEnhancer()
    {
        if (_enhance is null) return;
        // Job folders are this run's; whatever a run that did not end left is a copy of a
        // portrait nobody needs.
        TryDeleteDir(Path.Combine(_dataDir, "enhance"));
        LoadRemake();
        _enhanceLoop = Task.Run(EnhanceLoopAsync);
        WakeEnhancer();
    }

    private async Task EnhanceLoopAsync()
    {
        while (true)
        {
            try
            {
                await _enhanceWake.WaitAsync();
                lock (_gate) { if (_stopping) return; }
                // Read with each look for Codex while enhancing; never while off and unasked -
                // a refresh may reach OpenAI.
                if (await ProbeCodexAsync() && EnhanceOn()) StartListing(probe: false);
                _batch = null;   // a wake looks at everyone again; the launches of one wake share that look
                while (true)
                {
                    var job = PrepareEnhancement();
                    if (job is null) break;
                    CancellationTokenSource cts;
                    // The settings or the install may have changed while the job was prepared.
                    string? abandon;
                    lock (_gate)
                    {
                        abandon = _stopping ? "the app is stopping"
                            : !_settings.Enhance ? "turned off before the launch"
                            : _settings.EnhanceStyle != job.Style ? "the style changed before the launch"
                            : _settings.EnhanceModel != job.Codex.Model ? "the model changed before the launch"
                            : job.Generation != _generation ? "the game changed before the launch"
                            : null;
                        cts = abandon is null ? _jobCts = new CancellationTokenSource() : new CancellationTokenSource();
                    }
                    if (abandon is not null)
                    {
                        AbandonJob(job, abandon);
                        if (_stopping) return;
                        continue;
                    }
                    CodexResult result;
                    try
                    {
                        result = await _enhance!.Generate(job.Codex, job.Dir, cts.Token);
                    }
                    catch (Exception ex)
                    {
                        result = new CodexResult(null, "the generation threw: " + ex.Message, "");
                    }
                    lock (_gate) { if (ReferenceEquals(_jobCts, cts)) _jobCts = null; }
                    PublishEnhancement(job, result);
                }
            }
            catch (Exception ex)
            {
                _log?.Write($"the enhancer stopped on an error and will try again on the next wake: {ex}");
            }
        }
    }

    // Once at the start, so the window is right before the box is ticked; then, while
    // enhancing, when the window asked (the setting changed) or after a while.
    // True when it looked.
    private async Task<bool> ProbeCodexAsync()
    {
        bool probe;
        lock (_gate)
        {
            probe = !_codexProbed || (_settings.Enhance && (_reprobeCodex || DateTime.UtcNow - _codexProbedAt > ProbeAgain));
            _reprobeCodex = false;
        }
        if (!probe) return false;
        var status = await _enhance!.CodexFound(_enhanceStop.Token);
        lock (_gate) Probed(status);
        Changed?.Invoke();
        return true;
    }

    // Under _gate.
    private void Probed(string? status)
    {
        _codexProbed = true;
        _codexProbedAt = DateTime.UtcNow;
        _codexStatus = status;
        _current = _current with { CodexStatus = status, CodexProbed = true };
    }

    private bool EnhanceOn() { lock (_gate) return _settings.Enhance; }

    private static bool SignedIn(string? status) => status is not null && status != CodexImageGen.InstalledNotSignedIn;

    /// <summary>
    /// The window opened the model list (#105): whether Codex is signed in is looked at again -
    /// the player may have installed it or signed in since - and, if it is, its models are read.
    /// </summary>
    public void ListCodexModels() => StartListing(probe: true);

    private void StartListing(bool probe)
    {
        lock (_gate)
        {
            if (_stopping || _enhance?.CodexModels is null) return;
            _listProbe |= probe;
            if (_listing) { _listAgain = true; return; }
            _listing = true;
            _listTask = Task.Run(ListModelsAsync);
        }
    }

    private async Task ListModelsAsync()
    {
        try
        {
            await ListModelsLoopAsync(_enhanceStop.Token);
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException) _log?.Write($"enhance: Codex's models could not be listed: {ex.Message}");
            lock (_gate) _listing = false;
        }
    }

    // Until nobody asked again meanwhile. Leaves _listing false, or true when the app stops.
    // Whether this worker goes on is decided under the lock that gives up _listing: once it
    // is false, a new request starts a worker of its own, and this one must be done.
    private async Task ListModelsLoopAsync(CancellationToken stop)
    {
        while (true)
        {
            bool probe;
            bool read;
            string? status;
            lock (_gate)
            {
                // Only the player's open counts while enhancement is off: an automatic read
                // queued while it was on is dropped once it is turned off - a read may reach OpenAI.
                probe = _listProbe;
                read = probe || _settings.Enhance;
                _listProbe = false; _listAgain = false; status = _codexStatus;
            }
            if (probe)
            {
                status = await _enhance!.CodexFound(stop);
                lock (_gate) { if (_stopping) return; Probed(status); }
            }
            CodexModelList? models = null;
            if (read && SignedIn(status) && !stop.IsCancellationRequested)
            {
                try { models = await _enhance!.CodexModels!(stop); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _log?.Write($"enhance: Codex's models could not be listed: {ex.Message}"); }
            }
            bool again;
            lock (_gate)
            {
                if (_stopping) return;
                // Signed out, gone or failed: no list, and the window's field is a plain box.
                // A dropped automatic read leaves the list as it was.
                if (read) _current = _current with { CodexModels = models?.Models, CodexModelsAccount = models?.Account ?? false };
                again = _listAgain;
                if (!again) _listing = false;
            }
            if (read) Changed?.Invoke();
            if (!again) return;
        }
    }

    /// <summary>
    /// Under the pass gate, then the state gate, as a pass is: the next character to spend a
    /// generation on, its attempt recorded BEFORE this returns, or null when there is none.
    /// </summary>
    private EnhanceJob? PrepareEnhancement()
    {
        lock (_passGate)
        {
            Settings settings;
            WowInstall install;
            int generation;
            string? codex;
            bool sweep;
            ShellState shell;
            int run;
            lock (_gate)
            {
                if (_stopping || _current.Shell.Install is null) return Idle(null);
                settings = _settings;
                run = _enhanceRun;
                shell = _current.Shell;
                install = shell.Install!;
                generation = _generation;
                codex = _codexStatus;
                sweep = _sweptGeneration != generation;
                _sweptGeneration = generation;
            }
            // Whatever is still open in this install's history was begun by a run that did not
            // live to end it: this loop is the only launcher, and nothing of its is in flight
            // here. Closed, the row stops saying "enhancing"; the signature stays attempted.
            if (sweep)
            {
                var swept = new CutoutFolder(install.CutoutAddonDir);
                var closed = AttemptHistory.CloseOpen(swept.EnhancedDir,
                    Attempt.Cancelled + ": the app did not live to finish it", _clock(), m => _log?.Write("enhance: " + m));
                if (closed > 0)
                {
                    _log?.Write($"enhance: {closed} attempt(s) left open by an earlier run closed");
                    RefreshAfterEnhancement(swept, generation, null);
                }
            }
            // Free, so before the settings that decide spending: a picture made before is drawn
            // whether enhancing is on or not. Not while paused: nothing is written then.
            if (!shell.FirstStart && !shell.Paused) RestoreFromOriginals(install, generation);
            if (!settings.Enhance || shell.FirstStart || shell.Paused) return Idle(null);
            if (codex is null) return Idle("the Codex CLI is not on this PC");
            if (!install.RosterDrawsEnhanced) return Idle("the installed AltStable Roster cannot draw enhanced pictures");

            var folder = new CutoutFolder(install.CutoutAddonDir);
            if (!folder.Exists) return Idle("no portraits yet");
            var batch = _batch;
            var under = (settings.EnhanceStyle, settings.EnhanceModel, settings.EnhanceEffort, settings.EnhanceMinLevel);
            // A wake that arrived during the last generation - a pass after a roster or file
            // change, a setting - means the look is stale: a character hidden meanwhile, or an
            // account that can no longer be read, must not be sent from the old list.
            if (_enhanceWake.CurrentCount > 0) batch = null;
            if (batch is null || batch.Settings != under || batch.Generation != generation)
            {
                // The look: everyone placed - to launch, held, or done - once per wake, so the
                // held are offered together and the batch does not hash the roster for every launch.
                batch = _batch = Place(folder, install, settings, generation, under);
                if (batch is null) return null;
            }

            while (batch.Launched < batch.Launch.Count)
            {
                var (c, placedPrimary, placed) = batch.Launch[batch.Launched++];
                // The placement is a wake old, and a wake comes two seconds after the roster
                // changed on disk: the roster is read again for the one being launched. Hidden
                // since, below the level, another portrait, another race or class - or an
                // account that can no longer be read, which refuses everyone - and the look is
                // done again rather than spending on the old one.
                var freshSnapshot = SavedVariablesReader.Snapshot(install.AccountsDir, m => _log?.Write(m));
                var primaries = folder.Primaries(PortraitJudge.From(freshSnapshot));
                var fresh = Eligibility.Select(freshSnapshot,
                    settings.EnhanceMinLevel, guid => primaries.TryGetValue(guid, out var p) ? p.Base : null);
                if (fresh.Refused is { } refusedNow) { _batch = null; return Idle(refusedNow); }
                var still = fresh.Candidates.FirstOrDefault(e => e.Guid == c.Guid);
                if (still is null || still.Character != c.Character || still.FileBase != c.FileBase)
                {
                    _batch = null;
                    return PrepareEnhancement();
                }
                // The portrait, its sidecar and the history, likewise: a capture since (the same
                // pixels with a new epoch included), a render that is now newer, or a record since
                // would make it another picture.
                if (!primaries.TryGetValue(c.Guid, out var now) || !SamePrimary(now, placedPrimary))
                {
                    _batch = null;
                    return PrepareEnhancement();
                }
                var meta = now.Meta;
                var primary = now.Path;
                string sourceHash;
                RgbaImage canvas;
                try
                {
                    sourceHash = EnhancementSignature.HashOf(primary);
                    canvas = TgaCodec.Read(primary);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TgaFormatException)
                {
                    _log?.Write($"enhance: {c.FileBase}.tga could not be read this time: {ex.Message}");
                    continue;
                }
                var signature = EnhancementSignature.Compute(c.Guid, meta.Epoch, sourceHash, c.Character,
                    settings.EnhanceStyle, settings.EnhanceModel, settings.EnhanceEffort);
                if (signature != placed) { _batch = null; return PrepareEnhancement(); }
                AttemptHistory history;
                try
                {
                    history = AttemptHistory.Load(folder.EnhancedDir, c.Guid);
                }
                catch (AttemptHistoryException ex)
                {
                    _log?.Write($"enhance: {c.Character.Name} skipped: {ex.Message}");
                    continue;
                }
                if (!history.MayLaunch(signature)) continue;
                // The armory hold, at the launch too: a render's picture is made at most every N
                // days unless the player asked for this one - the retry after a cancel included.
                var confirmed = Allowed(signature) || AskedFor(c.Guid, now);
                if (now.Armory && !confirmed && (Armory.HeldUntil(history, settings.ArmoryRemakeHours, _clock()) is not null
                    || !settings.ArmoryEnhanceAuto
                    || (settings.ArmoryDailyLimit && Armory.LaunchedToday(folder.EnhancedDir, _clock()) >= settings.ArmoryDailyMax)))
                {
                    continue;
                }

                // The job folder: the reference (the manifest's crop of the primary, as a PNG),
                // and later the verdict. Ours, deleted when the job ends.
                var dir = Path.Combine(_dataDir, "enhance", Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(dir);
                    var w = Math.Clamp(meta.W, 1, canvas.Width);
                    var h = Math.Clamp(meta.H, 1, canvas.Height);
                    PngCodec.Write(Path.Combine(dir, "reference.png"), canvas.Crop(0, 0, w, h));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log?.Write($"enhance: the job folder could not be made: {ex.Message}");
                    return Idle("the job folder could not be made - see the log");
                }
                // The record, before the launch: whatever happens from here, this signature was attempted.
                try
                {
                    history.Begin(new Attempt
                    {
                        Signature = signature, Base = c.FileBase, Started = _clock(),
                        Style = settings.EnhanceStyle, Model = settings.EnhanceModel, Effort = settings.EnhanceEffort,
                        Prompt = EnhancementPrompt.Version, Epoch = meta.Epoch, SourceHash = sourceHash,
                        Source = now.Armory ? Attempt.FromArmory : Attempt.FromCapture,
                        Confirmed = confirmed ? true : null,
                    });
                }
                catch (AttemptHistoryException ex)
                {
                    _log?.Write($"enhance: {c.Character.Name} not launched: {ex.Message}");
                    TryDeleteDir(dir);
                    continue;
                }
                // The player's "Check now" is spent on this attempt, whatever comes of it.
                AskedDone(c.Guid);
                var codexJob = new CodexJob(EnhancementPrompt.Build(c.Character, settings.EnhanceStyle),
                    Path.Combine(dir, "reference.png"), settings.EnhanceModel, settings.EnhanceEffort,
                    TimeSpan.FromSeconds(settings.EnhanceTimeoutSeconds));
                lock (_gate)
                {
                    _enhanceRefused = null;
                    // Counted through the batch, the ones already made included: "B (2 of 3)".
                    _current = _current with { Shell = _current.Shell with { Enhancing = $"{c.Character.Name} ({batch.Done + batch.Launched} of {batch.Done + batch.Launch.Count})" } };
                }
                // The row says "Enhancing" from now: the record is open.
                RefreshAfterEnhancement(folder, generation, null);
                Changed?.Invoke();
                _log?.Write($"enhance: {c.Character.Name} ({c.FileBase}), {settings.EnhanceStyle}, {settings.EnhanceModel} {settings.EnhanceEffort}");
                return new EnhanceJob(c.Guid, c.FileBase, c.Character.Name, signature, sourceHash, meta, settings.EnhanceStyle,
                    dir, codexJob, generation, install.CutoutAddonDir, primary, install.AccountsDir, run);
            }
            return Idle(null, keepHeld: true);
        }
    }

    // Under _passGate. Everyone eligible, placed: to launch (in roster order), held (offered to
    // the window, by name, sorted), or done. Null when the roster refuses.
    private Placement? Place(CutoutFolder folder, WowInstall install, Settings settings, int generation,
        (string Style, string Model, string Effort, int Level) under)
    {
        HashSet<string> allowed;
        lock (_gate) { allowed = [.. _remakeAllowed]; }
        var plan = PlanLaunches(folder, install, settings, allowed);
        if (plan.Refused is { } refused) { Idle(refused); return null; }
        var (launch, held, done, inHistory) = (plan.Launch, plan.Held, plan.Done, plan.InHistory);
        var skipped = plan.Skipped.Count == 0 ? null : plan.Skipped;
        var names = held.Where(h => !h.Armory).Select(h => h.Name).ToList();
        var armoryNames = held.Where(h => h.Armory).Select(h => h.Name).ToList();
        var changed = false;
        lock (_gate)
        {
            _held = held;
            // A permission that is in the history has been used: the set shrinks to nothing, and the file with it.
            if (inHistory.Count > 0) { _remakeAllowed.ExceptWith(inHistory); SaveRemake(); }
            if (!(_current.Shell.EnhanceHeld ?? []).SequenceEqual(names))
            {
                _current = _current with { Shell = _current.Shell with { EnhanceHeld = names.Count == 0 ? null : names } };
                changed = true;
            }
            if (!(_current.Shell.ArmoryHeld ?? []).SequenceEqual(armoryNames))
            {
                _current = _current with { Shell = _current.Shell with { ArmoryHeld = armoryNames.Count == 0 ? null : armoryNames } };
                changed = true;
            }
            if (!SameSkipped(_current.Shell.EnhanceSkipped, skipped))
            {
                _current = _current with { Shell = _current.Shell with { EnhanceSkipped = skipped } };
                changed = true;
            }
        }
        if (changed) Changed?.Invoke();
        return new Placement(under, generation, launch, done);
    }

    private static bool SameSkipped(IReadOnlyDictionary<string, string>? a, IReadOnlyDictionary<string, string>? b) =>
        ReferenceEquals(a, b) || (a is not null && b is not null && a.Count == b.Count
            && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value));

    private sealed record LaunchPlan(
        List<(EnhanceCandidate C, Primary P, string Signature)> Launch,
        List<(string Name, string Signature, bool Armory)> Held, int Done, List<string> InHistory, string? Refused,
        IReadOnlyDictionary<string, string> Skipped);

    // Under _passGate. Who would launch, who is held and who is done, under these settings -
    // reading the disk and changing nothing: the worker places its batch from it, and the
    // window's count before turning this on is the same call.
    private LaunchPlan PlanLaunches(CutoutFolder folder, WowInstall install, Settings settings, IReadOnlySet<string> allowed)
    {
        var snapshot = SavedVariablesReader.Snapshot(install.AccountsDir, m => _log?.Write(m));
        var primaries = folder.Primaries(PortraitJudge.From(snapshot));
        var eligible = Eligibility.Select(snapshot, settings.EnhanceMinLevel, guid => primaries.TryGetValue(guid, out var p) ? p.Base : null);
        if (eligible.Refused is { } refused) return new([], [], 0, [], refused, new Dictionary<string, string>());

        var held = new List<(string Name, string Signature, bool Armory)>();
        // Automatic armory pictures left today, with the limit on: the rest wait for tomorrow.
        var budget = settings.ArmoryDailyLimit ? settings.ArmoryDailyMax - Armory.LaunchedToday(folder.EnhancedDir, _clock()) : int.MaxValue;
        var launch = new List<(EnhanceCandidate C, Primary P, string Signature)>();
        var done = 0;
        var inHistory = new List<string>();
        foreach (var c in eligible.Candidates)
        {
            if (!primaries.TryGetValue(c.Guid, out var p)) continue;
            var (primary, meta) = (p.Path, p.Meta);
            if (meta.Guid != c.Guid || !File.Exists(primary)) continue;
            string sourceHash;
            try
            {
                sourceHash = EnhancementSignature.HashOf(primary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log?.Write($"enhance: {c.FileBase}.tga could not be read this time: {ex.Message}");
                continue;
            }
            var signature = EnhancementSignature.Compute(c.Guid, meta.Epoch, sourceHash, c.Character,
                settings.EnhanceStyle, settings.EnhanceModel, settings.EnhanceEffort);
            AttemptHistory history;
            try
            {
                history = AttemptHistory.Load(folder.EnhancedDir, c.Guid);
            }
            catch (AttemptHistoryException ex)
            {
                _log?.Write($"enhance: {c.Character.Name} skipped: {ex.Message}");
                continue;
            }
            if (!history.MayLaunch(signature))
            {
                done++;
                if (allowed.Contains(signature)) inHistory.Add(signature);
                continue;
            }
            // A picture made from THIS portrait, with other settings or wording, stays until the
            // player asks for it: a style change or an app update is not a decision to spend. A
            // new capture (another epoch or other bytes) or no picture at all is.
            var made = history.WrittenFrom(meta.Epoch, sourceHash);
            if (!allowed.Contains(signature) && made is not null
                && File.Exists(Path.Combine(folder.EnhancedDir, c.FileBase + ".tga")))
            {
                held.Add((c.Character.Name, signature, false));
                continue;
            }
            if (p.Armory && !allowed.Contains(signature) && !AskedFor(c.Guid, p))
            {
                // A render's picture at most every N days (#63): this one waits, unasked, until then.
                if (Armory.HeldUntil(history, settings.ArmoryRemakeHours, _clock()) is not null) continue;
                // Not on its own: offered, as a picture of other settings is.
                if (!settings.ArmoryEnhanceAuto)
                {
                    held.Add((c.Character.Name, signature, true));
                    continue;
                }
                if (budget <= 0) continue;
                budget--;
            }
            launch.Add((c, p, signature));
        }
        held.Sort((x, y) => string.Compare(x.Name, y.Name, StringComparison.OrdinalIgnoreCase));
        return new(launch, held, done, inHistory, null, eligible.Skipped ?? new Dictionary<string, string>());
    }

    /// <summary>
    /// What turning enhanced portraits on - from this level, in this style - would do now:
    /// the worker's own placement, under the worker's own checks, with nothing changed and
    /// nothing spent. Reads every account's file and hashes the portraits, under the pass
    /// gate: off the UI thread.
    /// </summary>
    public EnhancePlan PlanEnhancement(int minLevel, string style)
    {
        lock (_passGate) return Plan(minLevel, style);
    }

    /// <summary>
    /// A press of "Make N pictures": the ticket <see cref="TurnOnEnhance"/> needs. The press
    /// waits behind a pass for as long as the pass takes, and the player may back out
    /// meanwhile - <see cref="WithdrawEnhance"/> - which no later turn-on may overrule.
    /// </summary>
    public int PressEnhance()
    {
        lock (_gate) return ++_enhancePress;
    }

    /// <summary>
    /// The player backed out of the question after pressing - unticked, cancelled, changed the
    /// level or the style - before the window heard back. Whichever way the press went, it is
    /// off afterwards: a press still on its way turns nothing on, and one that already turned
    /// it on is turned off again, under the same gate. Only for the player's own backing out:
    /// the window closing the question because it is on is not one.
    /// </summary>
    public void WithdrawEnhance(int press)
    {
        CancellationTokenSource? cancel = null;
        var changed = false;
        lock (_gate)
        {
            if (press == _enhancePress) _enhancePress++;
            if (press == _committedPress)
            {
                _committedPress = 0;
                if (_settings.Enhance)
                {
                    cancel = ChangeEnhance(_settings with { Enhance = false });
                    changed = true;
                }
            }
        }
        if (changed)
        {
            _log?.Write("enhance: turned off again - the player backed out right after pressing Make");
            AfterEnhanceChange(cancel);
        }
    }

    private int _enhancePress;                                // under _gate: the press that may still turn it on
    private int _committedPress;                              // under _gate: the press that did, if the window has not heard yet

    /// <summary>For tests only: held, it stands in for a pass that takes its time.</summary>
    internal Lock PassGate => _passGate;

    /// <summary>
    /// "Make N pictures": on, but only if the press was not withdrawn, and only if what it
    /// would make now is still what the player was <paramref name="shown"/> - a capture
    /// converted while they read the question would make it more. Counted under the pass gate,
    /// so no pass comes between; the press is checked and the setting changed under the state
    /// gate, as one step, so a withdrawal is either before it (off) or after it (an ordinary
    /// turning off). Null when it is on; otherwise the count as it is now, and it stays off.
    /// </summary>
    public EnhancePlan? TurnOnEnhance(int minLevel, string style, EnhancePlan shown, int press)
    {
        lock (_passGate)
        {
            var now = Plan(minLevel, style);
            if (now != shown || now.WaitingForCodex) return now;
            CancellationTokenSource? cancel;
            lock (_gate)
            {
                if (press != _enhancePress) return now;
                cancel = ChangeEnhance(_settings with { Enhance = true, EnhanceMinLevel = minLevel, EnhanceStyle = style });
                _committedPress = press;
            }
            AfterEnhanceChange(cancel);
            return null;
        }
    }

    // Under _passGate.
    private EnhancePlan Plan(int minLevel, string style)
    {
        Settings settings;
        WowInstall? install;
        string? codex;
        bool probed;
        HashSet<string> allowed;
        lock (_gate)
        {
            settings = _settings with { Enhance = true, EnhanceMinLevel = minLevel, EnhanceStyle = style };
            install = _current.Shell.Install;
            codex = _codexStatus;
            probed = _codexProbed;
            allowed = [.. _remakeAllowed];
        }
        if (install is null) return new(0, 0, 0, "no WoW folder is chosen");
        // Not looked for is not "not there": the window asks again once it has been.
        if (!probed) return new(0, 0, 0, EnhancePlan.CodexNotLookedFor);
        if (codex is null) return new(0, 0, 0, "the Codex CLI is not on this PC");
        if (!install.RosterDrawsEnhanced) return new(0, 0, 0, "the installed AltStable Roster cannot draw enhanced pictures");
        var folder = new CutoutFolder(install.CutoutAddonDir);
        if (!folder.Exists) return new(0, 0, 0);
        var plan = PlanLaunches(folder, install, settings, allowed);
        return new(plan.Launch.Count, plan.Held.Count, plan.Done, plan.Refused);
    }

    // Nothing to do, and why - said once in the log when it is a reason. Before the look, the
    // hold is cleared: the names the window offers are the last look's, and there was none.
    private EnhanceJob? Idle(string? because, bool keepHeld = false)
    {
        var changed = false;
        lock (_gate)
        {
            if (because is not null && _enhanceRefused != because) { _log?.Write("enhance: " + because); _enhanceRefused = because; }
            if (_current.Shell.Enhancing is not null)
            {
                _current = _current with { Shell = _current.Shell with { Enhancing = null } };
                changed = true;
            }
            if (!keepHeld && (_current.Shell.EnhanceHeld is not null || _current.Shell.ArmoryHeld is not null || _held.Count > 0))
            {
                _held = [];
                _current = _current with { Shell = _current.Shell with { EnhanceHeld = null, ArmoryHeld = null } };
                changed = true;
            }
            // Off, or unable to run: nobody is "not enhanced" for a reason of their own.
            if (!keepHeld && _current.Shell.EnhanceSkipped is not null)
            {
                _current = _current with { Shell = _current.Shell with { EnhanceSkipped = null } };
                changed = true;
            }
        }
        if (changed) Changed?.Invoke();
        return null;
    }

    // The job never ran: the record it left says so.
    private void AbandonJob(EnhanceJob job, string why)
    {
        var outcome = Attempt.Cancelled + ": " + why;
        var folder = new CutoutFolder(job.InstallDir);
        lock (_passGate)
        {
            Record(folder, job, outcome, null);
            RefreshAfterEnhancement(folder, job.Generation, null);
        }
        TryDeleteDir(job.Dir);
        Ended(job, outcome);
    }

    // How it ended, for the status line, the tooltip and the balloon.
    private void Ended(EnhanceJob job, string outcome, bool turnedOff = false)
    {
        var result = new EnhanceResult(_clock(), job.Name, outcome) { TurnedOff = turnedOff };
        lock (_gate)
        {
            // The activity ends with the job, not with the next look for one.
            _current = _current with { Shell = _current.Shell with { Enhancing = null, LastEnhanceResult = job.Generation == _generation ? result : _current.Shell.LastEnhanceResult } };
        }
        Changed?.Invoke();
        EnhanceCompleted?.Invoke(result);
    }

    /// <summary>
    /// What came back, decoded and checked OUTSIDE the gates; then, under them, the record and
    /// the files, in that order - the record first, so a crash between the two leaves an
    /// attempt that says "written" (the signature stays attempted, the player sees no picture
    /// and can delete the record to try again). A picture that came back complete is written
    /// into the install it was made for, whatever changed meanwhile: the usage is spent, and
    /// the portrait it was made from is the one check that matters.
    /// </summary>
    private void PublishEnhancement(EnhanceJob job, CodexResult result)
    {
        string outcome;
        Cutout? cutout = null;
        string? outputHash = null;
        if (!result.Ok)
        {
            outcome = (result.Failure == "cancelled" ? Attempt.Cancelled : Attempt.Failed + ": " + result.Failure);
            if (result.Detail.Length > 0) _log?.Write($"enhance: {job.Name}: {result.Failure}\n{result.Detail}");
        }
        else
        {
            try
            {
                var png = PngCodec.Read(result.Png!);
                cutout = Enhancement.ToCutout(png, job.PrimaryMeta with
                {
                    Shots = null,
                    // A render's own facts are its sidecar's, not the picture's.
                    Url = null, ETag = null, LastModified = null, Fetched = null, TgaHash = null, Skew = null,
                    Enhancement = new EnhancementMeta
                    {
                        SourceHash = job.SourceHash, Style = job.Style, Model = job.Codex.Model,
                        Effort = job.Codex.Effort, Prompt = EnhancementPrompt.Version, Signature = job.Signature,
                        Generated = DateTime.UtcNow,
                    },
                });
                var ms = new MemoryStream();
                TgaCodec.Write(ms, cutout.Canvas);
                outputHash = EnhancementSignature.HashOf(ms.ToArray());
                cutout = cutout with { Meta = cutout.Meta with { Enhancement = cutout.Meta.Enhancement! with { OutputHash = outputHash } } };
                outcome = Attempt.Written;
            }
            catch (PngFormatException ex)
            {
                outcome = Attempt.Failed + ": " + ex.Message;
            }
            catch (ThumbnailException ex)
            {
                outcome = Attempt.Refused + ": " + ex.Message;
            }
        }

        lock (_passGate)
        {
            var folder = new CutoutFolder(job.InstallDir);
            if (outcome == Attempt.Written)
            {
                // The portrait it was made from must still be the portrait: a new capture
                // since, or a render that took its place, means a new signature, and this
                // picture is nobody's.
                string now;
                try
                {
                    var judge = PortraitJudge.From(SavedVariablesReader.Snapshot(job.AccountsDir, m => _log?.Write(m)));
                    now = folder.Primaries(judge).TryGetValue(job.Guid, out var p) && SamePath(p.Path, job.PrimaryPath)
                        ? EnhancementSignature.HashOf(job.PrimaryPath) : "";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { now = ""; }
                if (now != job.SourceHash) outcome = Attempt.Failed + ": the portrait changed while the picture was made";
            }
            Record(folder, job, outcome, outputHash, account: !result.Ok && result.Account);
            if (outcome == Attempt.Written)
            {
                try
                {
                    folder.WriteEnhanced(job.Base, cutout!.Canvas, cutout.Meta);
                    _log?.Write($"enhance: {job.Name} written ({cutout.Meta.W}x{cutout.Meta.H})");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log?.Write($"enhance: {job.Name}: the picture could not be written: {ex.Message}");
                    // The record said written; it must not stay saying so.
                    outcome = Attempt.Failed + ": could not be written - " + ex.Message;
                    Record(folder, job, outcome, null);
                }
            }
            else
            {
                _log?.Write($"enhance: {job.Name}: {outcome}");
            }
            RefreshAfterEnhancement(folder, job.Generation, outcome == Attempt.Written ? job.Name : null);
        }
        if (outcome == Attempt.Written) KeepOriginal(job, result.Png!);
        TryDeleteDir(job.Dir);
        Ended(job, outcome, turnedOff: !result.Ok && result.Account && TurnOffForAccount(job));
    }

    /// <summary>
    /// A failure that is the account's (#102: the model refused, no image tool on ChatGPT Free)
    /// would repeat for every character left, each one a Codex turn spent: enhancement is
    /// turned off, and says why. The attempt did not use its signature up, so turning it back
    /// on - through the usual count - tries those characters again. False when it was off
    /// already, or when the settings changed since the job was prepared: a model refused just
    /// before the player applied another says nothing about the new one.
    /// </summary>
    private bool TurnOffForAccount(EnhanceJob job)
    {
        CancellationTokenSource? cancel;
        lock (_gate)
        {
            if (!_settings.Enhance || job.Run != _enhanceRun) return false;
            cancel = ChangeEnhance(_settings with { Enhance = false });
        }
        _log?.Write("enhance: turned off - the failure is the account's, and every character would fail the same way");
        AfterEnhanceChange(cancel);
        return true;
    }

    /// <summary>
    /// Where Codex's pictures are kept whole, as they came back, one per signature - the
    /// enhanced sidecar names it. The game draws a resample of it, so another size is made
    /// again from this file rather than from a new run. The app's own, not the contract's: the
    /// game never reads it, and it stays out of the AddOns folder.
    /// </summary>
    public string OriginalsDir => Path.Combine(_dataDir, "originals");

    public string OriginalPath(string signature) => Path.Combine(OriginalsDir, signature + ".png");

    /// <summary>
    /// A portrait whose picture was made before, but whose Enhanced\&lt;base&gt;.tga is now another
    /// one's: rebuilt from its kept original, with no Codex run. 1.2.0 put a render in a capture's
    /// place and made the render's picture over the capture's; when the capture became the
    /// portrait again, the enhancer counted its picture as made (its signature is in the history)
    /// and the game drew it plain. The same happens whenever a capture and a render trade places.
    /// Nothing is recorded: nothing was launched, and the attempt that made it still says so.
    /// </summary>
    private void RestoreFromOriginals(WowInstall install, int generation)
    {
        var folder = new CutoutFolder(install.CutoutAddonDir);
        if (!folder.Exists || !Directory.Exists(OriginalsDir)) return;
        lock (_passGate)
        {
            var restored = 0;
            var judge = PortraitJudge.From(SavedVariablesReader.Snapshot(install.AccountsDir, m => _log?.Write(m)));
            foreach (var (guid, p) in folder.Primaries(judge))
            {
                if (folder.Attached(p.Base, p.Path, p.Meta.Guid) is not null) continue;
                try
                {
                    // The history first: only a portrait with a picture made for its epoch is hashed.
                    var history = AttemptHistory.Load(folder.EnhancedDir, guid);
                    if (!history.Attempts.Any(a => a.Outcome == Attempt.Written && a.Epoch == p.Meta.Epoch)) continue;
                    var made = history.WrittenFrom(p.Meta.Epoch, EnhancementSignature.HashOf(p.Path));
                    if (made is null || !File.Exists(OriginalPath(made.Signature))) continue;
                    var cutout = Enhancement.ToCutout(PngCodec.Read(File.ReadAllBytes(OriginalPath(made.Signature))), p.Meta with
                    {
                        Shots = null,
                        Url = null, ETag = null, LastModified = null, Fetched = null, TgaHash = null, Skew = null,
                        Enhancement = new EnhancementMeta
                        {
                            SourceHash = made.SourceHash, Style = made.Style, Model = made.Model, Effort = made.Effort,
                            Prompt = made.Prompt, Signature = made.Signature, Generated = (made.Ended ?? made.Started).ToUniversalTime(),
                        },
                    });
                    var ms = new MemoryStream();
                    TgaCodec.Write(ms, cutout.Canvas);
                    var outputHash = EnhancementSignature.HashOf(ms.ToArray());
                    folder.WriteEnhanced(p.Base, cutout.Canvas, cutout.Meta with { Enhancement = cutout.Meta.Enhancement! with { OutputHash = outputHash } });
                    _log?.Write($"enhance: {p.Base}: the picture made from it before was rebuilt from its original (no Codex run)");
                    restored++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AttemptHistoryException
                    or PngFormatException or ThumbnailException or ArgumentException)
                {
                    _log?.Write($"enhance: {p.Base}: the picture made before could not be rebuilt: {ex.Message}");
                }
            }
            if (restored > 0) RefreshAfterEnhancement(folder, generation, null);
        }
    }

    /// <summary>
    /// After the picture is written, never instead of it: the TGA is what the player sees, and
    /// a copy that cannot be kept is said in the log and costs nothing else.
    /// </summary>
    private void KeepOriginal(EnhanceJob job, byte[] png)
    {
        var path = OriginalPath(job.Signature);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(OriginalsDir);
            File.WriteAllBytes(tmp, png);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Write($"enhance: {job.Name}: the full-size picture could not be kept: {ex.Message}");
            try { File.Delete(tmp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private void Record(CutoutFolder folder, EnhanceJob job, string outcome, string? outputHash, bool account = false)
    {
        try
        {
            var history = AttemptHistory.Load(folder.EnhancedDir, job.Guid);
            history.End(job.Signature, outcome, _clock(), outputHash, account);
            // A permission is used up once the history refuses the signature (made, refused,
            // failed, or cancelled twice); a cancel the history would try once more keeps it.
            if (!history.MayLaunch(job.Signature))
            {
                lock (_gate) { if (_remakeAllowed.Remove(job.Signature)) SaveRemake(); }
            }
        }
        catch (AttemptHistoryException ex)
        {
            _log?.Write($"enhance: {ex.Message}");
        }
    }

    // Under _passGate. The manifest and the rows again, from the folder as it is now; the
    // notice, when a picture was written - beside the last pass's, never instead of it.
    private void RefreshAfterEnhancement(CutoutFolder folder, int generation, string? written)
    {
        IReadOnlyList<ManifestEntry> entries;
        IReadOnlyDictionary<string, DateTime> times;
        IReadOnlySet<string>? roster;
        try
        {
            // The pass of this install remembers what the last listing found: it decides what
            // is new, so the log says a warning when it appears and not at every look.
            ConvertPass? pass;
            lock (_gate) pass = generation == _generation ? _pass : null;
            var listed = new List<string>();
            WowInstall? install;
            bool armory;
            lock (_gate)
            {
                install = generation == _generation ? _current.Shell.Install : null;
                armory = _settings.Armory == true;
            }
            // Another install meanwhile: nothing this writes is kept, and its roster is not this one's.
            var snapshot = install is null ? null : SavedVariablesReader.Snapshot(install.AccountsDir, m => _log?.Write(m));
            var judge = snapshot is null ? PortraitJudge.Unknown : PortraitJudge.From(snapshot);
            roster = snapshot is null ? null : Leftovers.Roster(install!.AccountsDir, snapshot);
            entries = folder.Inventory(judge, listed.Add);
            if (armory && install is not null) entries = Armory.Flag(entries, folder, install, m => _log?.Write(m));
            if (pass is not null) pass.Listed(listed);
            else foreach (var m in listed) _log?.Write(m);
            times = folder.FileTimes(entries);
            folder.WriteManifest(entries, _clock());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Write($"enhance: the manifest could not be written: {ex.Message}");
            return;
        }
        lock (_gate)
        {
            if (generation != _generation || _current.Shell.Report is not { } report) return;
            roster ??= report.Roster;
            var rows = WithArmory(Collection.Build(entries, report.Characters, times, folder.EnhanceState, roster, Leftovers.OwnedGuids(folder)));
            var shell = _current.Shell;
            EnhancedNote? note = null;
            if (written is not null)
            {
                // Unread news gathers: "Kaleid Sumner, Zoruka enhanced".
                var unread = shell.LastEnhanced is { } earlier && !shell.EnhanceSeen ? earlier.Names : [];
                note = new EnhancedNote(_clock(), [.. unread, written]);
            }
            _current = _current with
            {
                Shell = shell with
                {
                    Report = report with { Portraits = rows, Roster = roster },
                    LastEnhanced = note ?? shell.LastEnhanced,
                    EnhanceSeen = note is null && shell.EnhanceSeen,
                },
            };
        }
    }

    private static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    // The primary placed and the primary now are the same portrait: the same file, of the same
    // capture or render, the same size.
    private static bool SamePrimary(Primary now, Primary placed) =>
        SamePath(now.Path, placed.Path) && now.Armory == placed.Armory && now.Meta.Guid == placed.Meta.Guid
        && now.Meta.Epoch == placed.Meta.Epoch && now.Meta.TgaHash == placed.Meta.TgaHash
        && now.Meta.W == placed.Meta.W && now.Meta.H == placed.Meta.H;

    private bool Allowed(string signature)
    {
        lock (_gate) return _remakeAllowed.Contains(signature);
    }

    private void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log?.Write($"enhance: {dir} could not be deleted: {ex.Message}"); }
    }

    /// <summary>
    /// The enhancement settings. Turning it off or changing the style or model cancels the
    /// picture in flight. A null model keeps the current choice. The window turns it on only
    /// through <see cref="TurnOnEnhance"/>, after the count, and changes the options through
    /// <see cref="SetEnhanceOptions"/>.
    /// </summary>
    public void SetEnhance(bool on, int minLevel, string style, string? model = null) => UpdateEnhance(on, minLevel, style, model);

    /// <summary>
    /// The level, the style or the model, from the window: on or off stays as it is NOW, under
    /// the gate. The window's own idea of it may be stale - the enhancer turns it off on its
    /// own after a failure of the account's (#102) - and an option change must never turn it
    /// back on without the count.
    /// </summary>
    public void SetEnhanceOptions(int minLevel, string style, string? model = null) => UpdateEnhance(null, minLevel, style, model);

    private void UpdateEnhance(bool? on, int minLevel, string style, string? model)
    {
        CancellationTokenSource? cancel;
        lock (_gate)
        {
            var after = _settings with { Enhance = on ?? _settings.Enhance, EnhanceMinLevel = minLevel, EnhanceStyle = style, EnhanceModel = model ?? _settings.EnhanceModel };
            if (model is not null && !CodexImageGen.IsModelName(after.EnhanceModel))
                throw new ArgumentException("Invalid Codex model name.", nameof(model));
            if (_settings == after) return;
            cancel = ChangeEnhance(after);
        }
        AfterEnhanceChange(cancel);
    }

    // Under _gate: the change itself, and the picture in flight to cancel, if any.
    private CancellationTokenSource? ChangeEnhance(Settings after)
    {
        if (_settings == after) return null;
        CancellationTokenSource? cancel = null;
        if (!after.Enhance || _settings.EnhanceStyle != after.EnhanceStyle || _settings.EnhanceModel != after.EnhanceModel)
        {
            cancel = _jobCts;
            _jobCts = null;
        }
        _settings = after;
        _enhanceRun++;
        Write();
        _reprobeCodex = after.Enhance;
        _batch = null;
        _current = _current with { Enhance = after.Enhance, EnhanceMinLevel = after.EnhanceMinLevel, EnhanceStyle = after.EnhanceStyle, EnhanceModel = after.EnhanceModel };
        return cancel;
    }

    // Outside _gate.
    private void AfterEnhanceChange(CancellationTokenSource? cancel)
    {
        cancel?.Cancel();
        Changed?.Invoke();
        WakeEnhancer();
    }

    /// <summary>
    /// The player asked for the pictures the window offered: exactly those - each a character,
    /// a capture and the settings of the last look - may be made. Nothing else is allowed by it.
    /// </summary>
    public void RemakeEnhanced()
    {
        int count;
        lock (_gate)
        {
            count = _held.Count;
            foreach (var h in _held) _remakeAllowed.Add(h.Signature);
            if (count > 0) SaveRemake();
            _batch = null;
        }
        if (count == 0) return;
        _log?.Write($"enhance: {count} held picture(s) may be made again with the current settings");
        WakeEnhancer();
    }

    /// <summary>The picture in flight, if any, is given up; the loop stops at its next wake.</summary>
    private void StopEnhancer()
    {
        CancellationTokenSource? cancel;
        lock (_gate) { cancel = _jobCts; _jobCts = null; }
        cancel?.Cancel();
        try { _enhanceStop.Cancel(); } catch (ObjectDisposedException) { }
        WakeEnhancer();
    }
}
