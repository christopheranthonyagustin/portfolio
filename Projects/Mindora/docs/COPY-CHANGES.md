# Source copy for the NLR 2.0 retrieval tools (not installed, not merged into C:\portfolio\Projects\Mindora)

Made 2026-12-13 from the main tree (which holds the Phases 3-4 build awaiting the owner's install confirmation).

| File | Change |
|---|---|
| src/Mindora.App/RetrievalTools.cs (new) | status, find_files (name/type/date, cv~resume, families, latest), get_file (identity, sha256, text with page/slide/sheet refs from index or extracted now, optional bytes <= 5 MB, exists:false), related (links, backlinks, shared tags), lexical/semantic modes, optional folder/type filters, file-server compatibility helpers |
| src/Mindora.App/McpServer.cs | new tools in tools/list (when RetrievalTools is present); search: mode, folder, types, score/lexical_score/semantic_score, route; hidden compatibility names list_allowed_directories, read_text_file, read_file, read_multiple_files, list_directory, search_files, get_file_info; embedded resource for get_file bytes |
| src/Mindora.App/Composition.cs, Receiver.cs | RetrievalTools registered; /v1/mcp gets it |
| src/Mindora.Core/Retrieval/AgenticRag.cs | RetrieveAsync(forceHybrid) for mode=hybrid |
| src/Mindora.Infrastructure/Extraction/DocumentExtractors.cs, Composition.cs | PptxExtractor (slides, tables, speaker notes, slide number as page) |
| src/Mindora.Core/Options/MindoraOptions.cs, config/config.example.json | .pptx in DocumentExtensions (live config.json needs the same entry at install) |
| tests: RetrievalToolsTests.cs (7), N8nRecordContractTests.cs (1) | new |

Test result on this copy: 437 passed, 3 failed (the same 3 failures as the main tree since the 12-11 grounding change).
Identity/organization filters: not available until the identity registry (Ingestion 2.0 phase 4) exists; folder and type filters work now. Unfiltered search stays the default.

## 2026-12-13 additions: retrieval fixes 1-5 and Evidence Intelligence
| File | Change |
|---|---|
| src/Mindora.Core/Retrieval/QueryNormalizer.cs (new) | identifier normalization (fix 3) |
| src/Mindora.Core/Retrieval/RetrievalQuality.cs (new) | RetrievalRequest, RetrievalDiagnostics, short-query rule (fix 4), duplicate collapse (fix 5) |
| src/Mindora.Core/Evidence/EvidenceAssessor.cs, ClaimVerifier.cs (new) | evidence quality/sufficiency, claim verification |
| src/Mindora.Core/Retrieval/AgenticRag.cs | IRetriever.HybridDetailedAsync (default impl), QueryEngine.RetrieveDetailedAsync |
| src/Mindora.Core/Retrieval/Fusion.cs | rerank coverage with identifier forms |
| src/Mindora.Core/Model/Domain.cs, Options/MindoraOptions.cs | AlsoIn; ShortQueryTermFloor, ResultDedupThreshold, ExclusionOverfetch |
| src/Mindora.Infrastructure/Data/Store.cs | chat filter in SQL, identifier phrases in FTS query, SourceTimes |
| src/Mindora.Infrastructure/Retrieval/HybridRetriever.cs | exclusion before candidate selection (fix 1), Diagnose (fix 2), floor and dedup |
| src/Mindora.App/McpServer.cs, RetrievalTools.cs | diagnostics and evidence in search; verify_answer tool |
| src/Mindora.App/Program.cs | dev command mcp-rpc (one JSON-RPC message, no HTTP) |
| tests: RetrievalQualityTests.cs, Unit/EvidenceAndQueryTests.cs | new |

## 2026-12-13 validation follow-up
| File | Change |
|---|---|
| src/Mindora.Core/Retrieval/QueryNormalizer.cs | more stop words |
| src/Mindora.Core/Retrieval/RetrievalQuality.cs | TermRarity; diagnostics TermDocumentFrequency |
| src/Mindora.Core/Retrieval/Fusion.cs | rerank coverage half plain, half rarity-weighted |
| src/Mindora.Core/Retrieval/AgenticRag.cs | FindConflicts compares standalone date lines (certificate-date defect) |
| src/Mindora.Core/Evidence/EvidenceAssessor.cs | rarity coverage; a term found in no source -> Insufficient / NoRelevantEvidence |
| src/Mindora.Core/Evidence/ClaimVerifier.cs | separate support/contradiction tracking; conditional rows; address matching; state opposites; absent figure -> Unsupported |
| src/Mindora.Core/Options/MindoraOptions.cs | TermRarityWeighting (default true) |
| src/Mindora.Infrastructure/Data/Store.cs | TermRarity (FTS counts per term) |
| src/Mindora.Infrastructure/Retrieval/HybridRetriever.cs | rarity passed to rerank and trace |
| src/Mindora.App/McpServer.cs | rarity in search/verify_answer; verify_answer retrieves for question and draft; term_document_frequency in diagnostics |
| tests | EvidenceAndQueryTests (+4), OwnerQuestionTests (+1 regression), PersonalRecordTests and DecisionGroundingIntegrationTests updated to the safe refusal wording |

## 2026-12-13 connector reliability (spec 1, phase 2)
| File | Change |
|---|---|
| src/Mindora.App/Readiness.cs (new) | HEALTHY / DEGRADED / STARTING / FAILED from sqlite, vault, in-process MCP initialize + tools/list, keyword search, fetch, Ollama, Qdrant |
| src/Mindora.App/Receiver.cs | GET /v1/health/ready (200 HEALTHY/DEGRADED, 503 otherwise) |
| src/Mindora.App/Program.cs | startup log lines (pid, port, data, readiness and tools); clean message and exit 75 when the port is taken |
| src/Mindora.App/McpServer.cs, RetrievalTools.cs | hidden legacy alias directory_tree |

## 2026-12-13 Email Intelligence 1.1 (phase 2; off by default: Mindora:Email:Enabled=false)
| File | Change |
|---|---|
| src/Mindora.Infrastructure/Data/Migrations.cs | migration 7 email_registry (additive): email_accounts, email_messages, email_events (append-only), email_actions |
| src/Mindora.Core/Email/EmailRules.cs (new) | EmailMessage model; deterministic security screening (phishing, spam, risky attachments, look-alike domains, link mismatch, auth failures); rule classification; reply/action/deadline cues; quote/signature stripping |
| src/Mindora.Infrastructure/Email/EmailRegistry.cs (new) | intake (idempotent by provider+account+message id; checkpoint advances in the same transaction, forward only); leases; retries 1m/5m/15m/1h/4h then DEAD_LETTER; REVIEW_REQUIRED; WAITING_FOR_AI; recovery; label/draft actions for n8n; status |
| src/Mindora.Infrastructure/Email/EmailProcessor.cs (new) | stages: security -> classification (rules, then local model only for UNKNOWN) -> label action -> ingestion through ExternalRecords -> reply detection; never sends, deletes or marks read |
| src/Mindora.Core/Options/MindoraOptions.cs | EmailOptions (Enabled=false, AiClassification, ReconcileOverlapDays=2, MaxRetries=8, LabelPrefix, MaxBatch) |
| src/Mindora.App/Receiver.cs | /v1/email/messages, /checkpoint, /sync-result, /actions (claim, per account), /actions/{id}/result, /status, /{id}/reprocess |
| src/Mindora.App/Composition.cs, Services.cs, Worker.cs | DI; job kind email.process; email recovery every minute |
| tests | EmailIntelligenceTests (9, new); StorageTests migration list 1..7; receiver fixture registers EmailRegistry |
