# ADR 0011: Continuous portfolio synchronization (watcher as hint, reconciliation as truth)

- Status: Accepted
- Date: 2026-12-06

## Context
The portfolio (`C:\portfolio`, about 55,000 files, about 600 Markdown notes and 240 documents) changes all the time: files are added, edited, renamed, moved, replaced and deleted, in Obsidian, in Explorer, by git and by build tools. The index has to follow every change without duplicates, recover after downtime, and never lose knowledge because a file went away.

## Decision
1. **Two inputs, one engine.**
   - A `FileSystemWatcher` per root (64 KB buffer, subfolders) collects changed paths. Paths are debounced (`Sync.DebounceMilliseconds`) and processed incrementally as a `sync.paths` job.
   - A full reconciliation (`scan` job) runs at start-up, on a schedule (`Ingestion.ScanIntervalSeconds`), and whenever the watcher reports an overflow or an error.
   - Notifications are only hints. Reconciliation against the registry is the source of truth, so a lost event is harmless.
2. **Identity follows content, not the path.** A new path whose bytes match a source that is missing (or whose file is gone) is the same source, renamed or moved: it keeps its id, chunks, vectors, versions and history. `source_paths` records each old and new path with the reason (renamed, moved, moved and renamed, restored at a new location). A Mindora-generated note is also recognized by its `mindora_id` after it was moved and edited.
3. **Soft delete with retention.** A vanished file becomes `Missing`. Its chunks leave FTS and its vectors are tombstoned, but the registry row, raw text and versions stay. After `Sync.MissingRetentionDays` (30) it becomes `Deleted`. Its stored text is purged if `Sync.PurgeDeletedContent` is on, and audit and metadata stay. A file that comes back in time is restored as the same source.
4. **Only changed content is reprocessed.** Size and modified time are checked first, then the SHA-256 hash. On a real change, chunks are diffed by content hash. Unchanged chunks keep their ids and vectors, and only new text is embedded.
5. **Dependent knowledge is re-evaluated, never deleted.** Knowledge records (`artifacts`) list their sources.
   - A changed source marks them `outdated`.
   - A lost source marks them `source-missing` only when no other live source supports them, and raises a review flag.
   - After retention they become `source-deleted`.
   - The notes themselves are never deleted automatically.
6. **Bounded work.** At most `Sync.MaxFilesPerPass` changed files are processed per pass. The rest are queued for the next pass. A low-disk guard pauses synchronization, and temp files older than `Sync.TempRetentionHours` are cleaned.

## Consequences
- A rename or move costs one hash, with no re-extraction or re-embedding.
- Two identical files are still linked as duplicates (ADR 0008). A rename is told apart from a copy because the original path is gone.
- A deleted note's links become "broken" in the report until the note comes back or the links are fixed.
- Chunk ids are never reused while a vector deletion is pending. Before this, a re-added chunk could get the id of a removed one, and the pending deletion then removed the new vector. This was found by the acceptance tests and fixed.
