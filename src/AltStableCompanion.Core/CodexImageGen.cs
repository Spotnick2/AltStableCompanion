using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace AltStableCompanion.Core;

/// <summary>What one generation is asked for.</summary>
public sealed record CodexJob(string Prompt, string ReferencePng, string Model, string Effort, TimeSpan Timeout);

/// <summary>
/// What came back: the PNG's bytes, or why there are none. <see cref="Failure"/> is a short
/// reason for the attempt record; <see cref="Detail"/> is the tail of what Codex printed,
/// for the log.
/// </summary>
/// <summary>
/// The models Codex offers (#105). <see cref="Account"/>: not Codex's bundled fallback - the
/// signed-in account's catalog, or one the player configured with <c>model_catalog_json</c>
/// (rust-v0.175.0 <c>model_catalog.rs</c>) - so only then may the window say a model is not on it.
/// </summary>
public sealed record CodexModelList(IReadOnlyList<string> Models, bool Account);

public sealed record CodexResult(byte[]? Png, string? Failure, string Detail)
{
    public bool Ok => Png is not null;

    /// <summary>
    /// The failure is the account's, not this picture's (#102): Codex refused the model for
    /// it, or has no image tool on its plan. Every other character would fail the same way.
    /// </summary>
    public bool Account { get; init; }
}

/// <summary>
/// Runs the Codex CLI for one picture, and nothing else. The invocation is fixed (measured
/// on codex-cli 0.158.0, 2026-09-30: with these flags what still reaches the agent is the
/// player's own global instructions; no MCP servers, no web search):
/// <c>codex exec --ignore-user-config --ignore-rules --ephemeral --skip-git-repo-check
/// --sandbox workspace-write -m model -c model_reasoning_effort=effort -c web_search=disabled
/// -c project_doc_max_bytes=0 -C jobDir -i reference.png -o verdict</c>, the prompt on stdin.
///
/// Attribution is strict: Codex writes into its own <c>generated_images</c>; the folder is
/// listed before and after, exactly one new PNG must appear, and its path must be the one the
/// answer reports as <c>ARTIFACT_PATH:</c>. Zero, two, a wrong path, a wrong magic: the job
/// fails without guessing, and that folder is never cleaned. The job folder - the reference,
/// the verdict, a copy of the picture - is the caller's to delete.
/// </summary>
public sealed partial class CodexImageGen(string executable, string codexHome)
{
    public const string ArtifactPrefix = "ARTIFACT_PATH:";

    public string Executable { get; } = executable;
    public string CodexHome { get; } = codexHome;
    public string GeneratedImagesDir => Path.Combine(CodexHome, "generated_images");

    /// <summary>The user's Codex home: <c>CODEX_HOME</c>, else <c>~/.codex</c>.</summary>
    public static string DefaultHome()
    {
        var home = Environment.GetEnvironmentVariable("CODEX_HOME");
        return string.IsNullOrWhiteSpace(home)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex")
            : home;
    }

    /// <summary>
    /// The codex command on PATH - the npm shim <c>codex.cmd</c> on Windows - or null. Looked
    /// for the way the shell would: each PATH folder, each PATHEXT extension. A Mac app started
    /// from the Finder has none of the PATH a Terminal has, so the places Codex is installed to
    /// are looked in as well (#115).
    /// </summary>
    public static string? Find() => Find(MacFolders());

    internal static string? Find(IReadOnlyList<string> also)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        var exts = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [""];
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Concat(also))
        {
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir.Trim(), "codex" + ext.ToLowerInvariant());
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    // Homebrew on Apple Silicon and on Intel, npm's usual own folder, and Codex's installer.
    private static IReadOnlyList<string> MacFolders()
    {
        if (!OperatingSystem.IsMacOS()) return [];
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return ["/opt/homebrew/bin", "/usr/local/bin", Path.Combine(home, ".npm-global", "bin"), Path.Combine(home, ".local", "bin")];
    }

    /// <summary>
    /// What <c>codex login status</c> says, in a few words ("Logged in using ChatGPT"), or null
    /// when the command fails or says nothing. Local and quick; nothing is sent.
    /// </summary>
    public static async Task<string?> LoginStatusAsync(string executable, CancellationToken ct)
    {
        // Bounded: a codex that waits on something (a broken auth file, a prompt) must not hold
        // the enhancer; stdin is closed at once, both pipes are drained together.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(LoginStatusTimeout);
        try
        {
            using var p = Process.Start(StartInfo(executable, ["login", "status"], null, null));
            if (p is null) return null;
            try
            {
                p.StandardInput.Close();
                var output = p.StandardOutput.ReadToEndAsync(timeout.Token);
                var error = p.StandardError.ReadToEndAsync(timeout.Token);
                await p.WaitForExitAsync(timeout.Token);
                var text = (await output + "\n" + await error).Trim();
                var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                return p.ExitCode == 0 && line is not null ? line : null;
            }
            catch (OperationCanceledException)
            {
                Kill(p);
                return null;
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    public static readonly TimeSpan LoginStatusTimeout = TimeSpan.FromSeconds(30);

    /// <summary>What <c>codex login status</c> stands for when it fails: on this PC, not signed in.</summary>
    public const string InstalledNotSignedIn = "installed";

    /// <summary>
    /// The models Codex offers for this job (#105), in Codex's order, from <c>codex debug models</c>;
    /// null when the command fails, times out or prints something this cannot read. Measured on
    /// codex-cli 0.175.0: the account's own catalog, refreshed from OpenAI and cached in
    /// <c>~\.codex\models_cache.json</c>. But when the refresh fails and no catalog of this
    /// account is cached, Codex answers with its fallback - the bundled catalog, the one
    /// <c>--bundled</c> prints - and still exits 0 (models-manager <c>models_for_entry</c>,
    /// rust-v0.175.0). So the list is one Codex really uses (<see cref="CodexModelList.Account"/>:
    /// the account's, or a configured <c>model_catalog_json</c>) only when it is not the bundled
    /// one; otherwise it is suggestions. <c>debug</c> is no stable
    /// interface: a list to pick from and a warning, never a reason to refuse a launch.
    /// </summary>
    public static async Task<CodexModelList?> ListModelsAsync(string executable, CancellationToken ct)
    {
        if (await DebugModelsAsync(executable, ["debug", "models"], ct) is not { } models) return null;
        // Local, no refresh. A CLI that cannot say is no proof either way: suggestions.
        var bundled = ct.IsCancellationRequested ? null : await DebugModelsAsync(executable, ["debug", "models", "--bundled"], ct);
        return new CodexModelList(models, bundled is not null && !bundled.ToHashSet(StringComparer.Ordinal).SetEquals(models));
    }

    private static async Task<IReadOnlyList<string>?> DebugModelsAsync(string executable, IReadOnlyList<string> args, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(LoginStatusTimeout);
        try
        {
            using var p = Process.Start(StartInfo(executable, args, null, null));
            if (p is null) return null;
            try
            {
                p.StandardInput.Close();
                var output = p.StandardOutput.ReadToEndAsync(timeout.Token);
                var error = p.StandardError.ReadToEndAsync(timeout.Token);
                await p.WaitForExitAsync(timeout.Token);
                var json = await output;
                await error;
                return p.ExitCode == 0 ? ParseModels(json) : null;
            }
            catch (OperationCanceledException)
            {
                Kill(p);
                return null;
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The slugs of <c>codex debug models</c>' output that a player may pick: shown in Codex's
    /// own <c>/model</c> menu (<c>visibility</c> "list"; "hide" never is), taking an image (the
    /// reference goes with <c>-i</c>; a model that does not say is kept), and a name
    /// <see cref="Arguments"/> accepts. Null when it is not that JSON.
    /// </summary>
    public static IReadOnlyList<string>? ParseModels(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("models", out var models)
                || models.ValueKind != System.Text.Json.JsonValueKind.Array) return null;
            var slugs = new List<string>();
            foreach (var m in models.EnumerateArray())
            {
                if (m.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                if (!Text(m, "slug", out var slug) || !IsModelName(slug)) continue;
                if (!Text(m, "visibility", out var visibility) || visibility != "list") continue;
                if (m.TryGetProperty("input_modalities", out var input) && input.ValueKind == System.Text.Json.JsonValueKind.Array
                    && !input.EnumerateArray().Any(i => i.ValueKind == System.Text.Json.JsonValueKind.String && i.GetString() == "image")) continue;
                if (!slugs.Contains(slug, StringComparer.Ordinal)) slugs.Add(slug);
            }
            return slugs;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }

        static bool Text(System.Text.Json.JsonElement e, string name, out string value)
        {
            value = e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString()! : "";
            return value.Length > 0;
        }
    }

    private static void Kill(Process p)
    {
        try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
    }

    /// <summary>The arguments, as words: what a test can assert on, and what the shell gets.</summary>
    public static IReadOnlyList<string> Arguments(CodexJob job, string jobDir, string verdict)
    {
        if (!IsModelName(job.Model)) throw new ArgumentException("a model name starts with a letter or number and uses only letters, numbers, dots and dashes", nameof(job));
        if (!Token().IsMatch(job.Effort)) throw new ArgumentException("an effort is letters, digits, dots and dashes", nameof(job));
        return
        [
            "exec", "--ignore-user-config", "--ignore-rules", "--ephemeral", "--skip-git-repo-check",
            "--sandbox", "workspace-write",
            "-m", job.Model,
            "-c", "model_reasoning_effort=" + job.Effort,
            "-c", "web_search=disabled",
            "-c", "project_doc_max_bytes=0",
            "-C", jobDir,
            "-i", job.ReferencePng,
            "-o", verdict,
        ];
    }

    /// <summary>
    /// Generate one picture. <paramref name="jobDir"/> exists and holds the reference; the
    /// verdict is written into it. Cancellation and the job's timeout both kill the child
    /// tree. Never throws for what Codex does; throws for what the caller got wrong.
    /// </summary>
    public async Task<CodexResult> GenerateAsync(CodexJob job, string jobDir, CancellationToken ct)
    {
        var verdict = Path.Combine(jobDir, "verdict.md");
        var args = Arguments(job, jobDir, verdict);
        var before = Snapshot();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(job.Timeout);
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        string? stdoutError = null;
        string? stderrError = null;
        int exit;
        using (var p = new Process { StartInfo = StartInfo(Executable, args, jobDir, CodexHome) })
        {
            p.OutputDataReceived += (_, e) => Append(stdout, e.Data, ref stdoutError);
            p.ErrorDataReceived += (_, e) => Append(stderr, e.Data, ref stderrError);
            try
            {
                p.Start();
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return new CodexResult(null, "codex could not be started: " + ex.Message, "");
            }
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            try
            {
                try
                {
                    await p.StandardInput.WriteAsync(job.Prompt.AsMemory(), timeout.Token);
                    p.StandardInput.Close();
                }
                catch (IOException)
                {
                    // The pipe broke: Codex left before reading the prompt (no auth, no usage).
                    // Its exit code and what it printed say why, below.
                }
                await p.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                Kill(p);
                return new CodexResult(null, ct.IsCancellationRequested ? "cancelled" : $"timed out after {job.Timeout.TotalSeconds:0} s", Tail(stdout, stderr));
            }
            exit = p.ExitCode;
        }
        var detail = Tail(stdout, stderr);
        if (exit != 0)
        {
            var error = stderrError ?? stdoutError;
            if (error is null) return new CodexResult(null, $"codex exited with {exit}", detail);
            // Measured in #102 (a player's log): the account may not use the model. Every
            // character would fail the same way, so the account is named, not the picture.
            if (error.Contains("model is not supported when using Codex with a ChatGPT account", StringComparison.OrdinalIgnoreCase))
                return new CodexResult(null, Fit(error, 160) + " " + ModelHint, detail) { Account = true };
            return new CodexResult(null, Fit(error, 200), detail);
        }

        // Attribution.
        var fresh = Snapshot().Except(before, StringComparer.OrdinalIgnoreCase).ToList();
        if (fresh.Count == 0 && NoPictureAnswer(verdict) is { } answer) return answer with { Detail = detail };
        if (fresh.Count != 1)
        {
            return new CodexResult(null, fresh.Count == 0
                ? "no new picture appeared in Codex's generated_images"
                : $"{fresh.Count} new pictures appeared in Codex's generated_images; only one can be this character's", detail);
        }
        var reported = ReportedPath(verdict);
        var picture = fresh[0];
        if (reported is null || !SamePath(reported, picture))
        {
            return new CodexResult(null, reported is null ? "the answer names no picture" : "the answer names a picture that is not the one that appeared", detail);
        }
        byte[] bytes;
        try
        {
            var length = new FileInfo(picture).Length;
            if (length > PngCodec.MaxEncodedBytes) return new CodexResult(null, $"the picture is {length / (1024 * 1024)} MB; the most this app reads is {PngCodec.MaxEncodedBytes / (1024 * 1024)} MB", detail);
            bytes = File.ReadAllBytes(picture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CodexResult(null, "the picture could not be read: " + ex.Message, detail);
        }
        if (bytes.Length < 8 || bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47)
        {
            return new CodexResult(null, "the picture is not a PNG", detail);
        }
        return new CodexResult(bytes, null, detail);
    }

    public const string ModelHint = "Update the Codex CLI, or enter a model from its /model menu in Settings.";
    public const string FreePlanHint = "The ChatGPT Free plan does not include Codex image generation.";

    // The reasons go into a balloon, which Windows cuts at 255 characters: each one, its
    // prefix and its hint included, stays under that.
    private static string Fit(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    /// <summary>
    /// No picture appeared, and Codex's final answer - the verdict, which holds neither the
    /// echoed prompt nor the progress - says why, in its own words: that answer is the reason.
    /// An answer that reports a path is an attribution failure instead, and an empty or
    /// missing one says nothing: null for both. An answer saying the image tool is not there
    /// (#102: the reporter was on ChatGPT Free) is the account's, not the picture's.
    /// </summary>
    private static CodexResult? NoPictureAnswer(string verdict)
    {
        string text;
        try
        {
            if (!File.Exists(verdict)) return null;
            text = Whitespace().Replace(File.ReadAllText(verdict), " ").Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        if (text.Length == 0 || text.Contains(ArtifactPrefix, StringComparison.OrdinalIgnoreCase)) return null;
        var reason = "Codex made no picture: " + Fit(text, 160);
        return ImageToolUnavailable().IsMatch(text)
            ? new CodexResult(null, reason + " " + FreePlanHint, "") { Account = true }
            : new CodexResult(null, reason, "");
    }

    // Every PNG under generated_images, by full path. A folder that is not there yet is empty.
    private HashSet<string> Snapshot()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(GeneratedImagesDir)) return set;
        try
        {
            foreach (var f in Directory.EnumerateFiles(GeneratedImagesDir, "*.png", SearchOption.AllDirectories)) set.Add(Path.GetFullPath(f));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A folder that vanished mid-list: what was seen is what was seen.
        }
        return set;
    }

    private static string? ReportedPath(string verdict)
    {
        if (!File.Exists(verdict)) return null;
        string? last = null;
        foreach (var line in File.ReadLines(verdict))
        {
            var i = line.IndexOf(ArtifactPrefix, StringComparison.OrdinalIgnoreCase);
            if (i >= 0) last = line[(i + ArtifactPrefix.Length)..].Trim().Trim('"', '`', '\'', ' ');
        }
        return string.IsNullOrWhiteSpace(last) ? null : last;
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return false;
        }
    }

    // The launch. A .cmd or .bat (npm's shim) needs the command processor, run with no
    // AutoRun and the whole line quoted for it; anything else is started as it is.
    private static ProcessStartInfo StartInfo(string executable, IReadOnlyList<string> args, string? workingDir, string? codexHome)
    {
        ProcessStartInfo psi;
        var ext = Path.GetExtension(executable);
        if (OperatingSystem.IsWindows() && (ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            // Raw, not ArgumentList: that escapes the inner quotes for a C runtime, and cmd.exe
            // is not one. Under /s the outer quotes are stripped and the rest is the line.
            psi = new ProcessStartInfo("cmd.exe") { Arguments = CommandLine(executable, args) };
            var words = new[] { executable }.Concat(args).ToList();
            for (var i = 0; i < words.Count; i++) psi.Environment[Variable(i)] = words[i];
        }
        else
        {
            psi = new ProcessStartInfo(executable);
            foreach (var a in args) psi.ArgumentList.Add(a);
            // npm's codex is a script that asks PATH for node, which is beside it.
            if (OperatingSystem.IsMacOS())
            {
                psi.Environment["PATH"] = string.Join(Path.PathSeparator,
                    new[] { Path.GetDirectoryName(executable) ?? "", Environment.GetEnvironmentVariable("PATH") ?? "" }
                        .Concat(MacFolders()).Where(p => p.Length > 0));
            }
        }
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardInputEncoding = new UTF8Encoding(false);
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;
        if (workingDir is not null) psi.WorkingDirectory = workingDir;
        if (codexHome is not null) psi.Environment["CODEX_HOME"] = codexHome;
        return psi;
    }

    /// <summary>
    /// The cmd.exe line for a .cmd shim: <c>/d /s /c ""%ASC_ARG0%" "%ASC_ARG1%" …"</c>. No word
    /// is on the line itself: quotes do not stop cmd.exe expanding <c>%NAME%</c> inside them, so
    /// a folder called <c>job-%OS%</c> would reach the shim as <c>job-Windows_NT</c>. Each word
    /// is put in an environment variable of the child (see <see cref="Variable"/>), and the
    /// one expansion pass cmd.exe makes yields the word itself, whatever it holds - the result
    /// is not expanded again, and inside the quotes nothing else in it is special.
    /// </summary>
    public static string CommandLine(string executable, IReadOnlyList<string> args)
    {
        var words = new[] { executable }.Concat(args).ToList();
        for (var i = 0; i < words.Count; i++)
        {
            if (words[i].Length == 0) throw new ArgumentException("an empty word cannot be passed through cmd.exe", nameof(args));
            if (words[i].Contains('"')) throw new ArgumentException("a double quote cannot be passed through cmd.exe", nameof(args));
        }
        return "/d /s /c \"" + string.Join(' ', words.Select((_, i) => "\"%" + Variable(i) + "%\"")) + "\"";
    }

    /// <summary>The child's environment variable holding word <paramref name="i"/> of the line.</summary>
    public static string Variable(int i) => "ALTSTABLE_ARG" + i;

    private static void Append(StringBuilder sb, string? line, ref string? lastError)
    {
        if (line is null) return;
        // Remember the last CLI error even if later output pushes it out of the log tail.
        var trimmed = line.Trim();
        if (trimmed.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase) && trimmed.Length > "ERROR:".Length)
            lastError = trimmed;
        lock (sb)
        {
            sb.AppendLine(line);
            // Bounded: the log wants the tail, not a transcript.
            if (sb.Length > 16 * 1024) sb.Remove(0, sb.Length - 12 * 1024);
        }
    }

    private static string Tail(StringBuilder stdout, StringBuilder stderr)
    {
        string a, b;
        lock (stdout) a = stdout.ToString();
        lock (stderr) b = stderr.ToString();
        return Tail((b.Length > 0 ? b : a).Trim(), 600);
    }

    /// <summary>
    /// The end of the output, at most <paramref name="max"/> characters. It starts at a line
    /// when that costs little - half a word at the top reads as if the output began there -
    /// but never by giving up most of the window: a long error line followed by a short one
    /// is the cause, cut and marked with "…", not thrown away for the short one.
    /// </summary>
    public static string Tail(string text, int max)
    {
        if (text.Length <= max) return text;
        var tail = text[^max..];
        if (text[^(max + 1)] == '\n') return tail;          // the window starts at a line already
        var start = tail.IndexOf('\n');
        return start >= 0 && start < max / 3 ? tail[(start + 1)..] : "…" + tail;
    }

    public static bool IsModelName(string value) => value.Length > 0 && char.IsAsciiLetterOrDigit(value[0]) && Token().IsMatch(value);

    [GeneratedRegex(@"^[A-Za-z0-9.-]+\z")]
    private static partial Regex Token();

    // The reporter's answer: "the built-in image generation tool isn’t available in this session".
    [GeneratedRegex(@"\bimage generation(?: tool)? (?:is (?:not available|unavailable)|isn['’]t available)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ImageToolUnavailable();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
