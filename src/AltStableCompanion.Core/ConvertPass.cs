namespace AltStableCompanion.Core;

/// <param name="Armory">Portraits from the armory are on: the manifest says which characters
/// the armory keeps (contract section 4, <c>armory = true</c>).</param>
public sealed record ConvertOptions(bool KeepScreenshots = false, bool Armory = false);

public enum CharacterState
{
    /// <summary>A portrait of the newest capture is on disk.</summary>
    Portrait,
    /// <summary>The screenshots are not on disk (yet, or any more).</summary>
    Missing,
    /// <summary>The files on disk do not clearly belong to this capture; nothing was touched.</summary>
    Ambiguous,
    /// <summary>Both shots landed in one second; the client kept one file. Re-capture.</summary>
    Collided,
    /// <summary>The pair was looked at and is not a portrait (identical shots, the whole window...).</summary>
    Rejected,
    /// <summary>Something went wrong converting it this pass (a file in use, a folder that refuses writes).</summary>
    Failed,
}

/// <param name="Undated">Its portrait is from a converter that did not record which capture
///   it used: the portrait is there, and whether it is of THIS capture nobody knows.</param>
/// <param name="NearlySquare">The portrait is nearly as wide as it is tall: something other
///   than the character may be in it.</param>
/// <param name="Transient">A <see cref="CharacterState.Missing"/> that is expected to pass: a
///   screenshot that is in use or still being written, not one that is gone.</param>
public sealed record CharacterStatus(string Guid, string Name, DateTime LastCaptured, CharacterState State,
    string? Note, bool Undated = false, bool NearlySquare = false, bool Transient = false);

public sealed record PassReport(
    IReadOnlyList<CharacterStatus> Characters,
    IReadOnlyList<string> Written,
    long BytesFreed,
    (DateTime NewestShot, DateTime? NewestRecord)? Stale,
    bool FolderCreated,
    IReadOnlyList<string> Warnings,
    /// <summary>How many accounts have an AltStable.lua at all.</summary>
    int Accounts = 0,
    /// <summary>How many of their stores are a version this app does not read.</summary>
    int Refused = 0,
    /// <summary>The window's list: every portrait in the manifest, every character with a capture.</summary>
    IReadOnlyList<PortraitRow>? Portraits = null,
    /// <summary>
    /// The manifest on disk lists what <see cref="Portraits"/> was built from. False when it
    /// could not be written: the portraits are files, and the game has not been told.
    /// </summary>
    bool ManifestWritten = true,
    /// <summary>Every GUID in AltStableDB on any account, or null when a file could not be read (#77, <see cref="Leftovers.RosterGuids"/>).</summary>
    IReadOnlySet<string>? Roster = null);

/// <summary>
/// One full, idempotent pass: read every store, pair the newest capture of each character with
/// its screenshots, convert what is new, rebuild the manifest. Ported from make-cutout.py's
/// run_all and Update-Cutouts.ps1, with the contract's stricter rules:
/// <list type="bullet">
/// <item>"already converted" is the sidecar's guid + epoch, checked BEFORE looking for
///   screenshots - so a capture whose screenshots were consumed reads as done, not missing;</item>
/// <item>only the two files a capture consumed are deleted, after its cutout is written - no
///   superseded-file clean-up, which matched old stamps to whatever file was nearest;</item>
/// <item>a pair that was looked at and cannot be used stays on disk and is not decoded again
///   until either file changes;</item>
/// <item>one capture that fails does not take the others, or the manifest, with it.</item>
/// </list>
/// Keep one instance for the app's lifetime: the memory of unusable pairs lives on it. What
/// the player changes meanwhile is <see cref="Options"/>, not the instance.
/// </summary>
public sealed class ConvertPass(WowInstall install, ConvertOptions options, Action<string>? log = null)
{
    private volatile ConvertOptions _options = options;

    /// <summary>Read once, when a pass starts: a pass ends under the options it began with.</summary>
    public ConvertOptions Options
    {
        get => _options;
        set => _options = value;
    }

    private readonly Dictionary<string, (CharacterState State, string Note, bool Transient)> _unusable = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _logged = [];
    private HashSet<string> _listed = [];

    /// <summary>
    /// What the last listing of the cutouts found wrong with them, said in the log only where
    /// it is new since the listing before: a warning is written when it appears, not at every
    /// look - and written again if it goes away and comes back. The pass and the enhancer's
    /// looks between passes both list the folder; both report here. Callers hold the pass
    /// gate, as every user of this object does.
    /// </summary>
    public void Listed(IReadOnlyList<string> warnings)
    {
        foreach (var message in warnings.Distinct().Where(m => !_listed.Contains(m))) log?.Invoke(message);
        _listed = [.. warnings];
    }

    /// <summary>
    /// Cancelling stops the pass BETWEEN captures and lets it finish: the manifest is still
    /// rebuilt and the report still returned, so a cutout written before the stop is listed
    /// and reported. It does not throw.
    /// </summary>
    public PassReport Run(CancellationToken ct = default)
    {
        var warnings = new List<string>();
        // Warnings are in every report; the log gets each one once, not once a minute.
        void Warn(string message)
        {
            warnings.Add(message);
            if (_logged.Add(message)) log?.Invoke(message);
        }

        var options = _options;
        // Listed once, here, before anything is written: the count in the report is of these.
        IReadOnlyList<string> accounts;
        try
        {
            accounts = [.. SavedVariablesReader.FindStores(install.AccountsDir)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warn($"could not list the accounts: {ex.Message}");
            accounts = [];
        }
        // Read once: the capture stores, and the roster that says whether a character changed
        // since its capture (which of capture and render the manifest names).
        var snapshot = SavedVariablesReader.Snapshot(accounts, Warn);
        var stores = snapshot.Stores;
        foreach (var refused in stores.Where(s => s.Refused is not null))
        {
            Warn($"{refused.Path}: {refused.Refused}");
        }

        var newest = CapturePairing.NewestPerGuid(CapturePairing.Pair(stores));
        var times = CapturePairing.ShotTimes(install.Screenshots);
        var stale = CapturePairing.StoreIsStale(stores.Where(s => s.Refused is null), times);
        var folder = new CutoutFolder(install.CutoutAddonDir);

        var statuses = new List<CharacterStatus>();
        var written = new List<string>();
        var freed = 0L;
        var folderCreated = false;

        // Done already: this character's cutout is on disk and was made from THIS capture.
        var todo = new List<Capture>();
        // A cutout make-cutout.py wrote carries the guid and no epoch: whose it is, not which
        // capture it came from. What it does say - the shape - is kept for its row.
        var undated = new Dictionary<string, CutoutMeta>();
        // The screenshots the cutouts on disk were made from, where they are still there (the
        // player keeps screenshots, or one could not be deleted). They stay that cutout's -
        // also when its character has a NEWER capture waiting, which is when the cutout no
        // longer matches any capture this pass looks at.
        List<string> reserved =
        [
            .. folder.RecordedShots()
                .Select(name => Path.Combine(install.Screenshots, name))
                .Where(times.ContainsKey),
        ];
        foreach (var cap in newest)
        {
            var existing = folder.FileBaseOf(cap.Guid);
            var meta = existing is null ? null : folder.ReadMeta(existing);
            if (meta?.Epoch == EpochOf(cap))
            {
                statuses.Add(Status(cap, CharacterState.Portrait, null) with { NearlySquare = meta.NearlySquare });
                continue;
            }
            if (meta is { Epoch: null }) undated[cap.Guid] = meta;
            todo.Add(cap);
        }

        foreach (var a in CapturePairing.Assign(todo, times, reserved))
        {
            if (ct.IsCancellationRequested) break;
            var cap = a.Capture;
            try
            {
                switch (a.Problem)
                {
                    case MatchProblem.Collided:
                        statuses.Add(Status(cap, CharacterState.Collided,
                            $"both shots landed in the same second ({cap.First:HH:mm:ss}) - capture again"));
                        continue;
                    case MatchProblem.Missing when undated.TryGetValue(cap.Guid, out var old):
                        // The portrait is there and drawn; the converter that made it consumed
                        // the screenshots and did not say which capture they were. That is for
                        // the log: there is nothing in it for the player to do.
                        if (_logged.Add("undated " + cap.Guid))
                        {
                            log?.Invoke($"{cap.Name}: its portrait was made by an earlier converter, which did not record its capture");
                        }
                        statuses.Add(Status(cap, CharacterState.Portrait, null) with { Undated = true, NearlySquare = old.NearlySquare });
                        continue;
                    case MatchProblem.Missing:
                        statuses.Add(Status(cap, CharacterState.Missing, "no screenshots for this capture on disk"));
                        continue;
                    case MatchProblem.Ambiguous:
                        statuses.Add(Status(cap, CharacterState.Ambiguous,
                            "the screenshots on disk do not clearly belong to this capture - left alone"));
                        continue;
                }

                var black = a.Black!;
                var white = a.White!;
                var fingerprint = Fingerprint(black, white);
                if (_unusable.TryGetValue(fingerprint, out var known))
                {
                    statuses.Add(Status(cap, known.State, known.Note) with { Transient = known.Transient });
                    continue;
                }

                Cutout cutout;
                try
                {
                    var blackImg = ReadWithRetry(black);
                    var whiteImg = ReadWithRetry(white);
                    cutout = CutoutConverter.Convert(blackImg, whiteImg, cap.Guid, EpochOf(cap));
                    cutout = cutout with { Meta = cutout.Meta with { Shots = [Path.GetFileName(black), Path.GetFileName(white)] } };
                }
                catch (NotAPairException ex)
                {
                    statuses.Add(Status(cap, Remember(fingerprint, CharacterState.Rejected, ex.Message, false)));
                    continue;
                }
                catch (TgaFormatException ex) when (ex.Truncated)
                {
                    // Still being written, or cut short for good. Either way there is nothing
                    // to read again until the file changes - and a file being written does.
                    statuses.Add(Status(cap, Remember(fingerprint, CharacterState.Missing,
                        "a screenshot ends early - read again when it changes", true)));
                    continue;
                }
                catch (TgaFormatException ex)
                {
                    statuses.Add(Status(cap, Remember(fingerprint, CharacterState.Rejected,
                        $"a screenshot cannot be read: {ex.Message}", false)));
                    continue;
                }
                catch (IOException)
                {
                    // In use by something else. Its size and time will not change when that
                    // ends, so this one is NOT remembered.
                    statuses.Add(Status(cap, CharacterState.Missing, "a screenshot is in use - next pass") with { Transient = true });
                    continue;
                }

                if (folder.EnsureToc()) folderCreated = true;
                // The character's render's base when it has only a render; never a base another
                // character's capture OR render holds (section 4): Enhanced\<base> serves both.
                var fileBase = folder.BaseFor(cap.Guid, cap.Name);
                folder.WriteCutout(fileBase, cutout.Canvas, cutout.Meta);
                written.Add(cap.Name);
                log?.Invoke($"wrote {fileBase}.tga for {cap.Name}");
                statuses.Add(Status(cap, CharacterState.Portrait, null) with { NearlySquare = cutout.NearlySquare });

                // Only now, and only these two: a failed convert leaves its source to retry, and a
                // file this capture did not consume is not ours to delete.
                if (!options.KeepScreenshots)
                {
                    foreach (var spent in new[] { black, white })
                    {
                        try
                        {
                            var size = new FileInfo(spent).Length;
                            File.Delete(spent);
                            freed += size;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            Warn($"could not delete {Path.GetFileName(spent)}: {ex.Message}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // Whatever it was, it was this capture's. The others still get their turn, and
                // the manifest is still written.
                Warn($"{cap.Name}: {ex.Message}");
                statuses.Add(Status(cap, CharacterState.Failed, ex.Message));
            }
        }

        // The folder is listed once: what the manifest is written from is what the window shows.
        IReadOnlyList<ManifestEntry> entries = [];
        IReadOnlyDictionary<string, DateTime> fileTimes = new Dictionary<string, DateTime>();
        var manifestWritten = true;
        try
        {
            // With AltStable there, the addon is made at the first check, empty: that is how
            // AltStable knows the player uses this app (Spotnick2/AltStable#779), and the one
            // restart it needs can come before the first portrait.
            if (folder.Exists || install.AltStableInstalled)
            {
                if (folder.EnsureToc()) folderCreated = true;
                var listed = new List<string>();
                entries = folder.Inventory(PortraitJudge.From(snapshot), listed.Add);
                if (options.Armory) entries = Armory.Flag(entries, folder, install, log);
                warnings.AddRange(listed);
                Listed(listed);
                fileTimes = folder.FileTimes(entries);
                folder.WriteManifest(entries, DateTime.Now);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            manifestWritten = false;
            Warn($"could not write the manifest: {ex.Message}");
        }

        IReadOnlyList<CharacterStatus> characters =
            [.. statuses.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)];
        var roster = Leftovers.Roster(install.AccountsDir, snapshot);
        return new PassReport(
            characters, written, freed, stale, folderCreated, warnings,
            Accounts: accounts.Count,
            Refused: stores.Count(s => s.Refused is not null),
            Portraits: Collection.Build(entries, characters, fileTimes, folder.EnhanceState, roster, Leftovers.OwnedGuids(folder)),
            ManifestWritten: manifestWritten,
            Roster: roster);
    }

    // The capture's identity in a sidecar: the shot-1 epoch, or its local stamp for a record
    // made before epochs existed.
    private static long EpochOf(Capture cap) => (long)cap.OrderKey;

    private static CharacterStatus Status(Capture cap, CharacterState state, string? note) =>
        new(cap.Guid, cap.Name, cap.First, state, note);

    private static CharacterStatus Status(Capture cap, (CharacterState State, string Note, bool Transient) what) =>
        Status(cap, what.State, what.Note) with { Transient = what.Transient };

    private (CharacterState State, string Note, bool Transient) Remember(string fingerprint, CharacterState state,
        string note, bool transient) =>
        _unusable[fingerprint] = (state, note, transient);

    private static string Fingerprint(string black, string white)
    {
        static string Of(string p)
        {
            var f = new FileInfo(p);
            return f.Exists ? $"{p}|{f.Length}|{f.LastWriteTimeUtc.Ticks}" : p;
        }
        return Of(black) + "||" + Of(white);
    }

    // A screenshot can still be being written when the watcher fires: a file that ends early or
    // is in use is read again. One this codec does not understand is not - it will not change.
    private static RgbaImage ReadWithRetry(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return TgaCodec.Read(path);
            }
            catch (Exception ex) when (attempt < 5 && ex is IOException or TgaFormatException { Truncated: true })
            {
                Thread.Sleep(500);
            }
        }
    }
}
