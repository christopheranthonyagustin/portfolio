# ADR 0012: Obsidian as the primary workspace (two-way sync, link integrity, document knowledge)

- Status: Accepted
- Date: 2026-12-06

## Context
Obsidian is where the person works. Mindora reads every change made there and writes knowledge back. It must never reorganize the vault, silently overwrite or delete a note, or break links.

## Decision
1. **Read everything, change only through the policy.**
   - Frontmatter, tags, aliases, wikilinks, embeds and backlinks are parsed and stored for search and graph queries.
   - A Mindora write never re-serializes a note. Proposed content is the original text with only the intended change, so frontmatter and formatting stay byte-for-byte.
2. **Link integrity after renames and moves outside Obsidian.** Obsidian updates links only for renames made inside Obsidian. After Mindora sees a rename or move, it finds the notes whose links no longer resolve:
   - A bare `[[Name]]` link is pointed at the new name, or at the path when the name is not unique.
   - A path link `[[folder/Name]]` is pointed at the new path.
   - Links that still resolve are left alone.
   - In Mindora's own notes the fix is applied automatically. In your notes it goes through the publishing policy (ADR 0006), which normally means a proposal you approve.
3. **Generated notes respect what you do in Obsidian.**
   - A generated note you moved is followed by its `mindora_id`. If you moved it out of the knowledge folder, updates become proposals.
   - A generated note you deleted is not recreated. The knowledge record is kept as `note-deleted`, and restoring the file resumes updates.
   - A generated note you edited gets proposals instead of overwrites.
4. **Concurrent edits.** Every write is compare-and-swap. The note is re-read right before writing and replaced only if it still has the content the change was based on. If not, the change becomes a proposal, or an approval is refused.
5. **Document knowledge.** Each processed PDF, DOCX or XLSX with enough text (`Publishing.MinDocumentChars`) gets one note at `<KnowledgeFolder>/Documents/<Project>/<Title>.md`. The note has:
   - provenance (a link to the file and its version)
   - an outline from the document's sections
   - key points quoted from the document with page or sheet references
   - links to the project and to related notes

   It is extractive, so nothing is invented. No note is created when one of your notes already links or embeds the document, or when another copy of the same content already has a note. In that case the copy is added as an extra source. The note is refreshed when the document changes and follows it when it moves. The note itself is not indexed again, because the document is already indexed with exact provenance.

## Consequences
- With a large document collection, the first run creates one note per document that has enough text. `Publishing.PublishDocuments=false` turns this off.
- Link repairs in your notes appear as proposals until you approve them. The sync report counts the broken links in the meantime.
- A copied generated note (same `mindora_id` twice) is reported as a duplicate. Mindora keeps writing only to the original.
