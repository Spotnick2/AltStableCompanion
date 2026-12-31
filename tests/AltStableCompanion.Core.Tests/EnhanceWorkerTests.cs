using AltStableCompanion.Core;

namespace AltStableCompanion.Core.Tests;

/// <summary>The runner against a shim that plays the Codex CLI, never the real one.</summary>
public class CodexImageGenTests
{
    private static readonly string Pwsh = OperatingSystem.IsWindows() ? "pwsh" : "pwsh";

    // A codex.cmd on disk that runs a PowerShell script; the script reads what to do from a
    // file beside it, so one shim plays every part. It records the arguments and the prompt.
    private static (string Exe, string Home, string Control, string Seen) Shim(TempInstall t)
    {
        var dir = Path.Combine(t.Root, "codex shim");
        Directory.CreateDirectory(dir);
        var home = Path.Combine(t.Root, "codex home");
        Directory.CreateDirectory(Path.Combine(home, "generated_images"));
        var control = Path.Combine(dir, "behaviour.txt");
        var seen = Path.Combine(dir, "seen.txt");
        var script = Path.Combine(dir, "shim.ps1");
        File.WriteAllText(script, """
            $ErrorActionPreference = 'Stop'
            $Args = @($args)
            $here = Split-Path -Parent $MyInvocation.MyCommand.Path
            $behaviour = (Get-Content -LiteralPath (Join-Path $here 'behaviour.txt') -Raw).Trim()
            if ($Args -contains 'debug') {
                Add-Content -LiteralPath (Join-Path $here 'seen.txt') -Value ($Args -join ' ')
                $bundled = $Args -contains '--bundled'
                if ($behaviour -eq 'fail') { Write-Output '{"models":[{"slug":"x-1","visibility":"list"}]}'; exit 3 }   # a list, but a failed run
                if ($behaviour -eq 'garbage') { Write-Output 'not json'; exit 0 }
                if ($bundled -and $behaviour -eq 'nobundled') { exit 2 }
                if ($bundled -or $behaviour -eq 'fallback') { Write-Output '{"models":[{"slug":"gpt-6.2-astra","visibility":"list"},{"slug":"gpt-5.5","visibility":"list"}]}'; exit 0 }
                Write-Output ('{"models":[{"slug":"gpt-6.2-astra","visibility":"list","input_modalities":["text","image"],"base_instructions":"' + ('x' * 300000) + '"},' +
                    '{"slug":"gpt-reserve","visibility":"hide","input_modalities":["text","image"]},{"slug":"gpt-text","visibility":"list","input_modalities":["text"]},' +
                    '{"slug":"gpt-6-luna","visibility":"list","input_modalities":["text","image"]}]}')
                exit 0
            }
            if ($Args -contains 'login') { if ($behaviour -eq 'fail') { exit 3 }; Write-Output 'Logged in using ChatGPT'; exit 0 }
            if ($behaviour -eq 'earlyexit') { [Console]::Error.WriteLine('left early'); exit 3 }
            [Console]::InputEncoding = [Text.Encoding]::UTF8
            $prompt = [Console]::In.ReadToEnd()
            $verdict = $null; $jobDir = $null
            for ($i = 0; $i -lt $Args.Count; $i++) {
                if ($Args[$i] -eq '-o') { $verdict = $Args[$i + 1] }
                if ($Args[$i] -eq '-C') { $jobDir = $Args[$i + 1] }
            }
            Set-Content -LiteralPath (Join-Path $here 'seen.txt') -Value (($Args -join "`n") + "`n--prompt--`n" + $prompt) -NoNewline
            $png = [byte[]](0x89,0x50,0x4E,0x47,0x0D,0x0A,0x1A,0x0A,1,2,3,4)
            $images = Join-Path $env:CODEX_HOME 'generated_images'
            function Put($name, $bytes) {
                $folder = Join-Path $images ([guid]::NewGuid().ToString('N'))
                New-Item -ItemType Directory -Path $folder | Out-Null
                $p = Join-Path $folder $name
                [IO.File]::WriteAllBytes($p, $bytes)
                return $p
            }
            switch ($behaviour) {
                'one'       { $p = Put 'a.png' $png; Set-Content -LiteralPath $verdict -Value "done`nARTIFACT_PATH: $p" }
                'zero'      { Set-Content -LiteralPath $verdict -Value "nothing`nARTIFACT_PATH: C:\nowhere\x.png" }
                'echoonly'  { [Console]::Error.WriteLine('the image generation tool is unavailable'); Set-Content -LiteralPath $verdict -Value 'no picture' }
                'notool'    { Set-Content -LiteralPath $verdict -Value "I couldn’t generate the image: the built-in image generation tool isn’t available in this session.`n`nNo image was created." }
                'longtool'  { Set-Content -LiteralPath $verdict -Value ("The image generation tool is not available. " + ('y' * 400)) }
                'refusal'   { Set-Content -LiteralPath $verdict -Value "I can't make this one.`n  Sorry." }
                'silent'    { }
                'two'       { $p = Put 'a.png' $png; $q = Put 'b.png' $png; Set-Content -LiteralPath $verdict -Value "ARTIFACT_PATH: $p" }
                'wrongpath' { $p = Put 'a.png' $png; Set-Content -LiteralPath $verdict -Value "ARTIFACT_PATH: $($p + '.other.png')" }
                'noreport'  { $p = Put 'a.png' $png; Set-Content -LiteralPath $verdict -Value "done, no path" }
                'badmagic'  { $p = Put 'a.png' ([byte[]](1,2,3,4,5,6,7,8,9)); Set-Content -LiteralPath $verdict -Value "ARTIFACT_PATH: $p" }
                'huge'      { $big = New-Object byte[] (33 * 1024 * 1024); [Array]::Copy($png, $big, 8); $p = Put 'a.png' $big; Set-Content -LiteralPath $verdict -Value "ARTIFACT_PATH: $p" }
                'hang'      { Start-Sleep -Seconds 60 }
                'fail'      { [Console]::Error.WriteLine('no auth'); exit 3 }
                'model'     {
                    [Console]::Error.WriteLine('ERROR: earlier error')
                    [Console]::Error.WriteLine("  ERROR: The 'gpt-6-astra' model is not supported when using Codex with a ChatGPT account.  ")
                    [Console]::Error.WriteLine('x' * 17000)
                    exit 1
                }
                'stdout'    { [Console]::Out.WriteLine('  ERROR: Rate limited.  '); [Console]::Error.WriteLine('warning: retry later'); exit 1 }
            }
            """);
        File.WriteAllText(Path.Combine(dir, "codex.cmd"), $"@echo off\r\n\"{Pwsh}\" -NoProfile -ExecutionPolicy Bypass -File \"{script}\" -- %*\r\n");
        if (OperatingSystem.IsWindows()) return (Path.Combine(dir, "codex.cmd"), home, control, seen);
        var sh = Path.Combine(dir, "codex");
        File.WriteAllText(sh, $"#!/bin/sh\nexec {Pwsh} -NoProfile -File '{script}' -- \"$@\"\n");
        File.SetUnixFileMode(sh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return (sh, home, control, seen);
    }

    private static CodexJob Job(TempInstall t, TimeSpan? timeout = null)
    {
        var reference = Path.Combine(t.Root, "reference.png");
        PngCodec.Write(reference, new RgbaImage(2, 2));
        return new CodexJob("Draw a troll with two toes - élan, Ünterwelt.", reference, "gpt-6-astra", "low", timeout ?? TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task The_invocation_is_the_measured_one_and_one_picture_comes_back()
    {
        using var t = new TempInstall();
        var (exe, home, control, seen) = Shim(t);
        File.WriteAllText(control, "one");
        var gen = new CodexImageGen(exe, home);
        // A folder shaped like an environment variable, with a space: it must arrive as it is.
        var jobDir = Path.Combine(t.Root, "job %OS% %PATH% dir");
        Directory.CreateDirectory(jobDir);
        var result = await gen.GenerateAsync(Job(t), jobDir, CancellationToken.None);
        Assert.True(result.Ok, result.Failure);
        Assert.Equal(0x89, result.Png![0]);
        var args = File.ReadAllText(seen);
        foreach (var flag in new[] { "exec", "--ignore-user-config", "--ignore-rules", "--ephemeral", "--skip-git-repo-check",
                     "--sandbox\nworkspace-write", "-m\ngpt-6-astra", "model_reasoning_effort=low", "web_search=disabled",
                     "project_doc_max_bytes=0", "-C\n" + jobDir, "-i\n" + Path.Combine(t.Root, "reference.png"), "-o\n" + Path.Combine(jobDir, "verdict.md") })
        {
            Assert.Contains(flag, args);
        }
        // The prompt arrives whole, in UTF-8 - and through a folder with a space in its name.
        Assert.EndsWith("--prompt--\nDraw a troll with two toes - élan, Ünterwelt.", args.Replace("\r\n", "\n"));
        Assert.Contains(' ', Path.GetDirectoryName(exe)!);
        Assert.Equal("Logged in using ChatGPT", await CodexImageGen.LoginStatusAsync(exe, CancellationToken.None));
        File.WriteAllText(control, "fail");
        Assert.Null(await CodexImageGen.LoginStatusAsync(exe, CancellationToken.None));
        // Codex's own folder is left as it was found, picture included.
        Assert.Single(Directory.GetFiles(Path.Combine(home, "generated_images"), "*.png", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task The_accounts_models_come_from_codex_debug_models_and_a_failure_is_no_list()
    {
        // #105: the account's own catalog, then the bundled one, local, to tell them apart; a
        // big answer (the real one is 830 KB) drained whole; the hidden and text-only left out.
        using var t = new TempInstall();
        var (exe, _, control, seen) = Shim(t);
        File.WriteAllText(control, "one");
        var list = await CodexImageGen.ListModelsAsync(exe, CancellationToken.None);
        Assert.Equal(["gpt-6.2-astra", "gpt-6-luna"], list!.Models);
        Assert.True(list.Account);
        Assert.Equal(["-- debug models", "-- debug models --bundled"], File.ReadAllLines(seen));   // the shim's "--", then these
        // The refresh failed and Codex answered with its bundled fallback: suggestions, not the account's.
        File.WriteAllText(control, "fallback");
        var fallback = await CodexImageGen.ListModelsAsync(exe, CancellationToken.None);
        Assert.Equal(["gpt-6.2-astra", "gpt-5.5"], fallback!.Models);
        Assert.False(fallback.Account);
        // A CLI that cannot print the bundled one proves nothing either.
        File.WriteAllText(control, "nobundled");
        list = await CodexImageGen.ListModelsAsync(exe, CancellationToken.None);
        Assert.Equal(["gpt-6.2-astra", "gpt-6-luna"], list!.Models);
        Assert.False(list.Account);
        File.WriteAllText(control, "fail");
        Assert.Null(await CodexImageGen.ListModelsAsync(exe, CancellationToken.None));
        File.WriteAllText(control, "garbage");
        Assert.Null(await CodexImageGen.ListModelsAsync(exe, CancellationToken.None));
    }

    [Fact]
    public void Only_the_models_the_model_menu_shows_that_take_a_picture_are_offered()
    {
        Assert.Equal(["a-1", "c-3", "d-4"], CodexImageGen.ParseModels("""
            {"models": [
              {"slug": "a-1", "visibility": "list", "input_modalities": ["text", "image"]},
              {"slug": "b-2", "visibility": "hide", "input_modalities": ["text", "image"]},
              {"slug": "c-3", "visibility": "list"},
              {"slug": "d-4", "visibility": "list", "input_modalities": ["image"]},
              {"slug": "e-5", "visibility": "list", "input_modalities": ["text"]},
              {"slug": "--help", "visibility": "list"},
              {"slug": "a-1", "visibility": "list"},
              {"visibility": "list"},
              {"slug": 7, "visibility": "list"},
              "not a model"
            ]}
            """));
        Assert.Equal([], CodexImageGen.ParseModels("""{"models": []}"""));
        Assert.Null(CodexImageGen.ParseModels("""{"other": []}"""));
        Assert.Null(CodexImageGen.ParseModels("""[]"""));
        Assert.Null(CodexImageGen.ParseModels("not json"));
        Assert.Null(CodexImageGen.ParseModels(""));
    }

    [Theory]
    [InlineData("zero", "no new picture appeared")]                     // the answer reports a path: attribution, not an answer
    [InlineData("silent", "no new picture appeared")]                   // no answer at all
    [InlineData("echoonly", "Codex made no picture: no picture")]       // stderr's words are not the answer
    [InlineData("refusal", "Codex made no picture: I can't make this one. Sorry.")]
    [InlineData("notool", "Codex made no picture: I couldn’t generate the image: the built-in image generation tool isn’t available in this session. No image was created. The ChatGPT Free plan does not include Codex image generation.", true)]
    [InlineData("longtool", "Codex made no picture: The image generation tool is not available. yyy", true)]
    [InlineData("two", "2 new pictures")]
    [InlineData("wrongpath", "not the one that appeared")]
    [InlineData("noreport", "names no picture")]
    [InlineData("badmagic", "not a PNG")]
    [InlineData("huge", "the most this app reads is 32 MB")]
    [InlineData("fail", "exited with 3")]
    [InlineData("earlyexit", "exited with 3")]
    [InlineData("model", "ERROR: The 'gpt-6-astra' model is not supported when using Codex with a ChatGPT account. Update the Codex CLI, or enter a model from its /model menu in Settings.", true)]
    [InlineData("stdout", "ERROR: Rate limited.")]
    public async Task Anything_but_exactly_the_reported_picture_fails_without_guessing(string behaviour, string reason, bool account = false)
    {
        using var t = new TempInstall();
        var (exe, home, control, _) = Shim(t);
        File.WriteAllText(control, behaviour);
        var gen = new CodexImageGen(exe, home);
        var jobDir = Path.Combine(t.Root, "job");
        Directory.CreateDirectory(jobDir);
        // "earlyexit" leaves before reading stdin, with a prompt larger than the pipe: the
        // broken pipe is not the story, the exit code and stderr are.
        var job = behaviour == "earlyexit" ? Job(t) with { Prompt = new string('x', 400 * 1024) } : Job(t);
        var result = await gen.GenerateAsync(job, jobDir, CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Contains(reason, result.Failure);
        if (behaviour == "fail") Assert.Contains("no auth", result.Detail);
        if (behaviour == "earlyexit") Assert.Contains("left early", result.Detail);
        if (behaviour is "model" or "stdout" or "notool" or "refusal" or "echoonly") Assert.Equal(reason, result.Failure);
        // Only the account's failures say so: they turn enhancement off.
        Assert.Equal(account, result.Account);
        // A reason goes into a balloon, which Windows cuts at 255 characters, hint included.
        Assert.InRange(result.Failure!.Length, 1, 255);
        if (behaviour == "longtool") Assert.EndsWith("… " + CodexImageGen.FreePlanHint, result.Failure);
    }

    [Fact]
    public async Task A_timeout_and_a_cancellation_kill_the_child_and_say_which()
    {
        using var t = new TempInstall();
        var (exe, home, control, _) = Shim(t);
        File.WriteAllText(control, "hang");
        var gen = new CodexImageGen(exe, home);
        var jobDir = Path.Combine(t.Root, "job");
        Directory.CreateDirectory(jobDir);
        var timedOut = await gen.GenerateAsync(Job(t, TimeSpan.FromSeconds(3)), jobDir, CancellationToken.None);
        Assert.Contains("timed out", timedOut.Failure);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var cancelled = await gen.GenerateAsync(Job(t), jobDir, cts.Token);
        Assert.Equal("cancelled", cancelled.Failure);
    }

    [Fact]
    public void The_arguments_refuse_a_model_or_effort_that_is_not_a_token_and_the_shim_is_found_on_PATH()
    {
        var job = new CodexJob("p", "r.png", "gpt-6-astra", "low", TimeSpan.FromSeconds(1));
        Assert.Throws<ArgumentException>(() => CodexImageGen.Arguments(job with { Model = "bad model" }, "d", "v"));
        Assert.Throws<ArgumentException>(() => CodexImageGen.Arguments(job with { Model = "--help" }, "d", "v"));
        Assert.Throws<ArgumentException>(() => CodexImageGen.Arguments(job with { Effort = "low&del" }, "d", "v"));
        Assert.Equal(["exec", "--ignore-user-config"], CodexImageGen.Arguments(job, "d", "v").Take(2));
        // cmd.exe's line: raw, under /s, no word on it - each one comes from the child's environment.
        Assert.Equal(@"/d /s /c """"%ALTSTABLE_ARG0%"" ""%ALTSTABLE_ARG1%"" ""%ALTSTABLE_ARG2%"" ""%ALTSTABLE_ARG3%""""",
            CodexImageGen.CommandLine(@"C:\Users\John Smith\npm\codex.cmd", ["exec", "-C", @"C:\Users\John Smith\job-%OS%"]));
        Assert.Throws<ArgumentException>(() => CodexImageGen.CommandLine("codex.cmd", ["exec", ""]));
        Assert.Throws<ArgumentException>(() => CodexImageGen.CommandLine("codex.cmd", ["exec", "a\"b"]));

        using var t = new TempInstall();
        var (exe, _, _, _) = Shim(t);
        var path = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", Path.GetDirectoryName(exe));
            Assert.Equal(exe, CodexImageGen.Find([]), StringComparer.OrdinalIgnoreCase);
            Environment.SetEnvironmentVariable("PATH", t.Root);
            Assert.Null(CodexImageGen.Find([]));
            Assert.Equal(exe, CodexImageGen.Find([Path.GetDirectoryName(exe)!]), StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", path);
        }
    }
}

/// <summary>The worker in the controller, with a fake way to Codex: no CLI, no credits.</summary>
public class EnhanceWorkerTests
{
    private static readonly DateTime T0 = new(2026, 9, 29, 12, 0, 0);
    private const string Guid1 = "Player-1-0000AAAA";

    // A capture of a level-20 troll, with the roster tables the enhancement reads.
    private static void Roster(TempInstall t, string account, string name, string guid, DateTime at, int level = 20, string race = "Troll", int fw = 100, bool hidden = false)
    {
        var (b, w) = TestData.Pair(400, 1200, 150, 250, fw, 700);
        t.WriteShot(at, b);
        t.WriteShot(at.AddSeconds(1), w);
        var hide = hidden ? "[\"" + guid + "\"] = true,\n" : "";
        var db = "AltStableDB = {\n[\"" + guid + "\"] = {\n[\"name\"] = \"" + name + "\",\n[\"class\"] = \"WARLOCK\",\n[\"race\"] = \"" + race + "\",\n[\"gender\"] = \"Female\",\n[\"level\"] = " + level + ",\n[\"lastUpdate\"] = 1790000000,\n},\n}\nAltStableConfig = {\n[\"hiddenCharacters\"] = {\n" + hide + "},\n}\n";
        var store = "AltStablePortraits = {\n[\"version\"] = 1,\n[\"renders\"] = {\n" + TestData.Record(name, guid, 1, at) + ",\n" + TestData.Record(name, guid, 2, at.AddSeconds(1)) + ",\n},\n}\n";
        t.WriteStore(account, db + store);
    }

    private static void CapableRoster(TempInstall t)
    {
        var addon = Path.Combine(t.Install.AddOnsDir, "AltStable", "AltStable.toc");
        Directory.CreateDirectory(Path.GetDirectoryName(addon)!);
        File.WriteAllText(addon, "## Title: AltStable\n");
        var toc = Path.Combine(t.Install.AddOnsDir, "AltStableRoster", "AltStableRoster.toc");
        Directory.CreateDirectory(Path.GetDirectoryName(toc)!);
        File.WriteAllText(toc, "## Title: AltStable Roster\n## X-AltStable-Enhanced: 1\n");
    }

    // A picture Codex would be proud of: transparent, a standing figure, feet on the bottom.
    private static byte[] GoodPng()
    {
        var img = new RgbaImage(200, 400);
        for (var y = 40; y < 400; y++)
            for (var x = 60; x < 140; x++)
                img[x, y] = (150, 60, 200, 255);
        // With a tEXt chunk before IEND, as a generator writes and this app's encoder does
        // not: a copy that was decoded and encoded again is not these bytes.
        var plain = PngCodec.Write(img);
        var ms = new MemoryStream();
        ms.Write(plain, 0, plain.Length - 12);
        PngCodec.Chunk(ms, "tEXt", "Software test generator"u8);
        ms.Write(plain, plain.Length - 12, 12);
        return ms.ToArray();
    }

    private sealed class Fake
    {
        public int Calls;
        public byte[]? Png = GoodPng();
        public string? Failure;
        public bool Account;                           // the failure is the account's (#102)
        public string? FailOnlyFor;                    // the failure is this model's only; others make a picture
        public CodexModelList? Models = new(["gpt-6.2-astra", "gpt-6-luna"], true);
        public int ModelCalls;
        public TaskCompletionSource<bool>? ModelsHold;  // the model list's Codex call hangs until cancelled
        public volatile bool ModelsCancelled;
        public int ProbeCalls;                         // codex login status, each look
        public TaskCompletionSource<bool>? Hold;
        public bool FinishAnyway;                      // a cancellation arrives too late: the picture comes back
        public string? Status = "Logged in using ChatGPT";
        public readonly List<string> Prompts = [];
        public string? Model;

        public EnhanceHooks Hooks => new(async (job, dir, ct) =>
        {
            var hold = Hold;
            Model = job.Model;
            Interlocked.Increment(ref Calls);
            Prompts.Add(job.Prompt);
            Assert.True(File.Exists(job.ReferencePng));
            if (hold is not null)
            {
                using var reg = ct.Register(() => hold.TrySetCanceled());
                try { await hold.Task; }
                catch (OperationCanceledException) { if (!FinishAnyway) return new CodexResult(null, "cancelled", ""); }
            }
            return Failure is { } f && (FailOnlyFor is null || FailOnlyFor == job.Model)
                ? new CodexResult(null, f, "") { Account = Account } : new CodexResult(Png, null, "");
        }, async _ =>
        {
            Interlocked.Increment(ref ProbeCalls);
            if (ProbeHold is { } probe) await probe.Task;
            return Status;
        }, async ct =>
        {
            Interlocked.Increment(ref ModelCalls);
            if (ModelsHold is { } hold)
            {
                using var reg = ct.Register(() => { ModelsCancelled = true; hold.TrySetCanceled(); });
                await hold.Task;
            }
            return Models;
        });

        /// <summary>Set before the start: Codex is not looked for until it is released.</summary>
        public TaskCompletionSource<bool>? ProbeHold;
    }

    private static string Data(TempInstall t) => Path.Combine(t.Root, "data");

    private static Controller Started(TempInstall t, Fake fake, bool enhance = true, string style = EnhanceStyles.WowLike)
    {
        new Settings { Started = true, WowFlavorDir = t.Install.FlavorDir, Enhance = enhance, EnhanceStyle = style }.Save(Data(t));
        var c = new Controller(new StartupOptions(DataDir: Data(t)), () => throw new InvalidOperationException("detection was used"), enhance: fake.Hooks);
        c.Start();
        return c;
    }

    private static void Until(Func<bool> happened, string what, int seconds = 15)
    {
        var limit = DateTime.UtcNow.AddSeconds(seconds);
        while (!happened())
        {
            Assert.True(DateTime.UtcNow < limit, "never happened: " + what);
            Thread.Sleep(50);
        }
    }

    private static void Settle(int ms = 1200) => Thread.Sleep(ms);

    [Fact]
    public void Changing_the_model_cancels_the_old_job_and_keeps_finished_pictures_until_a_remake_is_requested()
    {
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new Fake { Hold = first };
        using var c = Started(t, fake);
        Until(() => Volatile.Read(ref fake.Calls) == 1, "the default model launched");
        Assert.Equal(Settings.DefaultEnhanceModel, fake.Model);

        const string model = "gpt-6-luna";
        fake.Hold = null;
        c.SetEnhance(true, 10, EnhanceStyles.WowLike, "  " + model + "  ");
        Until(() => first.Task.IsCanceled, "the old model was cancelled");
        Assert.Equal(model, c.Current.EnhanceModel);
        Assert.Equal(model, Settings.Load(Data(t)).EnhanceModel);
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);
        Until(() => folder.Inventory(PortraitJudge.Unknown).SingleOrDefault()?.Enhanced is not null, "the custom model wrote a picture");
        Assert.Equal(model, fake.Model);
        var attempts = AttemptHistory.Load(folder.EnhancedDir, Guid1).Attempts;
        Assert.Equal([Attempt.Cancelled, Attempt.Written], attempts.Select(a => a.Outcome));
        Assert.Equal([Settings.DefaultEnhanceModel, model], attempts.Select(a => a.Model));

        c.SetEnhance(true, 10, EnhanceStyles.WowLike, " ");
        Until(() => c.Current.Shell.EnhanceHeld is { Count: 1 }, "the finished picture is offered for a remake");
        Assert.Equal(Settings.DefaultEnhanceModel, Settings.Load(Data(t)).EnhanceModel);
        Assert.Equal(2, fake.Calls);
    }

    [Fact]
    public void The_accounts_models_are_read_while_enhancing_or_when_the_list_is_opened_and_never_otherwise()
    {
        // #105: a refresh may reach OpenAI. Off, nobody asked: not read until the list opens.
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var fake = new Fake();
        using (var c = Started(t, fake, enhance: false))
        {
            Until(() => c.Current.CodexProbed, "Codex looked for");
            Settle();
            Assert.Equal(0, fake.ModelCalls);
            Assert.Null(c.Current.CodexModels);
            c.ListCodexModels();
            Until(() => c.Current.CodexModels is not null, "the models, once asked");
            Assert.Equal(["gpt-6.2-astra", "gpt-6-luna"], c.Current.CodexModels);
            Assert.True(c.Current.CodexModelsAccount);
            Assert.Equal(0, fake.Calls);
        }
        // Enhancing: read on its own. Codex's bundled fallback is said to be one.
        using (var on = Started(t, new Fake { Models = new(["gpt-6-luna"], false) }, enhance: true))
        {
            Until(() => on.Current.CodexModels is not null, "the models, while enhancing");
            Assert.Equal(["gpt-6-luna"], on.Current.CodexModels);
            Assert.False(on.Current.CodexModelsAccount);
        }
        // Installed, signed out ("codex login status" failed): nothing to ask it. Signed in since:
        // opening the list looks again. Signed out again: the list goes.
        var later = new Fake { Status = CodexImageGen.InstalledNotSignedIn };
        using (var c = Started(t, later, enhance: false))
        {
            Until(() => c.Current.CodexProbed, "Codex looked for");
            c.ListCodexModels();
            Settle();
            Assert.Equal(0, later.ModelCalls);
            Assert.Null(c.Current.CodexModels);
            later.Status = "Logged in using ChatGPT";
            c.ListCodexModels();
            Until(() => c.Current.CodexModels is not null, "the models, once signed in");
            later.Status = CodexImageGen.InstalledNotSignedIn;
            c.ListCodexModels();
            Until(() => c.Current.CodexModels is null && c.Current.CodexStatus == CodexImageGen.InstalledNotSignedIn, "the list gone at sign-out");
            Assert.Equal(1, later.ModelCalls);
        }
    }

    [Fact]
    public void The_model_list_is_read_while_a_picture_is_in_flight()
    {
        // #105: opening the list mid-batch is answered at once, not after the roster.
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new Fake { Hold = hold };
        using var c = Started(t, fake);
        Until(() => Volatile.Read(ref fake.Calls) == 1 && c.Current.CodexModels is not null, "a picture in flight, and the models");
        fake.Models = new(["gpt-7-nova"], true);
        c.ListCodexModels();
        Until(() => c.Current.CodexModels is ["gpt-7-nova"], "read again, the picture still in flight");
        Assert.False(hold.Task.IsCompleted);
        Assert.Equal(1, fake.Calls);
        hold.TrySetResult(true);
    }

    [Fact]
    public void Asked_again_while_reading_the_models_are_read_once_more()
    {
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new Fake { ModelsHold = hold };
        using var c = Started(t, fake, enhance: false);
        Until(() => c.Current.CodexProbed, "Codex looked for");
        c.ListCodexModels();
        Until(() => Volatile.Read(ref fake.ModelCalls) == 1, "the first read under way");
        // The list opened twice more meanwhile: one more read, after this one, not two beside it.
        c.ListCodexModels();
        c.ListCodexModels();
        fake.ModelsHold = null;
        hold.TrySetResult(true);
        Until(() => Volatile.Read(ref fake.ModelCalls) == 2 && c.Current.CodexModels is not null, "read once more");
        Settle();
        Assert.Equal(2, fake.ModelCalls);
    }

    [Fact]
    public void A_list_opened_as_a_read_ends_gets_one_worker_not_two()
    {
        // Codex on #106: the ending reader gave up the list, then looked again after telling the
        // window - by then a new open had started a reader of its own, and both read.
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var fake = new Fake { Hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var c = Started(t, fake);
        Until(() => Volatile.Read(ref fake.ModelCalls) == 1 && c.Current.CodexModels is not null, "the read while enhancing");
        Settle();
        var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = 0;
        c.Changed += () =>
        {
            // The window, told of the new list, opens it again at once: that read is held.
            if (c.Current.CodexModels is ["gpt-7-nova"] && Interlocked.Exchange(ref opened, 1) == 0)
            {
                fake.ModelsHold = hold;
                c.ListCodexModels();
            }
        };
        fake.Models = new(["gpt-7-nova"], true);
        c.ListCodexModels();
        Until(() => Volatile.Read(ref fake.ModelCalls) == 3, "the open from the notification read");
        Settle();
        Assert.Equal(3, fake.ModelCalls);
        hold.TrySetResult(true);
    }

    [Fact]
    public void An_automatic_read_queued_behind_another_is_dropped_once_enhancement_is_off()
    {
        // Codex on #106: off means no read nobody asked for, even one queued while it was on.
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new Fake { ModelsHold = hold };
        using var c = Started(t, fake);
        Until(() => Volatile.Read(ref fake.ModelCalls) == 1 && Volatile.Read(ref fake.Calls) == 1, "the read while enhancing, held, and the picture made");
        Settle();
        var probes = Volatile.Read(ref fake.ProbeCalls);
        c.SetEnhance(true, 20, EnhanceStyles.WowLike);   // a setting changed: Codex looked at again, and its list
        Until(() => Volatile.Read(ref fake.ProbeCalls) > probes, "the look that queues a read");
        Settle();
        c.SetEnhance(false, 20, EnhanceStyles.WowLike);
        fake.ModelsHold = null;
        hold.TrySetResult(true);
        Until(() => c.Current.CodexModels is not null, "the first read published");
        Settle();
        Assert.Equal(1, fake.ModelCalls);
        Assert.NotNull(c.Current.CodexModels);   // the dropped read leaves the list as it was
        // The player's own open still reads while off.
        c.ListCodexModels();
        Until(() => Volatile.Read(ref fake.ModelCalls) == 2, "read when the list is opened");
    }

    [Fact]
    public async Task Quitting_cancels_the_model_lists_codex_call()
    {
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var fake = new Fake { ModelsHold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
        var c = Started(t, fake, enhance: false);
        Until(() => c.Current.CodexProbed, "Codex looked for");
        c.ListCodexModels();
        Until(() => Volatile.Read(ref fake.ModelCalls) == 1, "the list's Codex call hanging");
        var stopped = c.StopAsync();
        Until(() => fake.ModelsCancelled, "cancelled at Quit", seconds: 5);
        Assert.Same(stopped, await Task.WhenAny(stopped, Task.Delay(TimeSpan.FromSeconds(10))));
        c.Dispose();
    }

    [Fact]
    public void Off_by_default_nothing_is_sent_even_with_everything_in_place()
    {
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var fake = new Fake();
        using var c = Started(t, fake, enhance: false);
        Until(() => c.Current.Shell.Report is not null && !c.Current.Shell.Converting, "the first pass");
        Settle();
        Assert.Equal(0, fake.Calls);
        Assert.False(Directory.Exists(new CutoutFolder(t.Install.CutoutAddonDir).EnhancedDir));
    }

    [Fact]
    public void On_a_portrait_becomes_an_enhanced_picture_once_and_the_window_is_told()
    {
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var fake = new Fake();
        using var c = Started(t, fake);
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);
        Until(() => folder.Inventory(PortraitJudge.Unknown).SingleOrDefault()?.Enhanced is not null, "the enhanced picture");
        Assert.Equal(1, fake.Calls);
        Assert.Contains("two toes", fake.Prompts.Single());

        // The files, the contract's way; the record; the manifest; the row; the notice.
        var meta = folder.ReadEnhancedMeta("kaleid-sumner")!;
        Assert.Equal(Guid1, meta.Guid);
        Assert.Equal("wow-like", meta.Enhancement!.Style);
        Assert.Equal(EnhancementSignature.HashOf(Path.Combine(folder.CutoutsDir, "kaleid-sumner.tga")), meta.Enhancement.SourceHash);
        Assert.Equal(EnhancementSignature.HashOf(Path.Combine(folder.EnhancedDir, "kaleid-sumner.tga")), meta.Enhancement.OutputHash);
        var history = AttemptHistory.Load(folder.EnhancedDir, Guid1);
        Assert.Equal(Attempt.Written, history.Last!.Outcome);
        Assert.Equal(meta.Enhancement.OutputHash, history.Last.OutputHash);
        // Codex's own picture, whole and untouched, in the app's folder - found from the sidecar.
        Until(() => File.Exists(c.OriginalPath(meta.Enhancement.Signature!)), "the full-size picture kept");
        Assert.Equal(fake.Png, File.ReadAllBytes(c.OriginalPath(meta.Enhancement.Signature!)));
        Assert.StartsWith(Data(t), c.OriginalsDir);
        Assert.Single(Directory.GetFiles(c.OriginalsDir));      // no temporary left behind
        Assert.Contains("enhanced = {", File.ReadAllText(folder.ManifestPath));
        Until(() => c.Current.Shell.Report?.Portraits?.Single().Enhanced is not null, "the row");
        var row = c.Current.Shell.Report!.Portraits!.Single();
        Assert.Equal("enhanced (wow-like)", row.EnhanceNote);
        Assert.Equal(Path.Combine("Enhanced", "kaleid-sumner.tga"), row.ThumbnailFile);
        Assert.NotNull(row.EnhancedModified);
        Assert.Equal(row.EnhancedModified, row.LastActivity);
        // Beside the pass's own note, not instead of it: the status line keeps "Last written".
        Assert.Equal(["Kaleid Sumner"], c.Current.Shell.LastEnhanced!.Names);
        Assert.Equal(["Kaleid Sumner"], c.Current.Shell.LastWritten!.Written);
        Assert.Contains("Last written: Kaleid Sumner", PassText.Activity(c.Current.Shell with { LastPass = new PassNote(T0, []) }, T0));
        Assert.StartsWith("Portrait enhanced: Kaleid Sumner", PassText.Headline(c.Current.Shell).Title);
        c.AcknowledgeUpdate();
        Assert.DoesNotContain("enhanced", PassText.Headline(c.Current.Shell).Title);
        Until(() => c.Current.Shell.Enhancing is null, "the activity over");   // cleared when the job ends, a moment after the files
        Assert.Equal("Logged in using ChatGPT", c.Current.CodexStatus);

        // A later pass, a later wake: the same signature is never launched again.
        c.ConvertNow();
        Settle(2000);
        Assert.Equal(1, fake.Calls);
        // The job folder is gone.
        Assert.False(Directory.Exists(Path.Combine(Data(t), "enhance")) && Directory.GetDirectories(Path.Combine(Data(t), "enhance")).Length > 0);
    }

    [Fact]
    public void A_settings_change_holds_the_pictures_already_made_until_asked_and_a_new_capture_does_not()
    {
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var fake = new Fake();
        using var c = Started(t, fake);
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);
        Until(() => folder.Inventory(PortraitJudge.Unknown).SingleOrDefault()?.Enhanced is not null, "the first picture");
        Until(() => c.Current.Shell.Enhancing is null, "the first job over");
        Assert.Null(c.Current.Shell.EnhanceHeld);

        // Another style: nothing is spent; the window is told whom it would spend on.
        c.SetEnhance(true, 10, EnhanceStyles.Realistic);
        Until(() => c.Current.Shell.EnhanceHeld is { Count: 1 }, "the hold");
        Settle(1500);
        Assert.Equal(1, fake.Calls);
        Assert.Equal(["Kaleid Sumner"], c.Current.Shell.EnhanceHeld);
        Assert.Equal("Kaleid Sumner's enhanced portrait was made with other settings. It stays as it is until you ask.", PassText.EnhanceHeld(c.Current.Shell.EnhanceHeld));
        Assert.Equal("Make it again (1 generation)", PassText.EnhanceHeldButton(c.Current.Shell.EnhanceHeld));
        Assert.Equal("Make them again (2 generations)", PassText.EnhanceHeldButton(["A", "B"]));
        Assert.Equal("enhanced (wow-like)", c.Current.Shell.Report!.Portraits!.Single().EnhanceNote);

        // Asked: that combination is made, and the hold is gone.
        c.RemakeEnhanced();
        Until(() => fake.Calls == 2, "the remake");
        Until(() => c.Current.Shell.Report?.Portraits?.Single().EnhanceNote == "enhanced (realistic)", "the realistic picture");
        Until(() => c.Current.Shell.EnhanceHeld is null, "nothing held");

        // A third style holds again: the permission was for the one combination.
        c.SetEnhance(true, 10, EnhanceStyles.Cartoonish);
        Until(() => c.Current.Shell.EnhanceHeld is { Count: 1 }, "held again");
        Settle(1500);
        Assert.Equal(2, fake.Calls);

        // A new capture is the player's own decision: made on its own, in the current style, and nothing is held.
        var later = T0.AddMinutes(10);
        Roster(t, "1#1", "Kaleid Sumner", Guid1, later, fw: 120);
        Until(() => fake.Calls == 3, "the new capture's picture");
        Until(() => c.Current.Shell.Report?.Portraits?.Single().EnhanceNote == "enhanced (cartoonish)", "the cartoon");
        Assert.Null(c.Current.Shell.EnhanceHeld);
        var attempts = AttemptHistory.Load(folder.EnhancedDir, Guid1).Attempts;
        Assert.Equal([EnhanceStyles.WowLike, EnhanceStyles.Realistic, EnhanceStyles.Cartoonish], attempts.Select(a => a.Style));
        Assert.NotEqual(attempts[1].SourceHash, attempts[2].SourceHash);
        Assert.NotEqual(attempts[1].Epoch, attempts[2].Epoch);
    }

    [Fact]
    public void The_count_before_turning_it_on_is_the_launches_that_follow_and_counting_spends_nothing()
    {
        using var t = new TempInstall();
        CapableRoster(t);
        var fake = new Fake();
        using var c = Started(t, fake);                                  // wow-like, from level 10
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);

        // D: a picture made, wow-like. E: an attempt that failed, wow-like.
        Roster(t, "4#1", "Dee", "Player-1-0000000D", T0);
        Until(() => fake.Calls == 1 && folder.Inventory(PortraitJudge.Unknown).Any(e => e.Enhanced is not null), "D's picture");
        fake.Failure = "refused: test";
        Roster(t, "5#1", "Eee", "Player-1-0000000E", T0.AddMinutes(1), fw: 110);
        Until(() => fake.Calls == 2, "E's attempt");
        Until(() => c.Current.Shell.Enhancing is null, "E's attempt over");
        fake.Failure = null;
        c.SetEnhance(false, 10, EnhanceStyles.WowLike);

        // A: eligible, nothing made. B: below the level. C: hidden.
        Roster(t, "1#1", "Aaa", "Player-1-0000000A", T0.AddMinutes(2), fw: 120);
        Roster(t, "2#1", "Bbb", "Player-1-0000000B", T0.AddMinutes(3), level: 5, fw: 130);
        Roster(t, "3#1", "Ccc", "Player-1-0000000C", T0.AddMinutes(4), fw: 140, hidden: true);
        Until(() => folder.Inventory(PortraitJudge.Unknown).Count == 5, "five portraits");
        Until(() => !c.Current.Shell.Converting, "the pass over");

        // The same style: only A. D is made and E was tried - both done.
        Assert.Equal(new EnhancePlan(Launch: 1, Held: 0, Done: 2), c.PlanEnhancement(10, EnhanceStyles.WowLike));
        // Another style: A, and E (a new combination, and nothing of E's to keep); D is held.
        var plan = c.PlanEnhancement(10, EnhanceStyles.Realistic);
        Assert.Equal(new EnhancePlan(Launch: 2, Held: 1, Done: 0), plan);

        // Counting spent nothing, recorded nothing and offered nothing.
        Settle();
        Assert.Equal(2, fake.Calls);
        Assert.Null(c.Current.Shell.EnhanceHeld);
        Assert.Null(c.Current.Shell.EnhanceSkipped);
        Assert.Empty(AttemptHistory.Load(folder.EnhancedDir, "Player-1-0000000A").Attempts);

        // On: exactly the launches counted.
        c.SetEnhance(true, 10, EnhanceStyles.Realistic);
        Until(() => fake.Calls == 2 + plan.Launch, "the counted launches");
        Until(() => c.Current.Shell.Enhancing is null, "the batch over");
        Settle(2000);
        Assert.Equal(2 + plan.Launch, fake.Calls);
        Assert.Equal(["Dee"], c.Current.Shell.EnhanceHeld);
        // B and C, and why - for their rows.
        var skipped = c.Current.Shell.EnhanceSkipped!;
        Assert.Equal(2, skipped.Count);
        Assert.Equal("below level 10", skipped["Player-1-0000000B"]);
        Assert.Equal("hidden in WoW1", skipped["Player-1-0000000C"]);
        // Off: nobody is "not enhanced" for a reason of their own.
        c.SetEnhance(false, 10, EnhanceStyles.Realistic);
        Until(() => c.Current.Shell.EnhanceSkipped is null, "the reasons gone");
    }

    [Fact]
    public void The_question_says_how_many_now_what_it_costs_and_what_stays()
    {
        var three = PassText.EnhanceConfirm(new EnhancePlan(3, 0, 0), paused: false);
        Assert.StartsWith("This makes 3 pictures now, one Codex request each;", three);
        Assert.Contains("uses your Codex usage", three);
        Assert.DoesNotContain("paused", three);
        Assert.Equal("Make 3 pictures", PassText.EnhanceConfirmButton(new EnhancePlan(3, 0, 0)));
        Assert.Equal("Make 1 picture", PassText.EnhanceConfirmButton(new EnhancePlan(1, 2, 0)));

        Assert.Contains("1 picture made with other settings stays as it is", PassText.EnhanceConfirm(new EnhancePlan(1, 1, 0), false));
        Assert.Contains("2 pictures made with other settings stay as they are", PassText.EnhanceConfirm(new EnhancePlan(1, 2, 0), false));
        Assert.Contains("they start when it resumes", PassText.EnhanceConfirm(new EnhancePlan(1, 0, 0), paused: true));

        var none = PassText.EnhanceConfirm(new EnhancePlan(0, 0, 4), false);
        Assert.StartsWith("Nothing to make right now.", none);
        Assert.Equal("Turn on", PassText.EnhanceConfirmButton(new EnhancePlan(0, 0, 4)));

        var refused = new EnhancePlan(0, 0, 0, "1 account file(s) could not be read this time");
        Assert.StartsWith("Nothing can be made right now: 1 account file(s)", PassText.EnhanceConfirm(refused, false));
        Assert.Equal("Turn on", PassText.EnhanceConfirmButton(refused));
    }

    [Fact]
    public void A_capture_converted_while_the_question_was_open_is_asked_about_and_nothing_turns_on()
    {
        using var t = new TempInstall();
        CapableRoster(t);
        Roster(t, "1#1", "Aaa", "Player-1-0000000A", T0);
        var fake = new Fake();
        using var c = Started(t, fake, enhance: false);
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);
        Until(() => folder.Inventory(PortraitJudge.Unknown).Count == 1 && !c.Current.Shell.Converting, "A's portrait");
        Until(() => c.Current.CodexProbed, "Codex looked for");
        var shown = c.PlanEnhancement(10, EnhanceStyles.WowLike);
        Assert.Equal(new EnhancePlan(1, 0, 0), shown);

        // The player reads; a capture comes in.
        Roster(t, "2#1", "Bbb", "Player-1-0000000B", T0.AddMinutes(1), fw: 120);
        Until(() => folder.Inventory(PortraitJudge.Unknown).Count == 2 && !c.Current.Shell.Converting, "B's portrait");

        // "Make 1 picture" is no longer true: it stays off, and the new count comes back.
        Assert.Equal(new EnhancePlan(2, 0, 0), c.TurnOnEnhance(10, EnhanceStyles.WowLike, shown, c.PressEnhance()));
        Assert.False(c.Current.Enhance);
        Settle();
        Assert.Equal(0, fake.Calls);

        // Asked again, and answered: on, and exactly that.
        Assert.Null(c.TurnOnEnhance(10, EnhanceStyles.WowLike, new EnhancePlan(2, 0, 0), c.PressEnhance()));
        Assert.True(c.Current.Enhance);
        Until(() => fake.Calls == 2, "the two pictures");
        Settle(1500);
        Assert.Equal(2, fake.Calls);
    }

    [Fact]
    public async Task A_press_waiting_behind_a_pass_and_withdrawn_meanwhile_turns_nothing_on()
    {
        // Codex's sequence on 78b49e2: Make pressed while a pass holds the gate; the box
        // unticked before the press gets through. Nothing may be turned on, sent or written.
        using var t = new TempInstall();
        CapableRoster(t);
        Roster(t, "1#1", "Aaa", "Player-1-0000000A", T0);
        var fake = new Fake();
        using var c = Started(t, fake, enhance: false);
        Until(() => c.Current.Shell.Report is not null && !c.Current.Shell.Converting, "the first pass");
        Until(() => c.Current.CodexProbed, "Codex looked for");
        var shown = c.PlanEnhancement(10, EnhanceStyles.WowLike);
        Assert.Equal(new EnhancePlan(1, 0, 0), shown);

        Task<EnhancePlan?> pressed;
        using (c.PassGate.EnterScope())                                   // a pass that takes its time
        {
            var press = c.PressEnhance();
            pressed = Task.Run(() => c.TurnOnEnhance(10, EnhanceStyles.WowLike, shown, press));
            Thread.Sleep(300);
            Assert.False(pressed.IsCompleted);                            // waiting behind the pass
            c.WithdrawEnhance(press);                                     // the box unticked
        }
        Assert.Equal(shown, await pressed.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(c.Current.Enhance);
        Assert.False(Settings.Load(Data(t)).Enhance);
        Settle();
        Assert.Equal(0, fake.Calls);

        // A press after that, not withdrawn, is an ordinary yes; an older one is not.
        var old = c.PressEnhance();
        var fresh = c.PressEnhance();
        Assert.Equal(shown, c.TurnOnEnhance(10, EnhanceStyles.WowLike, shown, old));
        Assert.False(c.Current.Enhance);
        Assert.Null(c.TurnOnEnhance(10, EnhanceStyles.WowLike, shown, fresh));
        Assert.True(c.Current.Enhance);
        Until(() => fake.Calls == 1, "the one picture");
    }

    [Fact]
    public void A_press_withdrawn_after_it_turned_enhancement_on_turns_it_off_again()
    {
        // Codex's sequence on 6a348fc: Core has turned it on, the window has not heard yet, the
        // box is unticked. Paused, so the order is certain: nothing could launch in between.
        using var t = new TempInstall();
        CapableRoster(t);
        Roster(t, "1#1", "Aaa", "Player-1-0000000A", T0);
        var fake = new Fake();
        using var c = Started(t, fake, enhance: false);
        Until(() => c.Current.Shell.Report is not null && !c.Current.Shell.Converting, "the first pass");
        Until(() => c.Current.CodexProbed, "Codex looked for");
        c.SetPaused(true);
        var shown = c.PlanEnhancement(10, EnhanceStyles.WowLike);

        var press = c.PressEnhance();
        Assert.Null(c.TurnOnEnhance(10, EnhanceStyles.WowLike, shown, press));
        Assert.True(c.Current.Enhance);                                   // committed
        c.WithdrawEnhance(press);                                         // ...and backed out of
        Assert.False(c.Current.Enhance);
        Assert.False(Settings.Load(Data(t)).Enhance);

        c.SetPaused(false);
        Settle(1500);
        Assert.Equal(0, fake.Calls);

        // Backing out of an OLDER press touches nothing a newer one turned on.
        c.SetPaused(true);
        var older = c.PressEnhance();
        var newer = c.PressEnhance();
        Assert.Null(c.TurnOnEnhance(10, EnhanceStyles.WowLike, shown, newer));
        c.WithdrawEnhance(older);
        Assert.True(c.Current.Enhance);
        Assert.True(Settings.Load(Data(t)).Enhance);
    }

    [Fact]
    public void Asked_before_Codex_was_looked_for_the_count_waits_rather_than_saying_it_is_missing()
    {
        using var t = new TempInstall();
        CapableRoster(t);
        Roster(t, "1#1", "Aaa", "Player-1-0000000A", T0);
        var fake = new Fake { ProbeHold = new TaskCompletionSource<bool>() };
        using var c = Started(t, fake, enhance: false);
        Until(() => c.Current.Shell.Report is not null && !c.Current.Shell.Converting, "the first pass");

        var early = c.PlanEnhancement(10, EnhanceStyles.WowLike);
        Assert.True(early.WaitingForCodex);
        Assert.Equal("Looking for the Codex CLI on this PC…", PassText.EnhanceConfirm(early, paused: false));
        Assert.False(PassText.EnhanceConfirmable(early));
        // Nor can it be turned on from there.
        Assert.Equal(early, c.TurnOnEnhance(10, EnhanceStyles.WowLike, early, c.PressEnhance()));
        Assert.False(c.Current.Enhance);

        fake.ProbeHold.SetResult(true);
        Until(() => c.Current.CodexProbed, "Codex looked for");
        Assert.Equal(new EnhancePlan(1, 0, 0), c.PlanEnhancement(10, EnhanceStyles.WowLike));
    }

    [Fact]
    public void The_question_says_what_the_worker_waits_for_and_when_the_count_changed()
    {
        var two = new EnhancePlan(2, 0, 0);
        Assert.Contains("Nothing is made before you press Start watching.", PassText.EnhanceConfirm(two, paused: true, firstStart: true));
        Assert.DoesNotContain("paused", PassText.EnhanceConfirm(two, paused: true, firstStart: true));
        Assert.DoesNotContain("Start watching", PassText.EnhanceConfirm(new EnhancePlan(0, 0, 1), paused: false, firstStart: true));
        Assert.StartsWith("That changed while the question was open. This makes 2 pictures now",
            PassText.EnhanceConfirm(two, paused: false, changed: true));
        Assert.True(PassText.EnhanceConfirmable(two));
    }

    [Fact]
    public void Nothing_is_counted_where_nothing_could_be_made()
    {
        using var t = new TempInstall();
        Roster(t, "1#1", "Aaa", "Player-1-0000000A", T0);
        var fake = new Fake();
        using var c = Started(t, fake, enhance: false);
        Until(() => c.Current.Shell.Report is not null && !c.Current.Shell.Converting, "the first pass");
        Until(() => c.Current.CodexProbed, "Codex looked for");
        // No Roster that draws enhanced pictures.
        Assert.Equal(new EnhancePlan(0, 0, 0, "the installed AltStable Roster cannot draw enhanced pictures"), c.PlanEnhancement(10, EnhanceStyles.WowLike));
        CapableRoster(t);
        Assert.Equal(new EnhancePlan(1, 0, 0), c.PlanEnhancement(10, EnhanceStyles.WowLike));
        Assert.Equal(new EnhancePlan(0, 0, 0), c.PlanEnhancement(30, EnhanceStyles.WowLike));
    }

    [Fact]
    public void A_picture_left_behind_by_a_new_capture_is_logged_once_by_the_pass_and_the_enhancer()
    {
        // Measured on beta.3: the pass said it, then the enhancer's look before its next job
        // said it again. Once - and once more when it goes away and comes back.
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var fake = new Fake();
        using var c = Started(t, fake);
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);
        Until(() => folder.Inventory(PortraitJudge.Unknown).SingleOrDefault()?.Enhanced is not null, "the first picture");

        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0.AddMinutes(10), fw: 120);
        Until(() => fake.Calls == 2, "the new capture's picture");
        Until(() => c.Current.Shell.Enhancing is null, "the job over");

        int Said() => File.ReadAllLines(Path.Combine(Data(t), "log.txt")).Count(l => l.Contains("is not the portrait it was made from"));
        Assert.Equal(1, Said());

        // The new picture is attached: the warning is gone. A third capture brings it back.
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0.AddMinutes(20), fw: 140);
        Until(() => fake.Calls == 3, "the third capture's picture");
        Until(() => c.Current.Shell.Enhancing is null, "the job over");
        Assert.Equal(2, Said());
    }

    [Fact]
    public void A_character_with_an_earlier_picture_still_says_Enhancing_while_the_next_is_made()
    {
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var fake = new Fake();
        using var c = Started(t, fake);
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);
        Until(() => folder.Inventory(PortraitJudge.Unknown).SingleOrDefault()?.Enhanced is not null, "the first picture");
        Until(() => c.Current.Shell.Enhancing is null, "the first job over");
        // Another style, held in flight: the note says both, the row says Enhancing, and sits first.
        fake.Hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        c.SetEnhance(true, 10, EnhanceStyles.Realistic);
        Until(() => c.Current.Shell.EnhanceHeld is { Count: 1 }, "the hold");
        c.RemakeEnhanced();
        Until(() => fake.Calls == 2, "the second launch");
        Until(() => c.Current.Shell.Report?.Portraits?.Single().Enhancing == true, "the row in flight");
        var row = c.Current.Shell.Report!.Portraits!.Single();
        Assert.Equal("enhanced (wow-like); realistic enhancing", row.EnhanceNote);
        Assert.Equal("Enhancing", PassText.RowState(row));
        Assert.Equal(("enhanced (wow-like); realistic enhancing", true), folder.EnhanceState(Guid1));
        fake.Hold.SetResult(true);
        Until(() => c.Current.Shell.Report?.Portraits?.Single() is { Enhancing: false, EnhanceNote: "enhanced (realistic)" }, "the second picture");
    }

    private const string Guid2 = "Player-1-0000BBBB";
    private const string Guid3 = "Player-1-0000CCCC";

    [Fact]
    public void The_permission_is_for_the_pictures_offered_and_no_other()
    {
        // Codex's scenario on PR #25: A made in WoW style; Realistic chosen, A held, remake clicked, A made.
        // Cartoonish chosen: a new B is made on its own (none yet). Back to Realistic: A is done - and B
        // must be HELD, not made: the click was for A's realistic picture, not for every realistic picture.
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var fake = new Fake();
        using var c = Started(t, fake);
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);
        Until(() => folder.Inventory(PortraitJudge.Unknown).SingleOrDefault()?.Enhanced is not null && c.Current.Shell.Enhancing is null, "A in WoW style");
        c.SetEnhance(true, 10, EnhanceStyles.Realistic);
        Until(() => c.Current.Shell.EnhanceHeld is { Count: 1 }, "A held");
        c.RemakeEnhanced();
        Until(() => fake.Calls == 2 && c.Current.Shell.Enhancing is null, "A realistic");
        Assert.False(File.Exists(Path.Combine(Data(t), "remake.json")));   // used up, gone
        c.SetEnhance(true, 10, EnhanceStyles.Cartoonish);
        Until(() => c.Current.Shell.EnhanceHeld is { Count: 1 }, "A held under cartoon");
        Roster(t, "1#2", "Zoruka", Guid2, T0.AddMinutes(1));
        Until(() => fake.Calls == 3 && c.Current.Shell.Enhancing is null, "B made on its own, cartoon");
        Assert.Equal(["Kaleid Sumner"], c.Current.Shell.EnhanceHeld);
        c.SetEnhance(true, 10, EnhanceStyles.Realistic);
        Until(() => c.Current.Shell.EnhanceHeld is { Count: 1 }, "B held under realistic");
        Settle(2000);
        Assert.Equal(3, fake.Calls);
        Assert.Equal(["Zoruka"], c.Current.Shell.EnhanceHeld);
        // A permission still unused - B's realistic picture, asked for and then cancelled by a
        // style change - covers B's realistic picture and nothing else: under the new style B is held.
        fake.Hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        c.RemakeEnhanced();
        Until(() => fake.Calls == 4, "B realistic in flight");
        c.SetEnhance(true, 10, EnhanceStyles.Cartoonish);
        Until(() => c.Current.Shell.Enhancing is null, "cancelled by the style change");
        Assert.True(File.Exists(Path.Combine(Data(t), "remake.json")));   // kept: a cancel is tried once more
        Until(() => c.Current.Shell.EnhanceHeld is { Count: 1 }, "A held under cartoon again");
        Settle(2000);
        Assert.Equal(4, fake.Calls);
        Assert.Equal(["Kaleid Sumner"], c.Current.Shell.EnhanceHeld);   // B is done in cartoon; A is held
    }

    [Fact]
    public void The_hold_is_the_last_looks_and_a_look_that_stops_early_clears_it()
    {
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var fake = new Fake();
        using var c = Started(t, fake);
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);
        Until(() => folder.Inventory(PortraitJudge.Unknown).SingleOrDefault()?.Enhanced is not null && c.Current.Shell.Enhancing is null, "the picture");
        c.SetEnhance(true, 10, EnhanceStyles.Realistic);
        Until(() => c.Current.Shell.EnhanceHeld is { Count: 1 }, "held");
        // Off: nothing is offered, and the button - were it pressed - arms nothing.
        c.SetEnhance(false, 10, EnhanceStyles.Realistic);
        Until(() => c.Current.Shell.EnhanceHeld is null, "nothing offered while off");
        c.RemakeEnhanced();
        Assert.False(File.Exists(Path.Combine(Data(t), "remake.json")));
        c.SetEnhance(true, 10, EnhanceStyles.Realistic);
        Until(() => c.Current.Shell.EnhanceHeld is { Count: 1 }, "held again, not made");
        Settle(1500);
        Assert.Equal(1, fake.Calls);
        // Another game: the names are not this install's.
        using var other = new TempInstall();
        Assert.True(c.Browse(other.Install.FlavorDir));
        Until(() => c.Current.Shell.EnhanceHeld is null, "nothing held for another game");
    }

    [Fact]
    public void A_remake_the_app_did_not_live_to_finish_goes_on_after_a_restart()
    {
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var fake = new Fake();
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);
        using (var c = Started(t, fake))
        {
            Until(() => folder.Inventory(PortraitJudge.Unknown).SingleOrDefault()?.Enhanced is not null && c.Current.Shell.Enhancing is null, "the picture");
            c.SetEnhance(true, 10, EnhanceStyles.Realistic);
            Until(() => c.Current.Shell.EnhanceHeld is { Count: 1 }, "held");
            fake.Hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            c.RemakeEnhanced();
            Until(() => fake.Calls == 2, "the remake in flight");
            Assert.True(File.Exists(Path.Combine(Data(t), "remake.json")));
        }
        // Quit cancelled it; the permission was kept; the next start makes it without asking.
        fake.Hold = null;
        using var again = Started(t, fake, style: EnhanceStyles.Realistic);
        Until(() => fake.Calls == 3, "made again on the next start");
        Until(() => again.Current.Shell.Report?.Portraits?.Single().EnhanceNote == "enhanced (realistic)", "realistic on disk");
        Until(() => !File.Exists(Path.Combine(Data(t), "remake.json")), "the permission used up");
        Assert.Null(again.Current.Shell.EnhanceHeld);
    }

    [Fact]
    public void The_batch_counts_through_the_ones_already_made_and_offers_the_held_by_name()
    {
        using var t = new TempInstall();
        Roster(t, "1#1", "Zoruka", Guid2, T0);
        Roster(t, "1#2", "Aaron", Guid3, T0.AddMinutes(1));
        Roster(t, "1#3", "Kaleid Sumner", Guid1, T0.AddMinutes(2));
        CapableRoster(t);
        var fake = new Fake { Hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var c = Started(t, fake);
        Until(() => fake.Calls == 1, "the first launch");
        Assert.EndsWith("(1 of 3)", c.Current.Shell.Enhancing);
        var first = fake.Hold;
        fake.Hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // A new look in the middle of the batch (the level changed): the count still runs through
        // the ones already made - "2 of 3", not "1 of 2".
        c.SetEnhance(true, 9, EnhanceStyles.WowLike);
        first.SetResult(true);
        Until(() => fake.Calls == 2, "the second launch");
        Assert.EndsWith("(2 of 3)", c.Current.Shell.Enhancing);
        var second = fake.Hold;
        fake.Hold = null;
        second.SetResult(true);
        Until(() => fake.Calls == 3 && c.Current.Shell.Enhancing is null, "all three");
        // Held, by name, whatever the roster's order.
        c.SetEnhance(true, 10, EnhanceStyles.Realistic);
        Until(() => c.Current.Shell.EnhanceHeld is { Count: 3 }, "all held");
        Assert.Equal(["Aaron", "Kaleid Sumner", "Zoruka"], c.Current.Shell.EnhanceHeld);
        Assert.Equal("Make them again (3 generations)", PassText.EnhanceHeldButton(c.Current.Shell.EnhanceHeld));
    }

    [Fact]
    public void A_character_hidden_during_the_batch_is_not_sent_and_a_recapture_with_the_same_pixels_is_sent_once()
    {
        // Codex's two probes on PR #25: the batch reuses the look, but not past a wake, and not past a sidecar change.
        using var t = new TempInstall();
        Roster(t, "1#1", "Aaron", Guid3, T0);
        Roster(t, "1#2", "Zoruka", Guid2, T0.AddMinutes(1));
        CapableRoster(t);
        var fake = new Fake { Hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
        // Off until the passes are over, so the batch is placed with nothing pending; then Zoruka is
        // hidden on disk and Aaron's picture comes back AT ONCE - inside the watcher's two-second
        // debounce, before any pass or wake: the roster read before the launch is what must catch it.
        using var c = Started(t, fake, enhance: false);
        Until(() => c.Current.Shell.Report is not null && !c.Current.Shell.Converting, "the first pass");
        Settle(3000);
        c.SetEnhance(true, 10, EnhanceStyles.WowLike);
        Until(() => fake.Calls == 1, "Aaron in flight");
        Roster(t, "1#2", "Zoruka", Guid2, T0.AddMinutes(1), hidden: true);
        var first = fake.Hold;
        fake.Hold = null;
        first.SetResult(true);
        Until(() => c.Current.Shell.Enhancing is null, "Aaron made");
        Settle(2500);
        Assert.Equal(1, fake.Calls);
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);
        Assert.False(File.Exists(AttemptHistory.PathFor(folder.EnhancedDir, Guid2)));

        // Two placed; the second's portrait is written again with the same pixels and a newer epoch
        // while the first is in flight: one picture, with the new epoch.
        using var t2 = new TempInstall();
        Roster(t2, "1#1", "Aaron", Guid3, T0);
        Roster(t2, "1#2", "Kaleid Sumner", Guid1, T0.AddMinutes(1));
        CapableRoster(t2);
        var fake2 = new Fake { Hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
        // Off until the passes (and the rerun their deletions queue) are over, so no wake is pending
        // when the batch is placed: the sidecar re-read is the only thing that can catch the change.
        using var c2 = Started(t2, fake2, enhance: false);
        Until(() => c2.Current.Shell.Report is not null && !c2.Current.Shell.Converting, "the first pass");
        Settle(3000);
        c2.SetEnhance(true, 10, EnhanceStyles.WowLike);
        Until(() => fake2.Calls == 1, "Aaron in flight");
        var folder2 = new CutoutFolder(t2.Install.CutoutAddonDir);
        Until(() => folder2.ReadMeta("kaleid-sumner") is not null, "Kaleid's portrait");
        var meta = folder2.ReadMeta("kaleid-sumner")!;
        var canvas = TgaCodec.Read(Path.Combine(folder2.CutoutsDir, "kaleid-sumner.tga"));
        folder2.WriteCutout("kaleid-sumner", canvas, meta with { Epoch = meta.Epoch + 600 });
        var hold2 = fake2.Hold;
        fake2.Hold = null;
        hold2.SetResult(true);
        Until(() => fake2.Calls == 2 && c2.Current.Shell.Enhancing is null, "Kaleid made");
        Settle(2500);
        Assert.Equal(2, fake2.Calls);
        var attempts = AttemptHistory.Load(folder2.EnhancedDir, Guid1).Attempts;
        Assert.Single(attempts);
        Assert.Equal(meta.Epoch + 600, attempts[0].Epoch);
    }

    [Fact]
    public void A_picture_that_cannot_be_written_is_recorded_as_failed_not_written()
    {
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);
        // A folder where the file should go: the replace cannot succeed.
        Directory.CreateDirectory(Path.Combine(folder.EnhancedDir, "kaleid-sumner.tga"));
        var fake = new Fake();
        using var c = Started(t, fake);
        Until(() => fake.Calls == 1 && AttemptHistoryReady(folder), "the attempt");
        Until(() => !AttemptHistory.Load(folder.EnhancedDir, Guid1).Last!.Outcome.StartsWith("written"), "the record corrected", 5);
        var last = AttemptHistory.Load(folder.EnhancedDir, Guid1).Last!;
        Assert.StartsWith("failed: could not be written", last.Outcome);
        Assert.Null(last.OutputHash);
        Assert.Null(c.Current.Shell.LastEnhanced);
        // A picture that is not drawn is not kept either.
        Settle(300);
        Assert.False(Directory.Exists(c.OriginalsDir) && Directory.EnumerateFileSystemEntries(c.OriginalsDir).Any());
    }

    [Fact]
    public async Task A_picture_that_comes_back_as_the_app_stops_or_the_game_changes_is_still_written()
    {
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var fake = new Fake { Hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously), FinishAnyway = true };
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);
        using (var c = Started(t, fake))
        {
            Until(() => fake.Calls == 1, "the launch");
            await c.StopAsync().WaitAsync(TimeSpan.FromSeconds(20));
        }
        Assert.True(File.Exists(Path.Combine(folder.EnhancedDir, "kaleid-sumner.tga")));
        Assert.Equal(Attempt.Written, AttemptHistory.Load(folder.EnhancedDir, Guid1).Last!.Outcome);

        // Browse to another game while a picture is being made: the job is given up at once.
        using var t2 = new TempInstall();
        Roster(t2, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t2);
        using var other = new TempInstall();
        var fake2 = new Fake { Hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var c2 = Started(t2, fake2);
        Until(() => fake2.Calls == 1, "the launch");
        Assert.True(c2.Browse(other.Install.FlavorDir));
        var folder2 = new CutoutFolder(t2.Install.CutoutAddonDir);
        Until(() => AttemptHistoryReady(folder2), "the record");
        Assert.Equal(Attempt.Cancelled, AttemptHistory.Load(folder2.EnhancedDir, Guid1).Last!.Outcome);
        Until(() => c2.Current.Shell.Enhancing is null, "the activity over");
    }

    [Fact]
    public void Stale_job_folders_and_odd_records_do_no_harm()
    {
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var stale = Path.Combine(Data(t), "enhance", "stale");
        Directory.CreateDirectory(stale);
        File.WriteAllText(Path.Combine(stale, "reference.png"), "left by a run that died");
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);
        Directory.CreateDirectory(folder.EnhancedDir);
        // An outcome with no reason, as a hand edit or a later version might leave: a note, not a crash.
        File.WriteAllText(AttemptHistory.PathFor(folder.EnhancedDir, Guid1),
            "{\"Guid\":\"" + Guid1 + "\",\"Attempts\":[{\"Signature\":\"abc\",\"Started\":\"2026-09-29T12:00:00\",\"Ended\":\"2026-09-29T12:01:00\",\"Outcome\":\"failed\"}]}");
        Assert.Equal("enhancement failed: (no reason given)", folder.EnhanceNote(Guid1));
        var fake = new Fake();
        using var c = Started(t, fake, enhance: false);
        Until(() => c.Current.Shell.Report is not null && !c.Current.Shell.Converting, "the first pass");
        Assert.False(Directory.Exists(stale));
        Assert.Equal("enhancement failed: (no reason given)", c.Current.Shell.Report!.Portraits!.Single().EnhanceNote);
    }

    [Fact]
    public void A_refused_picture_and_a_failed_run_are_recorded_once_and_never_retried()
    {
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var opaque = new RgbaImage(100, 200);
        for (var i = 3; i < opaque.Pixels.Length; i += 4) opaque.Pixels[i] = 255;
        var fake = new Fake { Png = PngCodec.Write(opaque) };
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);
        using (var c = Started(t, fake))
        {
            Until(() => fake.Calls == 1 && AttemptHistoryReady(folder), "the refusal");
            var history = AttemptHistory.Load(folder.EnhancedDir, Guid1);
            Assert.Equal("refused: " + Enhancement.TransparentBorder, history.Last!.Outcome);
            Assert.False(File.Exists(Path.Combine(folder.EnhancedDir, "kaleid-sumner.tga")));
            Until(() => c.Current.Shell.Report?.Portraits?.Single().EnhanceNote is not null, "the row's note");
            Assert.Equal("enhancement refused: " + Enhancement.TransparentBorder, c.Current.Shell.Report!.Portraits!.Single().EnhanceNote);
            c.ConvertNow();
            Settle(2000);
            Assert.Equal(1, fake.Calls);
        }
        // A new controller, the same install: still not retried.
        using (var again = Started(t, fake))
        {
            Until(() => again.Current.Shell.Report is not null && !again.Current.Shell.Converting, "the first pass");
            Settle(2000);
            Assert.Equal(1, fake.Calls);
        }
        // A failure is likewise once.
        using var t2 = new TempInstall();
        Roster(t2, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t2);
        var failing = new Fake { Failure = "no auth" };
        using var c2 = Started(t2, failing);
        var folder2 = new CutoutFolder(t2.Install.CutoutAddonDir);
        Until(() => failing.Calls == 1 && AttemptHistoryReady(folder2), "the failure");
        Assert.Equal("failed: no auth", AttemptHistory.Load(folder2.EnhancedDir, Guid1).Last!.Outcome);
        c2.ConvertNow();
        Settle(2000);
        Assert.Equal(1, failing.Calls);
    }

    [Fact]
    public void A_failure_that_is_the_accounts_turns_enhancement_off_and_turning_it_back_on_tries_again()
    {
        // #102: on ChatGPT Free every character fails the same way. The first one turns it off;
        // the second is not spent on; and the failure does not use the signature up.
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        Roster(t, "1#2", "Zoruka", Guid2, T0.AddMinutes(1));
        CapableRoster(t);
        var fake = new Fake { Failure = "Codex made no picture: no image tool. " + CodexImageGen.FreePlanHint, Account = true };
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);
        using var c = Started(t, fake);
        Until(() => !c.Current.Enhance && c.Current.Shell.LastEnhanceResult is { TurnedOff: true }, "turned off by the account's failure");
        Settle(2000);
        Assert.Equal(1, fake.Calls);
        Assert.False(Settings.Load(Data(t)).Enhance);
        var failed = new[] { Guid1, Guid2 }.Select(g => AttemptHistory.Load(folder.EnhancedDir, g)).Single(h => h.Last is not null).Last!;
        Assert.Equal("failed: " + fake.Failure, failed.Outcome);
        Assert.True(failed.Account);
        Assert.EndsWith(PassText.EnhanceTurnedOff, PassText.EnhanceStatus(c.Current.Shell, DateTime.Now));

        // An option changed in the window, which may still think it on: it stays off.
        c.SetEnhanceOptions(11, EnhanceStyles.WowLike);
        Settle(1500);
        Assert.False(c.Current.Enhance);
        Assert.Equal(11, Settings.Load(Data(t)).EnhanceMinLevel);
        Assert.Equal(1, fake.Calls);

        // Fixed (a plan with images): back on, and both are made - the failed one included.
        fake.Failure = null;
        fake.Account = false;
        c.SetEnhance(true, 10, EnhanceStyles.WowLike);
        Until(() => fake.Calls == 3 && c.Current.Shell.Enhancing is null, "both made");
        foreach (var g in new[] { Guid1, Guid2 })
            Assert.Equal(Attempt.Written, AttemptHistory.Load(folder.EnhancedDir, g).Last!.Outcome);

        // A failure that is the picture's still turns nothing off.
        Roster(t, "1#3", "Mortivar", Guid3, T0.AddMinutes(2));
        fake.Failure = "Codex made no picture: I can't draw this one.";
        Until(() => fake.Calls == 4 && c.Current.Shell.LastEnhanceResult is { Name: "Mortivar" }, "the third fails");
        Assert.True(c.Current.Enhance);
        Assert.False(c.Current.Shell.LastEnhanceResult!.TurnedOff);
    }

    [Fact]
    public void A_refusal_of_the_old_model_after_another_was_applied_turns_nothing_off()
    {
        // #102: the old model's refusal comes back after the player applied a model the account
        // may use. It is recorded, and it says nothing about the new model.
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new Fake
        {
            Hold = hold, FinishAnyway = true, Account = true, FailOnlyFor = Settings.DefaultEnhanceModel,
            Failure = "ERROR: The model is not supported when using Codex with a ChatGPT account.",
        };
        using var c = Started(t, fake);
        Until(() => Volatile.Read(ref fake.Calls) == 1, "the default model launched");
        fake.Hold = null;
        c.SetEnhanceOptions(10, EnhanceStyles.WowLike, "gpt-6-luna");
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);
        Until(() => fake.Calls == 2 && c.Current.Shell.Enhancing is null
            && AttemptHistory.Load(folder.EnhancedDir, Guid1).Last?.Outcome == Attempt.Written, "the new model's picture");
        Assert.True(c.Current.Enhance);
        Assert.True(Settings.Load(Data(t)).Enhance);
        var attempts = AttemptHistory.Load(folder.EnhancedDir, Guid1).Attempts;
        Assert.Equal([true, null], attempts.Select(a => a.Account));
        Assert.Equal([Settings.DefaultEnhanceModel, "gpt-6-luna"], attempts.Select(a => a.Model));
    }

    [Fact]
    public void A_picture_whose_data_will_not_inflate_is_a_failed_attempt_and_the_next_candidate_is_not_kept_waiting()
    {
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var ms = new MemoryStream();
        ms.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var ihdr = new byte[13];
        ihdr[3] = 2; ihdr[7] = 2; ihdr[8] = 8; ihdr[9] = 6;
        PngCodec.Chunk(ms, "IHDR", ihdr);
        PngCodec.Chunk(ms, "IDAT", new byte[] { 0, 0, 0, 0 });
        PngCodec.Chunk(ms, "IEND", []);
        var fake = new Fake { Png = ms.ToArray() };
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);
        using var c = Started(t, fake);
        Until(() => fake.Calls == 1 && AttemptHistoryReady(folder), "the failure");
        Assert.StartsWith("failed: the image data is not valid zlib", AttemptHistory.Load(folder.EnhancedDir, Guid1).Last!.Outcome);
        Until(() => c.Current.Shell.Enhancing is null, "the activity line cleared");
        Assert.False(Directory.Exists(Path.Combine(Data(t), "enhance")) && Directory.GetDirectories(Path.Combine(Data(t), "enhance")).Length > 0);
    }

    private static bool AttemptHistoryReady(CutoutFolder folder)
    {
        try { return AttemptHistory.Load(folder.EnhancedDir, Guid1).Last?.Ended is not null; }
        catch (AttemptHistoryException) { return false; }
    }

    [Fact]
    public void Below_the_level_hidden_or_without_a_capable_roster_nobody_is_sent()
    {
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0, level: 9);
        CapableRoster(t);
        var fake = new Fake();
        using (var c = Started(t, fake))
        {
            Until(() => c.Current.Shell.Report is not null && !c.Current.Shell.Converting, "the first pass");
            Settle(1500);
            Assert.Equal(0, fake.Calls);
            // The level lowered from the window: now eligible, at once.
            c.SetEnhance(true, 5, EnhanceStyles.WowLike);
            Until(() => fake.Calls == 1, "the generation after the level change");
        }
        using var t2 = new TempInstall();
        Roster(t2, "1#1", "Kaleid Sumner", Guid1, T0);
        // No marker: the addon cannot draw it, so nothing is spent.
        var fake2 = new Fake();
        using var c2 = Started(t2, fake2);
        Until(() => c2.Current.Shell.Report is not null && !c2.Current.Shell.Converting, "the first pass");
        Settle(1500);
        Assert.Equal(0, fake2.Calls);
        Assert.NotNull(PassText.EnhanceUnavailable(codexFound: true, rosterCapable: false));
    }

    [Fact]
    public void Turning_it_off_cancels_the_picture_in_flight_and_records_it()
    {
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var fake = new Fake { Hold = new TaskCompletionSource<bool>() };
        // Off until the first pass has built the rows: the launch alone must then make the row say so.
        using var c = Started(t, fake, enhance: false);
        Until(() => c.Current.Shell.Report is not null && !c.Current.Shell.Converting, "the first pass");
        Settle(2500);  // and the rerun the pass's own deletions queue: no pass may rebuild the rows after the launch
        c.SetEnhance(true, 10, EnhanceStyles.WowLike);
        Until(() => fake.Calls == 1, "the launch");
        Until(() => c.Current.Shell.Enhancing is not null, "the activity");
        Assert.Contains("Kaleid Sumner (1 of 1)", c.Current.Shell.Enhancing);
        Assert.StartsWith("Enhancing Kaleid Sumner", PassText.Activity(c.Current.Shell, T0));
        // The row says so from the launch, and the tray.
        Until(() => c.Current.Shell.Report?.Portraits?.Single().Enhancing == true, "the row's state");
        Assert.Equal("Enhancing", PassText.RowState(c.Current.Shell.Report!.Portraits!.Single()));
        Assert.EndsWith("enhancing Kaleid Sumner (1 of 1)", PassText.TrayTip(c.Current.Shell));
        var ended = new List<EnhanceResult>();
        c.EnhanceCompleted += ended.Add;
        c.SetEnhance(false, 10, EnhanceStyles.WowLike);
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);
        Until(() => AttemptHistoryReady(folder), "the record");
        Assert.Equal(Attempt.Cancelled, AttemptHistory.Load(folder.EnhancedDir, Guid1).Last!.Outcome);
        Assert.False(File.Exists(Path.Combine(folder.EnhancedDir, "kaleid-sumner.tga")));
        Until(() => c.Current.Shell.Enhancing is null, "the activity line cleared");
        // The end is announced once, and stays under the switch.
        Until(() => ended.Count == 1, "the event");
        Assert.Equal(("Kaleid Sumner", Attempt.Cancelled), (ended[0].Name, ended[0].Outcome));
        Assert.Equal("Last: Kaleid Sumner cancelled, " + PassText.EnhanceStatus(c.Current.Shell, DateTime.Now)!.Split(", ")[1], PassText.EnhanceStatus(c.Current.Shell, DateTime.Now));
        Assert.False(c.Current.Shell.Report!.Portraits!.Single().Enhancing);
        // On again: the cancelled picture is tried once more - and, cancelled again, no more.
        fake.Hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        c.SetEnhance(true, 10, EnhanceStyles.WowLike);
        Until(() => fake.Calls == 2, "the second try");
        c.SetEnhance(false, 10, EnhanceStyles.WowLike);
        Until(() => AttemptHistory.Load(folder.EnhancedDir, Guid1).Attempts.Count(a => a.Ended is not null) == 2, "the second record");
        c.SetEnhance(true, 10, EnhanceStyles.WowLike);
        Settle(1500);
        Assert.Equal(2, fake.Calls);
        // Another style is another combination - and a picture in flight, of the old style,
        // is given up for it rather than spent to the end.
        var second = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Hold = second;
        c.SetEnhance(true, 10, EnhanceStyles.Realistic);
        Until(() => fake.Calls == 3, "the second style");
        var third = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Hold = third;
        c.SetEnhance(true, 10, EnhanceStyles.Cartoonish);
        Until(() => second.Task.IsCanceled, "the realistic picture given up");
        Until(() => fake.Calls == 4, "the third style");
        third.SetResult(true);
        Until(() => File.Exists(Path.Combine(folder.EnhancedDir, "kaleid-sumner.tga")), "the cartoon written");
        var attempts = AttemptHistory.Load(folder.EnhancedDir, Guid1).Attempts;
        Assert.Equal([Attempt.Cancelled, Attempt.Cancelled, Attempt.Cancelled, Attempt.Written], attempts.Select(a => a.Outcome));
        Assert.Equal([EnhanceStyles.WowLike, EnhanceStyles.WowLike, EnhanceStyles.Realistic, EnhanceStyles.Cartoonish], attempts.Select(a => a.Style));
    }

    [Fact]
    public void An_attempt_the_app_did_not_live_to_finish_is_closed_and_made_once_more()
    {
        using var t = new TempInstall();
        Roster(t, "1#1", "Kaleid Sumner", Guid1, T0);
        CapableRoster(t);
        var fake = new Fake();
        // First: a plain run, so the portrait exists and the signature is knowable.
        using (var c = Started(t, fake, enhance: false))
        {
            Until(() => c.Current.Shell.Report is not null && !c.Current.Shell.Converting, "the first pass");
        }
        var folder = new CutoutFolder(t.Install.CutoutAddonDir);
        var meta = folder.ReadMeta("kaleid-sumner")!;
        var character = new RosterCharacter(Guid1, "Kaleid Sumner", "WARLOCK", "Troll", "Female", 20, 1790000000);
        var signature = EnhancementSignature.Compute(Guid1, meta.Epoch, EnhancementSignature.HashOf(Path.Combine(folder.CutoutsDir, "kaleid-sumner.tga")),
            character, EnhanceStyles.WowLike, Settings.DefaultEnhanceModel, EnhanceEfforts.Low);
        // An "unknown": launched, never finished - as after a crash.
        AttemptHistory.Load(folder.EnhancedDir, Guid1).Begin(new Attempt { Signature = signature, Started = T0 });
        using var again = Started(t, fake);
        // Closed - the row must not say "enhancing" about a run that is dead - and, a cancel
        // being nobody's fault, tried once more.
        Until(() => folder.Inventory(PortraitJudge.Unknown).SingleOrDefault()?.Enhanced is not null, "the picture, on the second try");
        Assert.Equal(1, fake.Calls);
        var attempts = AttemptHistory.Load(folder.EnhancedDir, Guid1).Attempts;
        Assert.Equal(["cancelled: the app did not live to finish it", Attempt.Written], attempts.Select(a => a.Outcome));
        Assert.All(attempts, a => Assert.NotNull(a.Ended));
        Assert.Equal(signature, attempts[1].Signature);
    }
}
