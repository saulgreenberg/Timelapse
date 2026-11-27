# Undo/Redo plan for Timelapse

A working plan for adding undo and redo of database edits. Keep it up to date: it is how a new session picks up where the last one stopped.

- **Folder:** all work is in `D:\@Timelapse\Timelapse-2.5.3.1UndoTest`, branch `develop`. It started at commit `202893a`.
- **Standing rules:**
  - Commit only when Saul asks. Commit messages end with `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`, and checkpoint commits start with "Checkpoint:".
  - Don't change version numbers.
  - Saul builds and checks dialogs himself. When building while Visual Studio is open, build into a separate output folder.
- **How to resume:** read the Status table, then the step marked *In progress*, then the Session log at the end.

## Start of next session: remind Saul of these (saved 2026-11-27)

**Uncommitted:** everything since c31075a. That's P2.3–P2.5 (folder data, duplicates and extract frame, Delete data), the Overview duplicate fixes, folder creation undo, the tab switching, field flashing, and the folder-field focus fixes. It builds in the scratch copy. Saul hasn't yet said to commit; ask.

**For Saul to test** (scratch build `C:\Users\saulg\AppData\Local\Temp\claude\C--Users-saulg\ba3af10c-ace0-49f7-93b2-690a59bd497f\scratchpad\undocopy\src\Timelapse\bin\Release\net10.0-windows\win-x64\Timelapse.exe`, preferably on `C:\Users\saulg\Desktop\TestSets\PracticeImageSet-UndoCopy`):
1. **H18, Extract video frame:** extract a frame, then Ctrl+Z. The record is gone, and the .jpg is in `DeletedFiles\<folder>\`. Ctrl+Y restores both.
2. **H19, Delete data:**
   - "Only the data associated with the current file" on a file with markers and recognition boxes, then Ctrl+Z: its data, markers and boxes return. Do the same for several files marked for deletion.
   - Deleting the *files* too still greys out Undo.
3. **H20, mixed run** with the Undo Stack window open: a marker, a field edit, a duplicate (single image and Overview), a folder-data creation and edit, and a Delete data. Undo everything back to the start, then redo it all.
4. **What undo shows:** the tab switching, going to the changed file or folder, and the green flash on changed fields.

**For Claude to do:**
1. Commit a checkpoint, when Saul says so.
2. Time Delete data's capture once, about 10,000 files on the 100k copy. It's the one uncertain cost.
3. P2.6 wrap-up:
   - remove `TIMELAPSE_UNDO` and `TIMELAPSE_UNDO_TIMING`;
   - revisit the 2,000,000-value limit;
   - update this plan's summary.
4. Later, as Saul asked: make deleting the *files* (not only their data) undoable, by moving them back from DeletedFiles and re-inserting their records. It's riskier, since files on disk are involved.

**Open questions, answered by Saul 2026-11-27:**
1. **After redoing Delete data:** Saul changed his mind. It should show the file just after the (first) deleted one that remains, falling back to the one just before (e.g., when the last file was deleted). *Done:* `UndoRecordRowsRemoved` finds both from the file table when the data is deleted (`FileToShowAfterRedo`). Undoing shows the first deleted file, in file table order.
2. **CamtrapDP's automatic fields:** Saul asked when they are created. They're filled in only when "Click to edit data for this folder" creates a folder's data (`AutofillFieldsIfCamtrapDPStandards`):
   - data package level: the package ID and Created date;
   - deployment level: the DeploymentID, LocationID and start and end dates.

   They are already part of that one "Create folder data" step, not a separate one. *Saul agreed:* keep it as one step.
3. **Undoing Delete data in place:** do it if there's no risk. *Done.* The file table remembers the query that selected it (`FileTable.SelectQuery`). The step keeps that query and the record each file followed (`FileTableSelectQuery`, `RecordInsertedAfter`, with `NoRecordBefore` for the first). While the same query selects the files, undo and redo update the file table in place, in both views (`UndoIsFileTableUpdatedInPlace`). Otherwise, or for a random sample, an empty selection, or files not all in the table, they reselect as before. The rows are read 500 at a time, and consecutive files are put back in order.
   - In the Overview, only "Delete data of files marked for deletion" is available. The "current file" deletes are disabled there, as before, so mark files for deletion first.
   - *To test:* undo and redo of Delete data, for one file and for several (including consecutive ones and the first file), in both views. Also change the selection between the delete and the undo, which should reselect.

**Saul, 2026-11-27:** H18 to H20 passed. Don't time Delete data.

**Deleting files undoable (built 2026-11-27, not yet tested by Saul):**
- **Delete files and data:** now recorded like Delete data ("Delete files and data (N files)"), plus the files moved into DeletedFiles (`UndoStep.DeletedFiles`, a list of `FileSetAside` with the file's ID).
- **Delete files only:** recorded as "Delete files (N files)". Its Delete flags are recorded as cleared (`UndoRecordFilesDeleted`), along with the moved files. It reselects, as the deletion does.
- **Not recorded:** files deleted outright (DeleteFolderManagement = ImmediatelyDelete, or a path too long to back up). As before, these clear the history.
- **Undo:**
  - First checks that each file is still in DeletedFiles (or already back in place).
  - If any aren't, it asks: Yes undoes anyway (the data comes back and those files show as missing); No changes nothing and keeps the history (`Dialogs.UndoDeletedFilesMissingDialog`).
  - Then it releases the image cache, writes the data, and moves the files back on a background thread (`UndoMoveDeletedFilesAsync`).
- **Redo** moves the files aside again.
- **Conflicts:** a file is never overwritten. If something is in the way, it's left, with a status bar note.
- `CellCount` counts moved files, so a step that only moves a file (deleting an unmarked current file) isn't empty. `UndoApplyAsync` skips the write when there's nothing to write.
- **Fixed an existing bug** in `ImageRow.TryMoveFileToDeletedFilesFolder`: if DeletedFiles already held a file of the same name, it deleted that one and returned "deleted", leaving the file in place. It now replaces it and moves the file.
- **To test (Saul):**
  1. Delete files only, and files and data, for the current file and for marked files: undo, then redo.
  2. Empty DeletedFiles (or remove one file from it), then undo, and try both Yes and No.
  3. With "delete immediately" set, Undo is greyed out.

**Later, at the end:** evaluate the changes and risk of making Find missing file/folders and the Folder editor's rename/move undoable. Saul isn't sure they're worth it.

**Separate plan (Saul):** an undoable check-in. *Built, and Saul's first test passed (2026-11-27).* It now makes one copy and swaps files on undo and redo. See CheckInUndoPlan.md, which also has the remaining test.

**Undo/Redo stack window (built 2026-11-27, not yet tested by Saul):**
- **Retitled** "Undo/Redo stack".
- **Header:** the description is now a FormattedMessageContent "What".
- **Current state line:** a single separator across the whole table, with its text centred.
- **Details panel:** at the bottom, with a splitter. It shows the selected step's tooltip text. After every change, it selects the next step to undo, or else the next step to redo. A click selects another step.
- **Right-click:** "Undo to here" or "Redo to here" steps one at a time, 400 ms apart, through the same undo or redo as the button. It stops if a step doesn't happen (e.g., a cancelled dialog). The buttons are disabled meanwhile.
- **Check-in steps** show the checked-in .ddb paths, relative to the root folder (`DatabaseSnapshot.CheckedInPaths`).
- **Not changed:** the menu item is still "Show Undo Stack".
- **Saul's feedback (2026-11-27), fixed:**
  - **"Delete files" showed "0 files:".** The Files column now names the files from `DeletedFiles`, and the tooltip lists the files moved.
  - **Delete data of the current file went to the last file.** `MenuItemDeleteFiles` (TimelapseMenuEdit.cs) now skips the files being deleted, not just those marked for deletion, so it shows the next file, or else the previous one. This was an existing bug.

## Status

| Step | What | Status | Commit |
|---|---|---|---|
| A | Analysis of all update operations | Done 2026-11-26 | — |
| P1.0 | Timing instrumentation and baseline measurements | Done. Baseline recorded 2026-11-26 (see Baseline results) | a8e435b |
| P1.1 | Undo model: steps, history, limits (no UI) | Done and tested 2026-11-26 | e82d3ec |
| P1.2 | Recording single-file edits (typing, choices, flags, numbers, dates) | Done; checked in the app 2026-11-26 | a138f10 |
| P1.3 | Merging keystrokes and spins into one step | Done; checked in the app 2026-11-26 | a138f10 |
| P1.4 | Recording multi-file edits: Overview, Copy to all, Propagate (both) | Done; checked and timed in the app 2026-11-26 | b4181e8 |
| P1.5 | Grouped actions: QuickPaste, Copy previous values, Restore defaults | Done; checked in the app 2026-11-26 | 6f46e91 |
| P1.6 | Applying undo/redo: checks, database write, in-memory update, screen refresh | Done; checked in the app 2026-11-26 | ed48969 |
| P1.7 | Edit menu items and Ctrl+Z / Ctrl+Y | Done; checked in the app 2026-11-26 | ed48969 |
| P1.8 | Clearing the history after operations that aren't recorded | Done; checked in the app 2026-11-26 | f11392c |
| P1.9 | After-timing, hand tests, cleanup of temporary switches | Done 2026-11-26. Saul ran H1–H10; limits kept; switches kept until Phase 1.5 and 2 timing is done | aa8d5e0, 5f6e73a |
| — | Undo Stack window; typed text saved when the edit is complete | Done 2026-11-26 | 7630759, d4c9ecb |
| B0 | Bulk timing instrumentation and CSV baseline | Done 2026-11-26 | bd346d5 |
| B1 | Identify the rows of a bulk update | Done 2026-11-26 | bd346d5 |
| B2–B5 | Capture and record; populate dialogs, recognitions, CSV import, date corrections | Done 2026-11-26; CSV import checked by automation (undo and redo restore the data exactly) | 36d21f0 |
| B6 | After-timing and hand tests | Done 2026-11-26: CSV timing +8% (within target); Saul's hand tests H13–H15 passed, and the busy indicators worked | 36d21f0 |
| P2.0–P2.2 | Row changes (model and applying); markers undoable | Done 2026-11-26; automated marker check passed; Saul checked markers by hand, including undo in the Overview | (this commit) |
| P2.0–P2.2 fix | Markers redrawn after undo in the Overview | Done; Saul checked | c31075a |
| P2.3–P2.5 | Folder data, duplicates and extract frame, Delete data | Built 2026-11-26; model tests pass. **Waiting on Saul:** hand tests H17–H19 | (not yet committed) |
| P2.6 | Wrap-up | After H17–H19 | |
| S | Snapshots for merges, imports, deletions | Later, separate feature | |

## Phase 1 summary for review (2026-11-26)

Phase 1 is finished and committed on develop (last commit aa8d5e0), and not pushed. Every step was tested in the app through UI automation; none of it has been tested by hand yet.

**What it does:**
- **Undo and Redo** at the top of the Edit menu, named after the edit ("Undo Edit Species", "Undo Copy to all: Note0"), plus **Ctrl+Z**, **Ctrl+Y** and **Ctrl+Shift+Z**.
- **What can be undone:**
  - typing, choices, flags, numbers and dates on a single file,
  - Overview edits,
  - Copy to all, Copy forward and Propagate from last value,
  - QuickPaste, Copy previous values and Restore defaults, each as one step.
- **How steps are grouped:** typing in a field is one step. A step ends when you leave the field, move to another file, or change the Overview selection.
- **Undo goes back to the file it changed** if you've moved on (option A).
- **Before writing anything, undo checks that the data hasn't been changed some other way.** If it has, it refuses and changes nothing.
- **Saul's rule:** any operation that isn't undoable greys out Undo and Redo, and Ctrl+Z then shows "Operation is not undoable" beside the cursor.

**Two changes from the plan:**
- **Markers and folder-data edits also grey out Undo.** The plan had hoped to keep the history across marker clicks, but Saul's rule takes precedence.
- **In data entry fields, Ctrl+Z is always Timelapse's undo.** Those fields have always sent every Ctrl key to Timelapse, so their own text undo was never available. Since typing is grouped, Ctrl+Z undoes the whole typed value.

**Performance: no measurable cost.** Comparing undo on and off in the same build:
- **The step where undo does extra work** changed by +0.3% on 100,000 files and −0.7% on 1,000,000 files.
- **Other differences were hard-drive write noise.** A repeat test on the SSD showed Restore defaults taking the same time with undo on and off.
- **Memory:** the 1,000,000-file runs grew from 1.4 GB to about 5.5 GB with undo off too, so that's Timelapse's existing behavior at that size, and may be worth a look separately. Undo's own memory is about 64 MB at its limit.
- Full figures are under [After-timing results](#after-timing-results-2026-11-26-p19-the-finished-phase-1-code-f11392c).

**Bugs found and fixed during testing:**
- **Outside changes:** undo would have overwritten a change written to the database file while Timelapse was open. It now checks the database itself rather than Timelapse's in-memory copy.
- **Ctrl+Z in a text field** did nothing at all, because of how those fields handle Ctrl keys.

**Decided with Saul (2026-11-26):**
1. **Hand tests:** Saul ran H1–H10. H11 and H12 have been added for the later changes (see [Hand test script](#hand-test-script)).
2. **The limits stay at 100 steps and 2,000,000 fields.** Each recorded field takes about 32 bytes, so about 64 MB at the limit. Revisit the field limit in Phase 1.5, where a CSV import of 20 columns × 100,000 files already reaches it.
3. **The test switches `TIMELAPSE_UNDO` and `TIMELAPSE_UNDO_TIMING` stay for now.** Phase 1.5 and Phase 2 need timing tests: reading old values from the database adds cost to bulk dialogs and CSV import, and is measured with undo on and off in the same build. Remove both switches once the last of those timing tests has been run.

**Test copies made** (originals untouched):
- `C:\Users\saulg\Desktop\TestSets\UndoTiming100k`
- `C:\Users\saulg\Desktop\TestSets\UndoTiming1M` (448 MB)
- `D:\Rundelview-UndoTimingCopy`

**Before deleting `D:\Rundelview-UndoTimingCopy`,** run `cmd /c rmdir "D:\Rundelview-UndoTimingCopy\Gords pictures Camera 7"` first. Its image folder is a link (junction) to the real Rundelview images, and deleting the copy's folder recursively could follow the link and delete the real images. This command removes only the link.

## Goals and limits

- Users can undo and redo their recent **data-field edits**, using Edit → Undo/Redo or Ctrl+Z / Ctrl+Y.
- **Performance comes first.** Keeping undo available must not noticeably slow down routine work: typing, choosing values, navigating, the Overview, copy/propagate, or loading. The cost of *performing* an undo matters less. See [Timing tests](#timing-tests).
- The history lives in memory for the current session only. There are no database schema changes, so older Timelapse versions are unaffected.
- A partial facility is fine. Operations that aren't recorded clear the history, so an undo can never apply stale values.

## Summary of the analysis

How Timelapse writes data:
- **Single-file edits** go from the data entry controls through `DataEntryHandler.UpdateRowsDependingOnThumbnailGridState`, which is deferred with `Dispatcher.BeginInvoke(Send)`, to `FileDatabase.UpdateFileAsync`. In the Overview, they go to `UpdateFiles(List<int>, …)` and then `UpdateFilesCore`. Text controls write on **every keystroke**.
- **Date/time pickers** in the single view go through `DataEntryHandler.DateTimeUpdate`, which calls `ImageCache.Current.SetDateTime` and then `UpdateFiles(List<ColumnTuplesWithWhere>)`.
- **Copy to all and Propagate** go through `UpdateFiles(ImageRow/string, …, from, to)` to `UpdateFilesCore`. That runs the in-memory loop on a background thread, then one `Database.Update(… listOfIDs …)`.
- **Bulk dialogs and CSV import** build a list and call `UpdateFiles(List<ColumnTuplesWithWhere>, …)`, then the menu handler calls `FilesSelectAndShowAsync` (a full reselect).
- **Not user edits, never recorded:**
  - `DataRowExtensions.cs:65` calls `UpdateFile` to repair a date automatically.
  - The marker code (`TimelapseMarkingAndCounting.cs:66, 144`) calls `UpdateFileAsync` to set counters to match markers.
  - These are why recording is opt-in at user-action call sites, not automatic in `FileDatabaseUpdate.cs`.
- **Safety facts:**
  - `Database.Update(list)` runs in one transaction (`ExecuteNonQueryWithRollback`).
  - `FileShow` sets `IsProgrammaticControlUpdate`, so redrawing controls doesn't write again.
  - `FileTable.Find(id)` is a primary-key lookup.
  - File IDs change only when an image set is opened (`ResetIDsAndVacuum` for very large IDs) and after a merge check-in.

Decisions by operation:

| Operation | Decision |
|---|---|
| Single-file edits, Overview edits, Copy to all, Propagate, QuickPaste, Copy previous, Restore defaults | **Phase 1** |
| Bulk dialogs (populate metadata, dates, episodes, GUIDs, dark, CamtrapDP, recognition fields), CSV import, date corrections | Phase 1.5. They share one write method. Old values must be read from the database, as rows may be outside the selection |
| Counter markers, folder metadata, duplicate record and extract frame | Phase 2 |
| Deleting files or data, Folder editor, Find missing files/folders | Not recorded. Clears the history |
| Merge, check-in/out, recognition import or deletion, add images, template changes, ID reset, rename database, SQLite console | Not recorded. Clears the history. A database snapshot is a possible separate feature |

## Phase 1 design

### Data model (new file `src/Timelapse/Undo/UndoHistory.cs`, no WPF dependencies)
- **`CellChange`**: `long Id`, `string DataLabel`, `string OldValue`, `string NewValue`, all as database strings.
- **`UndoStep`**:
  - `string Name`, e.g. "Typing in Species" or "Copy to all: Species".
  - The list of `CellChange`s.
  - A merge key (data label plus target IDs) and `IsSealed`.
  - Bulk steps where every cell gets the same new value store that value once, to save memory.
- **`UndoHistory`**:
  - Holds the undo and redo stacks.
  - `Record(step)`, `Seal()`, `Clear(reason)`, `CanUndo`/`CanRedo`, and `PeekUndoName`/`PeekRedoName`.
  - A new recording clears the redo stack.
  - **Limits:** 100 steps and 2,000,000 cells in total. The oldest steps are dropped beyond that. A single step over the cell limit isn't recorded, and the history is cleared, with a status-bar note that it can't be undone.
  - Thread-safe (a lock), as `UpdateFilesCore` runs partly on a background thread.
- **Ownership:** one history per open image set, held by `FileDatabase`. Closing or opening an image set then clears it automatically.
- **Temporary switches** (removed or made debug-only in P1.9):
  - `TIMELAPSE_UNDO=0` turns off recording, for A/B timing in the same build.
  - `TIMELAPSE_UNDO_TIMING=1` writes timing lines to `%TEMP%\TimelapseUndoTiming.csv`.

### Recording rules
- **Record only after the database write succeeds.** If the retry dialog is abandoned, record nothing.
- **Skip no-op changes** where the old value equals the new one. Choice controls fire `SelectionConfirmed` even when the same item is chosen again.
- **Capture old values from memory** (`ImageRow.GetValueDatabaseString`) before they're overwritten. For `UpdateFilesCore`, capture them inside the existing loop via an optional parameter, so there's no second pass over the rows.
- **Date pickers:** capture `ImageCache.Current` DateTime before `SetDateTime`.

### Applying undo/redo
1. Wait until any queued or in-flight edits have finished. A pending-write counter, incremented at the deferred call and decremented after the write, prevents racing with a keystroke still in the queue. Then take `_fileTableWriteSemaphore`.
2. **Check that nothing changed in between.** Every cell must currently hold the step's `NewValue` (its `OldValue` for redo). Read rows in memory from `FileTable.Find`, and others with one `SELECT ID, <columns> … WHERE ID IN (…)`. If anything differs, don't apply, clear the history, and say why.
3. Write all cells with one `Database.Update(DBTables.FileData, List<ColumnTuplesWithWhere>)`, which is one transaction.
4. Update in-memory rows found by `FileTable.Find(id)`. Rows outside the selection need nothing.
5. **Refresh only what's visible:**
   - In the single view, call `FileShow(currentRow, true)`. If the step changed exactly one file that's in the selection but not shown, navigate to it first, so the user sees what changed.
   - In the Overview, refresh the data entry panel's common values. Thumbnails don't show field values.
6. Rows that no longer match the selection stay until the next reselect, the same as after a normal edit.

## Phase 1 steps

Each step lists its risk, rechecked against the code, and its tests. "Auto" tests are ones I can run. "Hand" tests are for Saul in the running app.

### P1.0 Timing instrumentation and baseline (no behavior change)
- **What:**
  - Add a small `UndoTiming` helper that does nothing unless `TIMELAPSE_UNDO_TIMING=1`.
  - Wrap these paths with stopwatches:
    - `UpdateRowsDependingOnThumbnailGridStateAsync` (per edit),
    - `DateTimeUpdate`,
    - `UpdateFilesCore`, split into the in-memory loop and the database write,
    - `MenuItemCopyCurrentValueToAllAsync`, both Propagate handlers, QuickPaste paste, Copy previous values, Restore defaults,
    - `FileShow` (navigation),
    - `FilesSelectAndShowAsync`.
  - Each line records time, operation, file count, milliseconds, and process private memory.
  - Commit it as a separate checkpoint, so before and after builds have identical instrumentation.
- **Risk: Low.** It has no effect unless the variable is set. The only risk is accidentally changing behavior inside a handler, which careful review guards against.
- **Auto:** build; with the variable unset, nothing is written; with it set, the CSV gets rows. Check the variable is read once, not per call.
- **Hand:** run the [Baseline timing script](#timing-tests).
- **Done (2026-11-26):**
  - **New file:** `src/Timelapse/DebuggingSupport/UndoTiming.cs`.
    - `UndoTiming.Start()` returns 0 and `Stop()` returns immediately unless `TIMELAPSE_UNDO_TIMING=1`. The variable is read once.
    - Lines are queued and written by a background thread to `%TEMP%\TimelapseUndoTiming.csv`, with the columns Time, Run, Operation, Files, Milliseconds, ManagedMB.
    - The Run column is `baseline`, or `undo=<value>` when `TIMELAPSE_UNDO` is set.
  - **Operations timed:**

    | Operation name | Where |
    |---|---|
    | `Edit`, `Edit in Overview` | `DataEntryHandler.UpdateRowsDependingOnThumbnailGridStateAsync` |
    | `Date/time edit` | `DataEntryHandler.DateTimeUpdate` |
    | `Copy to all`, `Propagate forward`, `Propagate from last value` | `DataEntryHandler`, around the update only (not the dialogs) |
    | `UpdateFilesCore in-memory loop`, `UpdateFilesCore database write` | `FileDatabaseUpdate.cs`, first attempt only |
    | `QuickPaste`, `Copy previous values` | These time only the setting of the controls; their deferred writes appear as separate `Edit` lines |
    | `Restore defaults` | `TimelapseMenuEdit.cs` |
    | `Show file` | `FileShow(int, bool)` and `FileShowAsync` |
    | `Select and show files` | `FilesSelectAndShowAsync(long, …)`, whose body was moved unchanged into `FilesSelectAndShowTimedAsync` so it could be timed despite its many returns |

  - **Checked:**
    - A Release build of a scratch copy succeeded with 0 warnings.
    - A run with the variable unset wrote no file.
    - A run with it set, on a 20-image scratch copy, logged `Show file` (247 ms) and `Select and show files` (305 ms, 20 files).
    - The process closed normally.
    - The edit timings weren't exercised automatically; the baseline run will show them.
  - **Noticed for P1.5:** `MenuItemRestoreDefaultValuesAsync` writes each field with `UpdateFileAsync`/`UpdateFiles` and then calls `SetContentAndTooltip`, which may trigger a second write through the control's change event. Check this before grouping.

### P1.1 Undo model
- **What:** the `CellChange`, `UndoStep` and `UndoHistory` classes above, with no callers yet.
- **Risk: Low.** It's new code that nothing uses yet.
- **Auto (scratch test harness referencing the built Timelapse assembly):**
  - record, undo and redo order,
  - a new record clears redo,
  - merging, sealing,
  - the step and cell limits drop the oldest; an oversized step clears the history,
  - same-value compression,
  - recording from several threads at once,
  - memory per 1 million recorded cells, both identical and distinct values.
- **Done (2026-11-26):**
  - **New files** in `src/Timelapse/Undo/`:
    - `CellChange.cs`: a readonly struct of `Id`, `DataLabel`, `OldValue`, `NewValue`, with `IsNoChange`.
    - `UndoStep.cs`: `Name`, `MergeKey`, `IsSealed` and `Changes`. No-op cells are dropped when it's built. `Merge` keeps each cell's first old value and latest new value, matching position by position when the cells are the same (the typing case) and by dictionary otherwise.
    - `UndoHistory.cs`:
      - `Record`, `Seal`, `BeginGroup`/`EndGroup`/`IsGroupOpen`, `PeekUndo`/`UndoApplied`, `PeekRedo`/`RedoApplied`, `Clear(reason)`.
      - `CanUndo`/`CanRedo`, `UndoName`/`RedoName`, `TotalCells`, `LastClearReason`.
      - Limits of 100 steps and 2,000,000 cells (constructor parameters for tests).
      - The static `IsRecordingEnabled` is false when `TIMELAPSE_UNDO=0`.
      - All methods are thread-safe through one `Lock`.
  - **Behavior decisions made here:**
    - An oversized step, or a group that grows oversized, clears the whole history and returns false. A group that overflows stays open but discards the rest of its steps until `EndGroup`, so they aren't recorded separately.
    - Steps with a null merge key never merge.
    - A recorded step seals the previous one.
    - Undo seals the step it undoes.
    - A new record clears redo.
    - Trimming drops the oldest steps but always keeps the newest.
    - `UndoApplied`/`RedoApplied` throw if given a step other than the one peeked, which catches caller bugs.
  - **Nothing calls it yet,** and the Timelapse Release build succeeded with 0 warnings.
  - **Tests:** `UndoTiming/UndoModelTests` is a console project that compiles the Undo files directly. Run it with `dotnet run -c Release` from that folder; with `TIMELAPSE_UNDO=0` and the argument `disabled`, it checks the off switch.
    - **30 of 30 checks pass:** order and names, redo cleared by a new record, merging (keystrokes, sealed, different keys, null key, dictionary path), no-op cells, step and cell limits, oversized step, groups (collect, empty, nested refused, oversized, resume afterwards), misuse throws, clear, and 8 threads recording 160,000 steps at once with consistent totals. The off switch is checked too.
    - **Measured:**
      - **32 bytes per recorded cell** (target ≤ 40): 2 million cells is about 64 MB.
      - **Capture 0.003 µs and building the step 0.013 µs per cell,** together about 0.2% of the existing 9 µs-per-row loop (target < 5%).
  - **Note for P1.4:** building an `UndoStep` copies the capture list, so for a moment both exist (about 32 MB extra per million cells). That's acceptable. If memory turns out tight at 1,000,000 files, let the step take over the list instead of copying it.

### P1.2 Record single-file edits
- **What:**
  - In `UpdateRowsDependingOnThumbnailGridStateAsync`, single view: capture the current row's old value, and after `UpdateFileAsync` succeeds, record a step.
  - In `DateTimeUpdate`: capture the DateTime before `SetDateTime`.
  - `UpdateFileAsync` gains a success result (it currently returns nothing when the retry is abandoned).
- **Risk: Medium.**
  - **Old values must be correct.** For example, `MultiLineControl_TextHasChanged` calls `SetContentAndTooltip` before the update. That's fine, since the control isn't the row, but each control type gets checked.
  - **Writes are deferred** via `BeginInvoke`, so the old value must be read when the write runs, not when the event fires. Otherwise two fast keystrokes would both see the same old value. Merging (P1.3) hides this, but the design must still be right.
  - **Counters edited by typing** are recorded; counters changed by markers aren't. Undoing a typed counter value after markers changed it fails the step-2 check and refuses, which is safe.
- **Auto:** harness tests on a **copy** of a test `.ddb`: write, record, undo, then confirm the database and the in-memory row both hold the original value, for each column type (text, choice, flag, integer, decimal, date, datetime).
- **Hand:** see H1 in the [hand test script](#hand-test-script).
- **Done (2026-11-26), code only:**
  - **New `Database/FileDatabaseUndo.cs`:**
    - `FileDatabase.UndoHistory`, one per opened image set.
    - `UndoFieldLabel(dataLabel)`, the user-visible label used in step names such as "Edit Species".
    - `UndoRecord(step)`, which records the step and, when timing is on, writes a note line to the timing CSV: `Undo recorded=<bool>: <name> -> history <top step name>`, with the total recorded cells in the Files column.
  - **`UpdateFileAsync`** now returns `Task<bool>` (false when the retry is abandoned) and takes an optional `undoName`.
    - Only when `undoName` is given does it read the old value, **inside the semaphore** (so rapid keystrokes each see the previous value), and record a step after a successful write.
    - The merge key is `dataLabel|fileID`.
    - The callers that pass no name aren't recorded: markers' counter updates and Restore defaults.
  - **`UpdateFiles(List<ColumnTuplesWithWhere>, …)`** now returns `bool`. Existing callers ignore it.
  - **DataEntryHandler:**
    - The single-view branch of `UpdateRowsDependingOnThumbnailGridStateAsync` passes `"Edit <label>"`.
    - `DateTimeUpdate` captures the DateTime database string before `SetDateTime`, and records after a successful write, with merge key `DateTime|ID`.
  - **Known and intended for later steps:**
    - Restore defaults' `SetContentAndTooltip` and QuickPaste/Copy previous values reach the recorded edit path through control events, so they're currently recorded as separate "Edit <field>" steps. P1.5 groups them.
    - Until P1.3, consecutive edits of the same field and file merge without a time or focus limit, so typing, leaving and coming back to the same field still merges.
    - The history is never cleared yet (P1.8), and nothing applies undo yet (P1.6).
  - **Build:** a Release build of a scratch copy succeeded with 0 warnings.
  - **Checked in the app (2026-11-26):**
    - Ran on the scratch 20-image test copy, after Saul added Note0, Choice0, DateTime_0 and Flag0 to its template. The script is `UndoTiming/scripts/p12check.ps1`.
    - **Results:**
      - Typing "Moose" gave 5 recordings, merged into one step (total cells stayed 1).
      - Two Species choices merged into one new step.
      - Flag0 became a new step.
      - Two DateTime changes merged into one step.
      - "Elk" on the next file became a new step.
      - Total: 5 cells in 5 steps.
    - The database values matched.
    - **Not exercised:** DateTime_0. The automation's arrow keys didn't change its value, so nothing was written. It uses the same recording path as Note0, Species and Flag0, and hand test H1 covers it.

### P1.3 Merge keystrokes and spins
- **What:** consecutive edits to the same field of the same target merge into the open step. The step keeps the first old value and the latest new value. A step is sealed by:
  - a different field or target,
  - navigating to another file,
  - an Overview selection change,
  - the data entry control losing keyboard focus,
  - any other recorded action,
  - undo or redo.
- **Risk: Medium.** This decides how undo *feels*. Sealing too early means undoing one letter at a time. Sealing too late means one undo removes more than expected. The focus-loss hook must be attached for every control type, including the multiline popup editor.
- **Auto:** harness simulation of sequences: typing, field change, navigation, refocus.
- **Hand:** H2.
- **Done (2026-11-26):**
  - **Merging itself** is already in place: P1.1's merge key with P1.2's `dataLabel|fileID` key. A different field or file never merges.
  - **P1.3 adds sealing:**
    - **Focus leaving a field:** `DataEntryHandler.SetDataEntryCallbacks` attaches `DataEntryControl_IsKeyboardFocusWithinChanged` to every control's `Container`. When focus leaves the whole control, not just one of its parts, it seals. The seal is posted at `DispatcherPriority.Background`, so a keystroke write still queued at `Send` priority is recorded first rather than split off.
      - **Remaining edge:** if a bulk update holds the write semaphore at that moment, the queued write could land after the seal and become its own step. That's harmless, just one extra step.
    - **Navigation:** `FileShow(int, bool)` and `FileShowAsync` call `FileShowSealUndoStepIfNewFile` when a different file is shown.
  - **Overview selection changes** aren't sealed yet. Add that in P1.4, when Overview edits start being recorded.
  - **Checked in the app** (scratch 20-image copy, script `UndoTiming/scripts/p13check.ps1`):

    | Action | Result |
    |---|---|
    | Type "ab" in Note0 | 2 recordings merged into 1 step |
    | Two Species choices | 1 step. Opening the drop-down doesn't seal, as WPF counts its popup as inside the control |
    | Back to Note0, type "c" | New step |
    | Type "d" without leaving | Merged |
    | Next file and back, then "e" | New step |

    That gave 4 steps, as expected.

### P1.4 Record multi-file edits
- **What:**
  - `UpdateFilesCore` gains an optional `List<CellChange>` sink, filled inside the existing loop. That covers Overview edits to selected files, Copy to all, Propagate forward, and Propagate from last value.
  - The callers name the step and record it after a successful write.
  - Overview typing merges like single-file typing, keyed by the selected ID set.
- **Risk: Medium.**
  - **Speed:** the capture runs once per row in the loop that already does `SetValueFromDatabaseString`. That call dominates the loop's cost (a DataRow proposed-record copy), so one extra read should add a few percent. P1.0 timing will confirm.
  - **Memory:** a 2-million-file Copy to all is the limit case. Old values held as references to existing strings cost about 30–40 bytes per cell.
  - **Thread safety:** the sink is local to the call, so there's no shared state.
- **Auto:**
  - On a synthetic 500,000-row FileTable: time the loop with and without the capture, 10 runs each, comparing medians.
  - Correctness: copy to all, undo, then check that every row matches its original.
- **Hand:** H3 and T3/T4.
- **Done (2026-11-26):**
  - **New `Undo/UndoRequest.cs`:** a record of `(Name, MergeWithSameFiles)`. The multi-file `UpdateFiles` overloads take an optional `UndoRequest` and pass it down to `UpdateFilesCore`. Without one, nothing is recorded, as before (e.g., Restore defaults in the Overview).
  - **`UpdateFilesCore`:**
    - When asked and recording is on, it adds a `CellChange` (old value from `GetValueDatabaseString`) inside the existing loop, just before `SetValueFromDatabaseString`.
    - After a successful write it records the step.
    - Mergeable steps get the key `dataLabel|<count>:<FNV-1a hash of the IDs>` (`UndoFilesKey`).
  - **Callers (DataEntryHandler):**
    - Overview edit: `"Edit <label> (<n> files)"`, or "1 file"; mergeable.
    - `"Copy to all: <label>"`, `"Copy forward: <label>"` and `"Propagate from last value: <label>"`: never merge.
    - Propagate-from-last afterwards sets the control, which writes the same value to the current file. That's a no-op, so nothing extra is recorded.
  - **Sealing:** `TimelapseWindow.ThumbnailGridVirtualized_SelectionChanged` seals, so a new Overview selection starts a new step.
  - **Checked in the app** (scratch 20-image copy; scripts `p14check.ps1`, `p14overview.ps1`):
    - Copy to all recorded 19 cells (the first file already had the value, so it was correctly dropped as a no-op).
    - Copy forward from file 3 recorded 17 cells.
    - In the Overview, 4 files selected and Species set twice gave one 4-cell step (merged). Then 1 other file selected and Species set gave a new step.
  - **Timed** (100,000-file copy; script `copyall100k.ps1`; same build with `TIMELAPSE_UNDO=1` and `0`):

    | | Undo on | Undo off |
    |---|---|---|
    | In-memory loop (ms) | 993, 876, 896 | 972, 875, 865 |
    | Median | 896 | 875 |

    - That's about +2.4%, within the < 5% target and near run-to-run noise. The baseline was 898 ms.
    - The database write is unchanged (about 240 ms).
    - Private memory after three Copy to all runs (300,000 recorded cells): 469 MB on, 468 MB off. The expected ~10 MB doesn't show above noise.
  - **Still to do:** the status-bar note when a step is too large to undo is in P1.7.

### P1.5 Grouped actions
- **What:**
  - `UndoHistory.BeginGroup(name)` collects the steps recorded by QuickPaste, Copy previous values, and Restore defaults into one step.
  - **Catch:** these set controls, whose writes are deferred via `BeginInvoke(Send)`, so the writes run *after* the calling method returns. The group must close after the queued writes, using the pending-write counter: it closes when the count reaches zero, or on a later `BeginInvoke` at `Background` priority.
- **Risk: Medium–High.** If the group closes too early, an action splits into several undo steps. That's annoying but not harmful. The bigger risk is copy previous values in the Overview or other paths I haven't traced, which this step will check one by one.
- **Auto:** harness test of a group with deferred recordings.
- **Hand:** H4.
- **Done (2026-11-26):**
  - **DataEntryHandler:**
    - A counter `pendingEditWrites`, incremented in `UpdateRowsDependingOnThumbnailGridState` before its `BeginInvoke` and decremented when the write task completes. Its continuation now always runs (it logged faults only before) and still logs faults.
    - `UndoWaitForPendingEditsAsync()` polls every 10 ms until the count is 0. P1.6 reuses it.
    - `UndoBeginGroup(name)`, and `UndoEndGroupAfterPendingEdits()`, which posts at Background priority, waits for pending writes, then calls `EndGroup` and notes it in the timing log.
  - **Callers:**
    - `QuickPasteEntryPasteIntoDataControls`: "QuickPaste: <title>".
    - `CopyPreviousValues_Click`: "Copy previous values".
    - `MenuItemRestoreDefaultValuesAsync`: "Restore default values". Its direct writes now pass the name (`UpdateFileAsync(..., undoName)`, or `UpdateFiles(..., new UndoRequest(undoName))` in the Overview), so they're recorded into the group. Setting the control afterwards writes the same value again, which is then a no-op. This answers the P1.0 note about a possible second write: yes, it happens, and it's now harmless.
  - **Checked in the app** (scratch copy; `setqp.py` writes a test QuickPaste item "Test QP" into the scratch database; script `p15check.ps1`):
    - The QuickPaste (Species, Note0, Flag0) gave 1 step of 3 cells.
    - Copy previous values gave 1 step of 2 cells (Species already matched).
    - Restore defaults gave 1 step of 3 cells.
    - Each group was recorded about 50 ms after its last write.
    - Repeated writes of the same value showed as `recorded=False` (no-op), as intended.

### P1.6 Applying undo and redo
- **What:** the apply sequence above: wait, check, write, update memory, refresh.
- **Risk: High.** This is the only step that writes data the user didn't directly type. Safeguards:
  - the check-before-apply (step 2),
  - a single transaction,
  - the semaphore,
  - refusing (and clearing the history) on any mismatch.
  
  If the check is ever wrong, the result is a refused undo, not corrupted data.
- **Auto:**
  - On a copy of a test `.ddb`, run random sequences of recorded edits, undos and redos (1,000 operations). After each, compare the database with a simple model of the expected values.
  - Mismatch test: change a cell directly, then confirm undo refuses.
- **Hand:** H5 and H6.
- **Done (2026-11-26), together with P1.7:**
  - **Data side, in `Database/FileDatabaseUndo.cs`:** `UndoApplyAsync(step, isUndo)` returns `UndoApplyResult` (Applied, Changed or Failed), and runs under `_fileTableWriteSemaphore`.
    1. **Check:** `UndoCellsHoldExpectedValues` reads every cell from the **database**, with `SELECT Id, CAST(<field> AS TEXT) … WHERE Id IN (…)` in chunks of 500. Each must equal the step's new value (for undo) or old value (for redo), with null treated as empty; a missing row counts as changed.
      - **Changed from the plan:** the check originally read rows in memory from `FileTable`. Testing showed that misses changes written to the file from outside, and the in-app test overwrote such a change, so it now always reads the database. `CAST` is needed because the DateTime column is declared `DATETIME`, which the SQLite library would otherwise convert to a date.
    2. **Write:** `UndoBuildUpdateStatements` makes one `UPDATE DataTable SET <field> = '<value>' WHERE Id IN (…)` per field and value, in chunks of 500. All statements run in one `ExecuteNonQueryWithRollback` transaction, with the usual retry dialog.
    3. **In memory:** for each cell, `FileTable.Find(id)?.SetValueFromDatabaseString(...)`.
    4. **History:** `UndoHistory.UndoApplied` or `RedoApplied`.
  - **Window side, in the new `TimelapsePartialClasses/TimelapseUndo.cs`:** `UndoOrRedoAsync(isUndo)`.
    - It does nothing while busy or while another undo is running.
    - It waits for queued edits (`DataHandler.UndoWaitForPendingEditsAsync`), then seals.
    - With nothing to undo or redo, it shows "Operation is not undoable" beside the cursor (`ToastNotifier.ShowInformationByCursor`).
    - Option A: a single-file step in the single view shows that file first (`UndoShowStepFileIfNeeded`).
    - After applying, it refreshes: `FileShow(currentRow, true)` in the single view, or `DataEntryControls.SetEnableState(MultipleImageView, selectedCount)` in the Overview. The status bar says "Undid: <name>" or "Redid: <name>".
    - **If Changed:** it clears the history, shows the notice, and explains in the status bar.
    - **If Failed:** it clears the history and explains in the status bar.
  - **Checked in the app:** script `p16check.ps1` gave 13 of 13 PASS on the scratch copy, and `p16overview.ps1` passed.
    - The empty history shows the notice, and the menu items are greyed out.
    - Species, then the typed note, are undone in turn; the note is undone as one step and shown on screen.
    - Ctrl+Y and Ctrl+Shift+Z redo.
    - Undo from file 10 went back to file 5.
    - Undo of Copy to all restored every file's own value.
    - A change written to the file from outside made undo refuse, changing nothing, with the notice, the status message, and the history cleared.
    - Ctrl+Z while typing in Note0 undid the typed text.
    - The DateTime picker edit was undone.
    - The Overview undo of a 4-file Species change restored each file's own value.
    - **Not checked automatically:** the Overview's Species box display after undo (its value isn't readable through UI Automation). Covered by hand test H3.

### P1.7 Menu and shortcuts
- **What:**
  - Add Edit → **Undo [name]** and **Redo [name]** at the top of the Edit menu. They're enabled in `Edit_SubmenuOpening`, and disabled when empty or while the busy indicator shows.
  - Add Ctrl+Z, plus Ctrl+Y and Ctrl+Shift+Z, in `TimelapseKeyboardShortcuts.cs`.
  - **Focus rule:** if keyboard focus is in a text box that has its own undo available (`TextBox.CanUndo`), let WPF handle Ctrl+Z. Otherwise Timelapse undoes.
- **When there's nothing to undo or redo** (Saul, 2026-11-26):
  - Undo and Redo are greyed out in the Edit menu. That includes after an operation that isn't undoable, since it clears the history (P1.8).
  - If the user presses Ctrl+Z (or Ctrl+Y / Ctrl+Shift+Z) anyway, show a brief notification attached to the cursor: **"Operation is not undoable"**. Use the existing `ToastNotifier.ShowInformationByCursor(message)` (`Util/ModernNotifications.cs`, held by `TimelapseWindow.ToastNotifier`; it closes after 3 seconds by default).
  - Use the same notification when an undo is refused by the check-before-apply (P1.6), with a fuller explanation in the status bar.
- **Risk: Medium.** Possible key conflicts with existing shortcuts (Ctrl+D is already duplicate, and Ctrl+Z, Y and Shift+Z are currently free). Also the focus rule inside the toolkit's controls, such as the IntegerUpDown text part and the combo boxes.
- **Auto:** build and check the shortcut table for clashes.
- **Hand:** H7.
- **Done (2026-11-26):**
  - **`TimelapseWindow.xaml`:** `MenuItemUndo` ("_Undo", Ctrl+Z), `MenuItemRedo` ("Re_do", Ctrl+Y, since R is taken by Restore defaults) and a separator, at the top of the Edit menu.
  - **`Edit_SubmenuOpening` calls `UndoSetMenuItems`,** which names the step ("Undo Edit Species", with underscores doubled) and greys out the items when there's nothing to act on, while busy, or while an undo is running.
  - **Shortcuts:** `Handle_PreviewKeyDown` handles Ctrl+Z, Ctrl+Y and Ctrl+Shift+Z.
    - **Focus rule, changed from the plan:** the data entry fields already pass every Ctrl key to `Handle_PreviewKeyDown` and mark it handled (`DataEntryControl.Do_PreviewKeyDown`). So their own text undo has never been reachable, and the planned "leave Ctrl+Z to the text box" rule made Ctrl+Z do nothing there.
    - Now, in data entry fields (`forceSendToMainWindow || DataEntryControls.IsKeyboardFocusWithin`), Ctrl+Z is always Timelapse's undo. Typing is merged, so that undoes the typed value.
    - Elsewhere, e.g. the Find box, a text box that can undo keeps the key.
    - **H7 is updated accordingly:** in a data entry field, Ctrl+Z undoes the field's typed value as a whole.
  - **No shortcut clashes:** the existing Ctrl shortcuts are F, D, Shift+D, Space and the QuickPaste digits.
  - **Status-bar note for a step too large to undo** (Saul's choice over a dialog): `FileDatabase.UndoRecord` shows it when `Record` rejects a step larger than `MaximumCells`. A group that overflows isn't reported, as it would need an Overview QuickPaste over more than 2 million cells.

### P1.8 Clear the history after operations that aren't recorded
- **What:** call `UndoHistory.Clear(reason)` when each of these finishes:
  - Opening or closing an image set (automatic through ownership), adding images.
  - Merge, check-in/out, recognition import, deleting old recognitions.
  - Deleting files or data, Folder editor, Find missing file/folder, check and correct folders.
  - Every bulk dialog and the date corrections, until Phase 1.5 records them.
  - CSV import, CamtrapDP populate, template change, the SQLite console (when it closes), renaming the database.
- **Risk: Medium.** Missing a site leaves stale steps, but the check-before-apply catches those and refuses. To find every site, list all callers of `UpdateFiles(List<…>)`, `ExecuteNonQueryWithRollback`, `Insert`, `DeleteFilesAndMarkers` and `UpdateRelativePathByReplacingPrefix`, and confirm each one either records or clears.
- **Auto:** a grep checklist recorded in this file. Harness: a stale step is refused after a direct database change.
- **Hand:** H8.
- **Done (2026-11-26):**
  - **Rule, from Saul's note:** any operation that changes data and isn't recorded clears the history, so Undo and Redo are greyed out and Ctrl+Z shows "Operation is not undoable".
    - **Changed from the plan:** this includes **adding or deleting markers** and **editing folder data**. The plan's H10 had kept history across marker clicks, but Saul's rule takes precedence. H10 is updated: after placing a marker, Undo is greyed out.
  - **Most clears are inside the low-level write methods,** so new callers are covered automatically:
    - `UpdateFile` (sync).
    - `UpdateFileAsync` when no `undoName` is given: marker-driven counter changes.
    - `UpdateFiles(List<ColumnTuplesWithWhere>, busy, isRecordedForUndo = false)`. The new parameter is true only from `DateTimeUpdate`. This covers CSV import, every populate dialog (metadata, dates, episodes, GUID, dark, CamtrapDP, recognition fields via `RecognitionsWriteFieldData`), re-read dates, find missing file, and the delete dialog's flag updates.
    - `UpdateFiles(ColumnTuplesWithWhere)`, which covers check-and-correct folders, and `UpdateFiles(ColumnTuple)`.
    - `UpdateFilesCore` when no `UndoRequest` is given.
    - `UpdateSyncMarkerToDatabase` (and so `MarkersUpdateMarkerRow`), `UpdateMarkers`, `MarkersTryInsertNewMarkerRow` (only when it inserts), `MarkersRemoveMarkerRow`.
    - `UpdateAdjustedFileTimes` and `UpdateExchangeDayAndMonthInFileDates` (all date corrections), `UpdateRelativePathByReplacingPrefix` (folder editor).
    - `AddFiles` (adding images, duplicating a record, extracting a video frame), `DeleteFilesAndMarkers`.
    - `MetadataTablesAndDatabaseUpdateValue`, `MetadataUpdateFolderDataPath`, `PopulateRecognitionTablesFromRecognizerAsync`.
  - **Explicit clears:**
    - `MetadataDataEntryHandler`, before its direct `Database.Update` of a folder-data field.
    - `MenuItemCheckInDatabases_ClickAsync`, after the merge dialog, whatever its result.
  - **Deliberately not cleared:**
    - `MetadataTablesAndDatabaseUpsertRow`, which also creates a folder's default row automatically when the folder is first shown. Clearing there would wipe the history just by navigating.
    - Undo's own writes go straight through `Database.ExecuteNonQueryWithRollback`, so they don't clear.
  - **Not data, so not cleared:**
    - The SQLite console only shows the statements Timelapse runs; it doesn't execute any of its own.
    - `RecognitionSelector` writes only temporary counting tables.
    - The CamtrapDP scientific-name upgrade and the template editor change the template, not file data.
    - Opening or closing an image set starts a new `FileDatabase`, and so a new history.
  - **Known side effect:** `DataRowExtensions` calls `UpdateFile` to repair an invalid date when it reads one, which clears the history. That's rare, and harmless apart from losing undo.
  - **Grep checklist,** to re-run when the code changes: every caller of `UpdateFiles(`, `UpdateFile(`, `UpdateFileAsync(`, `UpdateAdjustedFileTimes`, `UpdateExchangeDayAndMonthInFileDates`, `UpdateRelativePathByReplacingPrefix`, `DeleteFilesAndMarkers`, `AddFiles`, the `Markers*` writers, the `Metadata*` writers, `PopulateRecognitionTablesFromRecognizerAsync`, and direct `Database.Update/Insert/Execute*` outside `Database/`. All were reviewed on 2026-11-26.
  - **Checked in the app** (`p18check.ps1`): after an edit, Undo was "Undo Edit Note0". Duplicating the record (20 to 21 rows) greyed it out. Ctrl+Z then showed "Operation is not undoable" and changed nothing.

### P1.9 After-timing, hand tests, cleanup
- **What:**
  - Run the timing script again with undo on (`TIMELAPSE_UNDO=1`) and off (`=0`), and compare with the P1.0 baseline.
  - Final test: repeat T3, T4 and T8 on a copy of a 1,000,000-file set, with undo on and off.
  - Ask Saul again whether the 100-step and 2-million-cell limits should be lowered, given the measured memory.
  - Run every hand test.
  - Remove the switches or make them debug-only, and update this file.
- **Risk: Low.**

## Phase 1.5 plan: bulk dialogs, CSV import, date corrections

Written 2026-11-26, after a survey of the code. The steps are numbered B0–B6, so they don't clash with the earlier P1.5 (grouped actions).

### What is covered

| Operation | Where it writes | How its rows are identified |
|---|---|---|
| Populate fields from metadata (all fields, and dates only) | `FileMetadataPopulateAll`, `FileMetadataPopulateDatesOnly` → `UpdateFiles(List<ColumnTuplesWithWhere>)` | ID |
| Populate a field with episode data | `PopulateFieldWithEpisodeData` → same | ID |
| Populate a field with GUIDs | `PopulateFieldWithGUID` → same | ID |
| Dark image classification | `DarkImagesThreshold` → same | ID |
| CamtrapDP data fields | `PopulateCamtrapDataFields` → same | ID |
| Reread dates from files | `DateTimeRereadFromFiles` → same | ID |
| CSV import | `CsvReaderWriter.TryImportFromCsv` → same | **File and RelativePath, or File only** (one CSV row can match several database rows) |
| CSV import of duplicate records | `CsvReaderWriter.UpdateDuplicatesInDatabase` → same | ID |
| Date corrections: fixed, linear, daylight saving | `UpdateAdjustedFileDates` (its own `Database.Update`) | ID |
| Date correction: swap day and month | `UpdateExchangeDayAndMonthInFileDates` (its own `Database.Update`) | ID |
| Populate a field with recognition data, detection counts, categories or bounding boxes (found during B1) | `PopulateFieldWithRecognitionData` → `RecognitionsWriteFieldData` → `UpdateFiles(List<ColumnTuplesWithWhere>)` | ID |

**Still not recorded** (they keep clearing the history, as decided in the analysis):
- deleting files, and **Delete data** ("Only the data associated with…"). Saul asked to include Delete data, but it turned out not to empty fields: it removes the files' rows from the database, with their markers (`DeleteFilesAndMarkers`). Undoing it would mean re-inserting rows and markers, which the field-change model can't do. It's a candidate for Phase 2 or the snapshot feature.
- `DeleteImages`' own `UpdateFiles` call, which only clears the Delete flag after files were moved away (not undoable, since the files themselves moved),
- locating missing files (`TimelapseMenuEdit`, matched by RelativePath and File),
- folder checks (`TimelapseCheckAndCorrectFolders`),
- recognition imports (`FileDatabasePopulateRecognitions`).

### Design
- **Old values are read from the database, not from memory.** There are two reasons:
  - many callers change the in-memory row before building the update (for example, the date corrections call `image.SetDateTime` first);
  - CSV import can change rows outside the current selection, which aren't in memory.
- **How the reading is done:** read immediately before the write, in batches of 500 IDs, with `SELECT ID, CAST(col AS TEXT) … WHERE ID IN (…)`. This is the same form the undo check already uses.
- **New values** are recorded as `ColumnTuple.Value`, which is the exact text written to the database. This needs confirming for DateTime, Boolean and numeric tuples in B2.
- **Updates matched by File and RelativePath** (CSV import) are first resolved to IDs. One query of `ID, File, RelativePath` over the whole table builds a lookup, which also finds every row a File-only match changes.
- **One step per dialog run,** named e.g. "Populate from metadata: Species (4,210 files)", "CSV import (12 fields, 48,000 files)" or "Date correction: daylight saving (3,100 files)".
- **Recording happens only after a successful write.** A cancelled or failed write records nothing, but the history is still cleared, as now.
- **Too large to undo:** a step over the 2,000,000-field limit isn't recorded, and the history is cleared with the existing status-bar note. Nothing is read in that case: the field count is known before reading.
- **Undoing a bulk step reselects the files** (`FilesSelectAndShowAsync`), as the dialogs themselves do afterwards. Their changes can affect which files are selected and their sort order, which a plain refresh of the current file wouldn't show.
- **Background threads:** these writes run inside `Task.Run`. The history is already thread-safe, but the status-bar note and the undo timing must be marshalled to the UI thread.

### B0. Timing instrumentation and baseline for bulk operations
- **What:** add `UndoTiming` around `UpdateFiles(List<ColumnTuplesWithWhere>)`, `UpdateAdjustedFileDates` and `UpdateExchangeDayAndMonthInFileDates`, timing the write and, later, the capture separately. Then run a baseline with no recording on the 100,000-file copy:
  - CSV import of 1 field and of 10 fields,
  - Populate with GUIDs,
  - a fixed date correction.
  
  Do the same with CSV import (1 field) on the 1,000,000-file copy.
- **Who runs it:** I can drive CSV import by automation. The dialogs are easier for Saul to run by hand, using the timing switch.
- **Risk: low.** Timing only, with no effect unless the switch is set.
- **Done (2026-11-26):**
  - **Timing lines:** "Bulk update database write" in `UpdateFiles(List<ColumnTuplesWithWhere>)`, "Date correction database write" and "Swap day and month database write". Each covers the first attempt only, as in P1.0.
  - **Automation:** new scripts in `UndoTiming/scripts`:
    - `launch.ps1` opens a test copy in a build, answers the start-up dialogs, runs a step script and closes;
    - `bulk.ps1` has helpers for menus, dialogs and combo boxes;
    - `csvrun.ps1` runs CSV imports;
    - `explore_bulk.ps1` lists a dialog's controls.
    
    The GUID, episode and fixed-correction dialogs were opened and their controls listed. Driving them fully looks feasible, but wasn't needed (see below).
  - **Test CSVs:** `C:\Users\saulg\Desktop\TestSets\UndoTimingCsv\`. They change 1 field (`csv1field_A/B`) or 10 Note fields (`csv10fields_A/B`) in all 100,000 files of the 100k copy. A and B have different values, so alternating them always changes the data.
  - **Baseline, undo off** (`TIMELAPSE_UNDO=0`), 100k copy on the SSD:

    | CSV import | Overall (menu to "CSV file imported") | Database write |
    |---|---|---|
    | 1 field, 100,000 files | 15.1, 14.9, 14.9 s | 1,202, 1,170, 1,039, 1,026 ms (four runs) |
    | 10 fields, 100,000 files (1,000,000 values) | 16.1, 16.6, 16.7 s | 1,049, 1,050, 1,070 ms |

    Most of the overall time is reading and checking the CSV, then reselecting. The write is about 1 s.
  - **Decision (Saul, 2026-11-26):** skip the other baselines unless the timing is genuinely uncertain. All bulk operations share the new capture code, and CSV import is its worst case (the most values, plus resolving rows by File). So only CSV import is timed again in B6, on these same files.

### B1. Identify the rows of an update
- **What:**
  - `ColumnTuplesWithWhere` keeps the ID when its where clause is built from one (`SetWhere(long)` and the ID constructor).
  - A helper resolves File/RelativePath matches to IDs with one query.
  - No behavior change.
- **Risk: low.** An update whose rows can't be identified isn't recorded, and clears the history as before.
- **Auto test:** the model test project checks ID capture and resolution, including a File-only match that hits two rows (duplicates).
- **Done (2026-11-26):**
  - **Recording which rows a Where clause selects:** `ColumnTuplesWithWhere` now has `WhereId`, `WhereFile` and `WhereRelativePath`, set by each `SetWhere`. They are null for Where clauses that select by other columns.
  - **New `Undo/UndoRowMatcher.cs`,** with no WPF dependencies. Its `Match` turns each update into the IDs it changes:
    - By ID, the ID is used as given.
    - By File (and RelativePath), rows are matched by ordinal comparison, as SQLite's `=` does on text. NULL never matches.
    - The whole table's ID, File and RelativePath are read once, and only if needed.
    - An update with neither an ID nor a File makes the whole result null, meaning "can't record".
  - **`FileDatabase.UndoResolveRows`** supplies that table read.
  - **Model tests:** 11 new checks, 41 in all, passed. They cover ID, File plus RelativePath, case sensitivity, File-only duplicates, File-only across folders, no match, NULL RelativePath, a single read, no read for ID-only updates, and the unidentifiable case.
  - Built with 0 errors. Not used by anything yet, so there's no behavior change.

### B2. Capture and record in `UpdateFiles(List<ColumnTuplesWithWhere>, …, UndoRequest)`
- **What:**
  - A new optional `UndoRequest` parameter. When it's given: count the fields, read their old values (batched), write, then record one step.
  - Without it, behavior is unchanged (the history is cleared).
  - `DateTimeUpdate`'s existing `isRecordedForUndo` keeps working.
- **Risk: medium.**
  - The extra read costs time, and B0 and B6 measure it. If it's too slow for large updates, read the whole table's columns in one query instead of batches of IDs.
  - Text forms of values: a value recorded in a different form from the one stored would make the undo check refuse. B2 checks each `ColumnTuple` type against what the database returns.
- **Auto test:** on a scratch copy, run a populate (GUID) through automation, then undo and redo. The values match the database before and after, both in memory and on disk.

### B3. Record the populate dialogs and dark classification
- **What:** pass an `UndoRequest` from:
  - `FileMetadataPopulateAll` and `FileMetadataPopulateDatesOnly`,
  - `PopulateFieldWithEpisodeData` and `PopulateFieldWithGUID`,
  - `PopulateCamtrapDataFields`,
  - `DarkImagesThreshold`,
  - `DateTimeRereadFromFiles`.
- **Risk: low to medium.**
  - Each dialog is a one-line change, but some write in more than one place. For example, PopulateAll clears fields and then fills them, in the same list. Each run must produce exactly one step.
  - CamtrapDP changes several fields per file, which counts towards the field limit.
- **Hand test:** H13 below.

### B4. Record CSV import
- **What:** both `TryImportFromCsv` and `UpdateDuplicatesInDatabase`. A CSV import that also adds or removes duplicates uses both, and becomes one undo group.
- **Risk: medium.**
  - CSV import is the largest bulk operation: 20 columns × 100,000 rows reaches the field limit. Above it, the import stays not undoable, with the status-bar note.
  - The ID resolution query must use the same matching rules as the import, including case and trailing slashes in RelativePath.
- **Auto test:** import a CSV that changes 2 fields on the 100,000-file copy, undo, then compare the database with a copy taken before the import, using a column-by-column diff. Redo, and compare with the copy taken after the import.

### B5. Record the date corrections
- **What:**
  - `UpdateAdjustedFileDates` (fixed, linear and daylight saving) and `UpdateExchangeDayAndMonthInFileDates` capture the old DateTime values from the database and record one step.
  - The 1-second "no change" filter stays, so unchanged files aren't recorded.
  - A cancelled correction records nothing.
- **Risk: medium.** These change the in-memory rows before writing, so after an undo, the in-memory rows must be set back too. The existing apply code does this for rows it finds in `FileTable`.
- **Hand test:** H14 below.

### B2–B5 as done (2026-11-26)
- **Capture and record** (`FileDatabaseUndo.cs`):
  - `UndoCaptureBulk(updates, undo)` resolves the rows (B1). It builds each field's new value in write order, so a field written twice keeps the last value. It refuses steps over the field limit before reading anything. It then reads the old values from the database with `UndoReadValues`.
  - `UndoReadValues` reads every field involved in one query per 500 files. When an update covers at least 5,000 files and at least half the table, it reads the whole table once instead.
  - A failed read, or a missing file, means "don't record", and the history is cleared. Recording only part of an update would make its undo partial.
  - `UndoRecordBulk` names the step "<name> (N files)" and marks it `ReselectAfterApplying`. Undo and redo of such a step then reselect the files (`FilesSelectAndShowAsync`), as the operation itself did afterwards.
  - Timing lines: "Bulk update undo capture" and "Bulk update undo record".
- **Wiring:**
  - `UpdateFiles(List<ColumnTuplesWithWhere>, busyTimeoutMs, isRecordedForUndo, undo)` captures when `undo` is given. Otherwise it clears the history, as before.
  - `UpdateAdjustedFileTimes` and `UpdateExchangeDayAndMonthInFileDates` take an optional `UndoRequest` the same way.
  - **Names passed:**

    | Name | Where |
    |---|---|
    | "Populate from metadata" | `FileMetadataPopulateAll` |
    | "Populate dates from metadata" | `FileMetadataPopulateDatesOnly` |
    | "Populate episode data" | `PopulateFieldWithEpisodeData` |
    | "Populate GUIDs" | `PopulateFieldWithGUID` |
    | "Dark classification" | `DarkImagesThreshold` |
    | "Populate CamtrapDP fields" | `PopulateCamtrapDataFields` |
    | "Re-read dates from files" | `DateTimeRereadFromFiles` |
    | "Populate from recognitions: <field>" | `RecognitionsWriteFieldData` |
    | "Date correction: fixed amount", "daylight saving", "clock drift" (both paths), "swap day and month" | the date corrections |
    | "CSV import" | both writes in `CsvReaderWriter` |

- **Groups (one undo step per action):**
  - CSV import writes its rows, then each set of duplicates separately, so `MenuItemImportFromCsv_ClickAsync` wraps the import in an undo group.
  - The ambiguous-dates dialog swaps each date range separately, so its loop is wrapped in a group too.
  - `UndoStep.Merge` takes a group's first step as it is (fast for a large import), and a group reselects if any step in it does.
- **Undo check made faster:** `UndoCellsHoldExpectedValues` now uses `UndoReadValues` (all fields per query, or one whole-table read), instead of one query per field per 500 files.
- **Model tests:** 44 pass (3 new for groups of bulk steps).
- **Automated check on the 100k copy** (`b4check.ps1`, with `fingerprint.py` hashing the CSV's fields in the database):
  - Import the 10-field CSV with undo on.
  - Ctrl+Z: the database matches its state before the import exactly.
  - Ctrl+Y: it matches the CSV exactly.
  - Passed three times, importing B, then A, then B.
- **Timing, the same 10-field import of 100,000 files** (1,000,000 values; baseline 16.1–16.7 s):

  | Build | Overall | Capture | Write | Record | Undo | Redo |
  |---|---|---|---|---|---|---|
  | First version | 18.2 s | 1,265 ms | 1,160 ms | — | 17.2 s | 16.2 s |
  | With whole-table reads | 18.3 s | 999 ms | 1,134 ms | — | 14.2 s | 14.2 s |
  | With the group fast path | **17.8 s (+8%)** | 987 ms | 1,126 ms | 45 ms | **13.2 s** | **13.2 s** |

  The 1-field import changes a tenth as many values, so its capture should cost proportionally less. Per Saul's guidance, it wasn't timed again. The other operations use the same code on fewer values.

- **Busy indicator for long undos and redos** (Saul's request, 2026-11-26):
  - It's shown for steps of 10,000 values or more, and for all bulk steps. 10,000 is the same threshold as the indicator in `UpdateFilesCore`. Bulk steps are included because they reselect afterwards.
  - It looks like the one `UpdateFilesCore` uses for large updates: indeterminate, with Cancel disabled and reading "Please wait...". As usual, it only appears if the work takes longer than a moment.
  - **Messages by stage:**
    - "Undoing '<name>'. Checking that its N values haven't been changed since...",
    - then "...Updating the database...",
    - then "...Updating the files...".
    - For bulk steps, the reselect then shows its own "Selecting … from the database" message.
  - `UndoApplyAsync` reports the stages through an optional callback (`UndoApplyStage`), called on the UI thread between its background parts.
  - Built; not yet seen running.

### B6. After-timing, hand tests, cleanup
- **What:**
  - Rerun the B0 timings with undo on and off.
  - Saul's hand tests H13–H15.
  - Then remove the `TIMELAPSE_UNDO` and `TIMELAPSE_UNDO_TIMING` switches if Phase 2 doesn't need them, and revisit the 2,000,000-field limit.
- **Target:** a bulk operation with undo on takes no more than about 10% longer than with undo off. If it takes longer, decide with Saul whether that's acceptable for that operation.

### Hand tests for Phase 1.5
- **H13, populate dialogs:** run each populate dialog and dark classification on a copy, then press Ctrl+Z. Every changed file returns to its previous value, including files whose value was empty. Ctrl+Y restores the dialog's values. The Undo Stack shows one row per dialog run.
- **H14, date corrections:** apply a fixed correction of +1 hour, then undo; all dates are back as they were. Do the same for linear, daylight saving, and swap day/month. Undoing a correction that skipped some files leaves those files unchanged.
- **H15, CSV import** (the automated check above covers undo and redo on 100,000 files; this checks it by eye):
  - Export a CSV, change two columns in a spreadsheet, import it, then undo: the data is back as it was, including in files outside the current selection. Redo reapplies it.
  - An import too large to undo says so in the status bar, and Undo is greyed out.

## Phase 2 plan: markers, folder data, duplicate records, extract frame, Delete data

Written 2026-11-26 after a survey of the code.

**Saul's answers (2026-11-26):**
1. One undo step per marker.
2. Extract frame: (a), so undo moves the .jpg to the DeletedFiles folder and redo moves it back.
3. Deleting files: leave it for now, and try it at the end.
4. Folder data typing saves when the edit is complete.
5. Follow the plan as suggested: markers first (P2.0–P2.2), then check in with Saul before P2.3–P2.5.

### What is different from Phases 1 and 1.5
Everything undoable so far is a list of field changes in the main data table, keyed by file ID (`CellChange`). Phase 2 needs two more things:
- **Other tables:**
  - the Markers table (one row per file, one point-list column per counter);
  - the folder-level tables (one table per folder level, keyed by the folder path, not an ID);
  - for Delete data and duplicates, the recognition tables (Detections, DetectionsVideo, Classifications).
- **Rows that appear or disappear:**
  - the first marker on a file adds its Markers row, and removing the last marker deletes it;
  - a duplicate record or extracted frame adds a data row;
  - Delete data removes data rows, and the database then deletes their markers and recognitions too (`ON DELETE CASCADE` on Detections; `DeleteFilesAndMarkers` deletes Markers rows itself).

### Survey: how each operation writes now

| Operation | Writes | Now |
|---|---|---|
| **Add a marker** (`MarkableCanvas_AddMarker`) | the counter field (`UpdateFileAsync`, not awaited); the Markers row, inserted if it's the file's first marker (`MarkersTryInsertNewMarkerRow`), then its point list for that counter (`MarkersUpdateMarkerRow` → `UpdateSyncMarkerToDatabase`) | clears the history |
| **Remove a marker** (`MarkableCanvas_RaiseMarkerEvent`) | the counter field, decremented; the point list, or the whole Markers row when it was the file's last marker (`MarkersRemoveMarkerRow`) | clears the history |
| **Folder data edit** (`MetadataDataEntryHandler`, `MetadataTablesAndDatabaseUpdateValue`) | one field of a folder-level table, `WHERE FolderDataPath = ...` | clears the history |
| **Duplicate record** (`TimelapseDuplicates.DuplicateCurrentRecord`) | a new data row (`AddFiles`), inserted into the in-memory table after the original; copies of the original's detections and classifications | clears the history (via `AddFiles`) |
| **Extract video frame and create record** | a new .jpg file next to the video, then the same as a duplicate record | as above |
| **Delete data** ("Only the data associated with...", `DeleteImages` → `DeleteFilesAndMarkers`) | deletes data rows and Markers rows in one transaction; recognitions cascade; then VACUUM | clears the history |

### Design
- **A second kind of change, `RowChange`** (new file `Undo/RowChange.cs`, no WPF):
  - **Fields:** `Table`, `KeyColumn`, `Key` (an ID or a folder path, as text), `Before` and `After`.
  - **Before and After** are each a dictionary of column → value, or null. **Before = null** means the row didn't exist (an insert), and **After = null** means it was removed (a delete). For an update, they hold only the columns changed.
  - **Undo:** removes inserted rows, re-inserts removed rows with their original IDs, and sets updated columns back.
  - **Redo** does the opposite.
  - The check before applying (as now) compares the row's current values with After for undo, or Before for redo. A row that should be missing must be missing.
- **`UndoStep` gets an optional list of row changes** alongside its field changes. The field changes stay a compact list, as most steps have no row changes, so typing and Copy to all are unaffected.
- **Limits:** each column value in a row change counts as one field towards the 2,000,000 limit.
- **Applying:**
  - Field changes and row changes are written in one transaction.
  - Undo applies a step's row changes in reverse order. On re-insert, parent rows (data) come before child rows (markers, detections, then classifications). On removal, children come first.
  - The in-memory tables are then brought in line: the Markers list is reloaded, and for added or removed data rows the files are reselected (`ReselectAfterApplying`, as in Phase 1.5).
- **Recording:** each operation captures what it is about to change, from memory where that's reliable (the Markers list) or from the database (full rows for Delete data). It records one step after its writes succeed, using the existing undo groups where the writes are spread out (markers: counter plus point list).

### Steps

#### P2.0 Model: `RowChange`, and `UndoStep` holding row changes
- **What:** the class, merging rules, and counting towards the limits. Merging: steps with row changes don't merge, except folder-data typing (P2.3). No callers yet.
- **Risk: low.**
- **Auto:** model tests for counting, limits, groups with mixed changes, and undo/redo bookkeeping.

#### P2.1 Applying row changes
- **What:** `UndoApplyAsync` checks and writes row changes in the same transaction as field changes, ordered as above, with the busy indicator for large steps. Reload Markers, or reselect, afterwards.
- **Risk: medium.**
  - **Re-inserting rows with their original IDs:** IDs aren't reused by SQLite unless the highest ID was deleted. A re-insert can still fail if another row has taken that ID since; then the undo is refused, as with any change made since.
  - **Foreign keys:** detections need their data row present first.
- **Auto:** on a scratch copy, a hand-built step that deletes and re-inserts a data row with markers and detections. The database before and after is compared table by table.

#### P2.2 Markers
- **What:**
  - Adding or removing a marker becomes one undo step: "Add marker: <counter>" or "Remove marker: <counter>", made of the counter's field change plus the Markers row change, including inserting or deleting that row.
  - Uses an undo group, so the counter write, which isn't awaited, is included. Recorded from the in-memory Markers row, so there's no extra database read per click.
  - After undo or redo, the markers and counter are redrawn. Undo goes back to the file first (option A).
  - Saul's rule changes for markers: they would no longer grey out Undo.
- **Risk: medium.**
  - Marking is fast and frequent, so recording must add nothing noticeable per click. It only copies the row's point lists, which are short.
  - The counter write and the marker write are separate today, so a step must wait for both.
- **Hand test:** H16.

#### P2.0–P2.2 as done (2026-11-26)
- **Model:**
  - New `Undo/RowChange.cs`: Table, KeyColumn, Key, Before and After, with insert, remove and update meaning as designed.
  - `Then` combines two changes to the same row. Insert then update gives an insert with the new values; update then remove gives a remove of the original row; insert then remove gives no change.
  - `UndoStep` has an optional `RowChanges` list. It's combined per row when steps merge or are grouped, and its values count in `CellCount`, so the limits and the busy-indicator threshold cover them.
  - The two places that meant "field changes" now use `Changes.Count`: the Undo Stack tooltip, and showing a step's file.
  - Model tests: 55 pass, 11 of them new.
- **Applying:**
  - `UndoApplyAsync` now also checks row changes, each row with its own query: a row expected missing must be missing, and the columns set must hold the step's values.
  - It writes them in the same transaction as field changes. Undo does field changes first, then row changes in reverse; redo does row changes in order, then field changes. Each row becomes a DELETE, an INSERT (with its key) or an UPDATE of the columns changed.
  - After a step that touched the Markers table, it reloads the Markers list.
- **Markers:**
  - `MarkersTryInsertNewMarkerRow`, `MarkersUpdateMarkerRow` and `MarkersRemoveMarkerRow` record row changes, via `UndoRecordMarkerRowChange`, instead of clearing the history. An update records only the one counter's point list. `UpdateSyncMarkerToDatabase` now returns whether it saved.
  - If a marker write can't be saved, the history is cleared.
  - In `TimelapseMarkingAndCounting`, adding or removing a marker is an undo group, "Add marker: <counter>" or "Remove marker: <counter>". The counter write passes an undo name (`Edit <counter>`), and the group ends once that write, which isn't awaited, completes.
  - **Saul's rule (H10) no longer applies to markers:** they're undoable now, so they no longer grey out Undo.
  - Undo goes to the changed file (option A), also when a step changed only a Markers row.
- **Automated check** (`markercheck.ps1` and `markerdb.py`, on the Rundelview copy, Counter0, file 1), checking the database after each action. The counter started at 2, with no markers:
  - Placing 3 markers: counter 5, 3 markers.
  - Ctrl+Z ×3: (4, 2), (3, 1), then (2, 0) with the Markers row removed.
  - Ctrl+Y ×3: back to (5, 3), with the row re-inserted.
  - Right-click removal: (4, 2); Ctrl+Z restores (5, 3).
  - Three final undos left the copy as it started.
- **Not checked by the script:** whether the markers are redrawn correctly on screen. That's hand test H16.
- **Fix after Saul's test (2026-11-26):**
  - **Problem:** he added a marker, switched to the Overview, undid it, then returned to the full-size image, and the undone marker was still drawn until he navigated away and back.
  - **Cause:** in the Overview, undo only refreshed the fields. The shown file's own marker list (`markersOnCurrentFile`) wasn't reloaded, and returning to the same file doesn't reload it.
  - **Fix:** after any undo or redo that touched the Markers table, `UndoRefreshMarkersOfShownFile` reloads the shown file's markers and redraws them, in either view.
  - **That fix alone made things worse:** in the Overview the hidden image has no size, so the reloaded markers were drawn at zero size and never redrawn, and none showed on returning.
  - **Final fix:** `SwitchedToSingleImagesView` also reloads and redraws the shown file's markers once the image is laid out again (`Dispatcher.BeginInvoke` at Loaded priority).
  - **Checked:** a screenshot check (`overviewmarker.ps1`), then Saul by hand: "Works".

#### P2.3 Folder data edits
- **What:**
  - An edit of a folder-level field becomes a row change: the table, `FolderDataPath`, and the one column.
  - Typing merges into one step, as for file fields.
  - "Populate folder data" (`MetadataTablesAndDatabaseUpdateValue`) is recorded the same way.
  - Renaming or moving folders (`MetadataUpdateFolderDataPath`) stays not undoable.
- **Risk: low to medium.** The folder-data panel writes on every change, as the file fields did before d4c9ecb. Saving typed text when the edit is complete is a separate question (see question 4).
- **Hand test:** H17.

#### P2.3–P2.5 as done (2026-11-26)
- **P2.3 folder data:**
  - Question 4 was already the case: the folder-data panel saves Note, AlphaNumeric and number fields when focus leaves them, and commits on Enter, Escape and Tab.
  - `UpdateMetadataTableAndMetadataDatabase`, used by all panel fields and paste, and `MetadataTablesAndDatabaseUpdateValue`, used by the CamtrapDP taxonomic list, record a `RowChange` on the `Level<n>` table, keyed by `FolderDataPath`, instead of clearing the history. The step is named "Edit folder data: <label>". `MetadataDataEntryControl` gained an abstract `Label`.
  - Undo reloads that level's folder table, then redisplays the field. Setting the field to its reloaded value doesn't save again, since saving stops when the value is already the one held.
  - The Undo Stack window shows the field, its values and "Folder: <path>".
- **P2.4 duplicate and extract frame:**
  - `AddFiles(…, isRecordedForUndo: true)` keeps the history.
  - When the duplicate is complete, `UndoRecordFileRecordAdded` reads back its rows as inserts: data row, Markers row, Detections, and DetectionsVideo keyed by `DetectionID`. It records one step, "Duplicate record" or "Extract video frame", that reselects.
  - Extract frame also records a `FileSetAside` (new `Undo/FileSetAside.cs`): undo moves the .jpg to `DeletedFiles\<RelativePath>\`, and redo moves it back, after releasing the image cache's hold on it. If the move fails, the file stays where it is, with a status-bar note.
- **P2.5 Delete data:**
  - Only "Only the data associated with…" is recorded. Deleting the files too isn't, as decided (question 3).
  - `UndoCaptureFilesRemoved` reads the files' complete records before the delete, in batches of 500 files, children first. It refuses before reading if the file count × data columns is over the field limit.
  - `DeleteFilesAndMarkers(…, isRecordedForUndo)` now returns whether it saved. After the delete, the step "Delete data (N files)" is recorded, and it reselects.
- **Scale fixes for large row steps:**
  - `UndoStep.MergeRowChanges` uses a lookup instead of a search. A bug found by the model tests, where two changes that cancel out weren't dropped, is fixed.
  - The pre-undo check reads rows in batches of 500 keys, grouped by table and columns.
- **Recognitions:** undo clears `detectionDataTable`, so it's rebuilt from the database when next needed.
- **Changes after Saul's duplicate test (2026-11-26):**
  - **File names in the Undo Stack window:** steps that add or remove records now show the file names, taken from the recorded rows because the files may no longer be in the database. The tooltip lists the records added or removed.
  - **Which file is shown after undo or redo:** `UndoStep.FileToShowAfterUndo` and `FileToShowAfterRedo` say which file to show.
    - Duplicate and Extract frame: undo shows the original, redo shows the duplicate.
    - Delete data: undo shows the first file whose data was removed.
    - Before this, undoing a duplicate jumped to the last image, because the shown file no longer existed.
  - **No reselect for duplicate undo and redo:**
    - Duplicating deliberately avoids reselecting, which is slow with many files, so its undo and redo now don't reselect either.
    - `UndoUpdateFileTableRows` removes the duplicate's row from the in-memory file table, or re-inserts it after the original, read back with one query.
    - `UndoShowAfterFileTableChangedAsync` then resets the slider and episodes, and shows the file. In the Overview it reselects instead, since the grid shows the file table.
    - Delete data still reselects, as Delete data itself does.
  - **Undoing a duplicate raised `RowNotInTableException`:** the image cache still held the removed duplicate as its current file. Undo now releases the image cache (`TryInvalidate`) for every record a step removes, before applying it, while the row still has its data. This also fixed the same problem in Extract frame, which released the cache too late.
  - **Duplicating in the Overview wasn't recorded:**
    - It uses its own bulk method, `FileDatabase.DuplicateFilesAsync`, one transaction for all the selected files, which neither recorded nor cleared the history (a gap since Phase 1).
    - It now records one step, "Duplicate records (N files)", via `UndoRecordFileRecordsAdded`. `UndoStep.RecordInsertedAfter` maps each duplicate to its original, so redo in the single-image view re-inserts each one after its own original.
    - If the in-memory table falls out of step with the database, the history is cleared instead.
    - **Undo or redo in the Overview updates it in place, without reselecting** (Saul: reselecting is very expensive with many files):
      - `UndoUpdateFileTableRows` notes the positions it removed (before any removal) and inserted (once all are in). `UndoTakeFileTablePositionMap` turns them into an old-to-new position mapping; a removed position maps to the file that followed it.
      - The window passes that mapping to `TryUpdatePositionsAfterFileTableChanged`, split out of the Overview duplicate code, which updates the grid (`RefreshAfterFileTableInsertions`, which works for removals too), the current file, the dogear, the slider and the status bar.
      - It reselects only if that fails.
  - **Folder display (Saul):** the Undo Stack window shows a folder as a folder icon, the level's alias and the folder name, e.g. "📁 Station:Station4", via `UndoFolderDisplayName`. The tooltip adds the full folder path.
  - **Creating a folder's data is undoable** (Saul: "Click to edit data for this folder" wasn't on the stack):
    - `MetadataTablesAndDatabaseUpsertRow` records the inserted folder row (`UndoRecordFolderRowAdded`, keyed by `FolderDataPath`).
    - `AddMetadata_OnClick` wraps the creation and any CamtrapDP autofill in one undo group, "Create folder data: 📁 <alias>:<folder>", so they combine into a single row insert.
    - After undo or redo, `MetadataUI.RefreshAfterUndo(level)` calls `MetadataDataEntryPanel.RefreshAfterUndo`, which shows the fields with their values if the folder's data exists, or the "Click to edit…" button if it was removed. It builds the fields only when the row exists, so it never re-creates the data. The panel keeps its last location status for this.
    - CamtrapDP's automatic creation of the data package (`TryCreateMetadata`) goes through the same click handler, so it's recorded as a step too.
  - **Undo shows the tab where the change is** (Saul): `UndoShowTabOfStep` runs after a successful undo or redo.
    - A folder data step selects the Folder data tab and that level's tab (`MetadataUI.SelectLevelTab`).
    - A file step selects View images if the Folder data or Instructions tab is shown. The Data table is left as it is, since it shows file data too.
  - **Not a two-press undo:** Saul asked whether the first Ctrl+Z should only switch tabs, and the second undo. Decided against it: it makes the number of presses unpredictable, the same key would do two different things depending on the tab, and editors normally undo across views in one press. Instead:
    - **Go to the folder:** `UndoShowStepFolderIfNeeded` shows the first image in the changed folder (`FindFirstImageWithRootRelativePath`, as the folder buttons do) when the current image is in another folder at that level. Not in the Overview.
    - **Flash what changed:** `UndoFlashChangedFields` gives the fields a step changed the green paste flash. That covers the shown file's fields (any file in the Overview) and the folder's fields. Folder fields gained a paste flash (`MetadataDataEntryControl.FlashContentControl(FlashEnum)`), as they only had a short red flash before.
  - **Level tabs not switching, reproduced and fixed** on a copy of Saul's practice set (`C:\Users\saulg\Desktop\TestSets\PracticeImageSet-UndoCopy`, levels Project, Station, Deployment) with `folderundo.ps1` and `folderdb.py`:
    - **Real cause:** the tab switch was fine. When undoing the creation of Station2's data, the focused folder field lost focus and saved itself for a folder that no longer had data. The write changed nothing, but it was recorded as a new step, which cleared the redo history; undoing that phantom step was then refused and cleared the history. So the Level 3 edit could no longer be undone.
    - **Fix:** `UpdateMetadataTableAndMetadataDatabase` doesn't save when the folder has no data row.
    - **Ctrl+Z in a folder field is now Timelapse's undo,** as in the file fields; it used to be the text box's own undo. `UndoOrRedoAsync` first moves the focus out of the folder data (`UndoMoveFocusOutOfFolderData`), so typing still in a field is saved as a step and is the one undone.
    - **Getting the focus out took three tries:**
      - The image can't take the focus while Folder data is shown.
      - A cleared focus stops keys reaching Timelapse.
      - The window gives the focus back to its last focused element.

      So the method clears the focus, forgets the window's focused element, and then focuses the image if it's shown, otherwise the window.
    - **Moving the focus again during the tab switch, before the refresh,** re-saved stale text as a new step, so that was removed.
    - **Checked:** both orders (typed then Tab; typed with the cursor still in the field): undo 1 undoes the Station Name, undo 2 removes Station2's data, and undo 3 undoes the Deployment Name and switches to the Deployment tab. Redo all, then undo all via the menu, leaves the copy as it started.
- **Model tests:** 55 pass.
- **Automated Delete data check** (`deletecheck.ps1`, `filerecord.py`): the script didn't manage to drive the Delete dialog, so nothing was deleted. The file's record was unchanged, and a backup of the copy's database was taken first. Left to Saul's hand tests.

#### P2.4 Duplicate record and extract frame
- **What:** recorded as row inserts: the new data row, its copied detections and classifications, and its markers row if any. Undo removes them and reselects; redo re-inserts them.
- **The extracted .jpg** is handled as Saul decides (question 2).
- **Risk: medium.** The duplicate is inserted into the in-memory table at a particular position (after the original). Reselecting rebuilds that order, which needs checking with duplicate-aware sorting.
- **Hand test:** H18.

#### P2.5 Delete data
- **What:**
  - Before deleting, capture the full rows being removed: data rows, Markers rows, and Detections, DetectionsVideo and Classifications rows for those files, read from the database.
  - Undo re-inserts them with their original IDs, then reselects.
  - A Delete data run too large for the field limit stays not undoable, with the status-bar note.
- **Risk: medium to high.**
  - The most tables, and the largest steps: a full data row has about 40 columns.
  - The VACUUM that follows a delete doesn't change IDs, so re-inserting is safe. `ResetIDsAndVacuum` only runs when an image set is opened, and opening starts a new history.
- **Timing:** the capture adds a database read before the delete. Time it once, on deleting the data of 10,000 files on the 100k copy, since this is the one uncertain cost.
- **Hand test:** H19.

#### P2.6 Wrap-up
- Saul's hand tests H16–H20.
- Remove the `TIMELAPSE_UNDO` and `TIMELAPSE_UNDO_TIMING` switches.
- Revisit the 2,000,000-field limit, given Delete data's full rows and wide CSV imports.

### Hand tests for Phase 2 (proposed)
- **H16, markers:**
  - Add 3 markers to a counter, then Ctrl+Z three times. Each removes one marker, and the counter goes down by one each time.
  - Ctrl+Y adds them back at the same places.
  - Remove a file's only marker, then undo: the marker comes back.
  - Mark on file 5, go to file 50, then Ctrl+Z: Timelapse returns to file 5.
- **H17, folder data:** edit a folder-level field, then undo and redo. Type a word: one undo step.
- **H18, duplicates:** duplicate a record, then undo: the duplicate is gone, and the original keeps its data, markers and recognitions. Redo brings it back. Do the same with Extract video frame.
- **H19, Delete data:**
  - Mark files for deletion, choose "Only the data associated with...", then undo. The files' data, markers and recognitions are back.
  - Redo removes them again.
- **H20, mixed:** a sequence of a marker, a CSV import, a duplicate and a delete, undone all the way back, then redone forward.

### Questions for Saul
1. **Markers:** one undo step per marker (Ctrl+Z removes the last marker placed), or merge consecutive markers on the same file and counter into one step? **Recommended: one per marker.** At 100 steps, a long marking session keeps the last 100 markers undoable.
2. **Extract frame:** on undo, what happens to the extracted .jpg?
   - **(a) Move it to the DeletedFiles folder, and back on redo.** Recommended: it matches how Timelapse deletes files.
   - **(b) Leave it where it is.** But then "Add files to image set" would pick it up later.
3. **Deleting files** (not only their data) moves image files to DeletedFiles, as well as removing their rows. It could be made undoable too, by moving the files back and re-inserting the rows, but files on disk add risk. Include it in Phase 2, or leave it not undoable?
4. **Folder data typing** writes on every keystroke, as the file fields did. Should it also save when the edit is complete (the d4c9ecb approach), as part of P2.3?
5. **Order:** start with markers (P2.0–P2.2), since they bring the most everyday benefit, and check in with you before P2.3–P2.5?

## Timing tests

The aim is to show that **having undo available** costs nothing noticeable in routine work. The cost of performing an undo isn't measured here.

**Method:**
- The same build is run three ways: baseline (P1.0 build), undo on, and undo off.
- Set `TIMELAPSE_UNDO_TIMING=1` and read `%TEMP%\TimelapseUndoTiming.csv`.
- Compare **medians** of at least 20 repetitions, taking the first repetition separately (cold cache).
- Use a Release build, close other heavy programs, and run each test on the same image set.

**Thresholds** (worse than these means fixing or rethinking before continuing):

| Measure | Allowed added cost with undo on |
|---|---|
| Per-keystroke or per-choice edit, single view (T1) | < 0.2 ms median, and no change you can feel |
| Overview edit of 100 selected files (T2) | < 5% |
| Copy to all / Propagate, 10,000 files (T3) and the largest set available (T4) | < 5% of the in-memory loop, < 2% end to end |
| Date picker edit (T5) | < 0.2 ms |
| Navigation, file to file (T6) | No measurable change |
| QuickPaste / Copy previous / Restore defaults (T7) | < 1 ms per action |
| Loading and reselecting (T8) | No change (control test: undo doesn't touch these) |
| Memory after T4 | ≤ 40 bytes per recorded cell, released when the image set closes |

**Automated micro-benchmarks** (I run these): the P1.1 harness timings, and the P1.4 loop with and without capture on 500,000 synthetic rows.

**Timing script (Saul, in the running app):**
1. Copy a large test image set (100,000+ files if available) and use only the copy.
2. Open a Command Prompt and run:
   ```
   set TIMELAPSE_UNDO_TIMING=1
   set TIMELAPSE_UNDO=1
   "<path to the built Timelapse.exe>"
   ```
   For the undo-off runs, use `TIMELAPSE_UNDO=0`. For the baseline, run the P1.0 build.
3. **T1:** in the single view, type a 20-letter word in a Note field, choose 20 different values in a Choice field, and click a Flag 20 times.
4. **T2:** in the Overview, select 100 files and set a Choice field 20 times.
5. **T3:** select about 10,000 files, then use Copy to all on a Note field 5 times with different values. Do Propagate forward 5 times from the first file.
6. **T4:** select all files, then use Copy to all 3 times. Note the process memory in Task Manager before and after.
7. **T5:** change the date/time with the date picker 20 times.
8. **T6:** hold the right arrow key to move through 200 files.
9. **T7:** QuickPaste 20 times, Copy previous values 20 times, and Restore defaults 20 times.
10. **T8:** reselect all files 5 times (Select → Reselect).
11. Close Timelapse and send me the CSV, or tell me where it is. I'll compare the three runs and add the results below.

## Baseline results (2026-11-26, before any undo code)

**How it was run:**
- Claude drove the P1.0 Release build (commit a8e435b) through UI Automation, with `TIMELAPSE_UNDO_TIMING=1`.
- Raw data: `UndoTiming/baseline-2026-11-26.csv`.
- The automation scripts are in `UndoTiming/scripts`, to repeat the identical run after undo is added. They include `common.ps1` and `t1`, `t1choice`, `t2`, `t3`, `t4t8`, `t5t6`, `t7`, `t7qp`; the rest are exploration helpers. They need adjusting if the window layout or screen differs.

**Sets:**
- `D:\Rundelview` (5,092 files, HDD) for T1, T2, T3, T5, T6, T7. Saul has a backup of its database, since the run changed its data.
- `TestSets\UndoTiming100k` (100,000 files, no images) for T4 and T8.

**Deviations from the script:**
- T2 used Rundelview, because the Overview can't open on a set with no images. It used 104 selected files.
- T3 used all 5,092 Rundelview files instead of about 10,000.
- QuickPaste used Rundelview's existing item "QuickPaste #1".

**Results:**

| Test | Operation (files) | n | Median ms | Notes |
|---|---|---|---|---|
| T1 | Edit, single file (keystrokes, choices, flag; also the deferred writes from T7) | 416 | 111 | Almost all database write time on the HDD; range 0.4–1,880 |
| T5 | Date/time edit | 20 | 130 | |
| T6 | Show file (navigation) | 269 | 1.3 | p90 3.3 |
| T7 | QuickPaste (setting controls only) | 20 | 0.9 | Its writes are counted as Edits |
| T7 | Copy previous values (setting controls only) | 20 | 0.3 | Its writes are counted as Edits |
| T7 | Restore defaults | 21 | 712 | Writes each field one after another |
| T2 | Edit in Overview (104) | 20 | 260 | In-memory loop 0.56 ms; the rest is the database write |
| T3 | Copy to all (5,092) | 5 | 396 | In-memory loop 31.6 ms; database write 121–1,044 |
| T3 | Propagate forward (5,091) | 5 | 173 | In-memory loop 30.6 ms |
| T4 | Copy to all (100,000) | 3 | 1,103 | **In-memory loop 898 ms (about 9 µs per row)**; database write 204 ms |
| T8 | Select and show (100,000) | 6 | 1,028 | First load 2,056 |
| T8 | Select and show (5,092) | 2 | 382 | |

**Memory:** private memory was 393 MB before T4 and 453 MB after it, on 100,000 files.

**What this means for undo:**
- **Database writes dominate and vary a lot** (HDD: 100–1,000 ms for the same operation). So compare the stable numbers: the **UpdateFilesCore in-memory loop** (about 9 µs per row), and the medians of Show file, QuickPaste and Copy previous values.
- **The loop is where recording old values adds cost** (P1.4). At about 9 µs per row now, the target of under 5% means under about 0.45 µs per row for the capture.
- For **single edits**, undo's added cost (well under 0.2 ms) is tiny next to the 111 ms write. The risk is near zero, but it will still be measured.

## After-timing results (2026-11-26, P1.9: the finished Phase 1 code, f11392c)

**How it was run:** the same build was run with `TIMELAPSE_UNDO=0` (off) and `=1` (on), driven by UI automation.
- `p19run.ps1` runs T1–T8 in one go:
  - Part 1 on **`D:\Rundelview-UndoTimingCopy`**: copies of the Rundelview template and database, with `Gords pictures Camera 7` a **junction** to `D:\Rundelview\Gords pictures Camera 7`, so the images come from the same HDD without touching Saul's data.
  - Part 2 on `TestSets\UndoTiming100k`.
- `restoreab.ps1` is an off/on/off/on A/B test on the SSD scratch copy.
- `copyall100k.ps1 -Tdb …UndoTiming1M…` is the 1,000,000-file test.
- Raw data: `UndoTiming/after-undo-off|on-2026-11-26.csv` and `after-1M-undo-off|on-2026-11-26.csv`. Compare them with `scripts/compare.py label=file.csv …`.

**Results (medians, off vs on):**

| Measure | Off | On | Change | Verdict |
|---|---|---|---|---|
| T1 single edit (198 each) | 92.6 ms | 94.1 ms | +1.6% | Noise; it's the HDD write. Recording is microseconds |
| T5 date/time edit | 125 | 130 | +3.9% | Noise (HDD write) |
| T6 show file (268 each) | 1.20 | 1.18 | −1% | None |
| T7 QuickPaste / Copy previous (setting fields) | 0.27 / 0.13 | 0.27 / 0.13 | 0% | None |
| T7 Restore defaults, HDD | 254 | 301 | +18% | **Noise**: on the SSD A/B, 11.9 and 10.2 ms off vs 11.3 and 11.4 ms on |
| T2 Overview edit, 104 files | 392 | 388 | −1% | None |
| T3 Copy to all / Copy forward, 5,092 files | 476 / 500 | 553 / 723 | — | **Noise**: the HDD write ranges 172–1,138 ms within one run. Their in-memory loops: 31.4 → 33.8 and 31.0 → 31.3 ms |
| T4 Copy to all, 100,000: in-memory loop | 869 | 872 | **+0.3%** | None |
| T8 reselect, 100,000 | 1,026 | 1,040 | +1.3% | None (undo doesn't touch it) |
| **1,000,000 files:** Copy to all, total | 12,236 | 12,421 | +1.5% | None |
| **1,000,000:** in-memory loop | 11,213 | 11,131 | −0.7% | None |
| **1,000,000:** reselect | 8,495 | 8,468 | −0.3% | None |

**Conclusion: having undo available has no measurable cost on routine operations,** at 5,000, 100,000 or 1,000,000 files. All the thresholds in [Timing tests](#timing-tests) are met. The only differences above noise were in hard-drive write times, which undo doesn't change, and the SSD A/B test confirmed that.

**Memory:**
- At 1,000,000 files, private memory went from about 1.4 GB to about 5.5–5.8 GB over three Copy to all runs and three Reselects, **with undo off as much as on**. So it's Timelapse's existing behavior at that size, not undo. Managed memory swings 1.7–4.5 GB around reselects, which suggests DataTable reloads waiting for garbage collection. That may be worth a separate look, outside the undo work.
- Undo's own share for the two recorded 1,000,000-field Copy to all steps (2,000,000 cells, exactly the limit) is about 64 MB, plus any old text kept alive.

**Note:** in the 1,000,000-file undo-on run, the first Copy to all was correctly *not* recorded (`recorded=False`, 0 cells). The automation's typing hadn't changed the field, so every file already had the copied value, making every change a no-op.

## Hand test script

Use a **copy** of a test image set. Each test also needs: no error dialogs, and the values still correct after closing and reopening the image set.

- **H1, single-file edits:** in each field type (Note, Choice, MultiChoice, Flag, Counter typed, Integer, Decimal, Date, Time, DateTime), change the value, then Ctrl+Z. It should return to the previous value, and Ctrl+Y should restore it. Check both on screen and after reopening.
- **H2, merging:**
  - Type "Moose" in a Note field and press Ctrl+Z once: the whole word goes, not one letter.
  - Type in two fields, then Ctrl+Z twice: both are undone, in reverse order.
  - Spin a counter up 5 times, then Ctrl+Z once: it returns to the original.
- **H3, multi-file:**
  - In the Overview, set Species on 10 selected files, then undo: all 10 return to their *own* previous values.
  - Do the same with Copy to all and both Propagates.
- **H4, groups:** QuickPaste a 4-field item, then Ctrl+Z once: all 4 fields revert. Do the same for Copy previous values and Restore defaults.
- **H5, navigation:** edit file 5, go to file 50, then Ctrl+Z. Timelapse returns to file 5, showing the reverted value.
- **H6, refusal** (updated: the SQLite console only shows statements and can't change data):
  1. Edit a field and leave Timelapse open.
  2. Change the same cell in the database file with another tool, such as DB Browser for SQLite, and save.
  3. Press Ctrl+Z.
  
  It should refuse, with the notice and a status-bar explanation, clear the history, and change no data. The automated test p16check does this, and it passed.
- **H7, keys and menu** (updated in P1.7):
  - The Edit menu shows "Undo Edit Species", "Undo Copy to all: Note0" and so on, greyed out when there's nothing to undo.
  - In a **data entry field**, Ctrl+Z undoes the whole value typed in that field. The fields have always sent Ctrl keys to Timelapse, so they never had text undo of their own.
  - In other text boxes, such as Find, Ctrl+Z still undoes typing in the box.
  - Ctrl+Z doesn't trigger any other shortcut.
- **H8, clearing:**
  - After a recognition import, delete, folder edit, merge, CSV import or bulk dialog, Undo and Redo are greyed out in the Edit menu.
  - Pressing Ctrl+Z or Ctrl+Y then shows "Operation is not undoable" briefly beside the cursor, and nothing changes.
- **H9, limits:** Copy to all on more than 2,000,000 cells (or a temporarily lowered limit) says it can't be undone, and the history is cleared.
- **H10, markers** (updated in P1.8 to follow Saul's rule): make an edit, then place a marker (the counter goes up). Undo is now greyed out, and Ctrl+Z shows "Operation is not undoable" and changes nothing, so the marker and counter stay as they are.
- **H11, typed text is saved when the edit is complete** (added with d4c9ecb):
  - Type in a Note field, then end the edit in each of these ways: Tab, Enter, a menu, Ctrl+→, PageDown, the slider, Ctrl+scroll into the Overview, and hovering over Copy Previous (the preview shows the new text). Each time the text is kept, and the Undo Stack shows one step per edit.
  - In the Overview, type into a field with several files selected, then click another thumbnail. The text goes to the files that were selected while typing.
  - Type, then Ctrl+Z: the whole typed edit is undone as one step.
- **H12, Undo Stack window** (added with d4c9ecb):
  - Undo and Redo step through the list.
  - Clear empties the list, and greys out Undo in the Edit menu.
  - Close or Escape closes the window, and unchecks Options → Show Undo Stack.

**Saul ran H1–H10 on 2026-11-26, with no problems reported.**

## Questions for Saul

**Answered 2026-11-26:**
1. **Limits:** 100 steps and 2 million cells are "likely at the very high end". Keep them for now, but **ask Saul again after the P1.9 timing and memory results.**
2. **Oversized operations:** a status-bar note afterwards is enough. No change to the confirmation dialogs.
3. **Test set size:** 100,000 files for the timing tests (T1–T8). **Final test at 1,000,000 files**, the upper end of Timelapse's performance, as part of P1.9. Use copies only; the location of the sets is still to be given.
4. **Undo after navigating:** option A. When an undo or redo changes exactly one file that's in the selection but not shown, Timelapse navigates to that file first, so the change is visible (as in the P1.6 design). Multi-file steps are undone in place, with a status-bar note.
5. **Empty history:** yes, Ctrl+Z with nothing to undo (including before any edit) shows "Operation is not undoable".

**Still open:** none.

## Session log

- **2026-11-26:**
  - Analysis done.
  - Plan written.
  - Saul's rule added to P1.7: Undo/Redo greyed out when unavailable, and the shortcuts show "Operation is not undoable" beside the cursor through the existing `ToastNotifier.ShowInformationByCursor`.
  - Saul answered all five questions (recorded under Questions). For question 4 he chose A: go back to the changed file.
  - Saul said "Start P1.0". The instrumentation was added, built and checked (details under P1.0). It's uncommitted, pending Saul's OK.
  - P1.0 committed as a8e435b (with this plan). This status update is uncommitted.
  - **Test sets for timing:**
    - **`C:\Users\saulg\Desktop\TestSets\UndoTiming100k`** is a copy of Gracia's TacInfra_ORPI (CamtrapDP, 43 fields), trimmed to exactly 100,000 files, with no images. Use it for T2, T3, T4 and T8.
    - **`D:\Rundelview`** has 5,092 files with real images on an HDD. Saul made his own backup of its database. Use it for T1, T5, T6 and T7.
    - The 1,000,000-file final test will be a trimmed copy of Chloe's 5,967,712-file SPEC_Lion set (`TestSets\Chloe\CMN_troubleshootingTimeLapse 1\…`).
    - Audrey's master set (773,982 files) is the alternative.
  - At Saul's request, Claude ran the baseline itself by UI automation (Saul's own first attempt recorded nothing, because `set` in PowerShell doesn't set an environment variable). Results are under Baseline results. **P1.0 is complete.**
  - **Next:** Saul's go-ahead for P1.1.
  - Saul said yes. P1.1 is done and tested (details under P1.1), and uncommitted along with the `UndoTiming` folder (baseline CSV, automation scripts, model tests).
  - **Next:** commit P1.1 if Saul agrees, then his go-ahead for P1.2 (the first step that changes Timelapse's behavior: recording single-file edits).
  - P1.1 committed as e82d3ec. P1.2 code written and built (uncommitted). The app check is pending, because Saul was using the PC and the automation takes over the keyboard and mouse.
  - P1.2 checked in the app (after Saul added fields to the scratch template). P1.3 done and checked. Both are uncommitted.
  - **Next:** commit P1.2 and P1.3 if Saul agrees, then P1.4 (recording multi-file edits: Overview, Copy to all, Propagate).
  - Saul: "Continue to do all the P1 steps including tests unless you come to a situation that needs me."
  - **Commits:**

    | Commit | Steps |
    |---|---|
    | a138f10 | P1.2–P1.3 |
    | b4181e8 | P1.4 |
    | 6f46e91 | P1.5 |
    | ed48969 | P1.6–P1.7 |
    | f11392c | P1.8 |

    P1.9 timing is done (see After-timing results), with no measurable cost.
  - **Test copies made** (copies only, originals untouched):
    - `TestSets\UndoTiming100k`.
    - `TestSets\UndoTiming1M`: Chloe's set trimmed to 1,000,000 files, 448 MB.
    - `D:\Rundelview-UndoTimingCopy`: its image folder is a **junction**. To delete the copy, remove the junction first with `cmd /c rmdir "D:\Rundelview-UndoTimingCopy\Gords pictures Camera 7"`, which removes only the link, then delete the folder. Deleting the folder recursively through Explorer or PowerShell could follow the link into the real images.
  - **Phase 1 is functionally complete. Still needs Saul:**
    1. **Hand tests H1–H10** in his own build.
    2. **The limits question** he asked to be asked again: are 100 steps and 2,000,000 fields still right? The measured cost is 32 bytes per field (about 64 MB at the limit, plus any old text kept alive), and a single 1,000,000-file Copy to all fits twice.
    3. **The temporary switches** `TIMELAPSE_UNDO` and `TIMELAPSE_UNDO_TIMING`: keep them (they cost nothing when unset) or remove them.
  - **Undo Stack window**, at Saul's request, after committing 6f15b25. Built (0 warnings), not run, uncommitted.
    - **Options → Show Undo Stack** (`MenuItemShowUndoStack`) is a checkable item. Checking it opens `Dialog/UndoStackWindow`, a floating tool window owned by the main window; unchecking it or closing the window keeps the two in step.
    - **The window lists the history:**
      - Redo steps at the top, greyed and italic, furthest first; then a "current state" line; then undo steps, most recent first.
      - The step each button acts on next has a highlighted left edge.
      - Each entry shows its name, its file (or "N files: a, b, c, …"), and its fields when there's more than one. A tooltip gives the full paths.
      - With nothing to undo, it shows why the history was last cleared.
    - **Undo and Redo buttons** call the same `UndoOrRedoAsync` as the menu and shortcuts.
    - **Support code:**
      - `UndoHistory` has a static `Changed` event (raised outside the lock after record, undo/redo applied, or a clear that removed something) and `GetSteps()`.
      - `FileDatabase.UndoGetFilePaths(ids)` reads paths from the database only, one query per 500 IDs.
      - The window batches refreshes (150 ms), and checks each second whether a different image set was opened.
      - Step summaries are cached per step and recomputed only if the step has merged more cells.
    - **Not done:** remembering the window's position or open state between sessions.
    - **Changed to a table** at Saul's request: a `ListView`/`GridView` of `StepRow` records, with the columns Operation, Field, From → To, Files.
      - **From → To:** "Elk → Deer". "(various)" when files had different old or new values. "(empty)" for empty values. Values over 40 characters are shortened.
      - **Several fields** (e.g., QuickPaste) show as "Species: Elk → Deer; Note0: (empty) → QP".
      - **Row tooltip:** the first 10 individual changes, each with the file's full path.
      - **Rows:** redo rows are greyed and italic; the next row to act on is semi-bold; the "current state" line is a non-clickable row.
      - Built with 0 warnings; not run.
    - **Fix:** the table kept showing a stale value after a backspace merged into a typing step, because rows were recalculated only when the cell count changed. `UndoStep.Version` now increases on each merge, and the window recalculates when it changes.
    - **From and To are now separate columns** (the window is 840 wide).
      - A value too long to show (over 40 characters; 20 per field when several fields are listed; 150 in tooltips) is shortened around the edited part. The part between the common start and common end of the old and new values is shown, with 8 unchanged characters either side, and "…" where text is left out. If the edited part is itself too long, its beginning is shown.
      - The tooltip has one item per line: the operation, then for each of up to 10 changes, the file's full path, then indented Field, From and To lines, with a blank line between changes. It stays up for 60 seconds.
    - **Column widths:** the empty filler column is gone.
      - `StepList_SizeChanged` fits the columns to the table's width (less the scroll bar) in the proportions 22/13/20/20/25%, with a minimum of 30 pixels each.
      - A column the user resizes by dragging (detected by a `GridViewColumn.Width` change listener, ignoring the window's own fitting) keeps its width; only the other columns share the remaining width.
      - Manual widths aren't remembered after the window is closed.
  - **Undo Stack window, Clear and Close buttons:**
    - **Clear** is at the left. It empties the undo and redo stacks, giving the reason "You cleared it in the Undo Stack window", and is disabled when the stacks are empty.
    - Undo and Redo are at the right, then **Close**, set 24 pixels apart. Escape also closes the window.
  - **Typed text is saved when the edit is complete** (after checkpoint 7630759), at Saul's request.
    - **Why:** Note and AlphaNumeric fields wrote to the database on every keystroke, synchronously on the UI thread. That cost about 93–111 ms per keystroke on the D: hard drive (up to 1.9 s), versus 1–3 ms on an SSD.
    - **Behavior:** typing in these fields is now saved the way the numeric fields already were. Each edit is one write and one undo step.
    - **When the save happens:**
      - Enter, Escape, Tab, PageUp/PageDown, and any Ctrl shortcut (`Handle_PreviewKeyDown`);
      - when the field loses keyboard focus, which includes opening a menu, switching windows, the slider, and closing;
      - before showing a file (`FileShow`, `FileShowAsync`);
      - switching to or from the Overview, or changing its level (`MarkableCanvas.TryZoomInOrOutVirtualized`, with a backstop in the switch handlers);
      - an Overview selection change;
      - hovering over Copy Previous;
      - undo/redo and undo groups;
      - selecting files (`FilesSelectAndShowTimedAsync`), and closing the image set or Timelapse.
    - **The right files:** a pending edit captures its files (the current file, or the Overview's selection) at the first keystroke, so a late save still goes to the files it was typed for.
    - **What is deferred:** only typing in a focused field (a `TextChanged` with `UndoAction` Create or Merge).
      - Text that Timelapse sets itself (QuickPaste, Copy Previous, Restore defaults, autocomplete) is still saved immediately, after any earlier pending typing.
      - MultiLine fields are unchanged, since they already save when their popup editor commits.
    - **Code:** `DataEntryHandler.UpdateRowsOrDeferTypedEdit`, `CommitPendingTypedEdit(Async)`, `EditTarget` and `UpdateRowsAsync`.
    - Built; not yet tried by hand.
  - (Superseded) Saul runs the baseline timing script on a copy of a 100,000-file set, and sends or points to `%TEMP%\TimelapseUndoTiming.csv`. P1.1 can start in parallel, since it doesn't affect timing.
