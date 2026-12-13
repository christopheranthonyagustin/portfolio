# Known limitations

1. **Install from a normal PowerShell, not from inside a desktop app's terminal.** Some packaged desktop apps (including the one used to build Mindora) redirect `%LOCALAPPDATA%` to a private folder. Task Scheduler cannot see that folder. `install.ps1` detects this and refuses. Run it from Start → Windows PowerShell.
2. **Provider UI changes break capture silently.** The adapters read the visible page. When ChatGPT, Claude or Gemini change their markup, zero turns are captured until the selectors are updated. Synthetic fixtures are tested automatically; ChatGPT was also checked live (signed out) on 2026-12-06, after its December markup change had broken capture.
3. **Firefox was not run-tested.** It is lint-clean and unit-tested only. A permanent install needs the add-on to be signed (or Firefox Developer Edition).
4. **The local chat model is small.** With llama3.2:3b, generated answers are sometimes partial. For example, it described an older TV-power behaviour from the notes as the current one. Every sentence must cite evidence, otherwise Mindora falls back to quoted excerpts. A larger model (`Ollama.ChatModel`, such as an 8B model) gives better answers if the GPU allows. The extractive mode never invents text.
5. **Query latency is 8 to 15 s with the LLM** on an RTX 3050 4 GB. Retrieval itself is much faster. Use `--strategy direct` for exact lookups.
6. **Vendored third-party files in the vault.** About 400 notes are copies of jQuery-plugin READMEs under `Projects/*/dashboard/plugins/`. Dedup links the copies, but one copy of each (about 47 notes) is still indexed. To exclude them, add `"plugins"` to `Vault.ExcludedDirectoryNames` in `config.json`.
7. **Near-duplicate detection on very short notes.** Notes under about 40 words rarely reach the 0.80 shingle threshold after an edit, so they are kept as separate notes without a merge proposal.
8. **Scanned PDFs** (no text layer) are reported as failed, not OCR'd page by page.
9. **Handwriting** OCR quality is poor (Windows OCR is meant for printed text). whisper `base.en` is English only, so use `ggml-base.bin` for other languages.
10. **The receiver trusts the Windows user account.** Any program running as you that can read the DPAPI-protected token can post captures. This is the same boundary as your own files.
11. **Chrome blocks command-line extension loading**, so the automated browser e2e runs in Edge.
12. **Publishing is off after install** until you decide where generated notes go (ADR 0004). Until then Mindora only reads the vault.

13. **The first sync after this update ingests the vault's documents.** About 200 PDFs and a few DOCX and XLSX files are extracted and embedded, 300 changed files per pass, so the first hour after the upgrade is busy. Documents with enough text then get one knowledge note each under `<KnowledgeFolder>/Documents/`. Scanned PDFs without a text layer get no note (limitation 8).
14. **Link fixes in your own notes wait for approval.** After you rename or move a note outside Obsidian, links to it in your notes stay broken until you approve the proposal. Renames done inside Obsidian need nothing, because Obsidian fixes the links itself.
15. **Busy build folders can overflow the watcher.** Large builds (thousands of file events at once) can overflow its buffer. Mindora then runs a full reconciliation, which checks size and time first and finishes in seconds when little changed. Watch events never decide anything on their own.
16. **A copy and a rename look alike only while both exist.** A file copied and then deleted at its old place within the same pass is recognized as a move. A copy that keeps both files is a linked duplicate.

- **Signed-in ChatGPT renders long chats virtually.** Messages scrolled far off screen may not be in the page, so they are captured when you scroll to them. If the page gives no turn numbers, turns are numbered in page order, which can misnumber a chat that was opened scrolled to the middle.
