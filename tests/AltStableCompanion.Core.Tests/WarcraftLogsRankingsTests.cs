using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AltStableCompanion.Core;
using Xunit;

namespace AltStableCompanion.Core.Tests;

/// <summary>
/// Warcraft Logs answers for the rankings step, made up: character ids 7001-7099, encounter ids
/// 90001-90099, names nobody has. The shapes are the ones measured on 2026-12-10 (#109).
/// </summary>
internal static class FakeRankings
{
    /// <summary>A boss in a zoneRankings answer: its kills, and the percent when it has some.</summary>
    public static JsonObject Boss(long id, string name, int kills, double? percent = null, object? rank = null) => new()
    {
        ["encounter"] = new JsonObject { ["id"] = id, ["name"] = name },
        ["rankPercent"] = kills > 0 ? percent ?? 80.5 : null,
        ["medianPercent"] = kills > 0 ? (percent ?? 80.5) - 10 : null,
        ["lockedIn"] = true,
        ["totalKills"] = kills,
        ["fastestKill"] = kills > 0 ? 120000 : 0,
        ["bestAmount"] = kills > 0 ? 1000.25 : 0,
        ["spec"] = kills > 0 ? "Shadow" : null,
        ["allStars"] = kills > 0 ? new JsonObject { ["points"] = 50.5, ["possiblePoints"] = 120, ["rank"] = JsonValue.Create(rank ?? 12) } : null,
    };

    /// <summary>A zoneRankings answer with these bosses.</summary>
    public static JsonObject Zone(long zone, params JsonObject[] bosses)
    {
        var kills = bosses.Sum(b => b["totalKills"] is JsonValue v && v.TryGetValue<int>(out var k) ? k : 0);
        return new JsonObject
        {
            ["bestPerformanceAverage"] = kills > 0 ? 75.5 : null,
            ["medianPerformanceAverage"] = kills > 0 ? 65.25 : null,
            ["difficulty"] = 3,
            ["metric"] = "dps",
            ["partition"] = -1,
            ["zone"] = zone,
            ["size"] = 10,
            ["allStars"] = kills > 0 ? new JsonArray(new JsonObject { ["spec"] = "Shadow", ["points"] = 40.5, ["rank"] = 30 },
                new JsonObject { ["spec"] = "Discipline", ["points"] = 90.5, ["rank"] = "-" }) : new JsonArray(),
            ["rankings"] = new JsonArray([.. bosses]),
        };
    }

    /// <summary>
    /// A rankings answer for a character: each alias given, every other one with no kills, the
    /// zones' names, and <paramref name="failed"/> aliases as GraphQL field errors (null, with an error).
    /// </summary>
    public static string Answer(long id, string name, IReadOnlyDictionary<string, JsonObject>? tables = null, long? canonical = null,
        params string[] failed)
    {
        var character = new JsonObject { ["id"] = id, ["canonicalID"] = canonical ?? id, ["name"] = name };
        foreach (var z in WarcraftLogsRankings.LiveZones)
            foreach (var r in WarcraftLogsRankings.Roles)
            {
                var alias = $"z{z}{r.Key}";
                character[alias] = failed.Contains(alias) ? null
                    : tables?.TryGetValue(alias, out var t) == true ? t.DeepClone()
                    : Zone(z, Boss(90001, "Boss One", 0));
            }
        var world = new JsonObject();
        foreach (var z in WarcraftLogsRankings.LiveZones) world[$"n{z}"] = new JsonObject { ["name"] = $"Raid {z}" };
        var root = new JsonObject { ["data"] = new JsonObject { ["characterData"] = new JsonObject { ["character"] = character }, ["worldData"] = world } };
        if (failed.Length > 0)
        {
            root["errors"] = new JsonArray([.. failed.Select(a => (JsonNode)new JsonObject
            {
                ["message"] = "Unable to load rankings data for this zone.",
                ["path"] = new JsonArray("characterData", "character", a),
            })]);
        }
        return root.ToJsonString();
    }

    /// <summary>The lookup's answer: a character, or null for none.</summary>
    public static string Lookup(long? id, string? name = null) =>
        id is { } i
            ? new JsonObject { ["data"] = new JsonObject { ["characterData"] = new JsonObject { ["character"] = new JsonObject { ["id"] = i, ["canonicalID"] = i, ["name"] = name } } } }.ToJsonString()
            : """{"data":{"characterData":{"character":null}}}""";

    public static JsonElement Data(string answer) => JsonDocument.Parse(answer).RootElement.GetProperty("data").Clone();

    public static IReadOnlyDictionary<string, JsonObject> Tables(params (string Alias, JsonObject Table)[] tables) =>
        tables.ToDictionary(t => t.Alias, t => t.Table);
}

public class WarcraftLogsRankingsTests
{
    [Fact]
    public void A_ruleset_is_warcraft_logs_server_slug_and_one_without_is_not_looked_up()
    {
        Assert.Equal("normal", WarcraftLogsRankings.Slug("Normal"));
        Assert.Equal("pvp", WarcraftLogsRankings.Slug("PvP"));
        Assert.Equal("roleplay", WarcraftLogsRankings.Slug("RP"));
        Assert.Equal("roleplay-pvp", WarcraftLogsRankings.Slug("RPPvP"));
        Assert.Null(WarcraftLogsRankings.Slug("Hardcore"));
        Assert.Null(WarcraftLogsRankings.Slug(null));
    }

    [Fact]
    public void An_override_is_an_id_an_id_address_or_a_name_address()
    {
        Assert.Equal(new LogsTarget(7001), WarcraftLogsRankings.ParseOverride(" 7001 "));
        Assert.Equal(new LogsTarget(7002), WarcraftLogsRankings.ParseOverride("https://forever.warcraftlogs.com/character/id/7002?zone=3001#x"));
        Assert.Equal(new LogsTarget(null, "Aerin Testwood", "normal", "us"),
            WarcraftLogsRankings.ParseOverride("https://forever.warcraftlogs.com/character/US/Normal/Aerin%20Testwood"));
        Assert.Null(WarcraftLogsRankings.ParseOverride("forever.warcraftlogs.com/reports/abc"));
        Assert.Null(WarcraftLogsRankings.ParseOverride("0"));
        Assert.Null(WarcraftLogsRankings.ParseOverride("seven"));
    }

    [Fact]
    public void The_rankings_query_asks_three_roles_in_each_live_zone_by_id()
    {
        var q = WarcraftLogsRankings.RankingsQuery();
        Assert.Equal([3001L, 3002L, 3003L], WarcraftLogsRankings.LiveZones);
        Assert.Contains("character(id: $id)", q);
        Assert.Contains("z3001dps: zoneRankings(zoneID: 3001, metric: dps, role: DPS)", q);
        Assert.Contains("z3002hps: zoneRankings(zoneID: 3002, metric: hps, role: Healer)", q);
        Assert.Contains("z3003tank: zoneRankings(zoneID: 3003, metric: dps, role: Tank)", q);
        Assert.Contains("n3002: zone(id: 3002) { name }", q);
        Assert.Equal(9, q.Split("zoneRankings").Length - 1);
        Assert.DoesNotContain("3004", q);
    }

    [Fact]
    public void A_table_reads_its_bosses_and_a_role_not_played_or_a_failed_field_is_told_apart()
    {
        var answer = FakeRankings.Answer(7001, "Aerin Testwood", FakeRankings.Tables(
            ("z3001dps", FakeRankings.Zone(3001, FakeRankings.Boss(90001, "Boss One", 2, 80.5, rank: "-"), FakeRankings.Boss(90002, "Boss Two", 0)))),
            failed: "z3001tank");
        var data = FakeRankings.Data(answer);
        var fields = new HashSet<string> { "characterData.character.z3001tank" };

        var dps = WarcraftLogsRankings.Table(data, 3001, "dps", 1800000000, fields);
        Assert.True(dps.Answered);
        Assert.Equal((3, 10, -1), (dps.Difficulty, dps.Size, dps.Partition));
        var t = dps.Table!;
        Assert.Equal((1800000000L, 2, 75.5, 65.25), (t.Fetched, t.Kills, t.BestAvg, t.MedianAvg));
        Assert.Equal(new LogsAllStars(90.5, null), t.AllStars);                 // the most points; its rank is "-"
        Assert.Equal(new LogsBoss(90001, "Boss One", 2, 80.5, 70.5, 1000.25, 120000, "Shadow", new LogsAllStars(50.5, null)), t.Bosses[0]);
        Assert.Equal(new LogsBoss(90002, "Boss Two", 0), t.Bosses[1]);

        var hps = WarcraftLogsRankings.Table(data, 3001, "hps", 1800000000, fields);
        Assert.True(hps.Answered);
        Assert.Null(hps.Table);                                                 // a role not played: no table
        Assert.False(WarcraftLogsRankings.Table(data, 3001, "tank", 1800000000, fields).Answered);
        Assert.False(WarcraftLogsRankings.Table(data, 3001, "dps", 1800000000, new HashSet<string> { "characterData.character.z3001dps" }).Answered);
        Assert.False(WarcraftLogsRankings.Table(FakeRankings.Data(FakeRankings.Lookup(7001)), 3001, "dps", 1, null).Answered);
        Assert.Equal("Raid 3002", WarcraftLogsRankings.ZoneName(data, 3002));
        Assert.Equal((7001L, (long?)7001, "Aerin Testwood"), WarcraftLogsRankings.CharacterOf(data));
    }

    [Fact]
    public void A_table_whose_rows_cannot_say_their_kills_is_not_answered()
    {
        static LogsTableAnswer Of(JsonObject zone, IReadOnlySet<string>? fields = null) =>
            WarcraftLogsRankings.Table(FakeRankings.Data(FakeRankings.Answer(7001, "Aerin Testwood", FakeRankings.Tables(("z3001dps", zone)))), 3001, "dps", 1, fields);

        Assert.True(Of(FakeRankings.Zone(3001, FakeRankings.Boss(90001, "Boss One", 0))).Answered);   // measured: every boss with 0

        var noKills = FakeRankings.Boss(90001, "Boss One", 0);
        noKills.Remove("totalKills");
        Assert.False(Of(FakeRankings.Zone(3001, FakeRankings.Boss(90002, "Boss Two", 0), noKills)).Answered);
        var textKills = FakeRankings.Boss(90001, "Boss One", 0);
        textKills["totalKills"] = "0";
        Assert.False(Of(FakeRankings.Zone(3001, textKills)).Answered);
        var noEncounter = FakeRankings.Boss(90001, "Boss One", 0);
        noEncounter["encounter"] = new JsonObject { ["encounterID"] = 90001 };
        Assert.False(Of(FakeRankings.Zone(3001, FakeRankings.Boss(90002, "Boss Two", 0), noEncounter)).Answered);
        Assert.False(Of(FakeRankings.Zone(3001)).Answered);                     // no rows at all

        // An error under the table, not on it: the table still failed.
        Assert.False(Of(FakeRankings.Zone(3001, FakeRankings.Boss(90001, "Boss One", 0)),
            new HashSet<string> { "characterData.character.z3001dps.rankings.0.encounter" }).Answered);
        Assert.True(Of(FakeRankings.Zone(3001, FakeRankings.Boss(90001, "Boss One", 0)),
            new HashSet<string> { "characterData.character.z3001dpsx" }).Answered);
    }

    [Fact]
    public void Only_a_plain_null_character_is_no_character()
    {
        var none = FakeRankings.Data(FakeRankings.Lookup(null));
        Assert.True(WarcraftLogsRankings.NoCharacter(none, null));
        Assert.True(WarcraftLogsRankings.NoCharacter(none, new HashSet<string> { "worldData.n3001" }));
        Assert.False(WarcraftLogsRankings.NoCharacter(FakeRankings.Data(FakeRankings.Lookup(7001)), null));
        Assert.False(WarcraftLogsRankings.NoCharacter(FakeRankings.Data("""{"data":{"characterData":null}}"""), null));
        Assert.False(WarcraftLogsRankings.NoCharacter(FakeRankings.Data("""{"data":{"characterData":{"character":"7001"}}}"""), null));
        // A null that comes with an error on it, above it or under it is no "no".
        Assert.False(WarcraftLogsRankings.NoCharacter(none, new HashSet<string> { "characterData" }));
        Assert.False(WarcraftLogsRankings.NoCharacter(none, new HashSet<string> { "characterData.character" }));
        Assert.False(WarcraftLogsRankings.NoCharacter(none, new HashSet<string> { "characterData.character.canonicalID" }));
    }

    private static LogsTable T(int kills) => new(1, kills, [new LogsBoss(90001, "Boss One", kills)]);

    private static readonly IReadOnlyDictionary<long, string?> Names = new Dictionary<long, string?> { [3001] = "Raid 3001" };

    [Fact]
    public void Merging_keeps_a_table_not_answered_drops_one_answered_without_kills_and_a_zone_with_none_left()
    {
        var previous = new LogsEntry(7001, null, false, new Dictionary<long, LogsZone>
        {
            [3001] = new(3001, "Old name", 3, 10, -1, Dps: T(2), Hps: T(1)),
            [3002] = new(3002, Dps: T(4)),
        });
        var answers = new Dictionary<(long, string), LogsTableAnswer>
        {
            [(3001, "dps")] = new(true, T(5), 3, 20, -1),
            [(3001, "tank")] = new(true, null),
            [(3002, "dps")] = new(true, null),
        };
        var entry = WarcraftLogsRankings.Merge(previous, 7001, 7001, false, Names, answers);

        Assert.Null(entry.CanonicalId);                                         // the same as the id: not written
        var z = entry.Zones[3001];
        Assert.Equal(5, z.Dps!.Kills);
        Assert.Equal(1, z.Hps!.Kills);                                          // not answered: kept
        Assert.Null(z.Tank);
        Assert.Equal(("Raid 3001", 20), (z.Name, z.Size));
        Assert.Equal("dps", z.Auto);
        Assert.False(entry.Zones.ContainsKey(3002));                            // answered with no kills: gone, and the zone with it
        Assert.False(entry.Zones.ContainsKey(3003));

        Assert.Equal(7009, WarcraftLogsRankings.Merge(previous, 7001, 7009, true, Names, answers).CanonicalId);
    }

    [Fact]
    public void Another_warcraft_logs_character_drops_every_kept_zone()
    {
        var previous = new LogsEntry(7001, null, false, new Dictionary<long, LogsZone> { [3001] = new(3001, Dps: T(2)) });
        var entry = WarcraftLogsRankings.Merge(previous, 7002, null, true, Names, new Dictionary<(long, string), LogsTableAnswer>());
        Assert.Empty(entry.Zones);
        Assert.True(entry.Borrowed);
    }

    [Fact]
    public void Automatic_is_the_table_with_most_kills_and_none_on_a_tie()
    {
        Assert.Equal("hps", new LogsZone(3001, Dps: T(1), Hps: T(3), Tank: T(2)).Auto);
        Assert.Null(new LogsZone(3001, Dps: T(2), Hps: T(2)).Auto);
        Assert.Equal("tank", new LogsZone(3001, Tank: T(1)).Auto);
        Assert.Null(new LogsZone(3001).Auto);
    }

    [Fact]
    public async Task A_query_sends_its_variables_beside_it_and_an_answer_with_field_errors_stands()
    {
        string? body = null;
        var errorsWithoutPath = false;
        var cdn = new FakeCdn
        {
            Respond = r =>
            {
                if (FakeLogs.IsToken(r)) return FakeLogs.TokenOk();
                body = FakeLogs.Body(r);
                return FakeBattleNet.Json(errorsWithoutPath
                    ? """{"data":{"characterData":null},"errors":[{"message":"Syntax"}]}"""
                    : FakeRankings.Answer(7001, "Aerin Testwood", failed: "z3002dps"));
            },
        };
        var api = new WarcraftLogsApi(() => cdn, "1.6.0", () => DateTimeOffset.UtcNow);
        var answer = await api.QueryAsync(FakeLogs.Client, WarcraftLogsRankings.LookupQuery, () => true, default,
            new Dictionary<string, object?> { ["name"] = "Aerin \"Testwood\"", ["slug"] = "normal", ["region"] = "us" });

        Assert.Equal(WarcraftLogsStatus.Ok, answer.Status);
        Assert.Equal(new HashSet<string> { "characterData.character.z3002dps" }, answer.FieldErrors);
        using var sent = JsonDocument.Parse(body!);
        Assert.Equal(WarcraftLogsRankings.LookupQuery, sent.RootElement.GetProperty("query").GetString());
        Assert.Equal("Aerin \"Testwood\"", sent.RootElement.GetProperty("variables").GetProperty("name").GetString());
        Assert.Equal("us", sent.RootElement.GetProperty("variables").GetProperty("region").GetString());

        // An error that names no field is the query's: a failure, as before.
        errorsWithoutPath = true;
        Assert.Equal(WarcraftLogsStatus.Failed, (await api.QueryAsync(FakeLogs.Client, "{a}", () => true, default)).Status);
    }
}

public class LogsFolderTests
{
    private const string Guid1 = "Player-6796-0000A001";

    // Names that are hard to write: a quote, a backslash, a long bracket's end and a newline.
    private const string HardName = "Boss \"Quoted\" \\ back ]] end\nline";

    private static LogsEntry Entry(string bossName = "Boss One") => new(7001, 7005, true, new Dictionary<long, LogsZone>
    {
        [3001] = new(3001, "Raid's \"One\"", 3, 40, -1,
            Dps: new LogsTable(1800000000, 3, [new LogsBoss(90001, bossName, 3, 71.6264, 61.5, 500.37219501404, 619299, "Shadow", new LogsAllStars(84.01, 166)),
                new LogsBoss(90002, "Boss Two", 0)], 71.6264, 70.1, new LogsAllStars(84.0143, null)),
            Hps: new LogsTable(1800000000, 1, [new LogsBoss(90001, bossName, 1)])),
    });

    [Fact]
    public void The_file_reads_back_as_the_contract_has_it()
    {
        var text = LogsFolder.Render(new Dictionary<string, LogsEntry> { [Guid1] = Entry(HardName), ["bad key]] = 1"] = Entry() },
            DateTimeOffset.FromUnixTimeSeconds(1800000100));
        Assert.DoesNotContain("bad key", text);                                 // not a GUID: left out

        var data = (Dictionary<object, object?>)LuaTableScanner.ReadGlobal(text, "AltStableLogsData", out _)!;
        Assert.Equal(1.0, data["version"]);
        Assert.Equal(1800000100.0, data["written"]);
        var c = (Dictionary<object, object?>)((Dictionary<object, object?>)data["chars"]!)[Guid1]!;
        Assert.Equal((7001.0, 7005.0, true), (c["wclID"], c["canonicalID"], c["borrowed"]));
        var zone = (Dictionary<object, object?>)((Dictionary<object, object?>)c["zones"]!)[3001L]!;
        Assert.Equal(("Raid's \"One\"", 3.0, 40.0, -1.0, "dps"), (zone["zone"], zone["difficulty"], zone["size"], zone["partition"], zone["auto"]));
        var dps = (Dictionary<object, object?>)zone["dps"]!;
        Assert.Equal((1800000000.0, 71.6264, 70.1, 3.0), (dps["fetched"], dps["bestAvg"], dps["medianAvg"], dps["kills"]));
        var stars = (Dictionary<object, object?>)dps["allStars"]!;
        Assert.Equal(84.0143, stars["points"]);
        Assert.False(stars.ContainsKey("rank"));
        var boss = (Dictionary<object, object?>)((Dictionary<object, object?>)dps["bosses"]!)[1L]!;
        Assert.Equal("Boss \"Quoted\" \\ back ]] endline", boss["name"]);    // the newline dropped
        Assert.Equal((71.6264, 61.5, 500.37219501404, 3.0, 619299.0, "Shadow"),
            (boss["best"], boss["median"], boss["amount"], boss["kills"], boss["fastest"], boss["spec"]));
        Assert.Equal(166.0, ((Dictionary<object, object?>)boss["allStars"]!)["rank"]);
        var none = (Dictionary<object, object?>)((Dictionary<object, object?>)dps["bosses"]!)[2L]!;
        Assert.False(none.ContainsKey("best"));
        Assert.False(none.ContainsKey("amount"));
        Assert.Equal(0.0, none["kills"]);
        Assert.False(zone.ContainsKey("tank"));
    }

    [Fact]
    public void Lua_itself_loads_the_hard_names()
    {
        var lua = new[] { @"C:\Program Files (x86)\Lua\5.1\lua.exe" }.FirstOrDefault(File.Exists)
            ?? Environment.GetEnvironmentVariable("PATH")!.Split(Path.PathSeparator).Select(d => Path.Combine(d, "lua.exe")).FirstOrDefault(File.Exists);
        if (lua is null) return;                                                // no Lua on this machine (CI): the reader above covers the shape
        using var t = new TempInstall();
        var file = Path.Combine(t.Root, "LogsData.lua");
        File.WriteAllText(file, LogsFolder.Render(new Dictionary<string, LogsEntry> { [Guid1] = Entry(HardName) }, DateTimeOffset.FromUnixTimeSeconds(1)));
        var script = Path.Combine(t.Root, "load.lua");
        File.WriteAllText(script, "dofile(arg[1]) local z = AltStableLogsData.chars[\"" + Guid1 + "\"].zones[3001] "
            + "io.write(z.dps.bosses[1].name, \"|\", z.zone, \"|\", z.auto, \"|\", tostring(z.dps.bosses[1].amount))");
        var p = Process.Start(new ProcessStartInfo(lua, [script, file]) { RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8, UseShellExecute = false })!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(10000);
        Assert.Equal(0, p.ExitCode);
        Assert.Equal("Boss \"Quoted\" \\ back ]] endline|Raid's \"One\"|dps|500.37219501404", output);
    }

    [Fact]
    public void The_toc_follows_altstables_interface_and_the_file_is_written_only_when_it_changed()
    {
        using var t = new TempInstall();
        var folder = new LogsFolder(t.Install.AddOnsDir);
        Assert.Equal("16001", folder.Interface());                              // no AltStable TOC
        Directory.CreateDirectory(Path.Combine(t.Install.AddOnsDir, "AltStable"));
        var altStableToc = Path.Combine(t.Install.AddOnsDir, "AltStable", "AltStable.toc");
        File.WriteAllText(altStableToc, "## Title: AltStable\n## Interface: 16002\n");

        Assert.True(folder.EnsureToc());                                        // a new addon
        Assert.Equal(LogsFolder.Toc("16002"), File.ReadAllText(folder.TocPath));
        Assert.Contains("## Dependencies: AltStable\r\n", File.ReadAllText(folder.TocPath));
        Assert.EndsWith("\r\nLogsData.lua\r\n", File.ReadAllText(folder.TocPath));
        Assert.False(folder.EnsureToc());
        File.WriteAllText(altStableToc, "## Interface: 16003\n");
        folder.EnsureToc();
        Assert.Contains("## Interface: 16003", File.ReadAllText(folder.TocPath));
        File.WriteAllText(altStableToc, "## Interface: 16003; os.exit()\n");
        Assert.Equal("16001", folder.Interface());                              // not a version: not written into the TOC

        var entries = new Dictionary<string, LogsEntry> { [Guid1] = Entry() };
        Assert.True(folder.Write(entries, DateTimeOffset.FromUnixTimeSeconds(100)));
        Assert.False(folder.Write(entries, DateTimeOffset.FromUnixTimeSeconds(200)));   // only "written" differs
        Assert.Contains("written = 100,", File.ReadAllText(folder.DataPath));
        var bytes = File.ReadAllBytes(folder.DataPath);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);   // no BOM
        Assert.True(folder.Write(new Dictionary<string, LogsEntry> { [Guid1] = Entry() with { Borrowed = false } }, DateTimeOffset.FromUnixTimeSeconds(300)));
    }
}
