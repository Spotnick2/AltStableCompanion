namespace AltStableCompanion.Core;

public sealed partial class Controller
{
    /// <summary>
    /// Help, "Save diagnostics": the file, masked, written to <paramref name="folder"/>; its
    /// path. Reads the stores and the cutouts, so it belongs off the UI thread.
    /// </summary>
    public string SaveDiagnostics(string folder, string userProfile)
    {
        DiagnosticsFacts facts;
        lock (_gate)
        {
            var shell = _current.Shell;
            var how = _current.Pinned ? "given with --wow-dir"
                : _settings.InstallUnknown ? "not known: the settings could not be read"
                : _settings.WowFlavorDir is not null ? "chosen with Browse"
                : shell.Install is not null ? "detected"
                : "not found";
            if (shell.InstallProblem is { } problem) how += "; " + problem;
            facts = new DiagnosticsFacts(Version, shell.Install, how, _settings.Enhance, _current.CodexProbed,
                _current.CodexStatus, LogPath,
                _settings.Armory switch
                {
                    null => "not asked yet",
                    false => "off",
                    true => $"on ({(_settings.ArmorySd ? "SD" : "HD")}; an armory picture enhanced at most every {Armory.RemakeText(_settings.ArmoryRemakeHours, _settings.ArmoryRemakeInDays)})",
                }
                // Where the player's own API client stands, never the client itself.
                + _current.BlizzardClient switch
                {
                    ApiClientState.Saved => "; Blizzard API client saved",
                    ApiClientState.Refused => "; Blizzard API client refused this run",
                    ApiClientState.Unreadable => "; Blizzard API client cannot be read",
                    ApiClientState.NotDeleted => "; Blizzard API client removed, its file not deleted (not used)",
                    _ => "",
                },
                // Connected or not: never the sign-in, nor the spreadsheet's address.
                _current.Sheets.Google switch
                {
                    GoogleState.Unavailable => "not in this build",
                    GoogleState.Connected => "connected" + (_settings.GoogleSheetId is null ? "" : ", a spreadsheet saved")
                        + (_settings.SheetAutoExport ? $", exports {_settings.SheetAutoMinutes} minutes after the game closes" : ", exports when asked"),
                    GoogleState.Connecting => "connecting",
                    _ => "not connected",
                },
                // Where the player's own Warcraft Logs client stands, never the client itself.
                _current.WarcraftLogsClient switch
                {
                    ApiClientState.Saved => "API client saved",
                    ApiClientState.Refused => "API client refused this run",
                    ApiClientState.Unreadable => "API client cannot be read",
                    ApiClientState.NotDeleted => "API client removed, its file not deleted (not used)",
                    _ => "no API client",
                });
        }
        var now = _clock();
        var path = Diagnostics.Save(Diagnostics.Build(facts, now, userProfile), folder, now);
        _log?.Write("diagnostics saved");
        return path;
    }
}
