# ADR 0014: Generated notes pass a quality gate; project links point to your own project note

- Status: Accepted
- Date: 2026-12-06

## Context
The vault audit of 2026-12-06 (see [knowledge-quality.md](../personal/knowledge-quality.md)) found four problems in how Mindora wrote notes.

1. **Links to project notes that did not exist.** Every document and conversation note linked `[[<Project>]]`, for example `[[ShopifyLarkTracker]]`. No note had that name, so Obsidian drew a grey node. Clicking it made Obsidian create an empty note. The project's real record, its README, was never linked.
2. **Unrelated related notes.** The "Related notes" list came from a search of the whole vault on the document's title. A generic title such as "srs" linked the ShopifyLarkTracker requirements to Mindora documents, backup copies (`_bk`) and a career profile. 46 such links were found in 17 notes.
3. **A note was a success as soon as the file was written.** A document with no quotable sentence still got a note whose only content was the line "(No clear sentences could be extracted…)".
4. **Two copies of one conversation note.** The knowledge folder was moved and the note was not found by its `mindora_id` before Mindora's next scan, so a second copy was written in another folder.

The audit also found that 406 of 638 notes were README files of third-party libraries inside code folders (jQuery plugins, icon fonts). They were indexed as if they were your knowledge.

## Decision
- **Project record.** A project's record is the note you keep at the top of its folder: `README.md`, `<Project>.md`, `index.md`, `overview.md` or `README*.md`. Generated notes link it by path, for example `Project: [[Projects/ShopifyLarkTracker/README|ShopifyLarkTracker]]`. A project without such a note is named as plain text, and the audit lists it. Mindora does not write a second project note next to yours, because that would be a parallel, unsupported record.
- **Related notes come from the same project.** The search runs only over the notes and documents of the document's project. It uses the document's title, outline and first quoted sentences. Outside `Projects/`, only notes in the same top-level folder qualify. Backup, superseded and archive folders, third-party library docs and Mindora's own notes are never offered.
- **Quality gate before publishing** (`NoteQuality.ValidateGenerated`). The rules depend on the note type:
  - **Every generated note** needs `mindora_id`, `evidence_status`, a source (`source` or `conversation_url`) and the provenance callout. It must not be empty, title-only or headings-only, contain filler text in Mindora's own words, or have a section without content.
  - **Document notes** also need at least one sentence quoted from the document.
  - **Conversation notes** also need the question and the transcript.
- **A note that fails the gate is never reported as published.** The record is marked `needs-review` with the reasons, and a `needs-review` flag is raised.
  - No new note is created.
  - An existing Mindora note that you have not edited is kept. It gets `mindora_quality: "needs-review"` and a "Needs review" callout, and the previous version is saved as a revision.
  - Nothing is invented to fill the gap.
- **Generated notes are found by their ID.** If the database does not know where a generated note is, Mindora looks for its `mindora_id` in the knowledge folder before writing, so it never writes a second copy.
- **Headings-only chunks are not indexed.** An empty or title-only note can therefore never be retrieved and cited as evidence.
- **Third-party library docs are excluded from ingestion** (`Vault.ExcludeThirdPartyDocs`, default true). This applies to folders named plugins, vendor, vendors, third_party, bower_components and fonts. Files indexed before the rule existed are not marked missing (they still exist): their chunks and vectors are removed, their status becomes Skipped with the reason, and they come back if the rule is switched off. The files are never changed.
- **New read-only audit.** `mindora audit-vault` checks every Markdown note. `mindora repair-knowledge` republishes all document and conversation notes under these rules, then runs the audit.

## Consequences
- Document titles improve: "(anonymous)" and "Microsoft Word - X.docx" metadata are not used, and generic file names get their project in front. Existing notes keep their file names, so your links keep working. Only the heading changes.
- Fewer "Related notes", and the ones that remain belong to the same project. Six README links in a row are now told apart by their folder name.
- Notes for documents with no usable text (scans, some certificates) are flagged for review instead of being published with filler.
- Third-party READMEs drop out of search and the graph. Set `Vault.ExcludeThirdPartyDocs` to false to index them again.
- A project with no README or project note is named but not linked. Writing that note is your decision.
