using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AltStableCompanion.Core;
using Xunit;

namespace AltStableCompanion.Core.Tests;

/// <summary>
/// The rankings fetch through the controller (#109), against a made-up Warcraft Logs: who is
/// looked up, what is asked, and what the AltStableLogs addon then says.
/// </summary>
public class WarcraftLogsFetchTests
{
    // Made-up characters. Found: on Warcraft Logs as 7001. Missing: not on it. Hard: a ruleset with no slug.
    private const string Found = "Player-6796-0000F001";
    private const string Missing = "Player-6796-0000F002";
    private const string Hard = "Player-6796-0000F003";

    private sealed class Wcl
    {
        public readonly Dictionary<(string Name, string Slug, string Region), long> People = new() { [("Aerin Testwood", "normal", "us")] = 7001 };
        public readonly Dictionary<long, string> Answers = new();
        public readonly List<JsonElement> Lookups = [];
        public readonly List<long> Asked = [];
        public HttpStatusCode RankingsCode = HttpStatusCode.OK;
        public string? LookupAnswer;                                            // instead of the People's
        public Action<string>? Before;                                          // "lookup <name>" or "rankings <id>", before answering: a test can hold it there

        public Wcl()
        {
            Answers[7001] = FakeRankings.Answer(7001, "Aerin Testwood", FakeRankings.Tables(
                ("z3001dps", FakeRankings.Zone(3001, FakeRankings.Boss(90001, "Boss One", 2)))));
            Answers[7002] = FakeRankings.Answer(7002, "Borrowed Person", FakeRankings.Tables(
                ("z3002hps", FakeRankings.Zone(3002, FakeRankings.Boss(90011, "Boss Eleven", 1)))));
        }

        public HttpResponseMessage Respond(HttpRequestMessage r)
        {
            if (FakeLogs.IsToken(r)) return FakeLogs.TokenOk();
            using var body = JsonDocument.Parse(FakeLogs.Body(r));
            var vars = body.RootElement.TryGetProperty("variables", out var v) ? v.Clone() : default;
            if (body.RootElement.GetProperty("query").GetString() == WarcraftLogsRankings.LookupQuery)
            {
                lock (Lookups) Lookups.Add(vars);
                Before?.Invoke("lookup " + vars.GetProperty("name").GetString());
                var key = (vars.GetProperty("name").GetString()!, vars.GetProperty("slug").GetString()!, vars.GetProperty("region").GetString()!);
                return FakeBattleNet.Json(LookupAnswer ?? FakeRankings.Lookup(People.TryGetValue(key, out var id) ? id : null, key.Item1));
            }
            var asked = vars.GetProperty("id").GetInt64();
            lock (Asked) Asked.Add(asked);
            Before?.Invoke("rankings " + asked);
            if (RankingsCode != HttpStatusCode.OK) return new HttpResponseMessage(RankingsCode);
            return FakeBattleNet.Json(Answers.TryGetValue(asked, out var a) ? a : """{"data":{"characterData":{"character":null},"worldData":{}}}""");
        }
    }

    private static string Data(TempInstall t) => ArmoryWorkerTests.Data(t);

    private static void Roster(TempInstall t, string portal = "US", string foundName = "Aerin Testwood")
    {
        static string Record(string guid, string name, string ruleset) =>
            $"[\"{guid}\"] = {{\n[\"name\"] = \"{name}\",\n[\"class\"] = \"PRIEST\",\n[\"level\"] = 60,\n[\"ruleset\"] = \"{ruleset}\",\n[\"lastUpdate\"] = 1800000000,\n}},\n";
        t.WriteStore("1#1", "AltStableDB = {\n" + Record(Found, foundName, "Normal") + Record(Missing, "Nobody Anywhere", "PvP")
            + Record(Hard, "Brave Soul", "Hardcore") + "}\nAltStablePortraits = nil\n");
        Directory.CreateDirectory(Path.Combine(t.Install.FlavorDir, "WTF"));
        File.WriteAllText(Path.Combine(t.Install.FlavorDir, "WTF", "Config.wtf"), $"SET portal \"{portal}\"\n");
        Directory.CreateDirectory(Path.Combine(t.Install.AddOnsDir, "AltStable"));
        File.WriteAllText(Path.Combine(t.Install.AddOnsDir, "AltStable", "AltStable.toc"), "## Interface: 16001\n");
    }

    private static Controller Started(TempInstall t, Wcl wcl, FakeCdn? cdn = null, bool saved = true, bool restart = false)
    {
        cdn ??= new FakeCdn { Respond = wcl.Respond };
        if (saved) WarcraftLogsClientStore.Save(Data(t), FakeLogs.Client);
        if (!restart) new Settings { Started = true, WowFlavorDir = t.Install.FlavorDir, Armory = false }.Save(Data(t));
        var c = new Controller(new StartupOptions(DataDir: Data(t)), () => throw new InvalidOperationException("detection was used"),
            logsHttp: () => cdn, clock: () => new DateTime(2027, 1, 5, 21, 30, 0, DateTimeKind.Local));
        c.LogsGameRunning = _ => false;
        c.LogsTick = Timeout.InfiniteTimeSpan;
        c.Start();
        return c;
    }

    private static Dictionary<object, object?> Written(TempInstall t)
    {
        var path = new LogsFolder(t.Install.AddOnsDir).DataPath;
        if (!File.Exists(path)) return [];                                      // no addon: nothing written for anyone
        var text = File.ReadAllText(path);
        return (Dictionary<object, object?>)((Dictionary<object, object?>)LuaTableScanner.ReadGlobal(text, "AltStableLogsData", out _)!)["chars"]!;
    }

    private static Dictionary<object, object?> Zone(Dictionary<object, object?> chars, string guid, long zone) =>
        (Dictionary<object, object?>)((Dictionary<object, object?>)((Dictionary<object, object?>)chars[guid]!)["zones"]!)[zone]!;

    [Fact]
    public async Task A_fetch_finds_each_alt_by_name_ruleset_and_region_and_writes_the_addon()
    {
        using var t = new TempInstall();
        Roster(t);
        var wcl = new Wcl();
        using var c = Started(t, wcl);
        Assert.Empty(wcl.Lookups);                                              // nothing sent at the start

        await c.FetchRankingsAsync();

        Assert.Equal(2, wcl.Lookups.Count);                                     // the Hardcore one has no slug: not looked up
        var aerin = wcl.Lookups.Single(l => l.GetProperty("name").GetString() == "Aerin Testwood");
        Assert.Equal(("normal", "us"), (aerin.GetProperty("slug").GetString(), aerin.GetProperty("region").GetString()));
        Assert.Contains(wcl.Lookups, l => l.GetProperty("slug").GetString() == "pvp");
        Assert.Equal([7001L], wcl.Asked);                                       // rankings for the one found only

        var folder = new LogsFolder(t.Install.AddOnsDir);
        Assert.Equal(LogsFolder.Toc("16001"), File.ReadAllText(folder.TocPath));
        var chars = Written(t);
        Assert.Equal([Found], chars.Keys.Cast<string>());
        Assert.Equal(7001.0, ((Dictionary<object, object?>)chars[Found]!)["wclID"]);
        Assert.False(((Dictionary<object, object?>)chars[Found]!).ContainsKey("borrowed"));
        var zone = Zone(chars, Found, 3001);
        Assert.Equal(("Raid 3001", "dps"), (zone["zone"], zone["auto"]));
        Assert.Equal(new DateTimeOffset(new DateTime(2027, 1, 5, 21, 30, 0, DateTimeKind.Local)).ToUnixTimeSeconds(),
            (long)(double)((Dictionary<object, object?>)zone["dps"]!)["fetched"]!);

        var state = c.Current.WarcraftLogsFetch;
        Assert.False(state.Running);
        Assert.False(state.Problem);
        Assert.Contains("1 found, 0 borrowed, 1 not on Warcraft Logs, 1 not looked up", state.Note);
        Assert.Contains(PassText.LogsAddonCreated, state.Note);
        Assert.Equal(PassText.LogsFound(1), c.Current.WarcraftLogsRows[Found]);
        Assert.False(c.Current.WarcraftLogsRows.ContainsKey(Missing));

        // Counts only: no character's name or id in the log or diagnostics.
        var log = File.ReadAllText(c.LogPath);
        Assert.Contains("warcraft logs: rankings fetched: 1 found", log);
        var diagnostics = File.ReadAllText(c.SaveDiagnostics(Path.Combine(t.Root, "out"), t.Root));
        foreach (var secret in new[] { "Aerin", "Nobody", "7001", "Boss One", FakeLogs.Secret })
        {
            Assert.DoesNotContain(secret, log);
            Assert.DoesNotContain(secret, diagnostics);
        }
    }

    [Fact]
    public async Task Nobody_found_makes_no_addon_and_an_alt_no_longer_found_loses_its_rankings()
    {
        using var t = new TempInstall();
        Roster(t);
        var wcl = new Wcl();
        var aerin = wcl.People[("Aerin Testwood", "normal", "us")];
        wcl.People.Clear();
        using var c = Started(t, wcl);
        await c.FetchRankingsAsync();
        Assert.False(Directory.Exists(Path.GetDirectoryName(new LogsFolder(t.Install.AddOnsDir).TocPath)));   // none made for nothing

        wcl.People[("Aerin Testwood", "normal", "us")] = aerin;
        Roster(t, foundName: "Aerin Testwood");
        await c.FetchRankingsAsync();
        Assert.True(Written(t).ContainsKey(Found));

        // Renamed: looked up again under the new name, and nobody has it.
        Roster(t, foundName: "Aerin Renamed");
        await c.FetchRankingsAsync();
        Assert.Contains(wcl.Lookups, l => l.GetProperty("name").GetString() == "Aerin Renamed");
        Assert.False(Written(t).ContainsKey(Found));
        Assert.False(c.LogsCacheForTest.Lookups.ContainsKey(Found));
    }

    [Fact]
    public async Task A_found_alt_is_not_looked_up_again_until_its_region_slug_or_name_changes()
    {
        using var t = new TempInstall();
        Roster(t);
        var wcl = new Wcl();
        using (var c = Started(t, wcl))
        {
            await c.FetchRankingsAsync();
            await c.FetchRankingsAsync();
            Assert.Equal(1, wcl.Lookups.Count(l => l.GetProperty("name").GetString() == "Aerin Testwood"));
            Assert.Equal([7001L, 7001L], wcl.Asked);
        }
        // Kept across a restart, in the cache.
        using (var c = Started(t, wcl, restart: true))
        {
            await c.FetchRankingsAsync();
            Assert.Equal(1, wcl.Lookups.Count(l => l.GetProperty("name").GetString() == "Aerin Testwood"));
        }
        // Another region: looked up there; it is somebody else on Warcraft Logs, and the rankings kept go.
        Roster(t, portal: "EU");
        wcl.People[("Aerin Testwood", "normal", "eu")] = 7003;
        wcl.Answers[7003] = FakeRankings.Answer(7003, "Aerin Testwood", failed: "z3001dps");
        using (var c = Started(t, wcl, restart: true))
        {
            await c.FetchRankingsAsync();
            Assert.Contains(wcl.Lookups, l => l.GetProperty("region").GetString() == "eu");
            Assert.Equal(7003L, wcl.Asked[^1]);
            Assert.False(Written(t).ContainsKey(Found));                        // 7001's zones were not 7003's: none kept
        }
    }

    [Fact]
    public async Task A_zone_that_cannot_be_loaded_keeps_its_last_good_copy_and_no_kills_removes_it()
    {
        using var t = new TempInstall();
        Roster(t);
        var wcl = new Wcl();
        using var c = Started(t, wcl);
        await c.FetchRankingsAsync();

        wcl.Answers[7001] = FakeRankings.Answer(7001, "Aerin Testwood", failed: "z3001dps");
        await c.FetchRankingsAsync();
        Assert.Equal(2.0, ((Dictionary<object, object?>)Zone(Written(t), Found, 3001)["dps"]!)["kills"]);

        wcl.Answers[7001] = FakeRankings.Answer(7001, "Aerin Testwood");
        await c.FetchRankingsAsync();
        Assert.False(Written(t).ContainsKey(Found));                            // answered with no kills: no table, no zone, no entry
        Assert.Equal(PassText.LogsFound(0), c.Current.WarcraftLogsRows[Found]);
    }

    [Fact]
    public async Task An_override_borrows_another_character_and_clearing_it_takes_its_rankings_out_at_once()
    {
        using var t = new TempInstall();
        Roster(t);
        var wcl = new Wcl();
        using var c = Started(t, wcl);
        await c.FetchRankingsAsync();

        Assert.Equal(PassText.LogsOverrideHelp, c.SetLogsOverride(Found, "not a character"));
        Assert.Null(c.SetLogsOverride(Found, "https://forever.warcraftlogs.com/character/id/7002"));
        Assert.False(Written(t).ContainsKey(Found));                            // the old character's rankings go at once
        Assert.Equal(PassText.LogsBorrowed("id 7002"), c.Current.WarcraftLogsRows[Found]);
        var sent = wcl.Asked.Count;

        await c.FetchRankingsAsync();
        Assert.Equal(7002L, wcl.Asked[sent]);
        var entry = (Dictionary<object, object?>)Written(t)[Found]!;
        Assert.Equal((7002.0, true), (entry["wclID"], entry["borrowed"]));
        Assert.Equal("hps", Zone(Written(t), Found, 3002)["auto"]);
        Assert.Equal(PassText.LogsBorrowed("Borrowed Person"), c.Current.WarcraftLogsRows[Found]);
        Assert.Contains("1 borrowed", c.Current.WarcraftLogsFetch.Note);

        var requests = wcl.Asked.Count + wcl.Lookups.Count;
        c.ClearLogsOverride(Found);
        Assert.False(Written(t).ContainsKey(Found));                            // clean-up: gone without a fetch
        Assert.False(c.LogsCacheForTest.Overrides.ContainsKey(Found));
        Assert.Equal(requests, wcl.Asked.Count + wcl.Lookups.Count);
        Assert.DoesNotContain("Borrowed Person", File.ReadAllText(WarcraftLogsCache.PathIn(Data(t))));
    }

    // Holds the fake's next request of that kind until released, and says when it got there.
    private sealed class Hold : IDisposable
    {
        public readonly ManualResetEventSlim Reached = new(), Release = new();
        public Hold(Wcl wcl, string kind)
        {
            var once = 0;
            wcl.Before = k =>
            {
                if (k != kind || Interlocked.Exchange(ref once, 1) == 1) return;
                Reached.Set();
                Release.Wait(TimeSpan.FromSeconds(20));
            };
        }
        public void Dispose() => Release.Set();
    }

    [Fact]
    public async Task An_override_cleared_while_its_rankings_are_asked_for_stays_cleared()
    {
        using var t = new TempInstall();
        Roster(t);
        var wcl = new Wcl();
        using var c = Started(t, wcl);
        Assert.Null(c.SetLogsOverride(Found, "7002"));
        using var hold = new Hold(wcl, "rankings 7002");
        var fetch = c.FetchRankingsAsync();
        Assert.True(hold.Reached.Wait(TimeSpan.FromSeconds(15)));
        Assert.Null(c.ClearLogsOverride(Found));
        hold.Release.Set();
        await fetch;

        Assert.False(c.LogsCacheForTest.Overrides.ContainsKey(Found));         // not made again from the answer
        Assert.False(c.LogsCacheForTest.Entries.TryGetValue(Found, out var e) && e.Borrowed);
        Assert.False(Written(t).TryGetValue(Found, out var w) && ((Dictionary<object, object?>)w!).ContainsKey("borrowed"));
    }

    [Fact]
    public async Task An_override_replaced_while_the_old_one_is_looked_up_does_not_take_its_id()
    {
        using var t = new TempInstall();
        Roster(t);
        var wcl = new Wcl();
        wcl.People[("Borrowed Person", "normal", "us")] = 7002;
        using var c = Started(t, wcl);
        Assert.Null(c.SetLogsOverride(Missing, "https://forever.warcraftlogs.com/character/us/normal/Borrowed%20Person"));
        using var hold = new Hold(wcl, "lookup Borrowed Person");
        var fetch = c.FetchRankingsAsync();
        Assert.True(hold.Reached.Wait(TimeSpan.FromSeconds(15)));
        Assert.Null(c.SetLogsOverride(Missing, "https://forever.warcraftlogs.com/character/us/normal/Another%20Person"));
        hold.Release.Set();
        await fetch;

        var over = c.LogsCacheForTest.Overrides[Missing];
        Assert.Equal("Another Person", over.Target.Name);
        Assert.Null(over.WclId);                                                // the old one's 7002 not attached
        Assert.DoesNotContain(7002L, wcl.Asked);
        Assert.False(c.LogsCacheForTest.Entries.ContainsKey(Missing));
    }

    [Fact]
    public async Task Another_character_found_drops_the_old_rankings_even_when_its_own_cannot_be_had()
    {
        using var t = new TempInstall();
        Roster(t);
        var wcl = new Wcl();
        using var c = Started(t, wcl);
        await c.FetchRankingsAsync();
        Assert.True(Written(t).ContainsKey(Found));

        Roster(t, portal: "EU");
        wcl.People[("Aerin Testwood", "normal", "eu")] = 7003;
        wcl.RankingsCode = HttpStatusCode.ServiceUnavailable;
        await c.FetchRankingsAsync();
        Assert.Equal(7003L, wcl.Asked[^1]);
        Assert.True(c.Current.WarcraftLogsFetch.Problem);
        Assert.False(Written(t).ContainsKey(Found));                            // 7001's are not 7003's
    }

    [Fact]
    public async Task A_character_that_fails_or_comes_in_another_shape_keeps_what_was_kept()
    {
        using var t = new TempInstall();
        Roster(t);
        var wcl = new Wcl();
        using var c = Started(t, wcl);
        await c.FetchRankingsAsync();

        foreach (var answer in new[]
        {
            """{"data":{"characterData":{"character":null},"worldData":{}},"errors":[{"message":"x","path":["characterData","character"]}]}""",
            """{"data":{"characterData":null,"worldData":{}},"errors":[{"message":"x","path":["characterData"]}]}""",
            """{"data":{"characterData":{"character":{"name":"Aerin Testwood"}},"worldData":{}}}""",
            """{"data":{"characterData":{"character":null},"worldData":{}},"errors":[{"message":"x","path":["characterData","character","canonicalID"]}]}""",
        })
        {
            wcl.Answers[7001] = answer;
            await c.FetchRankingsAsync();
            Assert.True(c.Current.WarcraftLogsFetch.Problem, answer);
            Assert.True(Written(t).ContainsKey(Found), answer);
        }

        // A lookup whose character failed is not a "no": the kept lookup and rankings stay.
        Roster(t, portal: "EU");
        foreach (var answer in new[]
        {
            """{"data":{"characterData":{"character":null}},"errors":[{"message":"x","path":["characterData","character"]}]}""",
            """{"data":{"characterData":null},"errors":[{"message":"x","path":["characterData"]}]}""",
            """{"data":{"characterData":{"character":{"name":"Aerin Testwood"}}}}""",
            """{"data":{"characterData":{"character":null}},"errors":[{"message":"x","path":["characterData","character","canonicalID"]}]}""",
        })
        {
            wcl.LookupAnswer = answer;
            await c.FetchRankingsAsync();
            Assert.True(c.Current.WarcraftLogsFetch.Problem, answer);
            Assert.True(c.LogsCacheForTest.Lookups.ContainsKey(Found), answer);
        }

        // Only a plain null removes them.
        wcl.LookupAnswer = null;
        await c.FetchRankingsAsync();
        Assert.False(c.LogsCacheForTest.Lookups.ContainsKey(Found));
        Assert.False(Written(t).ContainsKey(Found));
    }

    [Fact]
    public async Task A_write_that_fails_is_said_and_clear_can_be_pressed_again()
    {
        using var t = new TempInstall();
        Roster(t);
        var wcl = new Wcl();
        var c = Started(t, wcl);
        Assert.Null(c.SetLogsOverride(Found, "7002"));
        await c.FetchRankingsAsync();
        var data = new LogsFolder(t.Install.AddOnsDir).DataPath;

        using (new FileStream(data, FileMode.Open, FileAccess.Read, FileShare.Read))   // held: it cannot be replaced
            Assert.Equal(PassText.LogsAddonNotWritten, c.ClearLogsOverride(Found));
        Assert.True((bool)((Dictionary<object, object?>)Written(t)[Found]!)["borrowed"]!);   // the game still has them

        // The app restarted before the retry: Clear still writes the addon from the cache.
        c.Dispose();
        using var again = Started(t, wcl, restart: true);
        c = again;
        Assert.Null(c.ClearLogsOverride(Found));                                // pressed again: written now
        Assert.False(Written(t).ContainsKey(Found));

        using (new FileStream(data, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await c.FetchRankingsAsync();
            Assert.True(c.Current.WarcraftLogsFetch.Problem);
            Assert.Contains(PassText.LogsAddonNotWritten, c.Current.WarcraftLogsFetch.Note);
        }
        Assert.False(Written(t).ContainsKey(Found));

        var cache = WarcraftLogsCache.PathIn(Data(t));
        using (new FileStream(cache, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(PassText.LogsCacheNotSaved, c.SetLogsOverride(Found, "7002"));
        Assert.Null(c.SetLogsOverride(Found, "7002"));
    }

    [Fact]
    public async Task An_override_by_name_address_is_looked_up_in_its_own_region()
    {
        using var t = new TempInstall();
        Roster(t);
        var wcl = new Wcl();
        wcl.People[("Borrowed Person", "pvp", "eu")] = 7002;
        using var c = Started(t, wcl);
        Assert.Null(c.SetLogsOverride(Missing, "https://forever.warcraftlogs.com/character/eu/pvp/Borrowed%20Person"));
        await c.FetchRankingsAsync();
        Assert.Contains(wcl.Lookups, l => l.GetProperty("name").GetString() == "Borrowed Person" && l.GetProperty("region").GetString() == "eu");
        Assert.True((bool)((Dictionary<object, object?>)Written(t)[Missing]!)["borrowed"]!);
    }

    [Fact]
    public async Task A_spent_hour_stops_the_fetch_and_keeps_what_was_there()
    {
        using var t = new TempInstall();
        Roster(t);
        var wcl = new Wcl();
        using var c = Started(t, wcl);
        await c.FetchRankingsAsync();

        wcl.RankingsCode = HttpStatusCode.TooManyRequests;
        await c.FetchRankingsAsync();
        Assert.True(c.Current.WarcraftLogsFetch.Problem);
        Assert.Contains("points are spent", c.Current.WarcraftLogsFetch.Note);
        Assert.True(Written(t).ContainsKey(Found));

        wcl.RankingsCode = HttpStatusCode.Unauthorized;
        await c.FetchRankingsAsync();
        Assert.Equal(ApiClientState.Refused, c.Current.WarcraftLogsClient);
        Assert.True(Written(t).ContainsKey(Found));
    }

    [Fact]
    public async Task No_region_in_config_looks_nobody_up_but_an_override_still_works()
    {
        using var t = new TempInstall();
        Roster(t);
        File.WriteAllText(Path.Combine(t.Install.FlavorDir, "WTF", "Config.wtf"), "SET gxApi \"D3D11\"\n");
        var wcl = new Wcl();
        using var c = Started(t, wcl);
        Assert.Null(c.SetLogsOverride(Hard, "7002"));
        await c.FetchRankingsAsync();
        Assert.Empty(wcl.Lookups);
        Assert.Equal([7002L], wcl.Asked);
        Assert.Contains("region is not in Config.wtf", c.Current.WarcraftLogsFetch.Note);
    }

    [Fact]
    public async Task Nothing_is_sent_without_a_client_and_the_game_closing_fetches_once()
    {
        using var t = new TempInstall();
        Roster(t);
        var wcl = new Wcl();
        var cdn = new FakeCdn { Respond = wcl.Respond };
        using var c = Started(t, wcl, cdn, saved: false);
        await c.FetchRankingsAsync();
        c.LogsTickOnce();
        Assert.Equal(0, cdn.Count);
        Assert.Equal(new LogsFetchState(false, null, false), c.Current.WarcraftLogsFetch);   // no fetch ran at all
        Assert.DoesNotContain("rankings", File.ReadAllText(c.LogPath));

        Assert.Null(c.SetWarcraftLogsClient(FakeLogs.Client.Id, FakeLogs.Client.Secret));
        c.LogsTickOnce();                                                       // the game was never seen: nothing
        Assert.Equal(0, cdn.Count);
        var running = true;
        c.LogsGameRunning = _ => running;
        c.LogsTickOnce();
        Assert.Equal(0, cdn.Count);                                             // still playing
        running = false;
        c.LogsTickOnce();
        ArmoryWorkerTests.Until(() => wcl.Asked.Count == 1 && !c.Current.WarcraftLogsFetch.Running, "the fetch after the game closed");
        var sent = cdn.Count;
        c.LogsTickOnce();
        Thread.Sleep(200);
        Assert.Equal(sent, cdn.Count);                                          // once per closing
    }

    [Fact]
    public async Task A_hidden_alt_is_not_written_and_one_no_longer_in_the_roster_is_dropped()
    {
        using var t = new TempInstall();
        Roster(t);
        var wcl = new Wcl();
        using var c = Started(t, wcl);
        await c.FetchRankingsAsync();
        Assert.True(Written(t).ContainsKey(Found));

        // Hidden in AltStable: not asked for, and not written.
        var store = File.ReadAllText(Path.Combine(t.Install.AccountsDir, "1#1", "SavedVariables", SavedVariablesReader.FileName));
        t.WriteStore("1#1", store.Replace("AltStablePortraits = nil", $"AltStableConfig = {{\n[\"hiddenCharacters\"] = {{\n[\"{Found}\"] = true,\n}},\n}}\nAltStablePortraits = nil"));
        await c.FetchRankingsAsync();
        Assert.False(Written(t).ContainsKey(Found));
        Assert.Single(wcl.Asked);

        // No longer in the roster: dropped, lookup and all.
        t.WriteStore("1#1", "AltStableDB = {\n}\nAltStablePortraits = nil\n");
        await c.FetchRankingsAsync();
        Assert.Empty(Written(t));
        Assert.Empty(c.LogsCacheForTest.Lookups);
    }
}
