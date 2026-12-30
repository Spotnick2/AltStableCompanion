using System.Globalization;

namespace AltStableCompanion.Core;

/// <summary>
/// What one pass did, written down when it ended. Its own record, and not read back out of
/// the last report: a pass that throws has no report, and the one before it is still there.
/// </summary>
/// <param name="At">When it ended.</param>
/// <param name="Written">The portraits it wrote.</param>
/// <param name="Unconverted">Captures it looked at and could not use: collided, rejected,
///   ambiguous, or failed in the writing. They are in the list, each with its reason.</param>
/// <param name="Waiting">Screenshots newer than any record: a capture may be waiting for a Reload.</param>
/// <param name="Failed">The pass itself threw.</param>
public sealed record PassNote(DateTime At, IReadOnlyList<string> Written, int Unconverted = 0,
    bool Waiting = false, bool Failed = false)
{
    public static PassNote Of(PassReport? report, DateTime at) => report is null
        ? new PassNote(at, [], Failed: true)
        : new PassNote(at, report.Written,
            report.Characters.Count(c => c.State is CharacterState.Collided or CharacterState.Rejected
                or CharacterState.Ambiguous or CharacterState.Failed),
            Waiting: report.Stale is not null);
}

/// <summary>Enhanced pictures written since the player last said "Got it", newest last.</summary>
public sealed record EnhancedNote(DateTime At, IReadOnlyList<string> Names);

/// <summary>How the last generation ended: who, and the attempt's outcome ("written", "refused: …", "failed: …", "cancelled…").</summary>
public sealed record EnhanceResult(DateTime At, string Name, string Outcome)
{
    public bool Written => Outcome == Attempt.Written;
    public bool Cancelled => Outcome.StartsWith(Attempt.Cancelled, StringComparison.Ordinal);

    /// <summary>The failure was the account's, and turned enhancement off (#102).</summary>
    public bool TurnedOff { get; init; }

    /// <summary>"refused - transparent border", "failed - codex exited with 1", "written", "cancelled".</summary>
    public string Words
    {
        get
        {
            var i = Outcome.IndexOf(": ", StringComparison.Ordinal);
            return i < 0 ? Outcome : Outcome[..i] + " - " + Outcome[(i + 2)..];
        }
    }
}

/// <summary>Everything the status line is worked out from. No UI type in it.</summary>
public sealed record ShellState(
    WowInstall? Install = null,
    string? InstallProblem = null,
    bool Paused = false,
    bool Converting = false,
    bool Stopping = false,
    string? LastError = null,
    PassReport? Report = null,
    /// <summary>The last pass of this install, whatever it found.</summary>
    PassNote? LastPass = null,
    /// <summary>The last pass of this install that wrote a portrait, since the app started.</summary>
    PassNote? LastWritten = null,
    /// <summary>The player has read that portraits were written ("Got it").</summary>
    bool UpdateSeen = false,
    /// <summary>The last enhanced pictures of this install, beside - never instead of - the last pass that wrote.</summary>
    EnhancedNote? LastEnhanced = null,
    /// <summary>The player has read that pictures were enhanced ("Got it").</summary>
    bool EnhanceSeen = false,
    /// <summary>How the last generation of this install ended, since the app started; null before any.</summary>
    EnhanceResult? LastEnhanceResult = null,
    /// <summary>"Kaleid Sumner (2 of 5)" while a picture is being made; null otherwise.</summary>
    string? Enhancing = null,
    /// <summary>
    /// Characters whose enhanced picture was made from the portrait they still have, with other
    /// settings or wording: kept as they are until the player asks for them again.
    /// </summary>
    IReadOnlyList<string>? EnhanceHeld = null,
    /// <summary>
    /// Characters whose armory picture is not enhanced on its own (the setting is off): offered,
    /// by name, with <see cref="EnhanceHeld"/>. Null when there are none.
    /// </summary>
    IReadOnlyList<string>? ArmoryHeld = null,
    /// <summary>
    /// While enhancing is on: why a character is not enhanced, by GUID ("hidden in WoW12",
    /// "below level 4"), for the row of its portrait. Null while it is off or cannot run.
    /// </summary>
    IReadOnlyDictionary<string, string>? EnhanceSkipped = null,
    /// <summary>
    /// The very first start: nothing is converted until the player has read what happens to
    /// their screenshots and said "Start watching".
    /// </summary>
    bool FirstStart = false);

public enum HeadlineKind
{
    /// <summary>Nothing to do.</summary>
    Good,
    /// <summary>The app is doing something.</summary>
    Busy,
    /// <summary>Something to know, or a step to take in the game.</summary>
    Info,
    /// <summary>Something in the list needs the player.</summary>
    Attention,
    /// <summary>Something is wrong with the app's own work.</summary>
    Problem,
}

/// <summary>What the window leads with: how things stand, and the one next step that applies.</summary>
public sealed record Headline(string Title, string? Next, HeadlineKind Kind, bool Dismissable = false);

/// <summary>
/// What the app says: the headline, the next step, the list's lines, the balloon. Plain
/// strings from plain data, here so that they are tested like the rest.
/// </summary>
public static class PassText
{
    // Not "first portrait created": the notice is owed for a NEW ADDON FOLDER, which can also
    // be one that was repaired, and it stays until it is dismissed.
    public const string RestartNotice =
        "Restart WoW once to enable the portraits addon. WoW only finds a new addon folder when it starts: "
        + "if the game is open, quit it completely and start it again. After that, /reload is enough.";

    public const string FirstStart =
        "AltStable Companion turns the captures you take in game into portraits, by itself. "
        + "Once a portrait is written, the two screenshots it was made from are deleted. "
        + "No other screenshot is ever touched.";

    /// <summary>
    /// The question the app asks once (#63), at the first start or after the update that
    /// brings it. Neither answer is chosen for the player; captures convert either way.
    /// </summary>
    public const string ArmoryQuestion =
        "Use Blizzard's armory pictures as portraits too? The armory website draws every character of level 10 or more: "
        + "a character you never captured gets a portrait, and a portrait follows your gear without a new capture. "
        + "The app then asks Blizzard's picture server for each character's picture - no account or key is sent. "
        + "Settings can change this later.";

    public const string ArmoryYes = "Yes, use the armory";
    public const string ArmoryNo = "No, captures only";

    /// <summary>Where to make a Battle.net API client.</summary>
    public const string BlizzardClientsUrl = "https://develop.battle.net/access/clients";

    /// <summary>The words under the optional API client: what it adds, what it sends, and how to get one.</summary>
    public const string BlizzardExplanation =
        "Optional. With your own Battle.net API client, the app also asks Blizzard's profile API about each character "
        + "that is not hidden, at any level, at the start and then every 6 hours. It learns the character's level and "
        + "when it last logged in, also on another PC, so it knows sooner when to look for a new picture. Each request "
        + "goes to oauth.battle.net and us.api.blizzard.com and names the character. To get a client, sign in at "
        + "develop.battle.net, create a client with any name (no redirect URL is needed), and copy its ID and secret here. "
        + "They are kept for this Windows user only, and never shown again.";

    /// <summary>Where to make a Warcraft Logs API client: Forever's own site, not www (retail).</summary>
    public const string WarcraftLogsClientsUrl = "https://" + WarcraftLogsApi.Host + "/api/clients/";

    /// <summary>The words under the Warcraft Logs client (#109): what it is for, what it sends, and how to get one.</summary>
    public const string WarcraftLogsExplanation =
        "Optional. Raid rankings from Warcraft Logs, for AltStable's Raids page, need your own Warcraft Logs API client. "
        + "With one saved, the app fetches them once after the game closes, and when you press Fetch rankings now: it sends "
        + "the client ID and secret to forever.warcraftlogs.com for a token, then each character's name, ruleset and region "
        + "(from the game's Config.wtf) to find it on Warcraft Logs, and asks for its rankings in Forever's raids. It writes "
        + "them into an AltStableLogs addon beside AltStable; the first time, restart the game once so it loads it. "
        + "A character's row can use another Warcraft Logs character instead (an override), for a test. Test only asks "
        + "for a token, the hour's points and the raid zones. "
        + "To get a client, sign in at forever.warcraftlogs.com, create a client with any name (no redirect URL is needed), "
        + "then on your profile, in the Web API section, click \"Use New Limits\": the Forever API refuses a client without it. "
        + "Copy the client's ID and secret here. They are kept for this Windows user only, and never shown again.";

    /// <summary>Where the Warcraft Logs client stands, under its buttons.</summary>
    public static string WarcraftLogsState(ApiClientState state) => state switch
    {
        ApiClientState.Saved => "A client is saved. Test asks Warcraft Logs for a token and the raid zones with it.",
        ApiClientState.Refused => "Warcraft Logs refused the saved client. Enter it again, or Test once it is fixed.",
        ApiClientState.Unreadable => "The saved client cannot be read by this Windows user. Enter it again.",
        ApiClientState.NotDeleted => "The client is not used, but its file (warcraftlogs-client.bin, in the app's data folder) could not be deleted. Remove tries again, or delete the file yourself.",
        _ => "No client.",
    };

    /// <summary>Said when a fetch created the AltStableLogs addon: the game finds a new addon only when it starts.</summary>
    public const string LogsAddonCreated =
        "The AltStableLogs addon was created: quit the game and start it again once so it loads it. After that, /reload picks up new rankings.";

    public const string LogsAddonNotWritten =
        "The AltStableLogs addon could not be written, so the game still reads what it had. Close what holds its files and press it again.";

    public const string LogsCacheNotSaved =
        "warcraftlogs.json could not be saved in the app's folder: the change lasts only until the app closes. Press it again to retry.";

    /// <summary>What an override may be, said when the pasted text is none of it.</summary>
    public const string LogsOverrideHelp =
        "Paste a Warcraft Logs character's address (forever.warcraftlogs.com/character/...) or its id.";

    /// <summary>A row whose alt uses another Warcraft Logs character (the override).</summary>
    public static string LogsBorrowed(string name) => $"Warcraft Logs: {name} (override)";

    /// <summary>A row whose alt was found on Warcraft Logs, with the zones it has rankings in.</summary>
    public static string LogsFound(int zones) => zones switch
    {
        0 => "Warcraft Logs: found, no rankings yet",
        1 => "Warcraft Logs: rankings in 1 raid",
        var n => $"Warcraft Logs: rankings in {n} raids",
    };

    /// <summary>The row's link when its alt has nothing on Warcraft Logs yet.</summary>
    public const string LogsSetOverride = "Warcraft Logs...";

    /// <summary>A Remove that could neither delete the client's file nor save the settings saying it is removed.</summary>
    public static string ApiClientNotRemoved(string fileName) =>
        $"The client is not used now, but neither its file ({fileName}, in the app's data folder) could be deleted nor the settings saved, "
        + "so the app may use it again at its next start. Delete the file yourself.";

    /// <summary>A client saved while the settings, which could not be written, still say the one before it is removed.</summary>
    public const string ApiClientNotKept =
        "The client is saved and used now, but the app's settings could not be written, and they still say the client before it "
        + "is removed: until they can be written (the app keeps trying), its next start would delete this one too.";

    /// <summary>Where the client stands, under its buttons.</summary>
    public static string BlizzardState(ApiClientState state) => state switch
    {
        ApiClientState.Saved => "A client is saved. Test asks Battle.net for a token with it.",
        ApiClientState.Refused => "Battle.net refused the saved client. The armory carries on without it; enter it again, or Test once it is fixed.",
        ApiClientState.Unreadable => "The saved client cannot be read by this Windows user. Enter it again.",
        ApiClientState.NotDeleted => "The client is not used, but its file (blizzard-client.bin, in the app's data folder) could not be deleted. Remove tries again, or delete the file yourself.",
        _ => "No client: the armory works without one.",
    };

    /// <summary>The words under the armory setting: what is asked, of whom, when, and what wins.</summary>
    public static string ArmoryExplanation(int hours, bool inDays = true, bool auto = true, bool limit = true, int max = Armory.DefaultDailyMax) =>
        "When on, the app asks Blizzard's picture server (render.worldofwarcraft.com) for the armory's picture of each "
        + "character of level 10 or more that is not hidden: once when it starts, then every hour from 6 to 24 hours after "
        + "you played that character, since the armory draws it again about 7 hours after you log off. One request at a time; "
        + "the address names the character by the number in its GUID, and nothing else is sent. A capture stays the portrait "
        + "until the character changes gear or look; the armory picture newer than the capture then takes over. US region only, for now. "
        + "With enhanced portraits on, a new armory picture is "
        + (auto ? "enhanced on its own" : "offered under the enhancement settings, and enhanced when you ask")
        + $" - at most once every {Armory.RemakeText(hours, inDays)} per character, and the armory is not asked about that character meanwhile"
        + (auto && limit ? $"; and at most {max} automatic armory picture{(max == 1 ? "" : "s")} in any 24 hours" : "")
        + ". A picture drawn again that looks the same keeps the enhanced picture made from it. A capture is always enhanced at once.";

    /// <summary>
    /// The line under "Check the armory now": how far it got while it runs, then what it found -
    /// "01:49: 1 new picture (Drucida Komakino), 6 unchanged, 1 held until 08:21 (Kaleidria Kashmere)".
    /// </summary>
    public static string ArmorySweepText(ArmorySweep s)
    {
        if (s.Running)
        {
            if (s.Api) return "Asking the Battle.net API about your characters first...";
            if (s.Total == 0) return "Checking the armory...";
            return $"Checking {Math.Min(s.Done + 1, s.Total)} of {s.Total}: {s.Current}...";
        }
        var parts = new List<string>();
        if (s.New.Count > 0) parts.Add($"{Count(s.New.Count, "new picture")} ({string.Join(", ", s.New)})");
        if (s.Unchanged > 0) parts.Add($"{s.Unchanged} unchanged");
        // Grouped by when the hold ends: "1 held until 08:21 (Kaleidria Kashmere)".
        foreach (var g in s.Held.GroupBy(h => h.Until.ToString("HH:mm", CultureInfo.InvariantCulture) + (h.Until.Date == s.Finished?.Date ? "" : h.Until.ToString(" ddd", CultureInfo.InvariantCulture))))
        {
            parts.Add($"{g.Count()} held by the remake setting until {g.Key} ({string.Join(", ", g.Select(h => h.Name))})");
        }
        if (s.NoRender.Count > 0) parts.Add($"{s.NoRender.Count} not drawn by the armory yet ({string.Join(", ", s.NoRender)})");
        if (s.Failed.Count > 0) parts.Add($"{s.Failed.Count} could not be checked ({string.Join(", ", s.Failed)}; the log says why)");
        var when = s.Finished is { } f ? f.ToString("HH:mm", CultureInfo.InvariantCulture) + ": " : "";
        var found = parts.Count > 0 ? string.Join(", ", parts)
            : s.Total == 0 && s.Stopped is null ? "no character of level 10 or more to check" : null;
        if (s.Stopped is { } why)
        {
            return when + (found is null ? $"not checked: {why}." : $"{found}; then stopped: {why}.");
        }
        return when + found + ".";
    }

    private static string Count(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";

    /// <summary>
    /// The words beside the enhancement setting: what it does, what leaves the PC, when it
    /// spends, what off does. Every clause is something the code does; nothing is promised
    /// beyond one attempt per combination.
    /// </summary>
    public static string EnhanceExplanation(int minLevel, string? codexStatus)
    {
        var signedIn = codexStatus is null || codexStatus == CodexImageGen.InstalledNotSignedIn ? "the account the Codex CLI on this PC is signed in to"
            : $"the account the Codex CLI on this PC is signed in to ({codexStatus.Replace("Logged in using ", "")})";
        return $"When on, the Codex CLI on this PC is asked for a new picture of each character of level {minLevel} or more that has a portrait "
            + "and is not hidden - the existing ones too, all of them, when you turn this on. What is sent: the portrait's cropped image and "
            + $"the character's race, gender and class, plus any instructions your Codex CLI is configured with, to {signedIn}. "
            + "A picture is made on its own only for a character who has none yet, or whose portrait was captured again; when only the "
            + "style, the model, the effort or the app's wording changed (an update may change the wording), the pictures already made stay "
            + "and this page offers to make them again. One attempt for each combination of capture, style, model, effort and wording; an attempt uses Codex usage whether or not a "
            + "picture comes back, and a picture that was refused or failed is not tried again for that combination. Turning this off "
            + "stops new attempts and cancels the one running (that one is tried once more when this is on again); pictures already "
            + "made stay, and the addon keeps showing them.";
    }

    /// <summary>Why the box is disabled, or null when it can be used.</summary>
    public static string? EnhanceUnavailable(bool codexFound, bool rosterCapable) =>
        !codexFound ? "The Codex CLI was not found on this PC." :
        !rosterCapable ? "The installed AltStable Roster cannot draw enhanced pictures yet: update the addon." : null;

    /// <summary>On a row whose picture could not be read this time. The portrait itself is not in question.</summary>
    public const string PreviewUnavailable = "preview unavailable: the file could not be read just now";

    /// <summary>The list, narrowed to the rows whose name has the text; all of them for none.</summary>
    public static IReadOnlyList<PortraitRow> Matching(IReadOnlyList<PortraitRow> rows, string? text)
    {
        var wanted = text?.Trim();
        if (string.IsNullOrEmpty(wanted)) return rows;
        return [.. rows.Where(r => r.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase))];
    }

    /// <summary>Always in view once watching has started: the one thing the player does.</summary>
    public const string AddHint = "To add one: in WoW, /alts portrait, then /reload.";

    public static readonly IReadOnlyList<string> HowItWorks =
    [
        "1. In WoW: /alts portrait. The game takes two screenshots.",
        "2. /reload (or log out), so the game saves what it captured.",
        "3. This app makes the portrait, within a few seconds.",
        "4. /reload again to see it. If you haven't restarted the game since this app added AltStableCutouts to it, do that instead, once.",
    ];

    /// <summary>
    /// How things stand and what to do next: the first of these that applies.
    ///
    /// The app can see files and capture records. It cannot see what the game has loaded, or a
    /// capture the game has not saved yet. So nothing here says "up to date", and what the
    /// player may have to do in the game is advice ("if WoW is open ..."), never a debt the
    /// app claims to have measured.
    /// </summary>
    public static Headline Headline(ShellState s) => Headline(s, restartNotice: false);

    /// <summary>
    /// The same, knowing whether the restart notice is owed: the one step that beats "/reload",
    /// because a reload does not find a new addon folder and the player would follow the
    /// headline, reload, and see nothing.
    /// </summary>
    public static Headline Headline(ShellState s, bool restartNotice)
    {
        if (s.Stopping) return new("Finishing...", null, HeadlineKind.Busy);
        if (s.Install is null)
        {
            return new("World of Warcraft folder not set",
                (s.InstallProblem ?? "Couldn't find the WoW folder") + ". Choose it in Settings.", HeadlineKind.Problem);
        }
        if (s.FirstStart) return new("Ready to start", null, HeadlineKind.Info);
        // A check that is running outranks the failure of the one before it: "something went
        // wrong" over a retry in progress reads as if the retry had failed already.
        if (s.Converting)
        {
            return new("Checking...", s.LastError is null ? null : "The check before this one failed.", HeadlineKind.Busy);
        }
        if (s.LastError is not null)
        {
            return new("The last check failed", s.Report is null
                ? "See the log, under Help."
                : "The list is from the last check that worked. See the log, under Help.", HeadlineKind.Problem);
        }
        if (s.Report is not { } report)
        {
            // Off is said once, by the marker under the headline, with the action beside it.
            return new("Not checked yet", null, s.Paused ? HeadlineKind.Info : HeadlineKind.Busy);
        }
        if (!report.ManifestWritten)
        {
            return new("Portraits written, but not listed",
                "The list the game reads could not be written. See the log, under Help.", HeadlineKind.Problem);
        }
        if (!s.Install.AltStableInstalled)
        {
            return new("AltStable is not installed in this game",
                "Install the AltStable addon, then start the game.", HeadlineKind.Problem);
        }
        if (report.Refused > 0)
        {
            return new("This app is too old for your AltStable", "Update AltStable Companion.", HeadlineKind.Problem);
        }
        // Both unread: the newer news first; "Got it" reads both.
        var enhanced = s.LastEnhanced is { Names.Count: > 0 } && !s.EnhanceSeen ? s.LastEnhanced : null;
        var written = s.LastWritten is { Written.Count: > 0 } && !s.UpdateSeen ? s.LastWritten : null;
        if (enhanced is not null && (written is null || enhanced.At >= written.At))
        {
            return new(enhanced.Names.Count == 1 ? $"Portrait enhanced: {Names(enhanced.Names)}" : $"{Names(enhanced.Names)} enhanced",
                restartNotice
                    ? "Restart WoW once to see " + (enhanced.Names.Count == 1 ? "it" : "them") + ": see below."
                    : "If WoW is open, /reload to load " + (enhanced.Names.Count == 1 ? "it." : "them."),
                HeadlineKind.Info, Dismissable: true);
        }
        if (s.LastWritten is { Written.Count: > 0 } wrote && !s.UpdateSeen)
        {
            return new(wrote.Written.Count == 1 ? $"Portrait written: {Names(wrote.Written)}" : $"{Names(wrote.Written)} written",
                restartNotice
                    ? "Restart WoW once to see " + (wrote.Written.Count == 1 ? "it" : "them") + ": see below."
                    : "If WoW is open, /reload to load " + (wrote.Written.Count == 1 ? "it." : "them."),
                HeadlineKind.Info, Dismissable: true);
        }
        var rows = report.Portraits ?? [];
        if (Attention(rows) is { } attention) return new(attention, "See the list.", HeadlineKind.Attention);
        if (report.Accounts == 0)
        {
            return new("No AltStable data yet", "Log in to WoW with the addon on, then /reload.", HeadlineKind.Info);
        }
        // Any screenshot newer than the records raises this, a hand-taken one too: it is a
        // hint about what MAY have happened, and the step is only for who did capture.
        if (report.Stale is not null)
        {
            return new("A capture may be waiting",
                "If you just captured a portrait, /reload in WoW so the game saves it.", HeadlineKind.Info);
        }
        if (rows.Count == 0)
        {
            return new("No portraits yet", "In WoW: /alts portrait, then /reload.", HeadlineKind.Info);
        }
        // A screenshot still on its way is not a capture that is converted, and not the
        // player's problem either: the next check looks again.
        if (rows.Any(r => r.Outcome == CaptureOutcome.Writing))
        {
            return new("A capture is still being written", "The next check looks at it again.", HeadlineKind.Info);
        }
        return new("Your portraits are ready",
            s.Paused ? null : "New captures are processed automatically while this app runs.", HeadlineKind.Good);
    }

    /// <summary>
    /// The number after "Your portraits ·": portrait files. A capture with no portrait is not
    /// a portrait, and a file two characters share is one portrait, not two.
    /// </summary>
    public static string Count(IReadOnlyList<PortraitRow> rows) =>
        rows.Where(r => r.Ready && !r.Gone).Select(r => r.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count()
            .ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// "1 character needs attention", beside the count. Characters, not portraits: a character
    /// with no file at all is the usual one.
    /// </summary>
    public static string? Attention(IReadOnlyList<PortraitRow> rows) => rows.Count(r => r.NeedsAttention) switch
    {
        0 => null,
        1 => "1 character needs attention",
        var n => $"{n} characters need attention",
    };

    /// <summary>The line of a row AltStable no longer has (#77); the full detail is its tooltip.</summary>
    public const string GoneRow = "AltStable no longer has this character";

    /// <summary>"2 characters AltStable no longer has", beside the count; null when there are none.</summary>
    public static string? GoneLine(IReadOnlyList<PortraitRow> rows) => rows.Count(r => r.Gone) switch
    {
        0 => null,
        1 => "1 character AltStable no longer has",
        var n => $"{n} characters AltStable no longer has",
    };

    /// <summary>
    /// What "Clean up the character list" asks about, one line per character: the name, the
    /// GUID (a beta character often shares its name with a live one), and when it was last
    /// captured or its picture written.
    /// </summary>
    public static IReadOnlyList<string> CleanUpLines(IReadOnlyList<PortraitRow> rows) =>
        [.. rows.Where(r => r.Gone && r.Guid is not null)
            .Select(r => r.Name + " · " + r.Guid + ((r.LatestCapture ?? r.FileModified) is { } t
                ? (r.LatestCapture is null ? " · picture of " : " · captured ") + t.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                : ""))];

    /// <summary>What the clean-up did, in a sentence.</summary>
    public static string CleanUpResult(int characters, int deleted, int kept, IReadOnlyList<string> failed)
    {
        var said = characters == 0 && kept == 0 ? "Nothing to clean up: their files were already gone."
            : characters == 0 ? "Nothing deleted."
            : $"Deleted {deleted} file{(deleted == 1 ? "" : "s")} of {characters} character{(characters == 1 ? "" : "s")}.";
        if (kept > 0) said += $" {kept} {(kept == 1 ? "is" : "are")} in AltStable again, so {(kept == 1 ? "it was" : "they were")} kept.";
        if (failed.Count > 0) said += $" {failed.Count} could not be deleted ({string.Join(", ", failed)}); the log says why.";
        return said;
    }

    public static string RowState(PortraitRow row) => row.Enhancing ? "Enhancing" : row.Ready ? "Ready" : "No portrait";

    /// <summary>
    /// The row's tooltip, from its <see cref="RowSummary"/> and <see cref="RowDetail"/>: the
    /// detail when the line is not already it, plus a word when the picture could not be read
    /// this time - and only that word when the line already says everything else. Null when
    /// there is nothing to add.
    /// </summary>
    public static string? RowTooltip(string? summary, string detail, bool previewFailed)
    {
        var more = summary is null ? null : detail;
        if (!previewFailed) return more;
        return more is null ? PreviewUnavailable : more + " · " + PreviewUnavailable;
    }

    /// <summary>
    /// The short line under a row's name, for a row with nothing to act on: only when - the
    /// capture's time for a portrait made from it, else the file's, each called what it is.
    /// The rest of <see cref="RowDetail"/> is for the tooltip. Null when the row has no short
    /// form: one that needs attention, one whose screenshot is still being written, or one
    /// that shares its name shows the full detail, because that line is the thing to read.
    /// </summary>
    public static string? RowSummary(PortraitRow row, DateTime today)
    {
        if (row.Gone) return GoneRow;
        if (row.NeedsAttention || row.Outcome == CaptureOutcome.Writing || row.ShowGuid) return null;
        var when = row.FromArmory && row.FileModified is { } fetched ? "Armory picture, " + When(fetched, today)
            : row.Outcome == CaptureOutcome.Converted && row.LatestCapture is { } captured ? "Captured " + When(captured, today)
            : row.FileModified is { } modified ? "Updated " + When(modified, today)
            : "";
        // What the armory last said: a hold, no render yet, a failure - the row's news.
        if (ArmoryWord(row, today) is { } armory) when = when.Length == 0 ? Cap(armory) : when + " · " + armory;
        // A skip is said on the line itself: it is decided in another account, where the game
        // logged in now cannot show it.
        return Skipped(row) is { } skipped ? (when.Length == 0 ? skipped : when + " · " + skipped) : when;
    }

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    // "not enhanced: hidden in WoW12" - or, beside a picture made earlier, that no new one is.
    private static string? Skipped(PortraitRow row) => row.EnhanceSkipped is not { } why ? null
        : (row.EnhanceNote is null ? "not enhanced: " : "no new pictures: ") + why;

    /// <summary>
    /// The rows, each portrait with the reason enhancing leaves it alone, from
    /// <see cref="ShellState.EnhanceSkipped"/>. A row without a portrait has nothing to enhance,
    /// and one being enhanced is not skipped.
    /// </summary>
    public static IReadOnlyList<PortraitRow> WithSkipped(IReadOnlyList<PortraitRow> rows, IReadOnlyDictionary<string, string>? skipped)
    {
        if (skipped is null || skipped.Count == 0) return rows;
        return [.. rows.Select(r => r.Ready && !r.Enhancing && r.Guid is not null && skipped.TryGetValue(r.Guid, out var why)
            ? r with { EnhanceSkipped = why } : r)];
    }

    /// <summary>
    /// The line under a row's name. The portrait's time and the capture's time are said apart,
    /// each as what it is: a capture that was rejected did not update the portrait.
    /// </summary>
    public static string RowDetail(PortraitRow row, DateTime today)
    {
        var parts = new List<string>();
        if (row.Source == PortraitSource.None && row.Outcome == CaptureOutcome.None)
        {
            // A character the armory knows, with no capture and no picture yet.
            parts.Add("no capture");
        }
        else if (row.Source == PortraitSource.File)
        {
            parts.Add(row.FromArmory ? "armory picture" : row.FileName ?? "");
            if (row.FileModified is { } modified) parts.Add((row.FromArmory ? "fetched " : "file modified ") + When(modified, today));
        }
        else
        {
            if (row.LatestCapture is { } captured) parts.Add("latest capture " + When(captured, today));
            parts.Add(row.Outcome switch
            {
                CaptureOutcome.Converted => "converted",
                CaptureOutcome.Unknown => "portrait from an earlier converter",
                CaptureOutcome.NoScreenshots when row.Ready => "not converted: its screenshots are gone",
                CaptureOutcome.NoScreenshots => (row.Note ?? "no screenshots") + " - capture again if they are gone",
                CaptureOutcome.Writing => row.Note ?? "a screenshot is still being written",
                _ => row.Note ?? "not converted",
            });
            if (row.Source == PortraitSource.ByName) parts.Add($"portrait found by name ({row.FileName})");
            // The capture converted, and a later armory picture shows instead.
            if (row.FromArmory && row.FileModified is { } fetched) parts.Add("showing the armory picture, fetched " + When(fetched, today));
            if (row.Ready && row.Outcome != CaptureOutcome.Converted && row.FileModified is { } modified)
            {
                parts.Add("file modified " + When(modified, today));
            }
        }
        if (row.Ready && row.NearlySquare && row.Outcome is CaptureOutcome.Converted or CaptureOutcome.Unknown)
        {
            parts.Add("nearly square: something else may be in it - capture again");
        }
        if (row.EnhanceNote is { } note)
        {
            // The picture on record is not the one drawn: made from the capture the armory picture
            // replaced, or from an armory picture the capture took back from. The game draws the
            // portrait plain until its own is made, or rebuilt.
            // Only the success is stale: what the last attempt said after it ("; realistic failed:
            // ...") stays, since that picture is not tried again on its own.
            if (row.Enhanced is null && note.StartsWith("enhanced (", StringComparison.Ordinal))
            {
                var after = note.IndexOf("; ", StringComparison.Ordinal) is var i and >= 0 ? note[i..] : "";
                note = (row.FromArmory ? "armory picture not enhanced yet" : "not enhanced yet") + after;
            }
            parts.Add(note);
        }
        if (Skipped(row) is { } skipped) parts.Add(skipped);
        if (ArmoryWord(row, today) is { } armory) parts.Add(armory);
        if (row.ShowGuid && row.Guid is not null) parts.Add(row.Guid);
        return string.Join(" · ", parts.Where(p => p.Length > 0));
    }

    // The armory's word on a row: the hold and when it ends, or what it last said.
    private static string? ArmoryWord(PortraitRow row, DateTime today) =>
        row.ArmoryHeldUntil is { } until ? "armory updates resume " + When(until, today) : row.ArmoryNote;

    /// <summary>The words of the row's link that asks the armory now, past the hold.</summary>
    public const string CheckNow = "Check now";

    // "today 12:13", "yesterday 09:05", else the date: for a row, where the minute is enough.
    private static string When(DateTime t, DateTime today) => Stamp(t, today, "HH:mm");

    /// <summary>
    /// What the last pass did, and when - so that a pass which found nothing still shows that
    /// it ran ("Convert now" with nothing to convert looked like a button that does nothing),
    /// and so that the last portrait written stays in view after later passes find nothing.
    /// Null until a pass has run.
    ///
    /// "Nothing new" is only said of a pass that had nothing to look at. One that looked at a
    /// capture and could not use it says so, and so does one with screenshots no record owns.
    /// A time that is not of <paramref name="today"/> carries its date: the app stays in the
    /// tray for days.
    /// </summary>
    public static string? Activity(ShellState s, DateTime today)
    {
        if (s.Enhancing is { } who) return $"Enhancing {who}…" + (s.LastPass is null ? "" : " " + Activity(s with { Enhancing = null }, today));
        if (s.LastPass is not { } pass) return null;
        var attention = pass.Unconverted switch
        {
            0 => null,
            1 => "1 capture could not be converted - see the list",
            var n => $"{n} captures could not be converted - see the list",
        };
        var what = pass.Failed ? "the pass failed"
            : pass.Written.Count > 0 ? "wrote " + Names(pass.Written) + (attention is null ? "" : "; " + attention)
            : attention is not null ? "nothing written; " + attention
            : pass.Waiting ? "nothing to convert yet"
            : "nothing new";
        var line = $"Last check {Time(pass.At, today)}: {what}.";
        if (pass.Written.Count == 0 && s.LastWritten is { Written.Count: > 0 } last)
        {
            line += $" Last written: {Names(last.Written)}, {Time(last.At, today)}.";
        }
        return line;
    }

    private static string Names(IReadOnlyList<string> names) =>
        names.Count == 1 ? names[0] : $"{names.Count} portraits";

    // The same to the second, for the check line.
    private static string Time(DateTime t, DateTime today) => Stamp(t, today, "HH:mm:ss");

    // One rule for both: today and yesterday by name, any other day by its date.
    private static string Stamp(DateTime t, DateTime today, string clock)
    {
        var time = t.ToString(clock, System.Globalization.CultureInfo.InvariantCulture);
        if (t.Date == today.Date) return "today " + time;
        if (t.Date == today.Date.AddDays(-1)) return "yesterday " + time;
        if (t.Date == today.Date.AddDays(1)) return "tomorrow " + time;
        return t.ToString("yyyy-MM-dd ", System.Globalization.CultureInfo.InvariantCulture) + time;
    }

    /// <summary>The pictures held back by a settings change, and the offer; null when none.</summary>
    public static string? EnhanceHeld(IReadOnlyList<string>? held, IReadOnlyList<string>? armory = null)
    {
        var settings = held is not { Count: > 0 } ? null
            : held.Count == 1
                ? $"{held[0]}'s enhanced portrait was made with other settings. It stays as it is until you ask."
                : $"{held.Count} enhanced portraits ({Names(held)}) were made with other settings. They stay as they are until you ask.";
        // Armory pictures not enhanced on their own (#63): the plain armory picture shows meanwhile.
        var fromArmory = armory is not { Count: > 0 } ? null
            : armory.Count == 1
                ? $"{armory[0]}'s armory picture is not enhanced yet: it shows plain until you ask."
                : $"{armory.Count} armory pictures ({Names(armory)}) are not enhanced yet: they show plain until you ask.";
        return settings is null ? fromArmory : fromArmory is null ? settings : settings + " " + fromArmory;
    }

    /// <summary>The button beside <see cref="EnhanceHeld"/>: what it spends.</summary>
    public static string EnhanceHeldButton(IReadOnlyList<string>? held, IReadOnlyList<string>? armory = null)
    {
        var n = (held?.Count ?? 0) + (armory?.Count ?? 0);
        var verb = held is { Count: > 0 } ? "again" : "now";
        return n > 1 ? $"Make them {verb} ({n} generations)" : $"Make it {verb} (1 generation)";
    }

    /// <summary>While the window counts what turning enhancement on would make.</summary>
    public const string EnhanceCounting = "Counting the pictures this would make…";

    /// <summary>
    /// The question before turning enhancement on: how many pictures it makes at once, from
    /// <see cref="Controller.PlanEnhancement"/>, and what it costs.
    /// </summary>
    public static string EnhanceConfirm(EnhancePlan plan, bool paused, bool firstStart = false, bool changed = false)
    {
        var lead = changed ? "That changed while the question was open. " : "";
        return lead + Confirm(plan, paused, firstStart);
    }

    private static string Confirm(EnhancePlan plan, bool paused, bool firstStart)
    {
        if (plan.WaitingForCodex) return "Looking for the Codex CLI on this PC…";
        if (plan.Refused is { } refused)
        {
            return $"Nothing can be made right now: {refused}. Once that changes, each eligible portrait gets a picture, "
                + "one Codex request each, which uses your Codex usage.";
        }
        var now = plan.Launch == 0
            ? "Nothing to make right now."
            : $"This makes {Pictures(plan.Launch)} now, one Codex request each; each request uses your Codex usage, "
              + "whether or not a picture comes back.";
        var held = plan.Held == 0 ? ""
            : $" {Pictures(plan.Held)} made with other settings {(plan.Held == 1 ? "stays" : "stay")} as {(plan.Held == 1 ? "it is" : "they are")} until you ask.";
        var later = " After that, each new capture gets a picture the same way.";
        // What the worker waits for before it makes anything, the way it waits.
        var wait = plan.Launch == 0 ? ""
            : firstStart ? " Nothing is made before you press Start watching."
            : paused ? " Processing is paused: they start when it resumes." : "";
        return now + held + later + wait;
    }

    /// <summary>The button that turns it on: what it spends at once.</summary>
    public static string EnhanceConfirmButton(EnhancePlan plan) =>
        plan.Refused is null && plan.Launch > 0 ? $"Make {Pictures(plan.Launch)}" : "Turn on";

    /// <summary>Whether the question can be answered yes: not while the count is still waiting for Codex to be looked for.</summary>
    public static bool EnhanceConfirmable(EnhancePlan plan) => !plan.WaitingForCodex;

    private static string Pictures(int n) => n == 1 ? "1 picture" : $"{n} pictures";

    /// <summary>The tray icon's tooltip: the app's name and, in a word, what it is doing.</summary>
    public static string TrayTip(ShellState s)
    {
        var what = s switch
        {
            { Stopping: true } => "finishing",
            { Install: null } => "no WoW folder",
            { FirstStart: true } => "not started: open the window",
            { Converting: true } => "converting",
            { Enhancing: { } who } => $"enhancing {who}",
            { Paused: true } => "automatic processing off",
            _ => "watching",
        };
        return $"AltStable Companion - {what}";
    }

    // What a written portrait's balloon asks of the player (#33). Advice, never a claim: the app
    // cannot see whether WoW is open, nor whether it has been restarted.
    //
    // The pass that created the folder knows a restart is needed.
    private const string RestartToSee =
        "WoW only notices a new addon folder at startup: quit the game completely and start it again once.";

    // Counted from when the addon was made, not from installing the app or the first portrait:
    // the first check makes it, possibly with WoW already open (Codex on #116).
    //
    // A later one, while the restart notice is still owed, does not: the notice only goes when the
    // player dismisses it, and many restart without doing so. Both cases are spelled out.
    private static string RestartOrReloadToSee(int count) =>
        "If WoW has not been restarted since this app added its AltStableCutouts addon, quit it completely and start it again once. "
        + (count == 1 ? "Otherwise, /reload to see it." : "Otherwise, /reload to see them.");

    private static string ReloadToSee(int count) =>
        count == 1 ? "If WoW is open, /reload to see it." : "If WoW is open, /reload to see them.";

    /// <summary>
    /// The balloon for a generation that ended: a picture written, refused or failed. A
    /// cancellation raises none - the player did that, or quit. <paramref name="restartOwed"/>
    /// is the controller's <c>RestartNotice</c>.
    /// </summary>
    public static (string Title, string Text)? EnhanceBalloon(EnhanceResult r, bool restartOwed)
    {
        if (r.Cancelled) return null;
        if (r.Written) return ($"Portrait enhanced: {r.Name}", restartOwed ? RestartOrReloadToSee(1) : ReloadToSee(1));
        if (r.Outcome.StartsWith(Attempt.Failed + ": ", StringComparison.Ordinal))
            return (r.TurnedOff ? EnhanceTurnedOffTitle : $"{r.Name}: enhancement failed", r.Outcome[(Attempt.Failed.Length + 2)..]);
        return ($"{r.Name}: enhancement {r.Words}", "This combination is not tried again. See the list.");
    }

    /// <summary>
    /// The line under the switch: what the enhancer is doing now, or how its last generation
    /// ended, or null when it has done nothing since the app started.
    /// </summary>
    public static string? EnhanceStatus(ShellState s, DateTime today)
    {
        if (s.Enhancing is { } who) return $"Enhancing {who}…";
        if (s.LastEnhanceResult is not { } last) return null;
        var line = $"Last: {last.Name} {last.Words}, {Time(last.At, today)}.";
        return last.TurnedOff ? line + " " + EnhanceTurnedOff : line;
    }

    /// <summary>
    /// The model in force, against the models Codex lists (#105): a warning when it is not one
    /// of them, or null - also when the list is unknown or empty, or is Codex's bundled fallback
    /// (<paramref name="account"/> false). It speaks of Codex's list, not the account's: a
    /// catalog the player configured (<c>model_catalog_json</c>) is listed the same way. A
    /// warning only: the list comes from an undocumented command, and Codex has the last word.
    /// </summary>
    public static string? ModelWarning(string model, IReadOnlyList<string>? offered, bool account) =>
        account && offered is { Count: > 0 } && !offered.Contains(model, StringComparer.Ordinal)
            ? $"{model} is not on Codex's model list, so Codex may refuse it." : null;

    public const string EnhanceTurnedOffTitle = "Portrait enhancement turned off";

    /// <summary>After a failure that was the account's: why it is off, and what turning it back on does.</summary>
    public const string EnhanceTurnedOff = "Enhancement was turned off, since every character would fail the same way. Turn it back on once this is fixed: these characters are tried again.";

    /// <summary>
    /// The balloon for a pass, or null when it wrote nothing. Rejections and failures never
    /// raise one: the list in the window is where they are read. <paramref name="restartOwed"/>
    /// is the controller's <c>RestartNotice</c>: the pass that created the folder is not the
    /// only one before the restart.
    /// </summary>
    public static (string Title, string Text)? Balloon(PassReport report, bool restartOwed)
    {
        if (report.Written.Count == 0) return null;
        var what = report.Written.Count == 1
            ? $"Portrait written: {Names(report.Written)}"
            : $"{Names(report.Written)} written";
        if (report.FolderCreated) return (what, RestartToSee);
        var count = report.Written.Count;
        return (what, restartOwed ? RestartOrReloadToSee(count) : ReloadToSee(count));
    }

    /// <summary>
    /// The window's top line, in its three parts: which game, whether the addon is in it, and
    /// how many accounts have its data. Forever is the game this app is for and is called by
    /// its name; any other flavour is called by its folder.
    /// </summary>
    public static (string Game, string Addon, string? Accounts) InstallSummary(WowInstall install, PassReport? report)
    {
        var forever = string.Equals(install.Flavor, WowInstallLocator.DefaultFlavor, StringComparison.OrdinalIgnoreCase);
        return (
            forever ? "World of Warcraft Forever" : $"World of Warcraft ({install.Flavor})",
            install.AltStableInstalled ? "AltStable detected" : "AltStable not installed",
            report is null ? null : report.Accounts == 1 ? "1 account" : $"{report.Accounts} accounts");
    }

    // ---- About, and updates: the Help page's last section

    public const string About =
        "A free fan tool that turns the portrait captures taken by the AltStable addon into the cutouts "
        + "its Roster draws. MIT licence; not affiliated with or endorsed by Blizzard.";

    public const string BlizzardCredit =
        "World of Warcraft is a trademark or registered trademark of Blizzard Entertainment, Inc., in the U.S. and/or other countries.";

    /// <summary>The links under About. The browser opens them; the app fetches nothing for them.</summary>
    public static readonly IReadOnlyList<(string Label, string Url, string Tip)> AboutLinks =
    [
        ("Project on GitHub", "https://github.com/" + Updater.Repository, "The source, the releases, the change log"),
        ("Report an issue", "https://github.com/" + Updater.Repository + "/issues", "Open the issues page; Open log is beside it, for what to attach"),
        ("The AltStable addon", "https://github.com/Spotnick2/AltStable", "The addon that takes the captures and draws the portraits"),
        ("Licence (MIT)", "https://github.com/" + Updater.Repository + "/blob/main/LICENSE", "The terms this app is given under"),
        ("Blizzard's trademark terms", "https://github.com/" + Updater.Repository + "/blob/main/Reference/Blizzard/README.md",
            "The emblem in the window is Blizzard's; these are the terms it is used under"),
    ];

    /// <summary>
    /// "Version 0.1.0-beta.1 (build 4eb2b19)", from the stamp the build left: the props'
    /// version, then the commit it was built from, "-dirty" when that tree had changes that
    /// were in no commit. A stamp that is not shaped like that is shown as it is.
    /// </summary>
    public static string VersionLine(string informational)
    {
        var v = ReleaseVersion.TryParse(informational);
        if (v is null) return "Version " + informational;
        if (v.Build.Length == 0) return "Version " + v.Text;
        var dirty = v.Build.EndsWith("-dirty", StringComparison.Ordinal);
        var sha = dirty ? v.Build[..^"-dirty".Length] : v.Build;
        if (sha.Length > 7) sha = sha[..7];
        return $"Version {v.Text} (build {sha}{(dirty ? ", with uncommitted changes" : "")})";
    }

    public const string CheckUpdatesOnOpen = "Check for updates when the window opens";
    public const string CheckUpdatesExplanation =
        "Otherwise the app looks only when you press Check for updates, under Help. Either way it asks "
        + "GitHub for the list of releases and nothing else; a download is always your press of a button.";

    /// <summary>The line beside the update buttons: where the update stands. Null before any check.</summary>
    public static string? UpdateLine(UpdateState? u, DateTime today)
    {
        if (u is null) return null;
        var version = u.Release?.Version.Text;
        return u.Stage switch
        {
            UpdateStage.None => null,
            UpdateStage.Checking => "Checking GitHub…",
            UpdateStage.UpToDate => $"This is the newest release{(u.CheckedAt is { } at ? " (checked " + Time(at, today) + ")" : "")}.",
            UpdateStage.Available => $"{version} is out{(u.Release!.PreRelease ? " (a pre-release)" : "")}. Update now downloads it; "
                + "nothing changes until you restart.",
            UpdateStage.Downloading => $"Downloading {version} ({u.Percent}%)…",
            UpdateStage.Ready => $"{version} is downloaded and checked. Restart now puts it in place; the app comes back on its own.",
            UpdateStage.Failed => (version is null ? "Could not check for updates: " : $"Could not download {version}: ") + u.Problem
                + (version is null ? "." : ". You can also download it from the release page."),
            _ => null,
        };
    }

    /// <summary>
    /// A detected install, and AltStable in other games beside it: which ones, and how to
    /// switch. Null when there is nothing to say.
    /// </summary>
    public static string? AltStableElsewhere(IReadOnlyList<string>? others)
    {
        if (others is not { Count: > 0 }) return null;
        var names = others.Select(Path.GetFileName).OfType<string>().ToList();
        var list = names.Count == 1 ? names[0] : string.Join(", ", names[..^1]) + " and " + names[^1];
        return $"AltStable is also installed in {list}. To use {(names.Count == 1 ? "that game" : "one of those")} instead, Browse to it in Settings.";
    }

    /// <summary>The generated .toc says Interface 16001: only Forever reads it as current.</summary>
    public static string? FlavorWarning(WowInstall install) =>
        string.Equals(install.Flavor, WowInstallLocator.DefaultFlavor, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"{install.Flavor} is not Forever ({WowInstallLocator.DefaultFlavor}): the game will mark the cutouts addon out of date.";
}
