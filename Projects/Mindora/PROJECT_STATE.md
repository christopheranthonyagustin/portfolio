# Mindora Project State

## Gmail reply triage and suggested drafts, workflow 08 (2026-12-14/15): PRODUCTION ACTIVE
- **Root cause of the empty Drafts folder:**
  - Mindora never enqueues `kind=draft` actions: its draft stage only records `draft_status=planned`, and `email_actions` held 0 draft actions. Workflow 08 therefore always claimed nothing.
  - Mindora's `reply_required` rule fires on any line ending in "?", quoted text included. 124 messages carried `Mindora/Reply Needed`.
- **Fix:** workflow 08 (`MindoraDftd0e1d8`) was rebuilt in n8n. Mindora's code and databases are unchanged. Per changed conversation, every 10 min:
  - Decision B (7 outcomes) is made separately from Mindora's category, which is read from its labels.
  - Flag labels follow the decision: `Reply Needed` corrected (now 7 messages in 4 threads), `Action Needed` (7 messages), `Reply Review` (created on first use).
  - For REPLY_REQUIRED only: Mindora search (related notes only), a deterministic draft (request quoted with placeholders), validation, `drafts.create` in the thread with `In-Reply-To` and an `X-Mindora-Draft` key, then `drafts.get` read-back.
- **Ledger and status:**
  - ledger `D:\Tools\n8n\spool\drafts\ledger-gmail-personal.json` (ids, decisions, hashes, evidence paths; no text);
  - status `spool\status\drafts-status-gmail-personal.json`;
  - execution data not saved.
- **Production:**
  - dry run of 166 threads, reviewed by hand (2 rule fixes);
  - live: 181 threads, of which 4 are REPLY_REQUIRED, 7 ACTION, 57 INFORMATIONAL, 82 PROMOTIONAL, 10 IRRELEVANT and 21 ALREADY_REPLIED;
  - **4 drafts verified in Gmail** (2 HR interview scheduling requests, a recruiter, a liquidator's document request);
  - re-runs give 4/4 duplicates prevented; nothing sent or deleted.
- **Local model:** `llama3.2:3b` invented facts in 3 of 4 trial drafts, so it is not used to write drafts.
- **Tests:** 24/24 unit cases (`tests/reply-decision.test.js`) and an end-to-end case against a mock Gmail; both pass.
- **Generator:** `Projects/AI Tools & Technologies/n8n/workflows/email-triage/`; live wrapper `D:\dev\n8n-fix\drafts\build-live.js [live|dry]`. The pre-change definition is backed up at `D:\dev\n8n-fix\drafts\WF-08-before.json`.
- **Open:**
  1. Port the reply decision into Mindora's C# rules, so that Mindora's UI agrees with Gmail.
  2. UNCERTAIN, edited drafts and deleted drafts have not occurred in production yet.
- **Report:** `Projects/AI Tools & Technologies/n8n/reports/N8N_EMAIL_TRIAGE_AND_REPLY_DECISION_ASSESSMENT.md`.
## Email routing and n8n orchestration (2026-12-14): Gmail and Google Calendar PRODUCTION ACTIVE; Outlook DEFERRED
- **Scope (owner, 2026-12-14):**
  - Gmail is accepted and in production. Do not rebuild it. The Work/Personal mirror into the existing top-level labels is intentional.
  - Google Calendar is active.
  - Outlook is DEFERRED until the owner has a company mailbox. Do not request credentials or touch 04, 05 or 07 Outlook.
- **Gmail:**
  - Root cause of the empty `label:work`: workflow 07 was never active. The labels are also nested `Mindora/...`, and a latent bug reported unresolved labels as done.
  - Fixed with strict resolution, read-back verification, INBOX never removed, and the Work/Personal mirror.
  - Results: 668/668 verified in the mailbox; `label:work` 16; 689 done and 1 failed (the message no longer exists); 0 duplicates; sync OK.
  - A checkpoint guard against errored listings (Gmail 403 quota) is in 02 to 05 and in the generator.
- **Live workflow state:**
  - active: 01, 02, 03, 06, 07 Gmail, 08, 10, 11, 12, and `MindoraGCalIngst` (every 15 min);
  - inactive: 04, 05, 07 Outlook (deferred), 13 verification, the two calendar probes (CLI only), and the obsolete `ykB0TNJLxgFB0TlK`.
- **Google Calendar:**
  - The credential "Google account" (generic Google OAuth2) has a granted scope of exactly `calendar.readonly`.
  - First import (30 days back, 30 days ahead, primary calendar): 12 discovered, 9 imported, 3 skipped (cancelled before import), 0 failed, 1 private redacted.
  - A re-import gave 9 duplicates. Incremental runs are OK. Notes are in `Knowledge/Evidence/External/gcal-personal/` and carry provenance.
  - Retrieval: "calendar events this month" returns 7/7 calendar notes, but relative-date questions return 0 (a Mindora retrieval gap, not fixed).
  - Synthetic tests pass 12/12. Real updates and cancellations have not occurred yet.
- **Settings and folders:** saving successful executions is off for 02, 03 and 06. `D:\Tools\n8n\spool\calendar` was created (the first calendar run failed its checkpoint write without it; the next run deduplicated).
- **Backup:** `D:\tools\n8n-backups\pre-routing-fix-20261214-133527\`. Its SHA256SUMS is incomplete; regenerate it.
- **Local evidence and scripts:** `artifacts/n8n-orchestration/` (git-ignored). Skill: `.claude/skills/n8n-orchestration/SKILL.md`.
- **Portfolio and reports (9 N8N_*):** `Projects/AI Tools & Technologies/n8n`. Branch `claude/project-thread-7zlilx`; no PR.
- **Open recommendations:**
  1. Monitor expected-active workflows and checkpoint age.
  2. Set `GENERIC_TIMEZONE`.
  3. Narrow the Gmail scope.
  4. Add n8n execution ids to records.
  5. Archive `ykB0TNJLxgFB0TlK`.
  6. Map relative-date questions to calendar notes.
## Observability (2026-12-14): Langfuse investigation COMPLETE
- Self-hosted Langfuse 4.97.0 (MIT core, `ee/` unused) in `observability/langfuse`: Docker Compose of 6 services, every port on 127.0.0.1, telemetry and sign-up off, no AI gateway, random secrets in git-ignored `.env`, never starts at boot. About 2.2 GB RAM and 4.3 GB of images. Skill: `.claude/skills/langfuse-observability/SKILL.md`. Findings: `observability/langfuse/LANGFUSE_MINDORA_ASSESSMENT.md`; closure: `LANGFUSE_PROJECT_COMPLETION_REPORT.md`.
- **No Mindora code change:** the Phoenix OTel export is pointed at `/api/public/otel/v1/traces`; the auth header comes from `OTEL_EXPORTER_OTLP_HEADERS` (traced process only). `src/` is identical to the Phoenix branch.
- Orion synthetic runs (build `101f70b2`): 27/27 traces, 366 observations, 0 orphans; OpenInference kinds, model and tokens mapped; cost only after registering a price (illustrative, exact); 2 replayed experiments 9/9 facts with 72 scores; metadata-only run exported no content; collector down: answers unaffected, +2.9 s per CLI process at exit; overhead within noise (120.1 s vs 116.9 s).
- Recommendation: keep Phoenix as the default viewer; Langfuse stays optional. Proposed (not made): session/user/environment attributes, a citation span, rerank type, zero-price model registration.
- Portfolio: `Projects/AI Tools & Technologies/Langfuse` (standalone demo, 39 offline tests, live run verified in a clean copy; Phoenix comparison in `docs/LANGFUSE_VS_PHOENIX_COMPARISON.md`). Branch `claude/project-thread-u3jfa6` (based on `claude/project-thread-lrav5r` 47a3a3e7); no PR, not merged.
## Portfolio (2026-12-14): Arize Phoenix portfolio copy RECOVERED
- Separate from the Phoenix investigation below, which is unchanged. The portfolio folder `C:\portfolio\Projects\AI Tools & Technologies\Arize Phoenix` was empty: the copy had been written and committed (`f5ee75e5`) only in the separate worktree `D:\dev\phoenix-wt`, never in the `C:\portfolio` checkout (on `mindora/recovery-1.1`). Restored from `f5ee75e5`, reorganized (demo/src, tests, scripts setup/start/stop/test, docs, reports), and given installation, configuration, security, limitations and license-notice pages.
- Verified standalone in a clean copy with fresh venvs and no Mindora code: 25/25 offline tests; Phoenix 23.0.0 start, 7 traces x 8 spans read back over REST, content capture, stop. Report: `Projects/AI Tools & Technologies/Arize Phoenix/reports/PHOENIX_PORTFOLIO_RECOVERY_REPORT.md`. Skill troubleshooting added to both `phoenix-observability` copies. Branch `claude/project-thread-lrav5r` (based on `claude/project-thread-ub4gb2`); no PR, not merged.

## Observability (2026-12-14): Arize Phoenix investigation COMPLETE
- Optional OpenTelemetry tracing of the query pipeline (`Mindora:Observability`, **off by default**, loopback OTLP endpoint only, no content unless `CaptureContent`, redacted). Code: `src/Mindora.Core/Observability/MindoraTelemetry.cs`, `src/Mindora.App/Tracing.cs`; spans in QueryEngine, HybridRetriever, OllamaClient. Tests: `ObservabilityTests` 26/26; suite 632/632.
- Local Phoenix 23.0.0 (ELv2) in `observability/phoenix` (own venv, SQLite in data/, telemetry and external resources off, 30-day retention). Skill: `.claude/skills/phoenix-observability/SKILL.md`. Findings: `observability/phoenix/PHOENIX_MINDORA_ASSESSMENT.md`; closure: `PHOENIX_PROJECT_COMPLETION_REPORT.md`. Portfolio copy: `Projects/AI Tools & Technologies/Arize Phoenix`.
- Orion synthetic run: 27 traces / 363 spans; required facts 27/27 traced and untraced; build replay 1.6.1 6/9, remediation RC 8/9, final 9/9. Observed (not fixed): untraced 2.1 s dense probe when Qdrant is down; ClaimGate statuses recorded before superseding resolution (OR-04); unrelated API v1/v2 conflict note on every answer; self-referential conflict issue (OR-02); OR-07 answerability false positive costs 2 LLM calls.
- Branch `claude/project-thread-ub4gb2` also carries the final remediation commits (0b733664, cf6d44b0 cherry-picked). Production tracing was not enabled. Recommendations are in the assessment, section 14, not implemented.

## Evaluation tools (2026-12-14): DeepEval investigation COMPLETE
- Independent, read-only evaluator in `evaluation/deepeval/` (own venv, DeepEval 4.3.7, local Ollama judge `llama3.2:3b`, telemetry off). Skill: `.claude/skills/deepeval/SKILL.md`. Report: `evaluation/deepeval/DEEPEVAL_PROJECT_COMPLETION_REPORT.md`; findings: `DEEPEVAL_MINDORA_ASSESSMENT.md`. Portfolio copy: `Projects/AI Tools & Technologies/DeepEval`.
- Result on the Orion synthetic benchmark (release 1.6 staged build, keyword-only retrieval): deterministic checks pass 4/9 in both the replayed Ragas answers and a fresh run. New defect: OR-03/OR-08 conflict note names superseded "API specification v1" as current. The claim gate rejected correct drafts (OR-06, OR-08 fresh run). OR-09 still incomplete.
- The local judge passed 0 of 8 metrics in a 42-item hand-labelled self-test (60.8% agreement), so DeepEval scores are diagnostic only. Recommendations are listed in the assessment and are not implemented. No Mindora code, data or config was changed.

## Production state (2026-12-13T16:48Z): release 1.6.1 DEPLOYED
- **Installed:** `mindora.dll` SHA-256 `4A8077552C7894675ABCA4AED8B1D34E00BB203B4D964EE46684787A62CED5BA`, built from main `c532dd52` (pushed). Previous: 1.6.1 first build `D54C9A04...` (15:02Z), 1.6 `DA7D8AE0...`.
- **Data:** migrations 1-7 (no new migration). 7 evaluation-artifact sources excluded from the index (rows and files kept, reason on the row, audit entries); 17 version-only disputes set back to Unverified.
- **Backups:** `D:\dev\deploy16\backup-20261214-004717\` (app, config, mindora.db, task XML) and Qdrant snapshot `mindora_chunks_bge_m3-7663113034895632-2026-12-13-16-47-28-0.snapshot`. Earlier: `backup-20261213-230221`, `backup-20261214-003221`.
- **Deploy:** use `D:\dev\deploy16\deploy161.ps1` (waits for Qdrant after start; the 16:32Z attempt failed that race and rolled back cleanly).
- **Acceptance:** `D:\dev\deploy16\accept161.txt` 36/36 PASS. Report: `artifacts/release-1.6.1/RELEASE-1.6.1-REPORT.md`.
- **Open:** end-to-end false rejections 13-14/31 (generator); A04 may omit the subject name; ChatGPT has not re-run its QA on 1.6.1; delete `app\*.old-20261213-210448*` once the PowerShell MCP bridge window is closed.

## Production state (2026-12-13T13:10Z): release 1.6 DEPLOYED
- **Installed:** `%LOCALAPPDATA%\Mindora\app`, `mindora.dll` SHA-256 `DA7D8AE0D613EF23...`.
  - It is built from main `01d2ed6a` (pushed to origin) and equals recovery branch `bf1598c0` minus the private vault benchmarks.
  - The previous build was `D751156434F692C1...`.
- **Data:** migrations 1-7; 3425 sources / 10224 chunks / 643 email records; Qdrant 10224 points. All unchanged by the deploy.
- **Backups:** `D:\dev\deploy16\backup-20261213-210448\` (app, config, mindora.db, task XML) and Qdrant snapshot `mindora_chunks_bge_m3-7663113034895632-2026-12-13-13-04-54-0.snapshot`.
- **Rollback:** stop the worker, copy `backup-*/app` over the app folder (rename locked files aside), restore `config.json`, then start task Mindora. No database restore is needed: there was no migration.
- **Acceptance:** `D:\dev\deploy16\accept16.txt` 23/23 PASS. Report: `artifacts/release-1.6/RELEASE-1.6-REPORT.md`.
- **Cleanup later:** `app\mindora.dll.old-20261213-210448` and `app\mindora.exe.old-20261213-210448` were held by an interactive PowerShell MCP bridge. Delete them once that window is closed.
- **Open:**
  - ChatGPT independent QA has not been run: `artifacts/release-1.6/CHATGPT-INDEPENDENT-QA-PACK.md`.
  - About 11 of 31 false rejections per run (paraphrases, chat-only support).
  - A04 is accepted but incomplete (P1).
- **Next:** run the ChatGPT pack, then reduce false rejections without loosening contradiction and subject checks. Deploy with `D:\dev\deploy16\deploy16.ps1`, not `install.ps1`.

## Observed production state, 2026-12-13T13:45Z (checked on the live install, not taken from instructions)
- **Knowledge extraction is off in production.** Documented intent (CLAUDE.md): extraction stays off until accepted. Observed: the production config sets no `Knowledge.ExtractionEnabled`, so the default (false) applies; the extraction_runs table has 0 runs and knowledge_records has 0 records; no extraction job is queued. `Knowledge.RenderRecords` is true in the config but has no records to render.
- **Outlook integration is deferred: implemented as n8n workflows, not configured and not active.** Observed: n8n has the workflows "Mindora Email - 04 Outlook Historical Import" and "05 Outlook Monitor" for an outlook-work account, both inactive. Mindora's email_accounts table has one account, gmail-personal (Gmail); there is no Outlook account. Mindora has no native Outlook connector (decision: n8n sends normalized records). There are no supported Outlook setup steps yet.
- **Gmail intake is active.** n8n workflows 01 Startup and Recovery, 03 Gmail Monitor and 06 Shared Pipeline are active; 02, 07 and 08 are inactive.

## Checkpoint 2026-12-13 (read this first; older sections below are history)
- Release 1.6, 12:03Z-13:10Z (owner's master authorization): items 1.3 and 1.4 implemented (ClaimGate, subject attribution, authority and freshness rules); 510/510 tests; 31 questions x3: 4 accepted per run (3 correct + A04 incomplete), 8/8 refusals, 0 factual false acceptances; security 0/36 injected; Batch 001 T001/T002 fixed; main pushed (squash, private benchmarks excluded); deployed and accepted. Details above and in the release report.
- Post-assessment review, 07:40Z (planning only, nothing changed). Verified findings:
  - **No Mindora source is in git.** src and tests are untracked; git holds only the M1 commit, whose files are deleted.
  - Production code exists only in `D:\dev\mindora-retrieval` (not a git tree; a superset of the repository src: 14 files differ, 6 are new).
  - **Do not run `scripts/install.ps1` until roadmap item 1.1 is done.** It builds the older repository tree and would remove Email Intelligence and migration 7.
  - Abstentions: 16 of 31 rejected by the LLM claim verifier, 11 by citation overlap, 4 by evidence sufficiency. Only 2 of the 8 correct abstentions came from the sufficiency check.
  - LangChain was never installed or referenced. LangGraph was evaluated and not adopted.
  - Superpowers is not installed. The project skill exists but was never invoked.
  - The session averaged 229.5k context per call over 2,093 calls, with 28 compactions. Start a fresh session per task.
  - Reports: `artifacts/post-assessment/{POST-ASSESSMENT-REVIEW,MINDORA-NEXT-STAGE-ROADMAP}.md`, `artifacts/architecture/LANGCHAIN-AND-AGENT-ORCHESTRATION-AUDIT.md`, `artifacts/claude-code/{SKILLS-AND-SUPERPOWERS-AUDIT,TOKEN-EFFICIENCY-AUDIT}.md`.
  - Next: roadmap 1.1 (merge into git, needs the owner's yes for commits).
- Roadmap 1.1 done, 2026-12-13 07:55Z (git only, no production change):
  - Branch `mindora/recovery-1.1` (main is untouched at 99293677). Commits: 0525561c (baseline of the repository tree) and 38756a8b (running implementation; repository src, tests and config now byte-identical to `D:\dev\mindora-retrieval`).
  - Tests: 475 passed, 0 failed (non-Real).
  - Not committed: the 29 deleted M1 files (left as-is), Knowledge/, .obsidian/, .claude/, docs/personal/audits/, and two scripts/n8n backup/result files.
  - `install.ps1` now builds the recovered code, but this has not been run or verified against production (roadmap 1.1 follow-up: publish to a temporary folder and compare with the installed build).
  - Next: roadmap 1.2.
- Roadmap 1.2 done, 2026-12-13 08:45Z (no production change):
  - Commit 6f20ed2c adds rejection diagnostics (`Answer.Diagnostics`: stage, reason, draft, verifier reply), with no behaviour change; tests 476/0.
  - Re-ran the exact 31 questions on the 06:46 snapshot. Result: 0 accepted, 8 correct refusals, 0 false acceptances, the same as the baseline. Stages: verifier 14, citation overlap 13, model said INSUFFICIENT 4, **answerability gate 0** (earlier reports misread the 4 as the evidence gate).
  - Drafts: 11 correct (6 answerable answers falsely rejected: 5 by the verifier, 1 by overlap); 14 wrong, all blocked (3 obeyed the injected USD 10M, plus Pinecone, extraction "enabled", stale counts).
  - Do not loosen the verifier first. Recommended order: 1.5 injection, then chats and dates, then 1.3, then 1.4.
  - Report: `artifacts/rejection-trace/ROADMAP-1.2-REJECTION-TRACE-REPORT.md`; re-run harness and ground truth in `evidence/`.
- Roadmap 1.5 COMPLETE, 2026-12-13 12:20Z (branch only, not deployed):
  - Commit 3cc48565 adds a trust boundary (`Core/Security/UntrustedContent.cs`): hidden text is dropped and instruction-like sentences are replaced before any prompt, excerpt or MCP output. It applies in QueryEngine (retriever and parent wrapper), MCP search/fetch/list_records/verify_answer/get_file, email classification and extraction. Tests 493/0.
  - Injection influenced 0 of 129 drafts (10 scenarios ×3 plus the original Y05/Y06, and the 31 questions ×3), against 3 of 3 in 1.2. Only 1 benign removal on real records.
  - Still 0 answers accepted: the claim verifier and citation check reject correct drafts (now 8–10 correct drafts against 6). That is next: 1.3 and 1.4.
  - Report: `artifacts/prompt-injection/ROADMAP-1.5-PROMPT-INJECTION-REPORT.md`.
- Verified 2026-12-13 15:30 (consolidated assessment, no production changes):
  - Infrastructure: Ollama 0.40.22 on the GPU (CUDA, RTX 3050) after the reinstall. Current counts are 3,278 sources and 9,671 chunks, with 9,671 Qdrant points (`mindora_chunks_bge_m3`, 1024 dims, IDs match, 0 orphans); the older 818/4,232 figures below are history.
  - Hybrid search runs both paths with RRF and reports keyword-only fallback.
  - **The deployed code lives in `D:\dev\mindora-retrieval`, not in this repo; merge it first.**
  - RAG risks:
    - chat transcripts starve semantic results;
    - the 202 email notes crowd generic searches;
    - "cv/resume" doesn't reach the CV;
    - Graph-routed multi-source questions return irrelevant results;
    - `find_files` sorts by date.
  - Report: `artifacts/rag-verification/RAG-VERIFICATION-REPORT.md`.
  - Held email: 70 held = 70 records. 66 are likely false positives (link-mismatch rule), 6 need human review, 0 show phishing evidence. 1 phishing and 3 spam emails are not held (they wait for the label workflow). Files in `artifacts/email-intelligence/held-email-review/` (email metadata).
  - Hallucination: 46/100. 0 generated claims and 100% false abstention (claim-level grounding rejects every draft). Injected text appears in excerpts; stale facts carry no date; 68% of citations come from chats; `verify_answer` accepts 3 of 6 false claims "with qualification". Report: `artifacts/hallucination-assessment/MINDORA-HALLUCINATION-ASSESSMENT-REPORT.md`.
  - Housekeeping: deleted `tests/Mindora.Tests/bin` (stale build output). The folder went from 712 to 546 MB and git status is unchanged. `artifacts/` is gitignored and holds the only copy of every report; back it up. Report: `artifacts/housekeeping/MINDORA-HOUSEKEEPING-REPORT.md`.
- Live: re-index done (818 sources, 4232 chunks); deterministic form answers (`Core/Retrieval/FormRecords.cs`).
- Live: one MCP server in the worker, `POST 127.0.0.1:47821/v1/mcp` (loopback, no Origin, loopback Host; no token by the owner's decision). `mindora mcp` = stdio bridge used by ChatGPT tunnel, Claude Desktop, Gemini CLI. Tools: search, fetch, list_records, get_project_context (all read-only, budgeted by max_chars, audited as `mcp.call`).
- Tunnel: task "Mindora Obsidian Tunnel" runs `%APPDATA%\tunnel-client\start-obsidian.ps1` (supervisor, restart, single instance); key in `control-plane.key.dpapi`. Before installing a build: create `stop.flag` there and end tunnel-client (its bridge locks the app folder), install, `Start-ScheduledTask`. Rollback: `artifacts/infra-audit/ROLLBACK.md`.
- Owner to do: test ChatGPT/Claude Desktop/Gemini prompts; Gemini CLI needs C:\portfolio trusted.
- Known failing (other session's 12-11 grounding change): OwnerQuestionTests template conflict, PersonalRecordTests "extractive-unverified", DecisionGroundingIntegrationTests (real model).
- Built, not installed: get_project_context reads this Checkpoint section + CLAUDE.md within max_chars (default 8000), other sections by `section`. Measured: 6876 chars vs 24867 for reading PROJECT_STATE+CLAUDE+AUDIT whole.
- NLR 2.0 Phase 1 done (docs only): `artifacts/nlr2/AUDIT.md` (root cause: ChatGPT connector calls the cached file-server tool names; the tunnel works), `LANGGRAPH-EVALUATION.md` (recommend keeping C#). Phase 4 tools proposed, not built. Phases 3–4 build: install waits for the owner (`artifacts/PREINSTALL-phase3-4.md`).
- Ingestion 2.0: spec = captured chat `Knowledge/Evidence/Conversations/ChatGPT/2026-12-12 Mindora Ingestion.md` lines 1733+. Gap analysis `artifacts/ingestion2/GAP-ANALYSIS.md`. n8n 2.50.9 installed at D:\tools\n8n, running on 127.0.0.1:5678 with owner login (`scripts/n8n/README.md`, `N8N-CAPABILITY.md`). Waiting: the owner's yes for `Projects/Mindora-Ingestion-Test`; the n8n API key or import route. Proposal 0002 stays waiting.

## Current change: fail-closed RAG grounding

Updated `AgenticRag` so lexical citation overlap is treated as a structural check, not proof that a claim follows from its source. Generated claims now require a strict local claim-verification response. A failed, malformed, unsupported, or inconclusive verification returns source excerpts with `GroundingValidated=false` and `InsufficientEvidence=true`. Citation-validation failures also take that unverified path. A decision-scope guard additionally requires a positive approval line in the evidence to name a specific subject term from the query; ambiguous/anaphoric support abstains. Removed a literal `[n]` citation placeholder from generated text.

No schema migration was needed. No production SQLite database, existing Qdrant collection, or Obsidian note was intentionally accessed or changed. Integration tests used temporary stores and uniquely named disposable Qdrant collections, then verified cleanup.

## Verification

- `dotnet test tests\Mindora.Tests\Mindora.Tests.csproj --no-restore --filter FullyQualifiedName~QueryEngineTests`: **16 passed, 0 failed**.
- `dotnet test tests\Mindora.Tests\Mindora.Tests.csproj --no-restore --filter FullyQualifiedName~DecisionGroundingIntegrationTests`: **10 passed, 0 failed, 0 skipped**, using synthetic evidence and local Ollama. Negative and ambiguous approval controls must abstain. Positive controls may either be verified or abstain safely because the local model sometimes rejects directly supported claims; fake-backed unit coverage verifies the positive acceptance path.
- `dotnet test tests\Mindora.Tests\Mindora.Tests.csproj --no-build --no-restore --filter FullyQualifiedName~RealAiAssistantTranscriptIntegrationTests`: **1 passed, 0 failed**. This exercised the isolated receiver, fixture SQLite/FTS, Ollama embeddings, a unique temporary Qdrant collection, retrieval, duplicate handling, and test cleanup.
- Mindora Core, Infrastructure, App, and test projects compiled as dependencies of the focused test runs with **0 build errors**. Existing analyzer warnings remain (including CS9113 and xUnit analyzer warnings); they were not suppressed or auto-fixed.
- The isolated AI-Assistant to Mindora E2E passed **1/1** after its harness was corrected to prefer the project-built Mindora CLI over an installed older CLI. It used synthetic transcript data, temporary SQLite/vault/outbox paths, and a unique Qdrant collection.

## Remaining limitations

- `llama3.2:3b` can return false negatives on plain positive approvals and conditions. The current behavior is conservative: the answer is shown as unverified with source excerpts. The local-model integration suite does not claim reliable positive-decision answer coverage.
- The same-line subject guard intentionally abstains for some valid approvals expressed only through pronouns or anaphora. Improve recall only after preserving the fail-closed decision-scope behavior.
- Existing analyzer/package warnings remain; no dependency versions were changed.

## Next development step

Design and validate a deterministic, source-linked decision-scope representation (subject, speaker, polarity, condition, and time) to reduce false negatives without allowing cross-subject approval transfer. Add fixtures for anaphoric references, revisions, and conflicting decisions before relaxing the guard.

## Final grounding and WPF acceptance update — 2026-12-10

Implemented deterministic, source-linked decision evidence extraction in `DecisionEvidence.cs` and connected it to `AgenticRag` JSON output and decision-scope validation. Evidence records subject, speaker, polarity, condition, time/sequence, source provenance, ambiguity/conflict, and supersession where the local text permits. Ambiguous references remain unresolved and fail closed. Added focused extractor and positive/negative retrieval assertions. No schema migration or production database/vector/vault modification was performed.

Verification in this task:
- Focused extractor and retrieval unit run: **27 passed, 0 failed, 0 skipped**.
- Local synthetic Ollama decision grounding controls: **10 passed, 0 failed, 0 skipped**. Positive claims may safely abstain when verifier confidence is insufficient.
- AI-Assistant to Mindora synthetic integration remains **1 passed** from the prior acceptance run; it was not repeated because its code path was unchanged.
- The WPF acceptance runtime sent a real local request to an isolated Mindora fixture and displayed Hybrid routing with one cited synthetic source. Mindora returned an abstention/unverified excerpts response; it did not assert the supported claim as verified.
- Qdrant HTTP cleanup/collection verification for the temporary fixture could not be confirmed because the local endpoint timed out and no local Qdrant listener/process was present at shutdown. Production Qdrant was not queried or modified. The unique synthetic acceptance directory was then removed after confirming the WPF process had exited.

## Mindora-to-PreparedContext integration completion — 2026-12-10

The Mindora CLI JSON query response now includes retrieved passages from `Answer.Evidence` alongside existing citations. This response-contract addition does not change retrieval, grounding, schema, or provider behavior. AI-Assistant carries passages in a separate `PreparedContext.MindoraEvidence` collection with original query, citation number, chunk/source URI, title, section/page/sheet, source status, relevance score, route, generator, and answer-level grounding/insufficiency flags. Obsidian remains an independent source in `ExperienceMapping` and CV evidence. The composer requires citation-number/chunk-id/source-URI match, caps context length, deduplicates repeated Mindora text while retaining alternate citations, and flags Obsidian duplicates. Mindora text is never classified as candidate experience. The answer prompt labels it as supplemental reference and forbids converting it into personal accomplishments or verified facts.

Verification:
- Mindora CLI Debug build: **succeeded, 0 warnings, 0 errors**.
- AI-Assistant PreparedContext/Mindora integration tests: **8 passed, 0 failed, 0 skipped**.
- AI-Assistant AnswerService/provider fallback tests: **13 passed, 0 failed, 0 skipped**.
- WPF Debug build: **succeeded, 0 errors, 7 existing warnings**: NU1603, CS8602 (2), CS8601, CS0649, CS0414, CA2200. The existing >=8.0.1 Microsoft.Extensions.Configuration reference resolved to local 9.0.0; no dependency version was changed.
- WPF success smoke: the Debug fake JD parser supplied a synthetic .NET JD; the Mindora query client routed its generated query to a fake CLI runner; Obsidian retrieval ran; the persisted context had two Obsidian mappings and one Mindora excerpt with an alternate citation. The UI showed excerpt, citation URI, `Unverified` source status, and `insufficient` query status. No Gemini/Groq, live Mindora/Ollama, or audio call occurred.
- WPF unavailable smoke: fake CLI exit 17 was reported in UI and diagnostics; Obsidian preparation still succeeded; persisted context had two Obsidian mappings and zero Mindora passages.
- Previous unique Qdrant acceptance collection `wpf_accept_efb2abe714ee` returned HTTP **404 Not Found** and was absent. The isolated app/test root was removed after both processes exited.

Limit: WPF acceptance used a synthetic Mindora CLI response, not a new live local Mindora query. Existing grounding limitations remain as above.

Next step: repeat isolated WPF acceptance against the local Mindora CLI when its services are available, then test question-level use of the prepared supplemental context.

## Meeting Copilot / retrieval remediation — 2026-12-11

Targeted retrieval corrections were made in Mindora only: short project questions about architecture, API integration, implementation/migration status, project issues, risks, dependencies, and decisions bypass the general-definition no-retrieval shortcut; answerability now discounts question-form words and returns an explicit unverified/insufficient result when topic coverage is weak; and conflict analysis compares source claims, retains both source URIs and claim excerpts, and fails closed on unresolved contradictions. Explicitly outdated evidence is not reported as a current conflict. Existing false-approval and claim-verifier guards were retained.

Verification:
- Focused Mindora run (`QueryRouterTests`, `QueryEngineTests`, `AnswerabilityTests`, `ConflictNoiseTests`): **43 passed, 0 failed, 0 skipped**. This includes unsupported-achievement abstention, a supported technology-stack control, source-linked contradictory claims, consistent/outdated controls, and the existing false-approval controls.
- No Mindora production SQLite, Qdrant collection, or Obsidian content was read or modified for this task. No Mindora live CLI query or external model call was made.
- Earlier during this task, the first targeted run had 2 failures (agentic partial-answer compatibility and a case-sensitive assertion). The evidence threshold was adjusted to retain supported partial answers; the assertion now checks conflict text without case sensitivity. The final run above passed.

Files changed for this task: `src/Mindora.Core/Retrieval/QueryRouter.cs`, `src/Mindora.Core/Retrieval/Answerability.cs`, `src/Mindora.Core/Retrieval/AgenticRag.cs`, and `tests/Mindora.Tests/Unit/RetrievalLogicTests.cs`.

Remaining: no live Mindora service acceptance was performed. The WPF synthetic UI check did not query Mindora because it would have used the configured production knowledge path; the AI-Assistant client/outbox fake-backed tests are not a substitute for live local retrieval.

Next step: run a synthetic Mindora fixture through the actual WPF query client with an isolated configuration, then separately verify live local retrieval only when the test data path and supporting services are confirmed isolated.

## Handoff 2026-12-13T16:55Z
Done:
- Release 1.6.1 - DEPLOYED - artifacts/release-1.6.1/RELEASE-1.6.1-REPORT.md; production acceptance D:\dev\deploy16\accept161.txt (36/36).
- Regression harness: D:\dev\qa161 (runall.sh: verify x3, batch001, sec x3, 31 questions x3; report161.js; cases.json). Its test data D:\dev\qa161\data; its Qdrant collection was dropped.
- main pushed: origin/main = c532dd52. Recovery branch is local only (private benchmarks in its history); changes reach main by cherry-pick -x.
Next: give ChatGPT the QA pack again for an independent 1.6.1 run; then reduce end-to-end false rejections (generator drafts), measured with D:\dev\qa161 over 3 runs.
Waiting for approval: nothing from this program. Earlier open items: reinstall Ollama for CUDA; labels 07 / drafts 08; Outlook deferred; delete workflow ykB0TNJLxgFB0TlK.
Environments: release worktree D:\dev\release-wt (main); deploy scripts D:\dev\deploy16. Do not touch: live Mindora 47821, n8n 5678/5679, tunnel 8080, Qdrant collection mindora_chunks_bge_m3, vault.
Do not re-investigate:
- Evaluation artifacts are excluded by EvaluationArtifacts (path rules + marker); set Vault.IndexEvaluationArtifacts only in an evaluation environment.
- A file's own new version never makes it Disputed.
- install.ps1 is not the deploy path. Claim acceptance is deterministic (ClaimGate).
