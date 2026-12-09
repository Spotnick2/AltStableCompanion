using System.Text.Json;
using System.Text.Json.Serialization;

namespace AltStableCompanion.Core;

/// <summary>One launch of Codex for one signature, and what came of it.</summary>
public sealed record Attempt
{
    public const string Unknown = "unknown";
    public const string Written = "written";
    public const string Refused = "refused";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public string Signature { get; init; } = "";
    public string? Base { get; init; }
    public DateTime Started { get; init; }
    public DateTime? Ended { get; init; }
    /// <summary>unknown (launched, the app did not live to record the end), written, refused:&lt;check&gt;, failed:&lt;reason&gt;, cancelled.</summary>
    public string Outcome { get; init; } = Unknown;
    public string? OutputHash { get; init; }
    public string? Style { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public int Prompt { get; init; }
    public long? Epoch { get; init; }
    public string? SourceHash { get; init; }

    public const string FromCapture = "capture";
    public const string FromArmory = "armory";

    /// <summary>What the portrait it was made from was: <see cref="FromCapture"/> or <see cref="FromArmory"/>. Missing is a capture: every record from before #63 is one.</summary>
    public string? Source { get; init; }

    /// <summary>The player asked for this one (the Settings "remake" offer): it went past the armory hold. Missing is false.</summary>
    public bool? Confirmed { get; init; }

    /// <summary>
    /// A failure that was the account's, not the picture's (#102): Codex refused the model, or
    /// had no image tool. It does not use the signature up. Missing is false.
    /// </summary>
    public bool? Account { get; init; }
}

/// <summary>
/// Every attempt ever made for one character, in <c>Cutouts\Enhanced\&lt;guid&gt;.attempts.json</c>.
/// It is the promise that Codex is launched at most once per signature, so it is written
/// BEFORE the launch and kept for good: a signature with any record - whatever came of it -
/// is not launched again, except after a cancel or a failure that was the account's
/// (<see cref="MayLaunch"/>). A history that cannot be read, or a record that cannot be
/// written, refuses the launch (<see cref="AttemptHistoryException"/>): not knowing is not
/// permission.
/// </summary>
public sealed class AttemptHistory
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;
    private readonly List<Attempt> _attempts;

    private AttemptHistory(string path, List<Attempt> attempts)
    {
        _path = path;
        _attempts = attempts;
    }

    public static string PathFor(string enhancedDir, string guid) => Path.Combine(enhancedDir, guid + ".attempts.json");

    /// <summary>The character's history: empty when there is no file, an error when there is one that cannot be read.</summary>
    public static AttemptHistory Load(string enhancedDir, string guid)
    {
        if (!ManifestWriter.IsSafeKey(guid)) throw new ArgumentException("not a GUID", nameof(guid));
        var path = PathFor(enhancedDir, guid);
        if (!File.Exists(path)) return new AttemptHistory(path, []);
        try
        {
            var file = JsonSerializer.Deserialize<Stored>(File.ReadAllText(path), Json);
            if (file?.Attempts is null || file.Guid != guid) throw new AttemptHistoryException($"{path} is not {guid}'s attempt history");
            if (file.Attempts.Any(a => a is null || string.IsNullOrEmpty(a.Signature))) throw new AttemptHistoryException($"{path} has an attempt with no signature");
            return new AttemptHistory(path, [.. file.Attempts.Select(a => a!)]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new AttemptHistoryException($"{path} could not be read: {ex.Message}");
        }
    }

    public IReadOnlyList<Attempt> Attempts => _attempts;

    /// <summary>Whether anything was ever launched for the signature. Any outcome counts, unknown included.</summary>
    public bool Has(string signature) => _attempts.Any(a => a.Signature == signature);

    /// <summary>
    /// Whether the signature may be launched: never attempted, or attempted once and cancelled
    /// - a cancel is the player's doing or a quit, not the picture's fault, and is worth one
    /// more try. Anything else (written, refused, failed, unknown, cancelled twice) is final.
    /// A failure that was the account's (<see cref="Attempt.Account"/>) does not count: it
    /// turned enhancement off, and the player turning it back on is the permission to retry.
    /// </summary>
    public bool MayLaunch(string signature)
    {
        var mine = _attempts.Where(a => a.Signature == signature && a.Account != true).ToList();
        return mine.Count == 0 || (mine.Count == 1 && mine[0].Ended is not null && mine[0].Outcome.StartsWith(Attempt.Cancelled, StringComparison.Ordinal));
    }

    public Attempt? Last => _attempts.Count == 0 ? null : _attempts[^1];

    /// <summary>The last attempt that wrote a picture, if any: what is on disk, whatever was asked for since.</summary>
    public Attempt? LastWritten => _attempts.LastOrDefault(a => a.Outcome == Attempt.Written);

    /// <summary>
    /// The last attempt that wrote a picture from THIS portrait (its epoch and bytes), if any.
    /// Not always <see cref="LastWritten"/>: a render that was the portrait for a while had its
    /// own picture made, and the capture it gave way back to keeps the one made from it.
    /// </summary>
    public Attempt? WrittenFrom(long? epoch, string sourceHash) =>
        _attempts.LastOrDefault(a => a.Outcome == Attempt.Written && a.Epoch == epoch && a.SourceHash == sourceHash);

    /// <summary>
    /// Record a launch before it happens. Refuses a signature that <see cref="MayLaunch"/> does
    /// not allow. Written to disk atomically before this returns; if that fails, nothing is launched.
    /// </summary>
    public Attempt Begin(Attempt attempt)
    {
        if (string.IsNullOrEmpty(attempt.Signature)) throw new ArgumentException("an attempt has a signature", nameof(attempt));
        if (!MayLaunch(attempt.Signature)) throw new AttemptHistoryException($"{attempt.Signature} was already attempted");
        var started = attempt with { Outcome = Attempt.Unknown, Ended = null };
        _attempts.Add(started);
        try
        {
            Save();
        }
        catch (AttemptHistoryException)
        {
            // Not written is not attempted: the next try, when the folder is back, is the first.
            _attempts.RemoveAt(_attempts.Count - 1);
            throw;
        }
        return started;
    }

    /// <summary>
    /// Every attempt in the folder that was begun and never ended is ended now, with this
    /// outcome. For the one launcher there is, at a moment when nothing is in flight: what is
    /// open then is an app that did not live to finish. Files that cannot be read are left.
    /// </summary>
    public static int CloseOpen(string enhancedDir, string outcome, DateTime when, Action<string>? warn = null)
    {
        if (!Directory.Exists(enhancedDir)) return 0;
        var closed = 0;
        foreach (var file in Directory.EnumerateFiles(enhancedDir, "*.attempts.json"))
        {
            var guid = Path.GetFileName(file)[..^".attempts.json".Length];
            if (!ManifestWriter.IsSafeKey(guid)) continue;
            try
            {
                var history = Load(enhancedDir, guid);
                foreach (var open in history._attempts.Where(a => a.Ended is null).ToList())
                {
                    history.End(open.Signature, outcome, when);
                    closed++;
                }
            }
            catch (AttemptHistoryException ex)
            {
                warn?.Invoke(ex.Message);
            }
        }
        return closed;
    }

    /// <summary>Record how the launch ended - or, ended again: a write that failed after the record said written.</summary>
    public void End(string signature, string outcome, DateTime when, string? outputHash = null, bool account = false)
    {
        // The last one: a signature cancelled once is begun a second time.
        var i = _attempts.FindLastIndex(a => a.Signature == signature);
        if (i < 0) throw new AttemptHistoryException($"{signature} was never begun");
        _attempts[i] = _attempts[i] with { Outcome = outcome, Ended = when, OutputHash = outputHash, Account = account ? true : null };
        Save();
    }

    private void Save()
    {
        var guid = Path.GetFileName(_path);
        guid = guid[..^".attempts.json".Length];
        var text = JsonSerializer.Serialize(new Stored { Guid = guid, Attempts = [.. _attempts] }, Json);
        var tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(tmp, text);
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(tmp); } catch (IOException) { }
            throw new AttemptHistoryException($"{_path} could not be written: {ex.Message}");
        }
    }

    private sealed class Stored
    {
        public string? Guid { get; set; }
        public List<Attempt?>? Attempts { get; set; }
    }
}

public sealed class AttemptHistoryException(string message) : Exception(message);
