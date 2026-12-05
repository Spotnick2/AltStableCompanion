namespace AltStableCompanion.Core;

/// <summary>
/// What a merge comes to: the characters the tabs draw, in the roster's order; the GUIDs the armory
/// has drawn, as any PC saw it; and the Data tab to write back.
/// </summary>
public sealed record MergedRoster(IReadOnlyList<Dictionary<object, object?>> Characters, IReadOnlySet<string> Drawn, SheetData Data);

/// <summary>
/// This PC's saved files and the sheet's Data tab, made one (#99): two PCs each running the app
/// meet in the sheet, so the one that played less recently no longer writes its older copies over
/// the other's. Pure. The rules, as agreed with Codex on #99:
/// <list type="number">
/// <item><b>Forgotten:</b> per character, the newer of forget and unforget wins, a forget on an
///   equal stamp, across every account's config and the sheet (AltStable's <c>==FORGOT1==</c>).
///   A forget drops a record not played since - <c>lastUpdate</c> at most its stamp - and a
///   character played since comes back (AltStable's CameBackSince).</item>
/// <item><b>Hidden:</b> one whole list, the owner's rule: each account's list and the sheet's, each
///   with its stamp; the highest stamp wins, and only the lists tied at it are joined. The app
///   cannot see AltStable's in-game sync, so a later change to a PC's character settings
///   (hidden, favourites, "show hidden") replaces the whole list - also on a PC that never saw a
///   hide. A per-character rule was tried and rejected: the saved files date the group, not each
///   character, so it lost hides or made up shows.</item>
/// <item><b>Records:</b> per GUID, the newer <c>lastUpdate</c>; on a tie the sheet's copy stays, so
///   both PCs agree and nothing changes at every export. Its account number stays the sheet's when
///   it has one - each PC numbers its own account folders, and the two would take turns - and
///   this PC's fills it when it has none. Drawn by the armory: on either side.</item>
/// <item>The tabs and the Data tab both get what is left, without the hidden characters: a hidden
///   character's data never goes to the sheet, and leaves it once hidden.</item>
/// </list>
/// Each record is cut to <see cref="SheetExport.DrawnFields"/>, so a tab draws a character the same
/// whichever PC's copy it is.
/// </summary>
public static class RosterMerge
{
    public static MergedRoster Merge(ExportRoster local, SheetData sheet, IReadOnlySet<string> drawnHere)
    {
        // 1. Forget and unforget decisions.
        var decisions = new Dictionary<string, SheetDecision>(sheet.Decisions, StringComparer.Ordinal);
        void Decide(string guid, SheetDecision d)
        {
            if (d.Beats(decisions.GetValueOrDefault(guid))) decisions[guid] = d;
        }
        foreach (var account in local.Configs)
        {
            foreach (var (guid, at) in account.Forgotten) Decide(guid, new SheetDecision(true, at));
            foreach (var (guid, at) in account.Unforgotten) Decide(guid, new SheetDecision(false, at));
        }

        // 2. The hidden list: the highest stamp, the lists tied at it joined.
        var lists = local.Configs.Select(a => new SheetHiddenList(a.HiddenStamp, a.Hidden)).Append(sheet.Hidden).ToList();
        var top = lists.Max(l => l.Stamp);
        var hidden = new SheetHiddenList(top, lists.Where(l => l.Stamp == top).SelectMany(l => l.Guids).ToHashSet(StringComparer.Ordinal));

        // 3. The records.
        var records = new Dictionary<string, Dictionary<object, object?>>(StringComparer.Ordinal);
        foreach (var (guid, c) in sheet.Characters) records[guid] = Cut(c, guid);
        foreach (var c in local.Characters)
        {
            if (c.TryGetValue("guid", out var g) is false || g is not string guid) continue;
            var mine = Cut(c, guid);
            if (records.TryGetValue(guid, out var theirs))
            {
                var winner = Updated(mine) > Updated(theirs) ? mine : theirs;
                // The sheet's number, else this PC's.
                if (theirs.TryGetValue("accountNumber", out var number) || mine.TryGetValue("accountNumber", out number))
                    winner["accountNumber"] = number;
                else winner.Remove("accountNumber");
                if (Drawn(theirs) || Drawn(mine)) winner["drawn"] = true;
                records[guid] = winner;
            }
            else
            {
                records[guid] = mine;
            }
        }
        foreach (var (guid, c) in records)
            if (drawnHere.Contains(guid)) c["drawn"] = true;

        // 4. What is left: not forgotten since it was last played, not hidden.
        var kept = records
            .Where(kv => !(decisions.GetValueOrDefault(kv.Key) is { Forget: true } f && Updated(kv.Value) <= f.Stamp))
            .Where(kv => !hidden.Guids.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var chars = kept.Values.ToList();
        chars.Sort(SheetExport.Order);
        var drawn = kept.Where(kv => Drawn(kv.Value)).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
        return new MergedRoster(chars, drawn, new SheetData(kept, decisions, hidden));
    }

    // The fields a tab draws, and the GUID the tabs key it by: a copy, never the record read.
    internal static Dictionary<object, object?> Cut(Dictionary<object, object?> c, string guid)
    {
        var cut = new Dictionary<object, object?>();
        foreach (var key in SheetExport.DrawnFields)
            if (c.TryGetValue(key, out var v) && v is double or string or bool) cut[key] = v;
        cut["guid"] = guid;
        return cut;
    }

    private static double Updated(Dictionary<object, object?> c) => c.TryGetValue("lastUpdate", out var v) && v is double d ? d : 0;

    private static bool Drawn(Dictionary<object, object?> c) => c.TryGetValue("drawn", out var v) && v is true;
}
