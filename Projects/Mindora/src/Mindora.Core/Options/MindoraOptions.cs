namespace Mindora.Core.Options;

/// <summary>Root configuration. Bound from the "Mindora" section of appsettings / user config.</summary>
public sealed class MindoraOptions
{
    public const string Section = "Mindora";

    /// <summary>Obsidian vault root. Read recursively; written only through the publishing policy.</summary>
    public string VaultPath { get; set; } = @"C:\portfolio";

    /// <summary>Runtime data root (database, logs, temp media, backups). Outside the vault by default.</summary>
    public string DataPath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mindora");

    public VaultOptions Vault { get; set; } = new();
    public PublishingOptions Publishing { get; set; } = new();
    public IngestionOptions Ingestion { get; set; } = new();
    public OllamaOptions Ollama { get; set; } = new();
    public QdrantOptions Qdrant { get; set; } = new();
    public RetrievalOptions Retrieval { get; set; } = new();
    public AgenticOptions Agentic { get; set; } = new();
    public ReceiverOptions Receiver { get; set; } = new();
    public MediaOptions Media { get; set; } = new();
    public DedupOptions Dedup { get; set; } = new();
    public StorageOptions Storage { get; set; } = new();
    public SyncOptions Sync { get; set; } = new();
    public KnowledgeOptions Knowledge { get; set; } = new();
    public EmailOptions Email { get; set; } = new();
    public ObservabilityOptions Observability { get; set; } = new();

    public string DatabasePath => Path.Combine(DataPath, "mindora.db");
    public string LogsPath => Path.Combine(DataPath, "logs");
    public string TempPath => Path.Combine(DataPath, "temp");
    public string BackupsPath => Path.Combine(DataPath, "backups");
    public string SecretsPath => Path.Combine(DataPath, "secrets");
    public string InboxPath => Path.Combine(DataPath, "inbox");
}

public sealed class VaultOptions
{
    /// <summary>File extensions discovered as vault notes.</summary>
    public List<string> NoteExtensions { get; set; } = [".md"];

    /// <summary>
    /// Leave out documentation of third-party libraries copied into code folders (folders named plugins, vendor, vendors,
    /// third_party, bower_components, fonts): READMEs of jQuery plugins and icon fonts are not your knowledge and would
    /// crowd search results and related links. Set to false to index them.
    /// </summary>
    public bool ExcludeThirdPartyDocs { get; set; } = true;

    /// <summary>
    /// Index evaluation-only material (QA packs, acceptance logs, Mindora test reports, benchmark sets, fixtures, prompt-injection
    /// test sets; see EvaluationArtifacts). Off in production: such files would answer the questions they were written to test.
    /// Turn on only in an evaluation environment with its own data path.
    /// </summary>
    public bool IndexEvaluationArtifacts { get; set; }

    /// <summary>Directory names excluded anywhere in the tree (runtime/build/tool folders).</summary>
    public List<string> ExcludedDirectoryNames { get; set; } =
    [
        ".git", ".obsidian", ".trash", ".vs", ".vscode", ".idea", "node_modules", "bin", "obj",
        "packages", "dist", "build", "out", "TestResults", "artifacts", "__pycache__", ".venv", "venv",
        ".next", ".cache", "coverage", "wwwroot\\lib"
    ];

    /// <summary>Vault-relative paths (prefix match, case-insensitive) excluded from ingestion.
    /// Mindora's own source/test/extension folders are excluded to prevent recursive ingestion.</summary>
    public List<string> ExcludedRelativePaths { get; set; } =
    [
        "Projects/Mindora/src", "Projects/Mindora/tests", "Projects/Mindora/extension",
        "Projects/Mindora/artifacts", "Projects/Mindora/scripts", "Knowledge/_Mindora Proposals"
    ];

    /// <summary>Largest note accepted for ingestion, in bytes.</summary>
    public long MaxNoteBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>Document types inside the vault that are monitored and ingested alongside notes (the whole portfolio,
    /// not only Markdown). Code, web assets and media are not included by default; media goes through the inbox.</summary>
    public List<string> DocumentExtensions { get; set; } = [".pdf", ".docx", ".xlsx", ".xlsm", ".pptx"];

    /// <summary>Largest document accepted for ingestion, in bytes.</summary>
    public long MaxDocumentBytes { get; set; } = 100L * 1024 * 1024;
}

/// <summary>Continuous portfolio and Obsidian synchronization (watcher + reconciliation).</summary>
public sealed class SyncOptions
{
    /// <summary>React to file system change notifications (in addition to scheduled reconciliation).</summary>
    public bool WatchEnabled { get; set; } = true;
    /// <summary>Quiet time after the last change notification before changes are processed.</summary>
    public int DebounceMilliseconds { get; set; } = 3000;
    /// <summary>Days a missing source (and the knowledge that depends on it) stays recoverable before it is treated as deleted.</summary>
    public int MissingRetentionDays { get; set; } = 30;
    /// <summary>After the retention period, drop the stored raw text and versions of a deleted source (audit and metadata are kept).</summary>
    public bool PurgeDeletedContent { get; set; } = true;
    /// <summary>Largest number of new or changed files processed in one pass; the rest continue in the next pass.</summary>
    public int MaxFilesPerPass { get; set; } = 300;
    /// <summary>Temporary files older than this are removed from the data temp folder during reconciliation.</summary>
    public int TempRetentionHours { get; set; } = 24;
}

public sealed class PublishingOptions
{
    /// <summary>Vault-relative folder that holds Mindora-generated knowledge notes.</summary>
    public string KnowledgeFolder { get; set; } = "Knowledge";

    /// <summary>Vault-relative folder that holds pending proposals awaiting approval.</summary>
    public string ProposalsFolder { get; set; } = "Knowledge/_Mindora Proposals";

    /// <summary>When false every write is planned and audited but nothing is written (dry run).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Allow automatic application of "safe" refinements to project documentation (versioned).</summary>
    public bool AutoApplySafeRefinements { get; set; } = false;

    /// <summary>Publish knowledge notes for documents (PDF/DOCX/XLSX) processed through RAG.</summary>
    public bool PublishDocuments { get; set; } = true;

    /// <summary>
    /// Write one classified note per useful conversation (Learning, Projects, …) besides its evidence transcript. Turn off
    /// once records and dashboards replace those notes: transcripts are still written, and the conversation is still indexed.
    /// </summary>
    public bool ClassifiedConversationNotes { get; set; } = true;

    /// <summary>Documents with less extracted text than this are indexed but get no knowledge note.</summary>
    public int MinDocumentChars { get; set; } = 600;

    /// <summary>Path fragments (case-insensitive) that mark approval-required portfolio assets (CVs, profiles, case studies).</summary>
    public List<string> ApprovalRequiredPatterns { get; set; } =
    [
        "cv", "resume", "résumé", "curriculum", "profile", "case-study", "case study", "casestudy", "portfolio"
    ];
}

public sealed class IngestionOptions
{
    /// <summary>Seconds between automatic vault scans in the background worker.</summary>
    public int ScanIntervalSeconds { get; set; } = 900;
    public int MaxChunkChars { get; set; } = 1800;
    public int MinChunkChars { get; set; } = 200;
    public int ChunkOverlapChars { get; set; } = 0;
    /// <summary>Chunking strategy: structure (default), fixed, recursive, markdown-section, paragraph, conversation, table-aware, parent-child.
    /// Changing it re-chunks sources as they are next processed ('mindora reindex' to apply everywhere). Measure first with 'mindora eval'.</summary>
    public string ChunkingStrategy { get; set; } = Mindora.Core.Text.ChunkingStrategies.Structure;
    public Mindora.Core.Text.ChunkingConfig Chunking => new(ChunkingStrategy, MaxChunkChars, MinChunkChars, ChunkOverlapChars);
    public int MaxAttempts { get; set; } = 5;
    /// <summary>Additional document folders (outside or inside the vault) scanned for PDF/DOCX/XLSX/HTML/TXT/media.</summary>
    public List<string> DocumentRoots { get; set; } = [];
    /// <summary>Seconds of inactivity after which a captured conversation is normalized and published.</summary>
    public int ConversationSettleSeconds { get; set; } = 600;
}

/// <summary>Knowledge records (phase 2): extraction of evidence-linked facts from conversations and their reconciliation.</summary>
public sealed class KnowledgeOptions
{
    /// <summary>Run knowledge.extract after each conversation settles. Off until extraction quality has been measured and accepted.</summary>
    public bool ExtractionEnabled { get; set; } = false;
    /// <summary>Local model used for extraction (empty: the Ollama chat model).</summary>
    public string ExtractionModel { get; set; } = "";
    /// <summary>Characters of conversation text sent to the model per request.</summary>
    public int WindowChars { get; set; } = 3000;
    /// <summary>bge-m3 cosine similarity at or above which a candidate joins an existing record of the same type.</summary>
    public double MergeSimilarity { get; set; } = 0.90;
    /// <summary>Similarity at or above which (and below MergeSimilarity) a new record is created and the pair goes to the review queue.</summary>
    public double ReviewSimilarity { get; set; } = 0.80;
    /// <summary>Hour (local time, 0-23) of the nightly reconcile job.</summary>
    public int NightlyHour { get; set; } = 3;
    /// <summary>Write record notes, Home and the dashboards after extraction and the nightly job (phase 3). Off until turned on.</summary>
    public bool RenderRecords { get; set; } = false;
    /// <summary>With ExtractionEnabled: also extract knowledge from indexed documents and notes (CVs, certificates, external records).</summary>
    public bool ExtractDocuments { get; set; } = true;
    /// <summary>Documents extracted per job run; the rest wait for the next run, so a backlog never blocks the queue.</summary>
    public int DocumentsPerRun { get; set; } = 10;
}

public sealed class OllamaOptions
{
    public string BaseUrl { get; set; } = "http://127.0.0.1:11434";
    public string EmbeddingModel { get; set; } = "bge-m3";
    /// <summary>Optional local LLM for agentic planning/answers/classification. Empty disables LLM use.</summary>
    public string ChatModel { get; set; } = "llama3.2:3b";
    public int EmbeddingBatchSize { get; set; } = 16;
    public int TimeoutSeconds { get; set; } = 120;
    /// <summary>Sampling temperature for answer generation (unchanged from earlier releases). Final remediation 2026-12-14: 0 (greedy)
    /// was tried and made llama3.2:3b write long padded drafts that the claim gate rejected (P1 end-to-end refused), so the
    /// determinism comes from <see cref="ChatSeed"/> instead.</summary>
    public double ChatTemperature { get; set; } = 0.1;
    /// <summary>Fixed sampling seed so identical prompts give identical drafts where the Ollama runtime allows it (P2: OR-09 passed in
    /// 2 of 3 identical runs without a seed).</summary>
    public int ChatSeed { get; set; } = 42;
}

public sealed class QdrantOptions
{
    public string BaseUrl { get; set; } = "http://127.0.0.1:6333";
    public string Collection { get; set; } = "mindora_chunks";
    /// <summary>Path to qdrant.exe when Mindora manages the Qdrant process itself (empty = external).</summary>
    public string ExecutablePath { get; set; } = "";
    public string StoragePath { get; set; } = "";
}

public sealed class RetrievalOptions
{
    public int TopK { get; set; } = 8;
    /// <summary>
    /// The vault owner's name as it appears on their own CV. Optional: when set, only CVs and profiles that name the
    /// owner count as the owner's personal records, so another person's CV in a project folder is never taken as yours.
    /// </summary>
    public string OwnerName { get; set; } = "";
    public int CandidatePool { get; set; } = 40;
    public int RrfK { get; set; } = 60;
    public int ContextCharBudget { get; set; } = 9000;
    /// <summary>Minimum fused relevance (0..1 normalized) for a chunk to count as evidence.</summary>
    public double MinEvidenceScore { get; set; } = 0.15;
    /// <summary>How dense and lexical candidate lists are combined: "rrf" (reciprocal rank fusion) or "linear" (weighted min-max scores).</summary>
    public string FusionMethod { get; set; } = "rrf";
    /// <summary>Weight of the dense (vector) list in fusion.</summary>
    public double DenseWeight { get; set; } = 1.0;
    /// <summary>Weight of the lexical (BM25) list in fusion.</summary>
    public double LexicalWeight { get; set; } = 1.0;
    /// <summary>BM25 column weights for text, title and section, comma separated.</summary>
    public string LexicalColumnWeights { get; set; } = "1.0,0.6,0.4";
    /// <summary>Reranker applied after fusion: "heuristic-v1" (fused rank, term coverage, dense similarity, title, evidence status) or "none".</summary>
    public string Reranker { get; set; } = "heuristic-v1";
    /// <summary>Number of fused candidates the reranker re-orders (0 = all). The rest keep their fused order below them.</summary>
    public int RerankDepth { get; set; } = 0;
    /// <summary>Fix 4 (2026-12-13): a 1-2 term query keeps only passages containing one of its terms (in any equivalent form).</summary>
    public bool ShortQueryTermFloor { get; set; } = true;
    /// <summary>Fix 5: near-identical results (3-shingle Jaccard at or above this) share one slot; 0 turns it off.</summary>
    public double ResultDedupThreshold { get; set; } = 0.85;
    /// <summary>Weight query terms by how rare they are in the index (coverage, title match, evidence verdict).</summary>
    public bool TermRarityWeighting { get; set; } = true;
    /// <summary>Fix 1: dense over-fetch factor when results are excluded (chat transcripts, filters), before fusion.</summary>
    public int ExclusionOverfetch { get; set; } = 5;
    /// <summary>Context assembly: drop a chunk whose word shingles overlap an already selected chunk at least this much (0 = off).</summary>
    public double ContextDedupThreshold { get; set; } = 0;
    /// <summary>Context assembly: replace a selected chunk with its whole section (parent) when the budget allows.</summary>
    public bool ContextParentExpansion { get; set; } = false;
}

/// <summary>Optional OpenTelemetry tracing (Arize Phoenix, 2026-12-14). Off unless explicitly enabled; spans go only to a
/// loopback OTLP/HTTP endpoint, exported in the background (never on the query path). Prompts, passages and answers are not
/// exported unless CaptureContent is set, and are redacted and truncated even then.</summary>
public sealed class ObservabilityOptions
{
    public bool Enabled { get; set; }
    /// <summary>OTLP/HTTP protobuf traces endpoint. Must be http(s) on 127.0.0.1, ::1 or localhost, or tracing stays off.</summary>
    public string OtlpEndpoint { get; set; } = "http://127.0.0.1:6006/v1/traces";
    /// <summary>Phoenix project the spans are filed under (resource attribute openinference.project.name).</summary>
    public string ProjectName { get; set; } = "mindora";
    /// <summary>Export question, passage, prompt and answer text (redacted, truncated). For synthetic data only.</summary>
    public bool CaptureContent { get; set; }
    public int MaxContentChars { get; set; } = 1000;
    /// <summary>Per-export HTTP timeout; an unreachable collector costs at most this, on the background export thread.</summary>
    public int ExportTimeoutMs { get; set; } = 2000;
}

public sealed class AgenticOptions
{
    public int MaxIterations { get; set; } = 3;
    public int MaxSubQueries { get; set; } = 4;
    public int MaxRetrievalCalls { get; set; } = 10;
    public int MaxLlmCalls { get; set; } = 6;
    public int TimeBudgetSeconds { get; set; } = 120;
}

public sealed class ReceiverOptions
{
    public bool Enabled { get; set; } = true;
    public int Port { get; set; } = 47821;
    public int MaxPayloadBytes { get; set; } = 2 * 1024 * 1024;
    /// <summary>Allowed extension origins, e.g. chrome-extension://abc..., moz-extension://uuid. Empty = any extension origin (token still required).</summary>
    public List<string> AllowedOrigins { get; set; } = [];
}

public sealed class MediaOptions
{
    public string FfmpegPath { get; set; } = "";
    public string WhisperPath { get; set; } = "";
    public string WhisperModelPath { get; set; } = "";
    public string OcrLanguage { get; set; } = "en-US";
    /// <summary>Keep raw media copies after verified extraction. Default false (SRS 6.4).</summary>
    public bool RetainRawMedia { get; set; } = false;
    public int VideoFrameIntervalSeconds { get; set; } = 30;
    public int MaxVideoFrames { get; set; } = 12;
    public int MinExtractedChars { get; set; } = 1;
}

public sealed class DedupOptions
{
    /// <summary>Jaccard similarity of word shingles at or above which a near-duplicate is flagged.</summary>
    public double NearDuplicateThreshold { get; set; } = 0.80;
    /// <summary>Cosine similarity at or above which a semantic-duplicate candidate is flagged (proposal only).</summary>
    public double SemanticThreshold { get; set; } = 0.92;
}

public sealed class StorageOptions
{
    /// <summary>Refuse new ingestion work when free space on the data drive falls below this many MB.</summary>
    public long MinFreeDiskMb { get; set; } = 2048;
    public int LogRetentionDays { get; set; } = 14;
    public int BackupRetentionCount { get; set; } = 10;
    public int AuditRetentionDays { get; set; } = 3650;
}

/// <summary>Email Intelligence 1.1: mail delivered by n8n. Off until the owner activates it; Gemini or other cloud AI is never used.</summary>
public sealed class EmailOptions
{
    /// <summary>Accept /v1/email/* requests and process queued mail.</summary>
    public bool Enabled { get; set; } = false;
    /// <summary>Ask the local model (Ollama) for a category when the rules leave a message UNKNOWN; WAITING_FOR_AI while it is down.</summary>
    public bool AiClassification { get; set; } = true;
    /// <summary>Reconciliation lists the provider from (checkpoint - overlap) so mail that arrived around a crash is not missed.</summary>
    public int ReconcileOverlapDays { get; set; } = 2;
    /// <summary>Retryable failures before a message goes to the dead-letter list.</summary>
    public int MaxRetries { get; set; } = 8;
    /// <summary>Provider label prefix. Mindora only adds labels under it; provider labels are never removed.</summary>
    public string LabelPrefix { get; set; } = "Mindora";
    /// <summary>Most messages accepted in one /v1/email/messages call.</summary>
    public int MaxBatch { get; set; } = 100;
}
