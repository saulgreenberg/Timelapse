# Undoable check-in: plan

Started 2026-11-27 at Saul's request, as a plan separate from UndoPlan.md. Check-out stays not undoable.

## What happens now

- **The menu:** File > Check in (`MenuItemCheckInDatabases_ClickAsync`, TimelapseMenuFile.cs) opens `MergeCheckinDatabaseFiles`.
- **The merge:** its `CheckInButton_ClickAsync` merges each selected .ddb into the open one, using raw SQL (`MergeDatabases.MergeSourceIntoDestinationDdb`):
  - It first deletes the open database's rows (data, markers, folder data) for the source's folder, then copies in the source's rows.
  - If IDs get very large, it renumbers them (`ResetIDsAndVacuum`), on the open database and on the source too.
- **Afterwards,** the menu handler clears the undo history whatever the result, refreshes the markers and detections, and reloads the display (`OnFolderLoadingCompleteAsync`).

### Is a backup always made before a check-in? No.

The check-in calls `fileDatabase.CreateBackupIfNeeded()`. That only copies the .ddb into Backups if the last backup is older than `Constant.File.BackupInterval`. Otherwise the latest backup may be missing recent edits. Those backups are also aged out (`NumberOfBackupFilesToKeep`, after 14 days). So undo can't rely on them, and needs its own copy.

### Facts that make a file-copy undo workable

- **The journal mode is DELETE (not WAL),** so the .ddb file alone is the whole database whenever no write is in progress. The regular backup already copies it this way.
- **Connections aren't pooled:** each operation opens and closes its own. So nothing holds the file between operations, and it can be replaced.

## Design

1. **Before the check-in:** always copy the .ddb (after saving any pending typing) to `Backups\UndoCheckIn\<name>.before.<timestamp>.ddb`.
   - It goes in a subfolder, so it never counts towards or ages out the regular backups.
   - If the copy fails, the check-in goes ahead as now: not undoable, and the history is cleared.
2. **After a check-in that merged at least one database:** record one undo step, "Check in (N databases)", holding the before copy and a path for an after copy. *Changed (Saul, 2026-11-27):* no after copy is made at check-in. The first undo creates it by renaming the database (see "Saul's first test" below).
   - The new `UndoStep.DatabaseSnapshot` would be a record of (BeforePath, AfterPath).
   - If nothing merged, or the copy fails, the history is cleared as now.
3. **Undo:**
   - First check that the before copy still exists. If it doesn't, show a dialog and leave everything as it is.
   - Then close the image set quietly: save the pending typing, but skip the DeletedFiles prompt and the copy clean-up.
   - Copy the before copy over the .ddb, then reopen the image set (template + .ddb), as opening it normally does.
   - Hand the same undo history to the reopened database, and move the step to the redo list.
4. **Redo:** the same, with the after copy. Undo and redo swap the files by renaming, with no copying.
5. **Earlier undo steps are kept** across a check-in, rather than cleared as now. They only ever apply once the check-in is undone, when the database is again exactly as it was before it. The usual check, that fields still hold the values a step left, still guards them.
6. **Clean-up:** this session's `UndoCheckIn` copies are deleted when the image set is closed (not by the quiet close used for undo), and when Timelapse exits. *Changed after the code review:* copies from earlier sessions, and copies kept because an undo failed partway, are never deleted automatically, as they may hold the only copy of the data.

## Effects to know about

- **Undoing or redoing reopens the image set,** taking about as long as opening it. The busy indicator shows.
- **The selection, sort and current file come back as saved in the restored copy,** i.e., as they were just before (or just after) the check-in.
- **The source databases aren't restored.** Checking in only changes one if its IDs were very large (renumbered first). The data is the same either way.
- **Disk space:** one extra copy of the .ddb while the step is in the history, deleted at close.

## Saul's answers (2026-11-27)

1. Keep the earlier undo history across a check-in.
2. Put the copies in `Backups\UndoCheckIn`, deleted when the image set closes.
3. Reopening on undo or redo is fine.
4. **Added:** as undoing or redoing a check-in can take a while, first show an OK/Cancel dialog saying what will happen.

## Risks

- **Reopening runs the normal open checks** (template compatibility, upgrades). Since the same files were just open in this session, these should pass silently, but they could raise a dialog.
- **Replacing the .ddb fails if something else has it open** (e.g., another program or an SQLite browser). Then the undo stops before anything changes, with a message.

## Built (2026-11-27, not yet tested)

- **Model:**
  - `Undo/DatabaseSnapshot.cs` (BeforePath, AfterPath) and `UndoStep.DatabaseSnapshot`, which counts as one cell.
  - `FileDatabase.UndoHistory` can now be handed on: `UndoAdoptHistory` clears it if opening the copy cleared the new history.
- **Copies:**
  - `UndoTryCopyDatabase(label)` writes `Backups\UndoCheckIn\<name>.<before|after>.<timestamp>.ddb`.
  - `UndoDeleteDatabaseCopies(ddbPath)` deletes them (and any left by an earlier session), when the image set closes and when Timelapse exits.
- **Check-in** (`MenuItemCheckInDatabases_ClickAsync`):
  - Saves any typing and waits for pending writes, then copies "before".
  - After the merge and reload, copies "after" and records "Check in (N databases)" (`UndoRecordCheckIn`). The earlier history is kept.
  - If nothing merged, or a copy fails, it clears the history as before and deletes the before copy.
  - `MergeCheckinDatabaseFiles.MergedDatabaseCount` was added for this.
- **Undo/redo** (`UndoOrRedoCheckInAsync` in TimelapseUndo.cs):
  1. If the copy is missing, a dialog appears and nothing changes (`Dialogs.UndoCheckInCopyMissingDialog`).
  2. Otherwise it asks for OK/Cancel (`Dialogs.UndoCheckInConfirmDialog`).
  3. It closes quietly (`CloseImageSet(isReopeningForUndo: true)`: no DeletedFiles prompt, copies kept), copies over the .ddb, then reopens (`TryOpenTemplateAndBeginLoadFoldersAsync(tdb, ddb, false)`), adopts the history, and moves the step.
  4. If the .ddb can't be replaced, it reopens unchanged, with a status bar note.
- **Known display quirk:** while a check-in is in effect, the Undo Stack window may show the wrong file names for steps made before it. Their IDs refer to the database from before the check-in.

## Saul's first test (2026-11-27): works as expected

- **Fixed:** the Undo Stack showed "0 files" for a check-in. It now shows "(whole database)", and the tooltip says what undo or redo restores.
- **Fixed:** "(file no longer present)" sounded like a deleted file. It's now "(name unavailable)", and the tooltip says the database has changed since that step, e.g., by a check-in.
- **Built (Saul agreed):** one copy instead of two for large databases. `UndoDatabaseCopyPath("after")` names the after file at check-in, but it's only created by an undo, in `UndoOrRedoCheckInAsync`, using `File.Move`.
  - **To test:** after a check-in, `Backups\UndoCheckIn` holds only a before copy. After an undo, it holds only an after copy. After a redo, only a before copy again.
- **The design as built:** make one copy instead of two for large databases. Copy "before" at check-in, but make no "after" copy. Undo and redo then swap files by renaming, which is instant on the same disk:
  - **Undo:** rename the .ddb to the after copy, then rename the before copy to the .ddb.
  - **Redo:** the reverse.
  - If the second rename fails, the first is reversed.
- **Proposed, optional:** at check-in, store the names of the files the earlier steps refer to, so the Undo Stack can show them correctly.

## To test (Saul)

On a practice copy with a checked-out database in a subfolder:

1. Make an edit, then check in.
   - "Check in (1 database)" is on the Undo Stack, and the edit is still below it.
   - `Backups\UndoCheckIn` holds a before copy only.
2. Ctrl+Z: the confirmation dialog appears.
   - Cancel changes nothing.
   - OK reopens the image set without the checked-in data. Ctrl+Z again undoes the earlier edit.
3. Redo twice: the edit, then the check-in, come back.
4. Delete the before copy, then undo the check-in: the "can't be undone" dialog appears, and nothing changes.
5. Close the image set: the `UndoCheckIn` copies are deleted.
