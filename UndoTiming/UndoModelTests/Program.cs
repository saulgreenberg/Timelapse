using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Timelapse.Undo;

static class P
{
    static int pass, fail;
    static void Check(bool ok, string what) { if (ok) pass++; else { fail++; Console.WriteLine("FAIL: " + what); } }
    static UndoStep Step(string name, string key, params (long id, string label, string o, string n)[] cells)
        => new(name, cells.Select(c => new CellChange(c.id, c.label, c.o, c.n)), key);

    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "disabled")
        {
            UndoHistory h0 = new();
            bool r = h0.Record(Step("x", null, (1, "A", "a", "b")));
            Console.WriteLine($"IsRecordingEnabled={UndoHistory.IsRecordingEnabled} recorded={r} canUndo={h0.CanUndo}");
            return (!UndoHistory.IsRecordingEnabled && !r && !h0.CanUndo) ? 0 : 1;
        }

        // 1 order and names
        UndoHistory h = new();
        h.Record(Step("first", null, (1, "A", "a", "b")));
        h.Record(Step("second", null, (2, "A", "c", "d")));
        Check(h.UndoName == "second" && h.CanUndo && !h.CanRedo, "1 names");
        UndoStep s = h.PeekUndo(); h.UndoApplied(s);
        Check(h.UndoName == "first" && h.RedoName == "second", "1 after undo");
        s = h.PeekRedo(); h.RedoApplied(s);
        Check(h.UndoName == "second" && !h.CanRedo, "1 after redo");

        // 2 new record clears redo
        h.UndoApplied(h.PeekUndo());
        Check(h.CanRedo, "2 redo available");
        h.Record(Step("third", null, (3, "A", "e", "f")));
        Check(!h.CanRedo && h.UndoName == "third", "2 redo cleared");
        Check(h.TotalCells == 2, $"2 total cells {h.TotalCells}");

        // 3 merging
        h = new();
        h.Record(Step("Typing in A", "A|1", (1, "A", "", "M")));
        h.Record(Step("Typing in A", "A|1", (1, "A", "M", "Mo")));
        h.Record(Step("Typing in A", "A|1", (1, "A", "Mo", "Moose")));
        UndoStep top = h.PeekUndo();
        Check(top.CellCount == 1 && top.Changes[0].OldValue == "" && top.Changes[0].NewValue == "Moose", "3 merge keeps first old, last new");
        Check(h.TotalCells == 1, "3 merged cell count");
        h.Seal();
        h.Record(Step("Typing in A", "A|1", (1, "A", "Moose", "Mooses")));
        Check(h.PeekUndo() != top, "3 sealed step not merged");
        h.Record(Step("Typing in B", "B|1", (1, "B", "", "x")));
        Check(h.UndoName == "Typing in B", "3 different key new step");
        h.Record(Step("Copy to all", null, (1, "B", "x", "y")));
        h.Record(Step("Copy to all", null, (1, "B", "y", "z")));
        Check(h.PeekUndo().Changes[0].OldValue == "y", "3 null key never merges");

        // 4 merge with different cell sets (dictionary path)
        h = new();
        h.Record(Step("ov", "k", (1, "A", "a1", "b1"), (2, "A", "a2", "b2")));
        h.Record(Step("ov", "k", (2, "A", "b2", "c2"), (3, "A", "a3", "c3")));
        top = h.PeekUndo();
        var byId = top.Changes.ToDictionary(c => c.Id);
        Check(top.CellCount == 3 && byId[1].NewValue == "b1" && byId[2].OldValue == "a2" && byId[2].NewValue == "c2" && byId[3].OldValue == "a3", "4 dictionary merge");
        Check(h.TotalCells == 3, "4 total cells after merge");

        // 5 no-op cells
        h = new();
        Check(!h.Record(Step("same", null, (1, "A", "a", "a"))) && !h.CanUndo, "5 all no-op not recorded");
        h.Record(Step("mixed", null, (1, "A", "a", "a"), (2, "A", "a", "b")));
        Check(h.PeekUndo().CellCount == 1, "5 no-op cell dropped");

        // 6 limits
        h = new(maximumSteps: 3, maximumCells: 10);
        for (int i = 1; i <= 5; i++) h.Record(Step("s" + i, null, (i, "A", "a", "b")));
        Check(h.UndoName == "s5" && h.TotalCells == 3, "6 step limit");
        int count = 0; while (h.CanUndo) { h.UndoApplied(h.PeekUndo()); count++; }
        Check(count == 3, $"6 three steps kept ({count})");
        h = new(maximumSteps: 100, maximumCells: 10);
        h.Record(Step("big1", null, Enumerable.Range(1, 6).Select(i => ((long)i, "A", "a", "b")).ToArray()));
        h.Record(Step("big2", null, Enumerable.Range(1, 6).Select(i => ((long)i, "B", "a", "b")).ToArray()));
        Check(h.UndoName == "big2" && h.TotalCells == 6, "6 cell limit drops oldest");
        bool rec = h.Record(Step("huge", null, Enumerable.Range(1, 11).Select(i => ((long)i, "C", "a", "b")).ToArray()));
        Check(!rec && !h.CanUndo && h.TotalCells == 0 && h.LastClearReason != null, "6 oversize step clears history");

        // 7 groups
        h = new();
        h.Record(Step("before", null, (9, "Z", "a", "b")));
        Check(h.BeginGroup("QuickPaste: Deer") && !h.BeginGroup("nested"), "7 begin, nested refused");
        h.Record(Step("Typing", "A|1", (1, "A", "", "Deer")));
        h.Record(Step("Typing", "B|1", (1, "B", "0", "2")));
        h.Record(Step("Typing", "A|1", (1, "A", "Deer", "Deer")));
        Check(h.UndoName == "before", "7 group not visible until ended");
        Check(h.EndGroup() && h.UndoName == "QuickPaste: Deer" && h.PeekUndo().CellCount == 2 && h.PeekUndo().IsSealed, "7 group recorded as one sealed step");
        h.BeginGroup("empty"); Check(!h.EndGroup() && h.UndoName == "QuickPaste: Deer", "7 empty group not recorded");
        h = new(maximumSteps: 100, maximumCells: 5);
        h.Record(Step("before", null, (9, "Z", "a", "b")));
        h.BeginGroup("too big");
        h.Record(Step("p1", null, (1, "A", "a", "b"), (2, "A", "a", "b"), (3, "A", "a", "b")));
        h.Record(Step("p2", null, (4, "A", "a", "b"), (5, "A", "a", "b"), (6, "A", "a", "b")));
        h.Record(Step("p3", null, (7, "A", "a", "b")));
        Check(!h.CanUndo && h.IsGroupOpen, "7 oversize group clears, stays open, discards");
        Check(!h.EndGroup() && !h.CanUndo && !h.IsGroupOpen, "7 oversize group not recorded");
        h.Record(Step("after", null, (1, "A", "b", "c")));
        Check(h.UndoName == "after", "7 recording resumes after group");

        // 8 misuse and clear
        h = new(); h.Record(Step("a", null, (1, "A", "a", "b"))); h.Record(Step("b", null, (2, "A", "a", "b")));
        UndoStep first = h.PeekUndo(); h.UndoApplied(first);
        bool threw = false; try { h.UndoApplied(first); } catch (InvalidOperationException) { threw = true; }
        Check(threw, "8 UndoApplied with wrong step throws");
        h.Clear("test"); Check(!h.CanUndo && !h.CanRedo && h.TotalCells == 0 && h.LastClearReason == "test", "8 clear");

        // 9 recording from several threads at once
        h = new(maximumSteps: 100, maximumCells: 2_000_000);
        Parallel.For(0, 8, t => { for (int i = 0; i < 20000; i++) { h.Record(Step("t", (i % 3 == 0) ? null : $"k{t}", (t * 100000 + i, "A", "a", "b" + (i & 7)))); if (i % 50 == 0) h.Seal(); } });
        int steps = 0, cells = 0; while (h.CanUndo) { var st = h.PeekUndo(); cells += st.CellCount; h.UndoApplied(st); steps++; }
        Check(steps <= 100 && steps > 0, $"9 steps within limit ({steps})");
        Check(h.TotalCells == cells, $"9 total cells consistent ({h.TotalCells} vs {cells})");

        // 10 finding the rows of a bulk update (B1): by ID, by File and RelativePath, by File alone (duplicates), no match, unidentifiable
        (long, string, string)[] table =
        [
            (1, "a.jpg", "cam1"), (2, "a.jpg", "cam2"), (3, "b.jpg", "cam1"), (4, "b.jpg", "cam1"),  // 3 and 4 are duplicates
            (5, "A.jpg", "cam1"), (6, null, "cam1"), (7, "c.jpg", null),
        ];
        int reads = 0;
        IEnumerable<(long, string, string)> ReadAll() { reads++; return table; }
        List<long[]> m = UndoRowMatcher.Match([(9, null, null), (null, "a.jpg", "cam1"), (null, "b.jpg", null), (null, "a.jpg", null),
                                               (null, "x.jpg", null), (null, "c.jpg", "cam1"), (null, "c.jpg", null)], ReadAll);
        Check(m != null && m.Count == 7, "10 one result per update");
        Check(m[0].SequenceEqual([9L]), "10 by ID, taken as given");
        Check(m[1].SequenceEqual([1L]), "10 by File and RelativePath (case-sensitive, so not A.jpg)");
        Check(m[2].SequenceEqual([3L, 4L]), "10 by File alone matches both duplicates");
        Check(m[3].SequenceEqual([1L, 2L]), "10 by File alone matches every folder");
        Check(m[4].Length == 0, "10 no matching file");
        Check(m[5].Length == 0, "10 a NULL RelativePath never matches");
        Check(m[6].SequenceEqual([7L]), "10 by File alone matches a row with NULL RelativePath");
        Check(reads == 1, $"10 rows read once ({reads})");
        reads = 0;
        Check(UndoRowMatcher.Match([(1, null, null), (2, null, null)], ReadAll) != null && reads == 0, "10 ID-only updates don't read the table");
        Check(UndoRowMatcher.Match([(1, null, null), (null, null, "cam1")], ReadAll) == null, "10 an update with neither ID nor File can't be identified");

        // 11 groups of bulk steps (B2): the first step is taken as it is, later ones merge, and the group reselects if any step does
        h = new();
        h.BeginGroup("CSV import");
        UndoStep bulk1 = Step("CSV import", null, (1, "A", "a", "b"), (2, "A", "c", "d"));
        bulk1.ReselectAfterApplying = true;
        h.Record(bulk1);
        h.Record(Step("CSV import", null, (2, "A", "d", "e"), (3, "B", "x", "y")));  // a set of duplicates, changing file 2 again
        h.EndGroup();
        UndoStep g = h.PeekUndo();
        var gById = g.Changes.ToDictionary(c => (c.Id, c.DataLabel));
        Check(g.Name == "CSV import" && g.CellCount == 3, $"11 group has 3 cells ({g.CellCount})");
        Check(gById[(1, "A")].OldValue == "a" && gById[(2, "A")].OldValue == "c" && gById[(2, "A")].NewValue == "e" && gById[(3, "B")].NewValue == "y", "11 group keeps first old and last new values");
        Check(g.ReselectAfterApplying, "11 group reselects when a step in it does");

        // 12 row changes (P2.0): combining changes to the same row, counting, and groups with field and row changes
        static Dictionary<string, string> Row(params (string c, string v)[] cols) => cols.ToDictionary(x => x.c, x => x.v);
        // Adding a file's first marker: insert its Markers row with defaults, then set a point list
        RowChange insert = new("MarkersTable", "Id", "7", null, Row(("Id", "7"), ("Count", "[]"), ("Birds", "[]")));
        RowChange setPoints = new("MarkersTable", "Id", "7", Row(("Count", "[]")), Row(("Count", "0.1,0.2")));
        RowChange both = insert.Then(setPoints);
        Check(both.IsInsert && both.After["Count"] == "0.1,0.2" && both.After["Birds"] == "[]" && both.After["Id"] == "7", "12 insert then update is an insert with the new values");
        // Removing a file's last marker: set the point list empty, then remove the row
        RowChange clear = new("MarkersTable", "Id", "7", Row(("Count", "0.1,0.2")), Row(("Count", "[]")));
        RowChange remove = new("MarkersTable", "Id", "7", Row(("Id", "7"), ("Count", "[]"), ("Birds", "[]")), null);
        RowChange gone = clear.Then(remove);
        Check(gone.IsRemove && gone.Before["Count"] == "0.1,0.2" && gone.Before["Birds"] == "[]", "12 update then remove is a remove of the original row");
        Check(insert.Then(remove) == null, "12 insert then remove is no change");
        RowChange upd2 = new("MarkersTable", "Id", "7", Row(("Birds", "[]")), Row(("Birds", "0.5,0.5")));
        RowChange two = setPoints.Then(upd2);
        Check(!two.IsInsert && !two.IsRemove && two.Before.Count == 2 && two.After["Count"] == "0.1,0.2" && two.After["Birds"] == "0.5,0.5", "12 two updates combine their columns");
        Check(new RowChange("T", "Id", "1", Row(("A", "x")), Row(("A", "x"))).IsNoChange, "12 unchanged update is no change");
        bool threwRow = false; try { insert.Then(new RowChange("MarkersTable", "Id", "8", null, Row(("Id", "8")))); } catch (ArgumentException) { threwRow = true; }
        Check(threwRow, "12 combining different rows throws");

        // A marker step: the counter's field change plus the Markers row change, recorded in a group (as P2.2 will)
        h = new();
        h.BeginGroup("Add marker: Count");
        h.Record(Step("Edit Count", null, (7, "Count", "0", "1")));
        h.Record(new UndoStep("Markers", [], null, [insert]));
        h.Record(new UndoStep("Markers", [], null, [setPoints]));
        h.EndGroup();
        UndoStep ms = h.PeekUndo();
        Check(ms.Name == "Add marker: Count" && ms.Changes.Count == 1 && ms.RowChanges.Count == 1 && ms.RowChanges[0].IsInsert && ms.RowChanges[0].After["Count"] == "0.1,0.2", "12 marker group holds the counter and one combined row change");
        Check(ms.CellCount == 1 + 3 && h.TotalCells == 4, $"12 cell count includes row values ({ms.CellCount}, total {h.TotalCells})");
        Check(new UndoStep("x", [], null, [insert, remove]).CellCount == 0 && !h.Record(new UndoStep("x", [], null, [insert, remove])), "12 a step whose row changes cancel out is empty and not recorded");
        // A row-only step can be undone and redone
        h.UndoApplied(ms); Check(h.RedoName == "Add marker: Count", "12 row step undone");
        h.RedoApplied(h.PeekRedo()); Check(h.UndoName == "Add marker: Count", "12 row step redone");

        Console.WriteLine($"{pass} passed, {fail} failed");

        // 10 memory and speed for 1,000,000 cells
        const int N = 1_000_000;
        string[] existing = Enumerable.Range(0, N).Select(i => "value" + i).ToArray(); // stands in for strings already in the file table
        string common = "Deer";
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        long before = GC.GetTotalMemory(true);
        List<CellChange> list = new(N);
        for (int i = 0; i < N; i++) list.Add(new CellChange(i, "Species", existing[i], common));
        UndoStep big = new("Copy to all: Species", list);
        list = null;
        h = new(); h.Record(big);
        long after = GC.GetTotalMemory(true);
        Console.WriteLine($"memory: {(after - before) / (double)N:F1} bytes per recorded cell (step only, after the capture list is released)");
        GC.KeepAlive(h); GC.KeepAlive(existing);

        // capture cost inside a loop that already exists (only the Add), best of 10
        double best = double.MaxValue;
        for (int r = 0; r < 10; r++)
        {
            List<CellChange> sink = new(N);
            var sw2 = Stopwatch.StartNew();
            for (int i = 0; i < N; i++) sink.Add(new CellChange(i, "Species", existing[i], common));
            sw2.Stop(); best = Math.Min(best, sw2.Elapsed.TotalMilliseconds);
        }
        Console.WriteLine($"capture (adding to a sink list): {best * 1000.0 / N:F3} µs per cell, best of 10");

        // building the step from the sink (copies the list, skipping no-ops), best of 10
        best = double.MaxValue;
        List<CellChange> filled = new(N);
        for (int i = 0; i < N; i++) filled.Add(new CellChange(i, "Species", existing[i], common));
        for (int r = 0; r < 10; r++)
        {
            var sw3 = Stopwatch.StartNew();
            UndoStep built = new("x", filled);
            sw3.Stop(); best = Math.Min(best, sw3.Elapsed.TotalMilliseconds); GC.KeepAlive(built);
        }
        Console.WriteLine($"building the step: {best * 1000.0 / N:F3} µs per cell, best of 10");
        return fail == 0 ? 0 : 1;
    }
}
