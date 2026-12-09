using System.Text.Json;

namespace AltStableCompanion.Core;

/// <summary>
/// What the app remembers, in <c>%APPDATA%\AltStableCompanion\settings.json</c>. Anything
/// missing or unreadable falls back to the defaults - settings are a convenience, never a
/// reason not to start.
/// </summary>
public sealed record Settings
{
    /// <summary>A flavour folder the player chose; null means detect it.</summary>
    public string? WowFlavorDir { get; init; }
    public bool KeepScreenshots { get; init; }
    public bool Paused { get; init; }

    /// <summary>
    /// The player has been told what happens to their screenshots and has said "Start
    /// watching". Until then nothing is converted. Written down here, and not read off whether
    /// a settings file exists: pausing from the tray writes one too.
    /// </summary>
    public bool Started { get; init; }

    /// <summary>
    /// What the window is made of: one of the addon's skins, so that the two match. A name that
    /// is not one of them - a file from a later version, a hand edit - reads as the default.
    /// </summary>
    public string Skin
    {
        get;
        init => field = Skins.Normalize(value);
    } = Skins.Clear;

    /// <summary>
    /// Which folder the player chose is not known: the settings could not be read at some
    /// start, and they have not chosen since. While this is set nothing is detected for them -
    /// it is cleared by Browse and by Detect again, and by nothing else.
    /// </summary>
    public bool InstallUnknown { get; init; }

    /// <summary>
    /// Enhanced portraits (docs/PORTRAIT-CONTRACT.md, section 3): off unless the player turned
    /// it on, because it sends a picture to a service. The minimum level is the armory's rule:
    /// a level-one alt is not worth a generation. The style is one of <see cref="EnhanceStyles"/>.
    /// Effort and timeout are tuned in the file.
    /// </summary>
    public bool Enhance { get; init; }

    public const int DefaultEnhanceMinLevel = 10;
    public const string DefaultEnhanceModel = "gpt-6-astra";
    public const int DefaultEnhanceTimeoutSeconds = 360;

    // No upper bound: the level cap is the client's to know, and the addon follows it. A
    // level nobody reaches means nobody, which is what it says.
    public int EnhanceMinLevel
    {
        get;
        init => field = Math.Max(1, value);
    } = DefaultEnhanceMinLevel;

    public string EnhanceStyle
    {
        get;
        init => field = EnhanceStyles.Normalize(value);
    } = EnhanceStyles.WowLike;

    public string EnhanceModel
    {
        get;
        init => field = NormalizeEnhanceModel(value);
    } = DefaultEnhanceModel;

    public static string NormalizeEnhanceModel(string? value) => string.IsNullOrWhiteSpace(value) ? DefaultEnhanceModel : value.Trim();

    public string EnhanceEffort
    {
        get;
        init => field = EnhanceEfforts.Normalize(value);
    } = EnhanceEfforts.Low;

    public int EnhanceTimeoutSeconds
    {
        get;
        init => field = Math.Clamp(value, 60, 1800);
    } = DefaultEnhanceTimeoutSeconds;

    /// <summary>
    /// Look on GitHub for a newer release whenever the window is opened. Off unless the player
    /// turned it on: the check is the app's one other way onto the network, and the README
    /// says it happens only when asked.
    /// </summary>
    public bool CheckUpdatesOnOpen { get; init; }

    /// <summary>
    /// Portraits from the armory's renders (#63): asked, never defaulted. Null is "not
    /// answered yet" - a file from before the question, or a new install that has not said -
    /// and nothing is requested until it is answered. Captures convert either way.
    /// </summary>
    public bool? Armory { get; init; }

    /// <summary>The SD (classic) model's render instead of the HD one.</summary>
    public bool ArmorySd { get; init; }

    /// <summary>
    /// "Remake an enhanced picture after an armory update at most every N hours or days", in
    /// hours: a render updates whenever the character is played, a picture costs the player's
    /// usage. No 0 - a player who wants no automatic spending turns enhancement off. A file from
    /// 1.2.3 or older says <c>ArmoryRemakeDays</c> instead: read as that many days.
    /// </summary>
    public int ArmoryRemakeHours
    {
        get;
        init => field = Math.Clamp(value, Core.Armory.MinRemakeHours, Core.Armory.MaxRemakeHours);
    } = Core.Armory.DefaultRemakeHours;

    /// <summary>The unit the player chose for <see cref="ArmoryRemakeHours"/>: days, else hours. Only how it is shown.</summary>
    public bool ArmoryRemakeInDays { get; init; } = true;

    /// <summary>
    /// With enhancement on: an armory picture is enhanced on its own (within the days above and
    /// the daily limit). Off, each one is offered on the Settings page and made when asked.
    /// </summary>
    public bool ArmoryEnhanceAuto { get; init; } = true;

    /// <summary>A guard on the usage automatic armory pictures spend: at most <see cref="ArmoryDailyMax"/> in any 24 hours.</summary>
    public bool ArmoryDailyLimit { get; init; } = true;

    public int ArmoryDailyMax
    {
        get;
        init => field = Math.Clamp(value, 1, Core.Armory.MaxDailyMax);
    } = Core.Armory.DefaultDailyMax;

    /// <summary>
    /// Leave characters AltStable no longer has out of the window's list (#77), without
    /// deleting anything: for a player who would rather not clean up. The list still says
    /// how many there are.
    /// </summary>
    public bool HideGoneCharacters { get; init; }

    /// <summary>
    /// The player removed their Blizzard API client but its file could not be deleted: it is
    /// never loaded again, and deleted at the next start if it can be. Saving a client clears it.
    /// </summary>
    public bool BlizzardRemoved { get; init; }

    /// <summary>The same for the Warcraft Logs API client (#109).</summary>
    public bool WarcraftLogsRemoved { get; init; }

    /// <summary>
    /// The spreadsheet the Google export writes (#82), and its address for "Open sheet"; null
    /// until the first export makes one. Kept through a Disconnect: connecting the same Google
    /// account again goes on writing it.
    /// </summary>
    public string? GoogleSheetId { get; init; }
    public string? GoogleSheetUrl { get; init; }

    /// <summary>
    /// The automatic export (#82, M2): on unless the player turns it off - connecting is their
    /// yes to the sheet - this many minutes after the game has closed and stayed closed.
    /// </summary>
    public bool SheetAutoExport { get; init; } = true;

    public const int DefaultSheetAutoMinutes = 15;
    public const int MinSheetAutoMinutes = 5;
    public const int MaxSheetAutoMinutes = 120;

    public int SheetAutoMinutes
    {
        get;
        init => field = Math.Clamp(value, MinSheetAutoMinutes, MaxSheetAutoMinutes);
    } = DefaultSheetAutoMinutes;

    /// <summary>The newest save (an account's AltStable.lua, UTC) the last export read.</summary>
    public DateTime? SheetExportedThrough { get; init; }

    /// <summary>The sheet's colours: <see cref="SheetPalette.DarkName"/> or <see cref="SheetPalette.LightName"/>; anything else is dark.</summary>
    public string SheetTheme
    {
        get;
        init => field = value == SheetPalette.LightName ? SheetPalette.LightName : SheetPalette.DarkName;
    } = SheetPalette.DarkName;

    /// <summary>
    /// Flavour folders that owe the player the "restart the game once" notice. A folder is
    /// added BEFORE the pass that may create its AltStableCutouts addon and removed when the
    /// notice is dismissed, so the notice survives the app being closed - or killed - in
    /// between. The notice shows once the addon's .toc exists. An install whose addon was
    /// already there when the app first met it is never added.
    /// </summary>
    public IReadOnlyList<string> RestartNoticeInstalls
    {
        get;
        // A file can say null, or hold one: neither is a reason not to start.
        init => field = [.. (value ?? []).Where(d => !string.IsNullOrWhiteSpace(d))];
    } = [];

    public bool OwesRestartNotice(string flavorDir) =>
        RestartNoticeInstalls.Contains(flavorDir, StringComparer.OrdinalIgnoreCase);

    public Settings WithRestartNotice(string flavorDir, bool owed) => this with
    {
        RestartNoticeInstalls = owed
            ? [.. RestartNoticeInstalls.Where(d => !Same(d, flavorDir)), flavorDir]
            : [.. RestartNoticeInstalls.Where(d => !Same(d, flavorDir))],
    };

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // A record compares a list by reference; two settings with the same folders are the same.
    public bool Equals(Settings? other) =>
        other is not null
        && WowFlavorDir == other.WowFlavorDir
        && KeepScreenshots == other.KeepScreenshots
        && Paused == other.Paused
        && Started == other.Started
        && Skin == other.Skin
        && InstallUnknown == other.InstallUnknown
        && Enhance == other.Enhance
        && EnhanceMinLevel == other.EnhanceMinLevel
        && EnhanceStyle == other.EnhanceStyle
        && EnhanceModel == other.EnhanceModel
        && EnhanceEffort == other.EnhanceEffort
        && EnhanceTimeoutSeconds == other.EnhanceTimeoutSeconds
        && CheckUpdatesOnOpen == other.CheckUpdatesOnOpen
        && Armory == other.Armory
        && ArmorySd == other.ArmorySd
        && ArmoryRemakeHours == other.ArmoryRemakeHours
        && ArmoryRemakeInDays == other.ArmoryRemakeInDays
        && ArmoryEnhanceAuto == other.ArmoryEnhanceAuto
        && ArmoryDailyLimit == other.ArmoryDailyLimit
        && ArmoryDailyMax == other.ArmoryDailyMax
        && BlizzardRemoved == other.BlizzardRemoved
        && WarcraftLogsRemoved == other.WarcraftLogsRemoved
        && HideGoneCharacters == other.HideGoneCharacters
        && GoogleSheetId == other.GoogleSheetId
        && GoogleSheetUrl == other.GoogleSheetUrl
        && SheetAutoExport == other.SheetAutoExport
        && SheetAutoMinutes == other.SheetAutoMinutes
        && SheetExportedThrough == other.SheetExportedThrough
        && SheetTheme == other.SheetTheme
        && RestartNoticeInstalls.SequenceEqual(other.RestartNoticeInstalls);

    public override int GetHashCode() =>
        HashCode.Combine(HashCode.Combine(WowFlavorDir, KeepScreenshots, Paused, Started, Skin, InstallUnknown, Enhance, RestartNoticeInstalls.Count),
            Armory, ArmorySd, HashCode.Combine(ArmoryRemakeHours, ArmoryRemakeInDays), ArmoryEnhanceAuto, ArmoryDailyLimit, HashCode.Combine(ArmoryDailyMax, BlizzardRemoved, HideGoneCharacters, GoogleSheetId));

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    // Whether the file names the property at all, whatever its value.
    private static bool Has(string json, string property)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(property, out _);
    }

    // 1.2.3 and older kept the remake hold in whole days, under this name.
    private static int? LegacyRemakeDays(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("ArmoryRemakeDays", out var v)
            && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var days) ? days : null;
    }

    public static string DefaultDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AltStableCompanion");

    public static Settings Load(string dir) => Load(dir, out _);

    /// <summary>
    /// The settings, and - when there IS a file and it could not be read - what was wrong with
    /// it. The defaults that come back then are not what the player chose: whoever acts on
    /// them has to know that. No file at all is a first start, and no problem.
    /// </summary>
    public static Settings Load(string dir, out string? problem)
    {
        problem = null;
        var path = Path.Combine(dir, "settings.json");
        try
        {
            if (!File.Exists(path)) return new Settings();
            var text = File.ReadAllText(path);
            var settings = JsonSerializer.Deserialize<Settings>(text, Json) ?? new Settings();
            // A file from before "Started" existed: whoever chose a folder, or is owed a restart
            // notice, has used the app, and their captures must not stop converting until they
            // find a card in a window they may never open. A file that SAYS Started is false
            // is this version's, written before the card was answered - Browse writes one -
            // and that answer is still owed.
            if (!settings.Started && !Has(text, nameof(Started))
                && (settings.WowFlavorDir is not null || settings.RestartNoticeInstalls.Count > 0))
            {
                settings = settings with { Started = true };
            }
            // A file from before hours: its days, still read in days (clamped as any value is).
            if (!Has(text, nameof(ArmoryRemakeHours)) && LegacyRemakeDays(text) is { } days)
            {
                settings = settings with
                {
                    ArmoryRemakeHours = (int)Math.Clamp(days * 24L, Core.Armory.MinRemakeHours, Core.Armory.MaxRemakeHours),
                    ArmoryRemakeInDays = true,
                };
            }
            return settings;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            problem = $"{path} could not be read: {ex.Message}";
            return new Settings();
        }
    }

    public void Save(string dir)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, Json));
        File.Move(path + ".tmp", path, overwrite: true);
    }
}

/// <summary>
/// The addon's skins (Skin.lua): what the window is made of. The looks themselves - the
/// colours, the blur - are the shell's; this is only which one was chosen.
/// </summary>
public static class Skins
{
    public const string Clear = "clear";
    public const string Smoked = "smoked";
    public const string Flat = "flat";

    public static readonly IReadOnlyList<string> All = [Clear, Smoked, Flat];

    public static string Normalize(string? name) =>
        name is not null && All.FirstOrDefault(s => string.Equals(s, name.Trim(), StringComparison.OrdinalIgnoreCase)) is { } known
            ? known
            : Clear;
}

/// <summary>
/// A plain text log beside the settings, rolled over at 1 MB. No logging library. Two logs on
/// one file - the crash handler's and the controller's - share one lock: an append that met
/// the other's would be dropped, and the line it dropped could be the crash.
/// </summary>
public sealed class Log(string dir)
{
    private const long MaxBytes = 1024 * 1024;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lock> Gates =
        new(StringComparer.OrdinalIgnoreCase);

    public string Path { get; } = System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, "log.txt"));

    private Lock _gate => Gates.GetOrAdd(Path, _ => new Lock());

    public void Write(string message)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                if (File.Exists(Path) && new FileInfo(Path).Length > MaxBytes)
                {
                    File.Move(Path, Path + ".old", overwrite: true);
                }
                File.AppendAllText(Path, Format(DateTime.Now, message));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A log that cannot be written must not take the app with it.
            }
        }
    }

    /// <summary>
    /// The lines one message becomes. EVERY line carries the time - an exception's stack, a
    /// piece of Codex's output - and the ones after the first say they continue it: a line
    /// without a time cannot be placed, and a reader that splits on it cannot parse it. Any
    /// line break counts (a lone CR too), and blank lines are left out - the first written is
    /// the first with something in it.
    /// </summary>
    public static string Format(DateTime when, string message)
    {
        var stamp = when.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        var lines = message.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Select(l => l.TrimEnd())
            .Where(l => l.Trim().Length > 0)
            .DefaultIfEmpty("");
        var sb = new System.Text.StringBuilder();
        var first = true;
        foreach (var line in lines)
        {
            sb.Append(stamp).Append(first ? "  " : "  | ").Append(line).Append(Environment.NewLine);
            first = false;
        }
        return sb.ToString();
    }
}
