# Knowledge quality: audit, root causes and repair (2026-12-06)

This page records the audit of the Obsidian vault `C:\portfolio`, what caused the empty and low-quality notes, what was changed in Mindora, and how to repair the notes that are already in the vault. The decisions are in [ADR 0014](../adr/0014-knowledge-quality-gate.md).

## Commands

```powershell
mindora audit-vault [--out <dir>]   # read-only; writes vault-audit-<time>.md and .json (default: %LOCALAPPDATA%\Mindora\reports)
mindora repair-knowledge [--out <dir>]  # republish every document and conversation note under the current rules, then audit
mindora revisions                   # previous versions of every note Mindora changed
mindora restore-revision <id>       # put one back
```

`audit-vault` never changes a file. `repair-knowledge` writes only Mindora's own notes in the knowledge folder:
- It saves a revision before each change.
- A note you edited gets a proposal, not an overwrite.
- It never deletes a note.

## What the audit checks

Every `.md` file in the vault is checked. Tool folders are skipped: `.git`, `.obsidian`, `node_modules`, `bin`, `obj` and similar.

| Category | Rule |
|---|---|
| Empty | No text, only frontmatter, or one or two stray characters |
| Title only | One heading and nothing else |
| Empty headings | Several headings and no content under any of them |
| Placeholder | TODO, TBD, "to be completed", "lorem ipsum", Mindora's old "(No clear sentences…)" line, and fewer than 60 words |
| Incomplete | Fewer than 25 words, or at least half of its sections empty |
| Duplicate | Same text as another note (exact, or near-identical by SimHash). Also two files carrying the same `mindora_id` |
| Malformed | YAML frontmatter that does not parse, or a code block that is never closed |
| Unsupported | A Mindora note whose source file is gone, or which lacks its source or provenance (missing citation) |
| Outdated | In a `_bk`, superseded, archive or deprecated folder, or frontmatter `status: superseded` (or deprecated, archived, obsolete) |
| Needs review | Links that do not resolve, links to unrelated projects, or a Mindora note that fails the publish check |
| Third-party library docs | READMEs in `plugins`, `vendor`, `fonts` and similar folders inside code |
| Healthy / Index | Useful content; or a hub of links |

Links are resolved the way Obsidian resolves them: an exact path, then a path suffix, then the file name, with `.md` implied. A link that only reaches an empty note Obsidian created is still counted as a missing note. The audit also reports:
- missing link targets (the grey graph nodes)
- notes with no links in or out
- projects without a README or project note
- folders inside the vault that were opened as a separate Obsidian vault

## Findings in C:\portfolio (before repair)

The full report is [audits/2026-12-06-vault-audit-before-repair.md](audits/2026-12-06-vault-audit-before-repair.md).

| | Notes |
|---|---:|
| Markdown notes audited | 640 |
| Third-party library docs (jQuery plugins, icon fonts in System Pest, SBS, Track) | 405 |
| Healthy (and 2 link indexes) | 153 |
| Empty: 17 files in the knowledge folder created by Obsidian (none written by Mindora), plus `Projects/Shopify/Shopify App/After Service/service-sync/CLAUDE.md` (two words) | 18 |
| Duplicates (mostly copies of the same doc in two folders; AceCom and iLOGON share one README) | 16 |
| Outdated (`_bk`, superseded) | 22 |
| Mindora notes needing review: 11 project links to notes that do not exist, 46 unrelated "Related notes" links, one placeholder | 22 |
| Malformed (`Projects/SalesDataConverterApp v.1.7.8/README.md`: a code block is never closed) | 1 |

## Root causes

1. **Empty notes were created by Obsidian, not written by Mindora.**
   - `Projects/Mindora/Knowledge` (and earlier `Projects/Mindora`) were opened in Obsidian as separate vaults; each got its own `.obsidian` folder.
   - Mindora writes links from the top of `C:\portfolio`, for example `[[Projects/ShopifyLarkTracker/docs/requirements/srs.pdf]]`. In the smaller vault those targets do not exist, so the graph showed them as grey nodes.
   - Clicking a grey node makes Obsidian create an empty note with that name. That is where `ShopifyLarkTracker.md` (one letter, "f") and 16 empty files such as `project-manager/VSynC_MEWS/Requirements/srs-sample.pdf.md` came from, all created between 11:26 and 11:36 on 2026-12-06.
   - Stage: none in Mindora's pipeline. This was the vault configuration in Obsidian.
2. **Links to project notes that did not exist** (stage: Markdown generation).
   - Every generated note ended its header with `Project: [[<Project>]]`. No note had that name, so the link never resolved, even in the real vault.
   - The project's real record, its README, was never linked.
3. **Unrelated related notes** (stage: retrieval for publishing).
   - The list came from a lexical search of the whole vault on the title. For `srs` it picked Mindora's requirements documents, backup copies in `_bk` and a career profile.
   - 46 links in 17 notes were affected.
4. **No quality gate** (stage: status transition after publishing).
   - A note counted as published once the file was written.
   - "Cisco - Introduction to Cybersecurity" was published with only "(No clear sentences could be extracted…)". The source PDF is a badge certificate with almost no running text, so this was an extraction limit, not lost content.
5. **Two copies of one conversation note** (stage: synchronization).
   - "Mindora Testing" exists in `Learning/` and in `Projects/Mindora/`, both with `mindora_id: conversation:chatgpt:6b147c17-…`.
   - The knowledge folder had been moved. The note was not yet registered at its new place, so Mindora did not find it before writing, and created another copy when the classification changed.
6. **Third-party docs indexed as knowledge** (stage: source discovery).
   - 406 READMEs of jQuery plugins and icon fonts inside the web front-ends were ingested.
   - They crowded search results and duplicated each other across the copied front-end folders.
7. **Weak titles** (stage: Markdown generation).
   - PDF and Office metadata gave titles such as "(anonymous)" and "Microsoft Word - Pest Control System Guide.docx".
   - Generic file names such as "srs" or "FIND" said nothing about the project.

Extraction, normalization, chunking and indexing did not lose content. The SRS PDF's text was extracted in full, and its quotes and page references are correct. The problems were in what was published, how it was linked, and when it counted as done.

## What changed

- **Project line.** `Project: [[Projects/ShopifyLarkTracker/README|ShopifyLarkTracker]]` links your own project note. Projects without one are named as text, for example `Project: Nova (folder Projects/Nova; it has no README or project note yet)`.
- **Related notes.** Only notes and documents of the same project (or the same top-level folder) are related. The search uses the document's own words and leaves out backups, third-party docs and Mindora's notes. READMEs are labelled with their folder.
- **Quality gate.** Every generated note is checked before it counts as published. A failure is recorded as `needs-review` with its reasons (`mindora audit`, `sync-report` flags) and never as published. An existing note is kept and marked `mindora_quality: "needs-review"` with a "Needs review" callout.
- **Lifecycle.**
  - Sources go through Registered (discovered), Extracted, Chunked and Indexed, or end as Failed, Skipped, Unsupported, Missing or Deleted.
  - Generated notes become `current` only after passing the gate (validated) and being written (published). Otherwise they are `needs-review`, `planned` (dry run), `note-deleted`, `source-missing` or `source-deleted`.
- **By-ID lookup.** Before writing, Mindora looks for a generated note's `mindora_id` in the knowledge folder, so a moved or re-filed note is updated in place.
- **Evidence.** Headings-only chunks are not indexed, so a title-only note is never evidence. Third-party library folders are excluded by default (`Vault.ExcludeThirdPartyDocs`).
- **Titles.** Junk metadata titles are ignored, and generic file names get the project or folder in front ("ShopifyLarkTracker - srs", "Track - FIND"). Existing notes keep their file names, so links keep working.

## Before and after (actual notes)

Before: Mindora's notes in `C:\portfolio` as they are now. After: the same sources processed by the fixed Mindora in a rehearsal copy (`%TEMP%\mindora-rehearsal`, 564 notes and 200 documents copied from the vault).

**ShopifyLarkTracker SRS.** Source: `Projects/ShopifyLarkTracker/docs/requirements/srs.pdf`.

| | Before | After |
|---|---|---|
| Title | `# srs` | `# ShopifyLarkTracker - srs` |
| Project | `[[ShopifyLarkTracker]]` (no such note: a grey node) | `[[Projects/ShopifyLarkTracker/README\|ShopifyLarkTracker]]` (the 19 KB README) |
| Related notes | 6 Mindora documents (assessment, traceability matrix, SRS change requests, documentation index, a `_bk` baseline) | 6 ShopifyLarkTracker READMEs: logivis-ui, LogiVis.WebApi, logivis-worker, docs/requirements, LogiVis.API, SpxTester |
| Key points | 6 quotes with page numbers | unchanged |

**Business_Problem (VSynC MEWS).** Related notes before: the VSynC READMEs plus `Projects/Mindora/_bk/sources/requirements/MINDORA_SRS_2_0.docx` and `careerops-profile`. After: only VSynC MEWS notes and PDFs (Business_Problem README, project objectives, project scope, project snapshot).

**Pest Control System Guide.** Title before: "Microsoft Word - Pest Control System Guide.docx". After: "Pest Control System Guide". The project line now links `Projects/System Pest/README`.

**Cisco - Introduction to Cybersecurity.**
- Before: published as healthy, with the single line "(No clear sentences could be extracted…)".
- After: not published as a success. It is recorded as needs review ("no Key points section"). In your vault the existing note is kept and marked "Needs review", because the certificate has no sentences to quote.

Rehearsal audit after: 49 document notes, all passing the gate; 0 broken links; 0 unrelated links; 1 note held for review.

## Retrieval checks (rehearsal copy, bge-m3, hybrid)

| Question | Result |
|---|---|
| What is in scope for phase 1 of the LogiVis Lark Messenger integration? | Answered from `srs.pdf` p. 1, with the API and worker READMEs |
| How should API and webhook errors be logged? | The right passage (`srs.pdf` p. 4, FR-11) was retrieved and cited, but the answer only listed excerpts ("closest evidence does not directly answer") instead of answering |
| Which Cisco courses have I completed? | Combined four certificate PDFs, each cited |
| Approved budget of ShopifyLarkTracker? (not in any source) | No budget was invented. It said the evidence does not answer, but it cited a `_bk` copy among the excerpts |
| Lark rollout plan (a title-only note added for this test) | The empty note was not retrieved or cited |

## Retrieval benchmark (rehearsal copy)

`mindora eval run --dataset benchmarks/retrieval/vault-v1.json` on the rehearsal copy (third-party docs excluded), run 20261206-120224-d21b:

| Suite | Recall@10 | MRR@10 | NDCG@10 |
|---|---:|---:|---:|
| lexical | 0.544 | 0.390 | 0.417 |
| hybrid | 0.574 | 0.398 | 0.435 |
| hybrid + rerank | 0.603 | 0.377 | 0.423 |

The earlier run on the full vault scored 0.618 Recall@10 and 0.377 MRR with hybrid + rerank. The two runs used different copies of the files (the rehearsal has no images or media), so they are not directly comparable. The quality fixes neither improved nor harmed retrieval measurably. That was expected, because they change what is published, not how retrieval ranks.

The three "no evidence" questions failed (pass rate 0): Mindora returned excerpts instead of saying it does not know. The benchmark dataset is still a draft, with 6 known issues awaiting your review.

## Not repaired (needs you)

- **The 17 empty files in `Projects/Mindora/Knowledge`.** Obsidian created them, and Mindora never deletes notes. Delete them after checking. They are listed in the audit report under "Empty".
- **The `.obsidian` folders in `Projects/Mindora` and `Projects/Mindora/Knowledge`.** Open `C:\portfolio` as the vault, then remove those two folders if you no longer use them as vaults.
- **The duplicate "Mindora Testing" note.** Mindora keeps writing to the most recent copy (`Learning/Mindora Testing.md`). Delete the other one, `Projects/Mindora/Mindora Testing.md`.
- **Projects without a README or project note** (Backup, CareerOps, Infra, JobTracker, VSynC App). Mindora will not invent one.
- **User notes flagged by the audit:**
  - the unclosed code block in the SalesDataConverterApp README
  - duplicate READMEs (AceCom System and iLOGON)
  - Mindora design documents copied in both `docs/` and `docs/03-design/` or `docs/07-assessment/`
- **Remaining work in Mindora:**
  - The extractive answer step sometimes lists excerpts instead of answering, even when the right passage was retrieved (the webhook-logging question above).
  - `_bk` and superseded copies are still searchable. They are left out of related notes, but not down-ranked in answers.
  - Questions with no supporting evidence are not refused clearly (benchmark no-answer pass rate 0).
