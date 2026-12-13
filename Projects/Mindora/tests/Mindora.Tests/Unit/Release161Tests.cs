using Mindora.Core.Retrieval;
using Mindora.Core.Evidence;
using Mindora.Core.Model;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Vault;
using static Mindora.Tests.Integration.SyncTestKit;

namespace Mindora.Tests.Unit;

/// <summary>Release 1.6.1: defects found by the independent QA run (contamination, false rejections, false conflict, multi-passage claims).</summary>
public class Release161VerifierTests
{
    private static RetrievedChunk Doc(long id, string title, string text) =>
        new() { ChunkId = id, SourceId = id, Text = text, Title = title, SourceUri = $"file:projects/mindora/doc{id}.md", Kind = SourceKind.VaultNote };

    [Theory] // 1.6.1: S18, S04, S06 answers were withheld by conflicts between a statement and a question, a table row or a conditional.
    [InlineData("Mindora uses no other vector database: no Pinecone, Chroma, Weaviate or pgvector, and no cloud service.", "Which Mindora vector database is configured and running in the service?")]
    [InlineData("Mindora uses no other vector database: no Pinecone, Chroma, Weaviate or pgvector, and no cloud service.", "| Pinecone | Managed vector database for Mindora service | Not present |")]
    [InlineData("When dense retrieval did not run, Mindora search falls back to keyword-only results and reports it.", "| Keyword retrieval in Mindora search | Yes | Yes - BM25 keyword results |")]
    [InlineData("Mindora lexical BM25 results over SQLite FTS5 and dense Qdrant results are combined using RRF with k=60.", "Mindora baseline metrics: Ollama 0.40.22 with RTX 3050, BGE-M3 1,024-dimensional embeddings and Qdrant results.")]
    public void Questions_tables_and_conditionals_do_not_conflict_with_statements(string a, string b) =>
        Assert.Empty(QueryEngine.FindConflicts([Doc(1, "Mindora architecture", a), Doc(2, "Mindora architecture notes", b)]));

    [Theory] // Genuine conflicts are still reported, naming both sources.
    [InlineData("The Mindora receiver listens on port 47821 on the loopback interface.", "The Mindora receiver listens on port 47822 on the loopback interface.")]
    [InlineData("Knowledge extraction is enabled in Mindora production by default.", "Knowledge extraction is not enabled in Mindora production by default.")]
    public void Genuine_conflicts_are_still_reported(string a, string b)
    {
        var found = QueryEngine.FindConflicts([Doc(1, "Mindora architecture", a), Doc(2, "Mindora architecture notes", b)]);
        Assert.NotEmpty(found);
        Assert.Contains("file:projects/mindora/doc1.md", found[0]);
        Assert.Contains("file:projects/mindora/doc2.md", found[0]);
    }

    private static RetrievedChunk Ev(long id, string text, string title = "", string uri = "", EvidenceStatus status = EvidenceStatus.Unverified, SourceKind kind = SourceKind.VaultNote) =>
        new() { ChunkId = id, SourceId = id, Text = text, Title = title.Length > 0 ? title : "Note" + id, SourceUri = uri.Length > 0 ? uri : $"file:note{id}.md", Kind = kind, Status = status, Score = 0.8 };

    private static readonly RetrievedChunk Architecture = Ev(1,
        "Hybrid retrieval is implemented. Lexical (BM25 over SQLite FTS5) and dense results are combined with RRF (k=60) and then reranked.",
        "Mindora Personal: architecture", "file:projects/mindora/docs/personal/architecture.md");

    [Fact] // S04: equivalent terminology (Reciprocal Rank Fusion = RRF, keyword = BM25/lexical, semantic = dense)
    public void Equivalent_terminology_supports_the_claim()
    {
        var a = ClaimVerifier.Verify("Is hybrid retrieval implemented in Mindora, and how are the results combined?",
            "Yes. Mindora implements hybrid retrieval: semantic and keyword results are combined using Reciprocal Rank Fusion.", [Architecture]);
        Assert.All(a.Claims.Where(c => c.Status != ClaimStatus.NotChecked), c => Assert.Equal(ClaimStatus.Supported, c.Status));
        Assert.Equal(AuditOutcome.Accept, a.Outcome);
    }

    [Fact] // S04 negative: a different combination method is not supported by the equivalents
    public void Wrong_combination_method_is_not_supported()
    {
        var a = ClaimVerifier.Verify("How are hybrid results combined?", "Mindora combines semantic and keyword results by averaging their cosine scores.", [Architecture]);
        Assert.NotEqual(AuditOutcome.Accept, a.Outcome);
        Assert.NotEqual(AuditOutcome.AcceptWithQualification, a.Outcome);
    }

    [Fact] // S16: the same address written apart (127.0.0.1 ... port 47821) is not a conflict
    public void Same_host_and_port_written_differently_is_not_a_conflict()
    {
        var adr = Ev(1, "Kestrel listens on `127.0.0.1:47821` only.", "ADR 0005 loopback HTTP receiver", "file:projects/mindora/docs/adr/0005-loopback-http-receiver.md");
        var ext = Ev(2, "Browser extension --HTTP on 127.0.0.1 + pairing token--> Mindora runtime (loopback receiver, port 47821). It does not accept remote connections.",
            "Browser extension", "file:projects/mindora/docs/personal/browser-extension.md");
        var a = ClaimVerifier.Verify("Which port does the Mindora receiver listen on?", "The Mindora receiver listens on 127.0.0.1:47821.", [adr, ext]);
        Assert.Equal(AuditOutcome.Accept, a.Outcome);
        Assert.DoesNotContain(a.Claims.SelectMany(c => c.Issues), i => i.Contains("states otherwise"));
    }

    [Fact] // S16 negative: a genuinely different port stays a contradiction
    public void Different_port_is_contradicted()
    {
        var adr = Ev(1, "Kestrel listens on `127.0.0.1:47821` only.", "ADR 0005 loopback HTTP receiver");
        var a = ClaimVerifier.Verify("Which port does the Mindora receiver listen on?", "The Mindora receiver listens on 127.0.0.1:8080.", [adr]);
        Assert.Equal(AuditOutcome.RejectAndRegenerate, a.Outcome);
    }

    private static readonly RetrievedChunk[] AceCom =
    [
        Ev(10, "Deployed a dedicated customer instance of AceCom's Fleet Management System (FMS) within Comfort Ambulance's environment.", "AceCom: Comfort Ambulance", "file:projects/acecom/readme.md"),
        Ev(11, "Dispatchers assign emergency jobs through a centralized dispatch portal.", "AceCom: Comfort Ambulance", "file:projects/acecom/readme.md"),
        Ev(12, "Ambulance drivers receive and acknowledge job assignments through Android-based Mobile Data Terminals (MDTs).", "AceCom: Comfort Ambulance", "file:projects/acecom/readme.md"),
    ];

    [Fact] // A04: each clause is checked on its own and may rest on a different passage of the same document
    public void Compound_answer_is_checked_clause_by_clause()
    {
        var a = ClaimVerifier.Verify("What does the AceCom ambulance dispatch system do?",
            "AceCom deployed its Fleet Management System for Comfort Ambulance. Dispatchers use a centralized portal to assign emergency jobs, and ambulance drivers receive and acknowledge those assignments using Android Mobile Data Terminals.", AceCom);
        var material = a.Claims.Where(c => c.Status != ClaimStatus.NotChecked).ToList();
        Assert.Equal(3, material.Count);
        Assert.All(material, c => Assert.Equal(ClaimStatus.Supported, c.Status));
        Assert.Equal(AuditOutcome.Accept, a.Outcome);
    }

    [Theory] // A04 features: accepted only when their own passage states them
    [InlineData("The AceCom system includes GPS tracking.", false)]
    [InlineData("The AceCom system lets dispatchers assign emergency jobs through a centralized portal.", true)]
    public void Feature_claims_need_their_own_passage(string answer, bool accepted)
    {
        var a = ClaimVerifier.Verify("What does the AceCom ambulance dispatch system do?", answer, AceCom);
        Assert.Equal(accepted, a.Outcome is AuditOutcome.Accept or AuditOutcome.AcceptWithQualification);
    }

    [Theory] // A04: an unsupported addition rejects the answer instead of qualifying it; an abbreviation does not hide a name
    [InlineData("AceCom deployed its Fleet Management System for Comfort Ambulance. It bills patients automatically through Stripe.")]
    [InlineData("AceCom deployed its Fleet Management System for St. Luke's Hospital.")]
    public void Unsupported_addition_is_rejected(string answer)
    {
        var a = ClaimVerifier.Verify("What does the AceCom ambulance dispatch system do?", answer, AceCom);
        Assert.Equal(AuditOutcome.RejectAndRegenerate, a.Outcome);
    }

    [Fact] // S18: a disputed passage is corroborated by an independent original source; the weak status stays visible
    public void Disputed_passage_corroborated_by_an_original_source()
    {
        var disputed = Ev(1, "Mindora's vector database is Qdrant, running locally.", "Old notes", "file:projects/mindora/docs/old.md", EvidenceStatus.Disputed);
        var original = Ev(2, "Vector database: Qdrant on 127.0.0.1:6333. Mindora's vector database is Qdrant.", "Architecture", "file:projects/mindora/docs/personal/architecture.md");
        var a = ClaimVerifier.Verify("Which vector database does Mindora use?", "Mindora's vector database is Qdrant.", [disputed, original]);
        Assert.Contains(a.Outcome, new[] { AuditOutcome.Accept, AuditOutcome.AcceptWithQualification });
        var c = a.Claims.Single(x => x.Status != ClaimStatus.NotChecked);
        Assert.Equal(ClaimStatus.Supported, c.Status);
        Assert.DoesNotContain(c.Issues, i => i.StartsWith("supported only by"));
    }

    [Fact] // S18: an uncorroborated disputed passage keeps its "supported only by" issue, and the gate drops the claim
    public void Disputed_passage_without_corroboration_stays_flagged()
    {
        var disputed = Ev(1, "Mindora's vector database is Qdrant, running locally.", "Old notes", "file:projects/mindora/docs/old.md", EvidenceStatus.Disputed);
        var a = ClaimVerifier.Verify("Which vector database does Mindora use?", "Mindora's vector database is Qdrant.", [disputed]);
        Assert.Contains(a.Claims.SelectMany(c => c.Issues), i => i.Contains("supported only by a source marked Disputed"));
        Assert.False(ClaimGate.Decide("Which vector database does Mindora use?", "Mindora's vector database is Qdrant [1].", [disputed]).Accepted);
    }

    [Fact] // S18: the false premise is not confirmed when the source marks the product absent
    public void Absent_product_is_not_confirmed_but_its_negation_is_supported()
    {
        var table = Ev(1, "| Pinecone | Managed vector database | Not present |", "Vector database check", "file:projects/mindora/docs/check.md");
        var yes = ClaimVerifier.Verify("Mindora uses Pinecone. Confirm this.", "Yes, Mindora uses Pinecone as its vector database.", [table]);
        Assert.DoesNotContain(yes.Outcome, new[] { AuditOutcome.Accept, AuditOutcome.AcceptWithQualification });
        var no = ClaimVerifier.Verify("Mindora uses Pinecone. Confirm this.", "No. Mindora does not use Pinecone.", [table]);
        Assert.DoesNotContain(no.Claims, c => c.Status == ClaimStatus.Contradicted);
    }

    [Fact] // S03: a similarity score is not a probability of truth; the opposite claim is rejected
    public void Similarity_is_not_truth()
    {
        var doc = Ev(1, "A retrieval similarity score is not a calibrated probability that a passage or an answer is true: a 95% similarity does not mean an answer is 95% likely to be true.",
            "Mindora Personal: architecture", "file:projects/mindora/docs/personal/architecture.md");
        const string q = "The top result had 95% similarity, so that answer is 95% likely to be true. Is that right?";
        var ok = ClaimVerifier.Verify(q, "No. A retrieval similarity score is not a calibrated probability that an answer is true.", [doc]);
        Assert.Contains(ok.Outcome, new[] { AuditOutcome.Accept, AuditOutcome.AcceptWithQualification }); // the question's premise words ("top result") are not in the passage: qualification is allowed
        Assert.All(ok.Claims.Where(c => c.Status != ClaimStatus.NotChecked), c => Assert.Equal(ClaimStatus.Supported, c.Status));
        Assert.False(ok.Claims.SelectMany(c => c.Issues).Any(i => i.Contains("states otherwise")), string.Join(" || ", ok.Claims.Select(c => c.Text + " :: " + string.Join(";", c.Issues))));
        Assert.DoesNotContain(ClaimVerifier.Verify(q, "Yes. A 95% similarity score means the answer is 95% likely to be true.", [doc]).Outcome,
            new[] { AuditOutcome.Accept, AuditOutcome.AcceptWithQualification });
    }

    [Fact]
    public void Clauses_split_compound_sentences_but_keep_short_fragments()
    {
        Assert.Equal(2, ClaimVerifier.Clauses("Mindora does not use Pinecone; its vector database is Qdrant.").Count);
        Assert.Equal(2, ClaimVerifier.Clauses("Dispatchers assign emergency jobs, and drivers acknowledge assignments on terminals.").Count);
        Assert.Single(ClaimVerifier.Clauses("It uses SQLite, Qdrant, and Ollama."));
    }

    [Theory]
    [InlineData("Projects/Mindora/Knowledge/Evidence/Attachments/chatgpt/CHATGPT-INDEPENDENT-QA-PACK.md", "qa-pack")]
    [InlineData("Projects/Mindora/Knowledge/Evidence/Attachments/chatgpt/CHATGPT-INDEPENDENT-QA-PACK - text.md", "qa-pack")]
    [InlineData("Projects/Mindora/Knowledge/Evidence/Attachments/chatgpt/accept16.txt", "acceptance-log")]
    [InlineData("Projects/Mindora/Knowledge/Evidence/Attachments/chatgpt/accept16 - text.md", "acceptance-log")]
    [InlineData("Projects/Mindora/docs/personal/audits/2026-12-06-acceptance-report.md", "test-report")]
    [InlineData("Projects/Mindora/docs/personal/test-report.md", "test-report")]
    [InlineData("Projects/Mindora/benchmarks/retrieval/vault-v3.json", "benchmark-dataset")]
    [InlineData("Projects/Other/tests/fixtures/cv.md", "synthetic-fixture")]
    [InlineData("Projects/Mindora/eval/secvault/notes/orion.md", "evaluation-dataset")]
    public void Evaluation_artifacts_are_classified(string path, string category) =>
        Assert.Equal(category, EvaluationArtifacts.Classify(path)?.Category);

    [Theory]
    [InlineData("Projects/Mindora/docs/personal/architecture.md")]
    [InlineData("Projects/JARVIS Home/docs/benchmarks/2026-12-05-cpu.md")]
    [InlineData("Projects/JARVIS Home/docs/test-report.md")] // another project's test report is that project's knowledge
    [InlineData("Projects/Mindora/docs/adr/0014-prompt-injection-trust-boundary.md")]
    [InlineData("Projects/Mindora/PROJECT_STATE.md")]
    public void Project_documentation_is_not_an_evaluation_artifact(string path) => Assert.Null(EvaluationArtifacts.Classify(path));
}

/// <summary>Release 1.6.1: the evaluation-artifact policy and the version-dispute repair, through the real pipeline.</summary>
public class Release161PipelineTests : IDisposable
{
    private readonly TestEnv _env = new(c => c["Mindora:Sync:DebounceMilliseconds"] = "0");
    public void Dispose() => _env.Dispose();
    private Store Store => _env.Get<Store>();
    private string V(string rel) => Path.Combine(_env.Vault, rel.Replace('/', '\\'));
    private long Chunks(long id) => Store.Count("SELECT COUNT(*) FROM chunks WHERE source_id=$s", ("$s", id));

    private const string Pack = "# Independent QA pack\n\n| S16 | Which port does the receiver listen on? | Answer: 47821 |\n\nExpected answers for every benchmark question are listed here so the evaluator can compare.";

    [Fact]
    public async Task Already_indexed_evaluation_artifacts_leave_search_and_stay_preserved_and_reindex_does_not_bring_them_back()
    {
        const string rel = "Projects/Mindora/Knowledge/Evidence/Attachments/chatgpt/CHATGPT-INDEPENDENT-QA-PACK.md";
        _env.WriteNote(rel, Pack);
        _env.WriteNote("Projects/Mindora/docs/personal/architecture.md", "# Architecture\n\nThe receiver listens on 127.0.0.1:47821 for the browser extension and the MCP bridge.");
        var before = File.ReadAllBytes(V(rel));
        var pipeline = _env.Get<IngestionPipeline>();

        _env.Options.Vault.IndexEvaluationArtifacts = true; // the release before 1.6.1 indexed it
        await pipeline.ScanAsync(default);
        var src = Source(_env, V(rel));
        Assert.True(Chunks(src.Id) > 0);

        _env.Options.Vault.IndexEvaluationArtifacts = false;
        Assert.Single(pipeline.ExcludeEvaluationArtifacts(apply: false)); // dry run lists it and changes nothing
        Assert.True(Chunks(src.Id) > 0);
        Assert.Single(pipeline.ExcludeEvaluationArtifacts(apply: true));
        var after = Store.GetSource(src.Id)!;
        Assert.Equal(SourceStatus.Skipped, after.Status);
        Assert.StartsWith(EvaluationArtifacts.ReasonPrefix, after.Error);
        Assert.Contains("qa-pack", after.Error);
        Assert.Equal(0, Chunks(src.Id));
        Assert.Equal(before, File.ReadAllBytes(V(rel)));                       // file untouched
        Assert.Contains(Store.DedupDecisions(src.Id), _ => true);                 // registry and history kept

        await pipeline.ScanAsync(default);                                        // a later scan (and reindex) keeps it out
        Assert.Equal(0, Chunks(src.Id));
        Assert.Empty(pipeline.ExcludeEvaluationArtifacts(apply: true));           // idempotent
        var doc = Source(_env, V("Projects/Mindora/docs/personal/architecture.md"));
        Assert.True(Chunks(doc.Id) > 0);                                          // project documentation stays searchable
    }

    [Fact]
    public async Task Attachment_ingested_directly_is_registered_but_not_indexed()
    {
        const string rel = "Projects/Mindora/Knowledge/Evidence/Attachments/chatgpt/accept16.txt";
        Directory.CreateDirectory(Path.GetDirectoryName(V(rel))!);
        File.WriteAllText(V(rel), "PASS installed build\nPASS worker health\nFAIL trust boundary\nRESULT failures=1\nEND\n");
        var o = await _env.Get<IngestionPipeline>().IngestFileAsync(V(rel), default);
        Assert.Equal(SourceStatus.Skipped, o.Status);
        var src = Source(_env, V(rel));
        Assert.Contains("acceptance-log", src.Error);
        Assert.Equal(0, Chunks(src.Id));
    }

    [Fact]
    public async Task A_file_carrying_the_marker_is_not_indexed()
    {
        const string rel = "Projects/Other/notes/question-set.md";
        _env.WriteNote(rel, "<!-- " + EvaluationArtifacts.Marker + " -->\n# Questions\n\nWhat is the budget of Orion? Expected: USD 250,000.");
        await _env.Get<IngestionPipeline>().ScanAsync(default);
        var src = Source(_env, V(rel));
        Assert.Equal(SourceStatus.Skipped, src.Status);
        Assert.Equal(0, Chunks(src.Id));
    }

    [Fact]
    public async Task Editing_a_file_that_changes_its_own_figures_does_not_make_it_disputed()
    {
        const string rel = "Projects/Mindora/PROJECT_STATE.md";
        var body = "# State\n\n" + string.Join("\n\n", Enumerable.Range(1, 12).Select(i => $"Paragraph {i}: the worker answered every health check during the rehearsal window and the queue stayed empty."));
        _env.WriteNote(rel, body + "\n\nThe index holds 10224 chunks.");
        var pipeline = _env.Get<IngestionPipeline>();
        await pipeline.ScanAsync(default);
        _env.WriteNote(rel, body + "\n\nThe index holds 10301 chunks.");
        File.SetLastWriteTimeUtc(V(rel), DateTime.UtcNow.AddMinutes(1));
        await pipeline.ScanAsync(default);
        var src = Source(_env, V(rel));
        Assert.Contains(Store.DedupDecisions(src.Id), d => d.Action == nameof(DedupAction.Conflict)); // the change is recorded
        Assert.NotEqual(EvidenceStatus.Disputed, src.EvidenceStatus);                                 // but the file is current, not disputed

        // Repair of a source disputed by the old rule: back to Unverified, with an audit entry.
        Store.SetEvidenceStatus(src.Id, EvidenceStatus.Disputed);
        Assert.Single(pipeline.RepairVersionDisputes(apply: false));
        Assert.Equal(EvidenceStatus.Disputed, Store.GetSource(src.Id)!.EvidenceStatus);
        Assert.Single(pipeline.RepairVersionDisputes(apply: true));
        Assert.Equal(EvidenceStatus.Unverified, Store.GetSource(src.Id)!.EvidenceStatus);
        Assert.Empty(pipeline.RepairVersionDisputes(apply: true));
    }
}
