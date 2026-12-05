using System.Text.Json.Nodes;

namespace AltStableCompanion.Core.Tests;

/// <summary>The hidden Data tab (#99): what it writes, and reading it back all or nothing.</summary>
public sealed class SheetDataTests
{
    private const string X = "Player-1-0000000X", Y = "Player-1-0000000Y";

    /// <summary>A Data tab as Google gives it back: the write's cells, read with UNFORMATTED_VALUE.</summary>
    internal static JsonArray Values(SheetData data) =>
        FakeGoogleService.Plain(GoogleSheets.BuildWriteRequests([data.ToTable()], new Dictionary<string, long> { [SheetData.Title] = 5 })
            .Select(r => r!["updateCells"]).OfType<JsonNode>().Single()["rows"]!.AsArray());

    private static SheetData Sample() => new(
        new Dictionary<string, Dictionary<object, object?>>(StringComparer.Ordinal)
        {
            [X] = RosterMerge.Cut(RosterMergeTests.Char(X, ("name", "Karuzo"), ("level", 60), ("ilvl", 61.25),
                ("lastUpdate", 1_700_000_123), ("restedArea", true), ("drawn", true), ("gearname_head", "Crown \"of\" Ash, \\ é")), X),
            [Y] = RosterMerge.Cut(RosterMergeTests.Char(Y, ("name", "Elegia"), ("lastUpdate", 5)), Y),
        },
        new Dictionary<string, SheetDecision>(StringComparer.Ordinal)
        {
            ["Player-1-000000F1"] = new(true, 500), ["Player-1-000000U1"] = new(false, 800),
        },
        new SheetHiddenList(1_700_000_200, new HashSet<string> { "Player-1-000000H1", "Player-1-000000H2" }));

    private static JsonArray Rows(params object?[][] rows) =>
        new([.. rows.Select(r => (JsonNode)new JsonArray([.. r.Select(v => v switch
        {
            null => null,
            string s => (JsonNode)s,
            int i => (double)i,
            double d => d,
            _ => throw new ArgumentException("a cell"),
        })]))]);

    private static object?[] Head => [SheetData.Header];
    private static object?[] HiddenRow => ["hidden", "", 0, "[]"];

    [Fact]
    public void What_is_written_reads_back_the_same()
    {
        var data = Sample();

        var back = SheetData.Parse(Values(data));

        Assert.Equal(data.Characters.Keys.Order(), back.Characters.Keys.Order());
        foreach (var (guid, c) in data.Characters)
            Assert.Equal(c.OrderBy(kv => (string)kv.Key).ToList(), back.Characters[guid].OrderBy(kv => (string)kv.Key).ToList());
        Assert.Equal(data.Decisions.OrderBy(kv => kv.Key), back.Decisions.OrderBy(kv => kv.Key));
        Assert.Equal(data.Hidden.Stamp, back.Hidden.Stamp);
        Assert.Equal(data.Hidden.Guids.Order(), back.Hidden.Guids.Order());
    }

    [Fact]
    public void An_empty_tab_is_a_first_run()
    {
        Assert.Same(SheetData.Empty, SheetData.Parse(null));
        Assert.Same(SheetData.Empty, SheetData.Parse([]));
        Assert.Same(SheetData.Empty, SheetData.Parse(Rows([], [""], [])));
    }

    [Fact]
    public void A_blank_row_between_rows_is_no_reason_to_stop()
    {
        var data = SheetData.Parse(Rows(Head, ["forget", X, 100], [], ["", ""], HiddenRow));

        Assert.True(data.Decisions[X].Forget);
    }

    [Theory]
    [InlineData("not the header")]
    [InlineData("a row the app does not write")]
    [InlineData("a char row without a GUID")]
    [InlineData("a char row that is not JSON")]
    [InlineData("a char row without a name")]
    [InlineData("a char row holding a table")]
    [InlineData("a char row without its time")]
    [InlineData("two rows for one character")]
    [InlineData("a forget without a stamp")]
    [InlineData("two decisions for one character")]
    [InlineData("no hidden list")]
    [InlineData("two hidden lists")]
    [InlineData("a hidden list that is not GUIDs")]
    [InlineData("an older format")]
    public void A_tab_that_does_not_read_whole_stops_the_export(string what)
    {
        object?[] Char(string guid = X, object? stamp = null, string json = "{\"name\":\"Karuzo\"}") => ["char", guid, stamp ?? 100, json];
        var rows = what switch
        {
            "not the header" => Rows(["Data"], HiddenRow),
            "a row the app does not write" => Rows(Head, ["note", "hello"], HiddenRow),
            "a char row without a GUID" => Rows(Head, Char(guid: ""), HiddenRow),
            "a char row that is not JSON" => Rows(Head, Char(json: "{name"), HiddenRow),
            "a char row without a name" => Rows(Head, Char(json: "{\"level\":60}"), HiddenRow),
            "a char row holding a table" => Rows(Head, Char(json: "{\"name\":\"Karuzo\",\"gear\":{\"head\":1}}"), HiddenRow),
            "a char row without its time" => Rows(Head, ["char", X, "", "{\"name\":\"Karuzo\"}"], HiddenRow),
            "two rows for one character" => Rows(Head, Char(), Char(), HiddenRow),
            "a forget without a stamp" => Rows(Head, ["forget", X, 0], HiddenRow),
            "two decisions for one character" => Rows(Head, ["forget", X, 100], ["unforget", X, 200], HiddenRow),
            "no hidden list" => Rows(Head, Char()),
            "two hidden lists" => Rows(Head, HiddenRow, HiddenRow),
            "a hidden list that is not GUIDs" => Rows(Head, ["hidden", "", 5, "[\"a b\"]"]),
            "an older format" => Rows(["altstable-data/0"], HiddenRow),
            _ => throw new ArgumentException(what),
        };

        var ex = Assert.Throws<SheetDataException>(() => SheetData.Parse(rows));
        Assert.False(ex.Newer);
        // The well-formed version of the same tab reads.
        SheetData.Parse(Rows(Head, Char(), HiddenRow));
    }

    [Fact]
    public void A_tab_from_a_newer_app_says_so()
    {
        var ex = Assert.Throws<SheetDataException>(() => SheetData.Parse(Rows(["altstable-data/2"], ["what", "ever"])));

        Assert.True(ex.Newer);
        Assert.StartsWith("Not exported: the spreadsheet was last written by a newer", SheetText.ExportFailed(ex));
    }

    [Fact]
    public void The_longest_record_fits_one_cell_with_room_to_spare()
    {
        // Every drawn field at its longest: a 64-character text (an item's name is at most about
        // 60), a 13-digit number.
        var longest = new Dictionary<object, object?>();
        foreach (var key in SheetExport.DrawnFields)
            longest[key] = key is "restedArea" or "drawn" ? true
                : key.StartsWith("gear_", StringComparison.Ordinal) || key.StartsWith("rep_", StringComparison.Ordinal)
                  || key.StartsWith("prof", StringComparison.Ordinal) || key is "level" or "money" or "lastUpdate" ? 1_700_000_000_123.0
                : new string('é', 64);

        var json = SheetData.RecordJson(longest);

        Assert.InRange(json.Length, 1, SheetData.CellLimit / 2);
    }

    [Fact]
    public void A_cell_over_Google_limit_fails_rather_than_being_cut()
    {
        var huge = RosterMerge.Cut(RosterMergeTests.Char(X, ("name", new string('a', SheetData.CellLimit))), X);
        var data = SheetData.Empty with { Characters = new Dictionary<string, Dictionary<object, object?>> { [X] = huge } };

        Assert.Throws<SheetDataException>(data.ToTable);
    }

    [Fact]
    public void The_Data_tab_is_written_hidden_and_its_columns_are_not_fitted()
    {
        var requests = GoogleSheets.BuildWriteRequests([.. SheetExport.Build([], 0), Sample().ToTable()],
            new Dictionary<string, long> { ["Characters"] = 1, ["Skills"] = 2, ["Reputations"] = 3, ["Gear"] = 4, [SheetData.Title] = 5 });

        var properties = requests.Select(r => r!["updateSheetProperties"]).OfType<JsonNode>().ToList();
        Assert.Equal([5L], properties.Where(p => (bool?)p["properties"]!["hidden"] == true).Select(p => (long)p["properties"]!["sheetId"]!));
        Assert.Equal(["gridProperties(rowCount,columnCount,frozenRowCount,frozenColumnCount,hideGridlines),hidden"],
            properties.Where(p => (long)p["properties"]!["sheetId"]! == 5).Select(p => (string)p["fields"]!));
        // The others leave a tab the player hid as it is.
        Assert.All(properties.Where(p => (long)p["properties"]!["sheetId"]! != 5),
            p => Assert.DoesNotContain("hidden", (string)p["fields"]!, StringComparison.Ordinal));
        Assert.DoesNotContain(requests, r => (long?)r!["autoResizeDimensions"]?["dimensions"]?["sheetId"] == 5);
    }
}
