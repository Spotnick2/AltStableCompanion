using System.Text.Json.Nodes;

namespace AltStableCompanion.Core.Tests;

/// <summary>Two PCs' exports meeting in the sheet (#99): <see cref="RosterMerge"/>, pure.</summary>
public sealed class RosterMergeTests : IDisposable
{
    private const string X = "Player-1-0000000X", Y = "Player-1-0000000Y";
    private static readonly HashSet<string> NoneDrawn = new(StringComparer.Ordinal);
    private readonly string _dir = Directory.CreateTempSubdirectory("asc-merge-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    internal static Dictionary<object, object?> Char(string guid, params (string Key, object? Value)[] fields)
    {
        var c = fields.ToDictionary(f => (object)f.Key, f => f.Value is int i ? (double)i : f.Value);
        c["guid"] = guid;
        c.TryAdd("name", "Name" + guid[^1]);
        return c;
    }

    private static ExportRoster Local(params Dictionary<object, object?>[] chars) => Local([AccountConfig.None], chars);

    private static ExportRoster Local(AccountConfig[] accounts, params Dictionary<object, object?>[] chars) =>
        new([.. chars], [], Accounts: accounts);

    private static SheetData Sheet(IEnumerable<Dictionary<object, object?>>? chars = null,
        Dictionary<string, SheetDecision>? decisions = null, SheetHiddenList? hidden = null) =>
        new((chars ?? []).ToDictionary(c => (string)c["guid"]!, c => c, StringComparer.Ordinal),
            decisions ?? new Dictionary<string, SheetDecision>(StringComparer.Ordinal), hidden ?? SheetHiddenList.None);

    private static AccountConfig Config(long hiddenStamp = 0, string[]? hidden = null,
        (string Guid, long At)[]? forgotten = null, (string Guid, long At)[]? unforgotten = null) =>
        new((hidden ?? []).ToHashSet(StringComparer.Ordinal), hiddenStamp,
            (forgotten ?? []).ToDictionary(f => f.Guid, f => f.At, StringComparer.Ordinal),
            (unforgotten ?? []).ToDictionary(f => f.Guid, f => f.At, StringComparer.Ordinal));

    private static HashSet<string> Set(params string[] guids) => guids.ToHashSet(StringComparer.Ordinal);

    private static double? Level(MergedRoster m, string guid) =>
        m.Characters.SingleOrDefault(c => (string)c["guid"]! == guid)?["level"] as double?;

    // --- Records -------------------------------------------------------------------------

    [Fact]
    public void The_newer_copy_wins_from_either_side()
    {
        // The issue's case: the laptop levelled X, the desktop's copy is older.
        var m = RosterMerge.Merge(Local(Char(X, ("level", 50), ("lastUpdate", 100))),
            Sheet([Char(X, ("level", 60), ("lastUpdate", 200))]), NoneDrawn);
        Assert.Equal(60.0, Level(m, X));
        Assert.Equal(200.0, m.Data.Characters[X]["lastUpdate"]);

        m = RosterMerge.Merge(Local(Char(X, ("level", 61), ("lastUpdate", 300))),
            Sheet([Char(X, ("level", 60), ("lastUpdate", 200))]), NoneDrawn);
        Assert.Equal(61.0, Level(m, X));
        Assert.Equal(300.0, m.Data.Characters[X]["lastUpdate"]);
    }

    [Fact]
    public void On_an_equal_lastUpdate_the_sheet_copy_stays()
    {
        var m = RosterMerge.Merge(Local(Char(X, ("level", 50), ("lastUpdate", 200))),
            Sheet([Char(X, ("level", 60), ("lastUpdate", 200))]), NoneDrawn);

        Assert.Equal(60.0, Level(m, X));
    }

    [Fact]
    public void A_character_only_one_side_holds_is_kept()
    {
        var m = RosterMerge.Merge(Local(Char(X, ("level", 10))), Sheet([Char(Y, ("level", 20))]), NoneDrawn);

        Assert.Equal(10.0, Level(m, X));
        Assert.Equal(20.0, Level(m, Y));
        Assert.Equal(Set(X, Y), m.Data.Characters.Keys.ToHashSet());
    }

    [Fact]
    public void The_sheet_account_number_stays_and_this_PC_fills_a_missing_one()
    {
        // Each PC numbers its own account folders: taking this PC's would alternate 2, 1, 2, 1.
        var m = RosterMerge.Merge(Local(Char(X, ("accountNumber", 1), ("lastUpdate", 300))),
            Sheet([Char(X, ("accountNumber", 2), ("lastUpdate", 200))]), NoneDrawn);
        Assert.Equal(2.0, m.Characters.Single()["accountNumber"]);

        m = RosterMerge.Merge(Local(Char(X, ("accountNumber", 1), ("lastUpdate", 100))),
            Sheet([Char(X, ("lastUpdate", 200))]), NoneDrawn);
        Assert.Equal(1.0, m.Characters.Single()["accountNumber"]);

        m = RosterMerge.Merge(Local(Char(X, ("lastUpdate", 300))), Sheet([Char(X, ("lastUpdate", 200))]), NoneDrawn);
        Assert.False(m.Characters.Single().ContainsKey("accountNumber"));
    }

    [Fact]
    public void Drawn_by_the_armory_on_either_PC_is_drawn()
    {
        var m = RosterMerge.Merge(Local(Char(X, ("lastUpdate", 300)), Char(Y)),
            Sheet([Char(X, ("lastUpdate", 200), ("drawn", true))]), Set(Y));

        Assert.Equal(Set(X, Y), m.Drawn);
        Assert.Equal(true, m.Data.Characters[X]["drawn"]);
        Assert.Equal(true, m.Data.Characters[Y]["drawn"]);
    }

    [Fact]
    public void A_record_is_cut_to_the_fields_the_tabs_draw_and_draws_the_same()
    {
        var full = Char(X, ("name", "Karuzo"), ("level", 60), ("ilvl", 61.5), ("class", "MAGE"), ("faction", "Horde"),
            ("race", "Troll"), ("raceName", "Troll"), ("sexID", 1), ("money", 123456), ("lastUpdate", 1_700_000_000),
            ("restPercent", 40), ("xpMax", 1000), ("restedArea", true), ("bind", "Orgrimmar"), ("guild", "Stable"),
            ("realm", "Forever PvP"), ("ruleset", "PvP"), ("accountNumber", 2), ("prof_Tailoring", 300), ("profmax_Tailoring", 300),
            ("cooking", 150), ("cookingMax", 225), ("riding", 75), ("ridingMax", 150), ("rep_76", 8), ("rep_529", 6),
            ("gear_head", 66), ("gearid_head", 16914), ("gearname_head", "Netherwind Crown"), ("gearq_head", 4),
            ("gearench_head", "Arcanum of Focus"), ("gear_mainhand", 77), ("gearid_mainhand", 19356), ("gearq_mainhand", 4),
            ("secret", "not drawn"), ("portrait", new Dictionary<object, object?> { ["x"] = 1.0 }));

        var cut = RosterMerge.Cut(full, X);

        Assert.False(cut.ContainsKey("secret"));
        Assert.False(cut.ContainsKey("portrait"));
        var avatars = new AvatarSource(false, Set(X));
        string Requests(Dictionary<object, object?> c) => GoogleSheets.BuildWriteRequests(
            SheetExport.Build([c], 1_800_000_000, avatars),
            new Dictionary<string, long> { ["Characters"] = 1, ["Skills"] = 2, ["Reputations"] = 3, ["Gear"] = 4 }).ToJsonString();
        Assert.Equal(Requests(full), Requests(cut));
    }

    // --- Forgotten -----------------------------------------------------------------------

    [Fact]
    public void A_forget_drops_a_copy_not_played_since_and_one_played_since_comes_back()
    {
        foreach (var (updated, kept) in new[] { (90, false), (100, false), (101, true) })
        {
            // Forgotten on this PC; the other PC's copy is on the sheet.
            var m = RosterMerge.Merge(Local([Config(forgotten: [(X, 100)])]),
                Sheet([Char(X, ("lastUpdate", updated))]), NoneDrawn);
            Assert.Equal(kept, m.Data.Characters.ContainsKey(X));
            Assert.Equal(kept, m.Characters.Any());
            Assert.Equal(new SheetDecision(true, 100), m.Data.Decisions[X]);
        }
    }

    [Fact]
    public void The_sheet_forget_drops_this_PC_stale_copy()
    {
        var m = RosterMerge.Merge(Local(Char(X, ("lastUpdate", 90))),
            Sheet(decisions: new() { [X] = new SheetDecision(true, 100) }), NoneDrawn);

        Assert.Empty(m.Characters);
        Assert.Empty(m.Data.Characters);
    }

    [Fact]
    public void The_newer_of_forget_and_unforget_wins_and_a_forget_wins_a_tie()
    {
        var record = Char(X, ("lastUpdate", 50));
        // A newer unforget here lets it back.
        var m = RosterMerge.Merge(Local([Config(unforgotten: [(X, 200)])], record),
            Sheet(decisions: new() { [X] = new SheetDecision(true, 100) }), NoneDrawn);
        Assert.Single(m.Characters);
        Assert.Equal(new SheetDecision(false, 200), m.Data.Decisions[X]);

        // An older unforget does not.
        m = RosterMerge.Merge(Local([Config(unforgotten: [(X, 99)])], record),
            Sheet(decisions: new() { [X] = new SheetDecision(true, 100) }), NoneDrawn);
        Assert.Empty(m.Characters);

        // An equal stamp is a forget, from either side.
        m = RosterMerge.Merge(Local([Config(unforgotten: [(X, 100)])], record),
            Sheet(decisions: new() { [X] = new SheetDecision(true, 100) }), NoneDrawn);
        Assert.Empty(m.Characters);
        m = RosterMerge.Merge(Local([Config(forgotten: [(X, 100)])], record),
            Sheet(decisions: new() { [X] = new SheetDecision(false, 100) }), NoneDrawn);
        Assert.Empty(m.Characters);
        Assert.True(m.Data.Decisions[X].Forget);
    }

    [Fact]
    public void Decisions_are_never_capped()
    {
        var many = Enumerable.Range(0, 450).ToDictionary(i => $"Player-1-{i:X8}", i => new SheetDecision(true, 1000 + i), StringComparer.Ordinal);
        many[X] = new SheetDecision(true, 10);         // the oldest

        var m = RosterMerge.Merge(Local(Char(X, ("lastUpdate", 5))), Sheet(decisions: many), NoneDrawn);

        Assert.Equal(451, m.Data.Decisions.Count);
        Assert.Empty(m.Characters);
    }

    // --- Hidden --------------------------------------------------------------------------

    [Fact]
    public void The_highest_stamp_hidden_list_wins_whole_both_ways()
    {
        // The other PC hid X later: hidden here too, and its record leaves the Data tab.
        var m = RosterMerge.Merge(Local([Config(20)], Char(X), Char(Y)),
            Sheet([Char(X)], hidden: new SheetHiddenList(30, Set(X))), NoneDrawn);
        Assert.Equal([Y], m.Characters.Select(c => (string)c["guid"]!));
        Assert.False(m.Data.Characters.ContainsKey(X));
        Assert.Equal(new HashSet<string> { X }, m.Data.Hidden.Guids);
        Assert.Equal(30, m.Data.Hidden.Stamp);

        // This PC's list is newer: X shows again.
        m = RosterMerge.Merge(Local([Config(40)], Char(X), Char(Y)),
            Sheet(hidden: new SheetHiddenList(30, Set(X))), NoneDrawn);
        Assert.Equal(Set(X, Y), m.Characters.Select(c => (string)c["guid"]!).ToHashSet());
        Assert.Empty(m.Data.Hidden.Guids);
        Assert.Equal(40, m.Data.Hidden.Stamp);
    }

    [Fact]
    public void Lists_tied_at_the_highest_stamp_are_joined_and_no_others()
    {
        var m = RosterMerge.Merge(Local([Config(30, [X]), Config(10, [Y])], Char(X), Char(Y)),
            Sheet(hidden: new SheetHiddenList(30, Set("Player-1-0000000Z"))), NoneDrawn);

        Assert.Equal(Set(X, "Player-1-0000000Z"), m.Data.Hidden.Guids.ToHashSet());
        Assert.Equal([Y], m.Characters.Select(c => (string)c["guid"]!));
    }

    [Fact]
    public void A_stale_account_hide_does_not_take_a_newer_account_stamp()
    {
        // Account A still hides X at 10; account B changed a favourite at 30; the sheet showed X at 20.
        var m = RosterMerge.Merge(Local([Config(10, [X]), Config(30)], Char(X)),
            Sheet(hidden: new SheetHiddenList(20, Set())), NoneDrawn);

        Assert.Single(m.Characters);
        Assert.Equal(30, m.Data.Hidden.Stamp);
        Assert.Empty(m.Data.Hidden.Guids);
    }

    [Fact]
    public void An_unhide_on_the_sheet_shows_this_PC_newest_copy_of_a_character_it_hides()
    {
        // The desktop hides X (stamp 10) at level 60; the laptop unhid it at 20 and exported its level 50.
        var m = RosterMerge.Merge(Local([Config(10, [X])], Char(X, ("level", 60), ("lastUpdate", 300))),
            Sheet([Char(X, ("level", 50), ("lastUpdate", 200))], hidden: new SheetHiddenList(20, Set())), NoneDrawn);

        Assert.Equal(60.0, Level(m, X));
    }

    // --- Reading AltStableConfig ---------------------------------------------------------

    private string Store(string account, string text)
    {
        var path = Path.Combine(_dir, account, "SavedVariables", SavedVariablesReader.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void Load_keeps_hidden_characters_and_reads_each_account_config()
    {
        var a = Store("A", "AltStableDB = {\n" + SheetExportTests.Record(X, ("name", "Hidden")) + "}\n"
            + "AltStableConfig = {\n"
            + "[\"hiddenCharacters\"] = { [\"" + X + "\"] = true, },\n"
            + "[\"prefsStamps\"] = { [\"characters\"] = 1700000123, [\"appearance\"] = 5, },\n"
            + "[\"forgottenCharacters\"] = {\n"
            + "  [\"Player-1-000000F1\"] = { [\"at\"] = 900, [\"forgottenAt\"] = 500, [\"name\"] = \"Gone\", },\n"
            + "  [\"Player-1-000000F2\"] = { [\"at\"] = 700, },\n"
            + "  [\"Player-1-000000F3\"] = { [\"name\"] = \"No stamp\", },\n"
            + "},\n"
            + "[\"unforgottenCharacters\"] = { [\"Player-1-000000U1\"] = { [\"at\"] = 800, }, },\n"
            + "}\n");
        var b = Store("B", "AltStableDB = {\n}\nAltStableConfig = {\n[\"hiddenCharacters\"] = { [\"" + Y + "\"] = true, },\n}\n");
        var c = Store("C", SheetExportTests.Db());

        var roster = SheetExport.Load([a, b, c]);

        Assert.Equal(["Hidden"], roster.Characters.Select(x => x["name"]));
        Assert.Equal(3, roster.Configs.Count);
        var first = roster.Configs[0];
        Assert.Equal(Set(X), first.Hidden.ToHashSet());
        Assert.Equal(1700000123, first.HiddenStamp);
        Assert.Equal(new Dictionary<string, long> { ["Player-1-000000F1"] = 500, ["Player-1-000000F2"] = 700 }, first.Forgotten);
        Assert.Equal(new Dictionary<string, long> { ["Player-1-000000U1"] = 800 }, first.Unforgotten);
        // No stamp but a list: Config.lua's GroupStamp, the oldest choice. Untouched: nobody's.
        Assert.Equal(1, roster.Configs[1].HiddenStamp);
        Assert.Equal(0, roster.Configs[2].HiddenStamp);
    }
}
