using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Mindora.App;
using Mindora.Core.Options;
using Mindora.Core.Retrieval;
using Mindora.Core.Text;
using Mindora.Infrastructure.Conversations;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Indexing;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Operations;
using Mindora.Infrastructure.Publishing;
using Mindora.Infrastructure.Sync;
using Mindora.Infrastructure.Vault;

return await Cli.RunAsync(args);

namespace Mindora.App
{
    public static class Cli
    {
        public const string Usage = """
            Mindora Personal — local-first personal knowledge system

            Usage: mindora <command> [options]

              run                       Start the background worker and local capture receiver (used by the login task)
              mcp [--url <url>]         MCP over stdio for AI clients (ChatGPT tunnel, Claude Desktop, Gemini CLI): a bridge to the
                                        running worker's local endpoint (default http://127.0.0.1:47821/v1/mcp). Read-only tools:
                                        search, fetch, list_records, get_project_context
              stop                      Ask the running worker to shut down gracefully
              status                    Health and diagnostics (database, vault, Ollama, Qdrant, OCR, transcription, disk, queue)
              scan                      Reconcile the vault and document folders with the index: new, changed, renamed, moved,
                                        deleted and restored files; link repair; document notes; then index
              sync-report [--json]      Synchronization health: missing, unindexed, stale, duplicate, broken links, lost sources
              publish-documents [<n>]   Publish knowledge notes for processed documents that have none yet
              ingest <path>             Ingest one file (document/media) without moving or modifying it
              attach <file> [--conversation <provider> <id>] [--employment-offer]
                                        Keep a copy of a file that was uploaded in a chat (the page cannot give its bytes) under
                                        Knowledge/Evidence/Attachments, linked to the conversation; the original is only read.
                                        --employment-offer also writes an employment offer note read from the file by rules
              index                     Embed and upsert pending chunks into the vector store
              reindex [--vectors]       Force re-processing of all sources (and rebuild vectors from the embedding cache)
              reindex-from-vault        Rebuild the search index from the vault files alone: drop all vectors, re-read every file, index
              query "<question>" [--strategy direct|hybrid|graph|agentic] [--json] [--trace]
                                        Answer from personal knowledge with citations
              refine [<vault-prefix>]   Review existing notes; apply safe refinements or create proposals
              proposals [<status>]      List proposals (default: pending)
              approve <id> | reject <id>
              revisions [<vault-path>]  List saved revisions of notes Mindora changed
              restore-revision <id>     Restore a note to a saved revision
              dedup [<n>]               Show recent deduplication decisions with explanations
              conventions               Show the vault conventions Mindora discovered
              publish-conversations     Normalize and publish all captured conversations now
              repair-conversations [--apply]
                                        Split conversations that mixed several chats (ChatGPT local chats stored as
                                        "local-chatgpt"), using the page address kept with each turn. Dry run by default
              clean-knowledge [--fresh] [--apply] [--no-backup] [--out <dir>]
                                        Remove unedited Mindora-generated notes from the knowledge folder (backup
                                        first; transcripts, your notes and edited notes are kept). --fresh empties the
                                        folder except .obsidian. --no-backup keeps no copies. Dry run by default
              publish-transcripts       Write the evidence transcript of every captured conversation from the database
              render-records            Write record notes, Home and dashboards from the knowledge records
              extract-knowledge [--documents <n>] [--conversation <provider> <id>] [--source <identity>]
                                        Run knowledge extraction now (documents pending extraction, one conversation or one source)
              reconciliation [<n>]      Show the latest reconciliation entries (new, additional, correction, obsolete, conflict, ...)
              rebuild-conversations [--apply] [--out <dir>]
                                        Rebuild the order of conversations captured with page-order numbering (older
                                        extension, signed-in ChatGPT) from the capture history. Dry run by default;
                                        writes a Markdown report (and, with --apply, a manifest of the previous values)
              inbox                     Process the temporary media inbox now
              pair                      Show the receiver URL and token for the browser extension
              backup [<dir>]            Create a backup archive
              verify-backup <zip>       Verify a backup archive
              restore <zip> [--force]   Restore from a backup (worker must be stopped)
              verify                    Database integrity, queue and vector consistency checks
              audit [<n>]               Show recent audit events
              explain "<question>"      Show every retrieval stage for a query: route, lexical and dense candidates with scores,
                                        fusion, rerank, final order with exact locations, context assembly, latency
              audit-vault [--out <dir>] Read-only quality audit of every Markdown note in the vault: empty, title-only, placeholder,
                                        incomplete, duplicate, outdated and unsupported notes, broken links and graph integrity
              coverage-report [--out <dir>]  Read-only: files on disk vs discovered, extracted, chunked, embedded; failures; graph
                                        nodes, edges and orphans (no note text in the report)
              repair-knowledge          Republish all document and conversation notes with the current rules (quality gate, project
                                        links, related notes); previous versions are kept as revisions; then audit the vault
              eval <subcommand>         Retrieval quality benchmarks on isolated evaluation indexes ("mindora eval help")
            """;

        public static async Task<int> RunAsync(string[] args)
        {
            var cmd = args.Length == 0 ? "help" : args[0].ToLowerInvariant();
            if (cmd is "help" or "--help" or "-h") { Console.WriteLine(Usage); return 0; }
            if (cmd == "run") return await RunHostAsync(args.Skip(1).ToArray());
            // MCP over stdio for AI clients: a thin bridge to the worker's /v1/mcp, so every client uses the one running
            // server and the real database (a process started by a packaged app sees a virtualized copy of AppData).
            if (cmd == "mcp") return await McpBridge.RunAsync(args.Skip(1).ToArray());

            var builder = Host.CreateApplicationBuilder();
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddMindoraConfiguration();
            builder.Logging.ClearProviders();
            builder.Logging.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning);
            builder.Services.AddMindora(builder.Configuration);
            using var host = builder.Build();
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            // Optional tracing (off by default; see Tracing). Flushed with a bounded wait before the command exits.
            var tracing = Tracing.Start(host.Services.GetRequiredService<MindoraOptions>().Observability, m => Console.Error.WriteLine(m));
            try
            {
                return await ExecuteAsync(cmd, args.Skip(1).ToArray(), host.Services, cts.Token);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Console.Error.WriteLine("error: " + e.Message);
                return 1;
            }
            finally { Tracing.Stop(tracing); }
        }

        public static async Task<int> ExecuteAsync(string cmd, string[] rest, IServiceProvider sp, CancellationToken ct)
        {
            var o = sp.GetRequiredService<MindoraOptions>();
            var store = sp.GetRequiredService<Store>();
            switch (cmd)
            {
                case "status":
                {
                    var h = await sp.GetRequiredService<HealthService>().CheckAsync(ct);
                    Console.WriteLine($"Mindora: {(h.Healthy ? "healthy" : "UNHEALTHY")}{(h.Degraded ? " (degraded mode)" : "")}");
                    foreach (var (k, v) in h.Checks) Console.WriteLine($"  {k,-16} {(v is string s ? s : JsonSerializer.Serialize(v))}");
                    return h.Healthy ? 0 : 2;
                }
                case "scan":
                {
                    var run = await sp.GetRequiredService<PortfolioSync>().ReconcileAsync(ct);
                    Console.WriteLine("scan:  " + run.Scan);
                    Console.WriteLine($"sync:  links updated={run.LinkNotesUpdated} proposed={run.LinkNotesProposed} · document notes published={run.DocumentsPublished} · temp files removed={run.TempFilesRemoved}");
                    foreach (var ch in run.Scan.Changes.Take(40))
                        Console.WriteLine($"  {ch.Kind,-10} {ch.Identity}{(ch.OldIdentity is null ? "" : "  (was " + ch.OldIdentity + ")")}");
                    if (run.Scan.Changes.Count > 40) Console.WriteLine($"  … {run.Scan.Changes.Count - 40} more (see 'mindora audit')");
                    if (run.MoreQueued) Console.WriteLine("more changed files remain; run 'mindora scan' again or let the worker continue");
                    Console.WriteLine("index: " + run.Index);
                    return 0;
                }
                case "sync-report":
                {
                    var rep = sp.GetRequiredService<SyncReport>();
                    var report = rep.Build();
                    var path = rep.WriteMarkdown(report);
                    if (rest.Contains("--json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
                        return report.Healthy ? 0 : 2;
                    }
                    Console.WriteLine($"Synchronization: {(report.Healthy ? "in sync" : "needs attention")}");
                    foreach (var (k, v) in report.Registry) Console.WriteLine($"  {k,-28} {v}");
                    foreach (var s in report.Sections)
                    {
                        Console.WriteLine($"  [{s.Severity,-7}] {s.Name,-40} {s.Count}");
                        foreach (var e in s.Examples.Take(5)) Console.WriteLine($"             · {e}");
                    }
                    foreach (var (k, v) in report.Runtime) Console.WriteLine($"  {k,-28} {v ?? "n/a"}");
                    Console.WriteLine($"Full report: {path}");
                    return report.Healthy ? 0 : 2;
                }
                case "publish-documents":
                {
                    var n = sp.GetRequiredService<PortfolioSync>().PublishPendingDocuments(rest.Length > 0 && int.TryParse(rest[0], out var max) ? max : null);
                    Console.WriteLine($"document notes created or updated: {n}");
                    Console.WriteLine(await sp.GetRequiredService<VectorIndexer>().IndexPendingAsync(ct));
                    return 0;
                }
                case "ingest":
                {
                    if (rest.Length == 0) { Console.Error.WriteLine("usage: mindora ingest <path>"); return 64; }
                    var r = await sp.GetRequiredService<IngestionPipeline>().IngestFileAsync(rest[0], ct);
                    Console.WriteLine($"{r.Action} / {r.Status}: {r.Message} (chunks: {r.Chunks})");
                    Console.WriteLine("index: " + await sp.GetRequiredService<VectorIndexer>().IndexPendingAsync(ct));
                    return r.Status == Mindora.Core.Model.SourceStatus.Failed ? 3 : 0;
                }
                case "attach":
                {
                    if (rest.Length == 0) { Console.Error.WriteLine("usage: mindora attach <file> [--conversation <provider> <id>] [--provider <provider>] [--employment-offer] [--source-url <url>]"); return 64; }
                    var ci = Array.IndexOf(rest, "--conversation");
                    string? prov = ci >= 0 && ci + 2 < rest.Length ? rest[ci + 1] : Array.IndexOf(rest, "--provider") is var pi && pi >= 0 && pi + 1 < rest.Length ? rest[pi + 1] : null, conv = ci >= 0 && ci + 2 < rest.Length ? rest[ci + 2] : null;
                    var r = await sp.GetRequiredService<Mindora.Infrastructure.Ingestion.Attachments>().ImportAsync(rest[0], prov, conv, rest.Contains("--employment-offer"), ct, sourceUrl: Array.IndexOf(rest, "--source-url") is var si && si >= 0 && si + 1 < rest.Length ? rest[si + 1] : null);
                    Console.WriteLine($"{r.Outcome}: {r.FilePath} (sha256 {r.Sha256})");
                    if (r.NotePath is not null) Console.WriteLine("attachment note: " + r.NotePath);
                    if (r.OfferNotePath is not null) Console.WriteLine("employment offer note: " + r.OfferNotePath); if (r.TextNotePath is not null) Console.WriteLine("extracted text note: " + r.TextNotePath);
                    if (r.Error is not null) { Console.Error.WriteLine(r.Error); return 3; }
                    Console.WriteLine("index: " + await sp.GetRequiredService<VectorIndexer>().IndexPendingAsync(ct));
                    return 0;
                }
                case "index":
                    Console.WriteLine(await sp.GetRequiredService<VectorIndexer>().IndexPendingAsync(ct));
                    return 0;
                case "reindex-from-vault":
                {
                    // Obsidian is the store; the index is derived. Vectors are dropped and rebuilt (from the embedding cache
                    // where the text is unchanged); every file in the vault is read again; files gone from disk are marked missing.
                    await sp.GetRequiredService<QdrantVectorStore>().DropCollectionAsync(ct);
                    store.ClearVectorSync();
                    store.SetSetting(VectorIndexer.DimensionKey(o.Ollama.EmbeddingModel), "");
                    var pipeline = sp.GetRequiredService<IngestionPipeline>();
                    var (known, added) = await pipeline.ReprocessAllFilesAsync(ct);
                    var scan = await pipeline.ScanAsync(ct);
                    Console.WriteLine($"re-read {known} known and {added} new file(s); scan: {scan}");
                    Console.WriteLine(await sp.GetRequiredService<VectorIndexer>().IndexPendingAsync(ct));
                    return 0;
                }
                case "reindex":
                {
                    if (rest.Contains("--vectors"))
                    {
                        await sp.GetRequiredService<QdrantVectorStore>().DropCollectionAsync(ct);
                        store.ClearVectorSync();
                        store.SetSetting(VectorIndexer.DimensionKey(o.Ollama.EmbeddingModel), "");
                    }
                    var pipeline = sp.GetRequiredService<IngestionPipeline>();
                    var n = 0;
                    foreach (var s in store.ListSources().Where(s => s.Path is not null && File.Exists(s.Path)))
                    {
                        await pipeline.IngestFileAsync(s.Path!, ct, identityOverride: s.Identity, force: true);
                        n++;
                    }
                    Console.WriteLine($"reprocessed {n} source(s)");
                    Console.WriteLine(await sp.GetRequiredService<VectorIndexer>().IndexPendingAsync(ct));
                    return 0;
                }
                case "repair-disputes":
                {
                    // Release 1.6.1: sources marked Disputed only by changes between versions of the same file. Dry run unless --apply.
                    var apply = rest.Contains("--apply");
                    var changed = sp.GetRequiredService<IngestionPipeline>().RepairVersionDisputes(apply);
                    Console.WriteLine((apply ? "set to Unverified: " : "would set to Unverified (dry run; --apply to change): ") + changed.Count);
                    foreach (var id in changed.Take(200)) Console.WriteLine("  " + id);
                    return 0;
                }
                case "exclude-evaluation-artifacts":
                {
                    // Release 1.6.1: take evaluation-only material (QA packs, acceptance logs, test reports, benchmark sets) out of
                    // search. Dry run unless --apply. Files, source rows and history stay; only their index entries go.
                    var apply = rest.Contains("--apply");
                    var hits = sp.GetRequiredService<IngestionPipeline>().ExcludeEvaluationArtifacts(apply);
                    Console.WriteLine((apply ? "excluded: " : "would exclude (dry run; --apply to change): ") + hits.Count);
                    foreach (var (id, why) in hits.Take(200)) Console.WriteLine("  " + id + " :: " + why);
                    if (apply) Console.WriteLine(await sp.GetRequiredService<VectorIndexer>().IndexPendingAsync(ct));
                    return 0;
                }
                case "dev-claim-gate":
                {
                    // Development aid (roadmap 1.4): re-run the claim gate offline on saved "query --json" outputs (their draft and evidence).
                    if (rest.Length == 0) { Console.Error.WriteLine("usage: mindora dev-claim-gate <folder of query --json files>"); return 64; }
                    foreach (var file in Directory.GetFiles(rest[0], "*.json").OrderBy(f => f, StringComparer.Ordinal))
                    {
                        var rawJson = File.ReadAllText(file);
                        var brace = rawJson.IndexOf('{');
                        if (brace < 0) continue;
                        using var doc = JsonDocument.Parse(rawJson[brace..]);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("Query", out var qEl)) continue;
                        var draftText = root.TryGetProperty("Diagnostics", out var dg) && dg.TryGetProperty("Draft", out var dr) && dr.ValueKind == JsonValueKind.String ? dr.GetString()! : "";
                        var ctx = new List<Mindora.Core.Model.RetrievedChunk>();
                        if (root.TryGetProperty("evidence", out var evs))
                            foreach (var e in evs.EnumerateArray())
                            {
                                var uri = e.GetProperty("SourceUri").GetString() ?? "";
                                ctx.Add(new Mindora.Core.Model.RetrievedChunk
                                {
                                    ChunkId = e.GetProperty("ChunkId").GetInt64(), SourceId = e.GetProperty("ChunkId").GetInt64(), Text = e.GetProperty("Text").GetString() ?? "",
                                    Title = e.GetProperty("Title").GetString() ?? "", SourceUri = uri,
                                    Kind = uri.StartsWith("conv:", StringComparison.Ordinal) ? Mindora.Core.Model.SourceKind.ConversationTurn : default,
                                    Status = Enum.TryParse<Mindora.Core.Model.EvidenceStatus>(e.GetProperty("status").GetString(), out var st) ? st : default
                                });
                            }
                        var gate = draftText.Length == 0 ? null : Mindora.Core.Evidence.ClaimGate.Decide(qEl.GetString() ?? "", draftText, ctx);
                        var shown = gate is null ? "(no draft)" : (gate.Accepted ? gate.Text : gate.Reason).Replace('\n', ' ');
                        Console.WriteLine($"{Path.GetFileNameWithoutExtension(file)}\t{(gate is null ? "no-draft" : gate.Stage)}\t{gate?.Kept ?? 0}/{gate?.Dropped ?? 0}\t{(shown.Length > 220 ? shown[..220] : shown)}");
                    }
                    return 0;
                }
                case "query":
                {
                    if (rest.Length == 0) { Console.Error.WriteLine("usage: mindora query \"<question>\""); return 64; }
                    RetrievalStrategy? strategy = null;
                    var si = Array.IndexOf(rest, "--strategy");
                    if (si >= 0 && si + 1 < rest.Length)
                        strategy = rest[si + 1].ToLowerInvariant() switch
                        {
                            "direct" => RetrievalStrategy.DirectLookup, "graph" => RetrievalStrategy.Graph, "agentic" => RetrievalStrategy.Agentic, _ => RetrievalStrategy.Hybrid
                        };
                    var a = await sp.GetRequiredService<QueryEngine>().AskAsync(rest[0], ct, strategy,
                        rest.Contains("--no-chats") ? c => c.Kind == Mindora.Core.Model.SourceKind.ConversationTurn || c.SourceUri.StartsWith("conv:", StringComparison.Ordinal) : null);
                    store.Audit("query.answered", null, new { strategy = a.Route.Strategy.ToString(), a.RetrievalCalls, a.LlmCalls, a.Iterations, citations = a.Citations.Count, a.InsufficientEvidence, a.Generator });
                    if (rest.Contains("--json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new
                        {
                            a.Query, route = a.Route.Strategy.ToString(), reason = a.Route.Reason, a.Text, a.InsufficientEvidence, a.GroundingValidated, a.Generator,
                            a.Citations, a.Decisions,
                            evidence = a.Evidence.Select((item, index) => new
                            {
                                number = index + 1, item.ChunkId, item.Title, item.SourceUri,
                                item.Section, item.Page, item.Sheet, status = item.Status.ToString(),
                                item.Text, item.Score
                            }),
                            a.Trace, a.Diagnostics, a.Conflicts, a.RetrievalCalls, a.LlmCalls, a.Iterations, a.BudgetExhausted, a.KnowledgeScope
                        }, new JsonSerializerOptions { WriteIndented = true }));
                        return 0;
                    }
                    Console.WriteLine(a.Text);
                    Console.WriteLine();
                    foreach (var c in a.Citations)
                        Console.WriteLine($"[{c.Number}] {c.Title}{(c.Section is null ? "" : " § " + c.Section)}{(c.Page is null ? "" : $" p.{c.Page}")} — {c.ObsidianLink ?? c.SourceUri} ({c.Status})");
                    Console.WriteLine();
                    Console.WriteLine($"strategy: {a.Route.Strategy} ({a.Route.Reason}) · generator: {a.Generator} · retrievals: {a.RetrievalCalls} · llm calls: {a.LlmCalls} · scope: {a.KnowledgeScope}");
                    if (rest.Contains("--trace")) foreach (var t in a.Trace) Console.WriteLine("  · " + t);
                    return 0;
                }
                case "refine":
                {
                    var r = sp.GetRequiredService<NoteRefiner>().Run(rest.FirstOrDefault());
                    Console.WriteLine($"reviewed={r.NotesReviewed} link_fixes={r.LinkFixes} conflict_notices={r.ConflictNotices} auto_applied={r.AutoApplied} proposed={r.Proposed} refused={r.Refused}");
                    return 0;
                }
                case "proposals":
                    foreach (var p in sp.GetRequiredService<VaultWriter>().ListProposals(rest.FirstOrDefault() ?? "pending"))
                        Console.WriteLine($"#{p.Id} [{p.Status}] {p.Kind} ({p.Risk}) {p.TargetPath}: {p.Summary}{(p.ProposalNotePath is null ? "" : "  → " + p.ProposalNotePath)}");
                    return 0;
                case "approve":
                case "reject":
                {
                    if (rest.Length == 0 || !long.TryParse(rest[0], out var id)) { Console.Error.WriteLine($"usage: mindora {cmd} <id>"); return 64; }
                    var w = sp.GetRequiredService<VaultWriter>();
                    var r = cmd == "approve" ? w.Approve(id, Environment.UserName) : w.Reject(id, Environment.UserName);
                    Console.WriteLine($"{r.Outcome}: {r.RelativePath} — {r.Reason}");
                    return r.Outcome is "refused" ? 4 : 0;
                }
                case "revisions":
                    foreach (var r in sp.GetRequiredService<VaultWriter>().Revisions(rest.FirstOrDefault()))
                        Console.WriteLine($"#{r.Id} {r.CreatedAt} {r.Path} — {r.Reason}");
                    return 0;
                case "restore-revision":
                {
                    if (rest.Length == 0 || !long.TryParse(rest[0], out var id)) { Console.Error.WriteLine("usage: mindora restore-revision <id>"); return 64; }
                    var r = sp.GetRequiredService<VaultWriter>().RestoreRevision(id);
                    Console.WriteLine($"{r.Outcome}: {r.RelativePath}");
                    return 0;
                }
                case "dedup":
                    foreach (var d in store.DedupDecisions(null, rest.Length > 0 && int.TryParse(rest[0], out var n) ? n : 30))
                        Console.WriteLine($"{d.Action,-14} {d.Layer,-24} {d.Identity}\n    {d.Reason}");
                    return 0;
                case "conventions":
                {
                    var c = sp.GetRequiredService<VaultScanner>().DiscoverConventions(o.VaultPath);
                    Console.WriteLine($"notes: {c.TotalNotes}, with frontmatter: {c.NotesWithFrontmatter}, with wikilinks: {c.NotesWithWikiLinks}, naming: {c.NamingStyle}");
                    Console.WriteLine("top-level folders: " + string.Join(", ", c.TopLevelFolders));
                    Console.WriteLine("frontmatter keys: " + string.Join(", ", c.FrontmatterKeys.OrderByDescending(k => k.Value).Take(20).Select(k => $"{k.Key}({k.Value})")));
                    Console.WriteLine("tags: " + string.Join(", ", c.Tags.OrderByDescending(k => k.Value).Take(20).Select(k => $"{k.Key}({k.Value})")));
                    return 0;
                }
                case "publish-conversations":
                {
                    var pub = sp.GetRequiredService<ConversationPublisher>();
                    List<(string, string)> convs;
                    using (var c = store.Db.Open()) convs = Db.Query(c, "SELECT provider, conversation_id FROM conversations", r => (r.GetString(0), r.GetString(1)));
                    foreach (var (p, id) in convs)
                    {
                        var r = pub.Publish(p, id);
                        Console.WriteLine($"{p}:{id} → {r.Outcome} {r.Kind} {r.NotePath} — {r.Reason}");
                    }
                    Console.WriteLine(await sp.GetRequiredService<VectorIndexer>().IndexPendingAsync(ct));
                    return 0;
                }
                case "repair-conversations":
                {
                    var repair = sp.GetRequiredService<ConversationRepair>();
                    var plans = repair.Plan();
                    var apply = rest.Contains("--apply");
                    Console.WriteLine($"database: {o.DatabasePath}");
                    if (plans.Count == 0) { Console.WriteLine("No conversation mixes several chats; nothing to repair."); return 0; }
                    foreach (var p in plans)
                    {
                        Console.WriteLine($"{p.Provider}:{p.ConversationId} — {p.Captures} captured turn version(s) belong to {p.Targets.Count} conversation(s):");
                        foreach (var t in p.Targets)
                            Console.WriteLine($"  → {t.ConversationId}: {t.Captures} capture(s), turns {string.Join(",", t.TurnIndexes)}, {t.FirstSeen[..16]} – {t.LastSeen[..16]}{(t.AlreadyExists ? " (conversation already exists; captures are added to it)" : "")}");
                        if (p.Unresolved.Count > 0) Console.WriteLine($"  ! {p.Unresolved.Count} capture(s) have no usable page address and stay in {p.ConversationId} (flagged): ids {string.Join(",", p.Unresolved)}");
                        Console.WriteLine($"  {p.TurnSources} indexed turn(s) of the merged conversation leave search (raw text and versions are kept)");
                        if (p.ArtifactNote is not null) Console.WriteLine($"  its note '{p.ArtifactNote}' is marked outdated and left in the vault (not deleted)");
                    }
                    if (!apply) { Console.WriteLine("Dry run: nothing changed. Run `mindora repair-conversations --apply` to apply (back up first: `mindora backup`)."); return 0; }
                    var made = repair.Apply(plans);
                    foreach (var p in plans.Where(p => p.Unresolved.Count > 0))
                        store.Flag($"conversation:{p.Provider}:{p.ConversationId}", "unresolved-captures", $"{p.Unresolved.Count} capture(s) could not be assigned to a conversation (no page address).");
                    Console.WriteLine($"Applied: {made.Count} conversation(s) now hold their own turns; they are published (with transcripts) by the worker's settle job.");
                    return 0;
                }
                case "eval-extraction":
                {
                    // Read-only measurement of knowledge extraction against a hand-checked gold set (nothing is written to records).
                    if (rest.Length == 0) { Console.Error.WriteLine("usage: mindora eval-extraction <gold.json> [--out <dir>] [--model <name>]"); return 2; }
                    var outAt = Array.IndexOf(rest, "--out");
                    var outDir = outAt >= 0 && outAt + 1 < rest.Length ? rest[outAt + 1] : Directory.GetCurrentDirectory();
                    var modelAt = Array.IndexOf(rest, "--model");
                    if (modelAt >= 0 && modelAt + 1 < rest.Length) o.Knowledge.ExtractionModel = rest[modelAt + 1];
                    var model = string.IsNullOrWhiteSpace(o.Knowledge.ExtractionModel) ? o.Ollama.ChatModel : o.Knowledge.ExtractionModel;
                    var eval = new Mindora.Infrastructure.Knowledge.ExtractionEval(sp.GetRequiredService<CaptureService>(),
                        sp.GetRequiredService<Mindora.Infrastructure.Knowledge.KnowledgeExtractor>(), sp.GetRequiredService<Mindora.Core.IChatModel>());
                    var candAt = Array.IndexOf(rest, "--candidates");
                    var saved = candAt >= 0 && candAt + 1 < rest.Length ? File.ReadAllText(rest[candAt + 1]) : null;
                    if (saved is not null) model += " (re-scored from saved candidates)";
                    var md = await eval.RunAsync(Mindora.Infrastructure.Knowledge.ExtractionEval.Load(rest[0]), model, ct, saved);
                    Directory.CreateDirectory(outDir);
                    var file = Path.Combine(outDir, $"extraction-eval-{model.Replace(':', '-').Replace('/', '-').Replace(' ', '-').Replace('(', '-').Replace(')', '-')}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.md");
                    File.WriteAllText(file, md);
                    File.WriteAllText(Path.ChangeExtension(file, ".candidates.json"), eval.Candidates);
                    Console.WriteLine(md.Split('\n').Take(12).Aggregate((a, b) => a + "\n" + b));
                    Console.WriteLine($"report: {file}");
                    return 0;
                }
                case "rebuild-conversations":
                {
                    var rebuild = sp.GetRequiredService<ConversationRebuild>();
                    var apply = rest.Contains("--apply");
                    var outAt = Array.IndexOf(rest, "--out");
                    var outDir = outAt >= 0 && outAt + 1 < rest.Length ? rest[outAt + 1] : Directory.GetCurrentDirectory();
                    var plans = rebuild.Plan();
                    Directory.CreateDirectory(outDir);
                    var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
                    var report = Path.Combine(outDir, $"rebuild-conversations-{(apply ? "apply" : "dry-run")}-{stamp}.md");
                    File.WriteAllText(report, RebuildReport.Render(plans, o.DatabasePath, apply));
                    Console.WriteLine($"database: {o.DatabasePath}");
                    foreach (var p in plans)
                        Console.WriteLine($"{p.Verdict,-12} {p.Provider}:{p.ConversationId}  current {p.CurrentTurns} → rebuilt {(p.Verdict == "rebuild" ? p.Turns.Count : p.CurrentTurns)}  ({p.Captures} captures)");
                    Console.WriteLine($"report: {report}");
                    if (!apply) { Console.WriteLine("Dry run: nothing changed. Run `mindora rebuild-conversations --apply` to apply (back up first: `mindora backup`)."); return 0; }
                    var done = rebuild.Apply(plans, Path.Combine(outDir, $"rebuild-conversations-manifest-{stamp}.json"));
                    Console.WriteLine($"Applied to {done.Count} conversation(s); their transcripts are republished by the worker's settle job.");
                    return 0;
                }
                case "clean-knowledge":
                {
                    // Removes only unedited Mindora-generated notes from the knowledge folder (see KnowledgeCleanup). Dry run by default.
                    var cleanup = sp.GetRequiredService<KnowledgeCleanup>();
                    var apply = rest.Contains("--apply");
                    var fresh = rest.Contains("--fresh");
                    // Only on the owner's explicit request: no database backup and no copies of the removed files.
                    var noCopies = rest.Contains("--no-backup");
                    var outAt = Array.IndexOf(rest, "--out");
                    var outDir = outAt >= 0 && outAt + 1 < rest.Length ? rest[outAt + 1] : Directory.GetCurrentDirectory();
                    Directory.CreateDirectory(outDir);
                    var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
                    var plan = cleanup.Plan(fresh);
                    var report = Path.Combine(outDir, $"clean-knowledge-{(apply ? "apply" : "dry-run")}-{stamp}.md");
                    File.WriteAllText(report, KnowledgeCleanup.Report(plan, apply));
                    File.WriteAllText(Path.ChangeExtension(report, ".json"), cleanup.ToJson(plan));
                    Console.WriteLine($"knowledge folder: {plan.KnowledgeFolder}");
                    Console.WriteLine($"delete {plan.Delete.Count()}, keep {plan.Entries.Count(e => e.Action == CleanupAction.Keep)}, keep (uncertain) {plan.Entries.Count(e => e.Action == CleanupAction.Uncertain)}");
                    Console.WriteLine($"report: {report}");
                    if (!apply) { Console.WriteLine("Dry run: nothing changed."); return 0; }
                    if (!noCopies)
                    {
                        var backups = sp.GetRequiredService<BackupService>();
                        var zip = backups.CreateBackup();
                        var (okBackup, msg) = backups.Verify(zip);
                        Console.WriteLine($"backup {zip}: {msg}");
                        if (!okBackup) { Console.Error.WriteLine("Backup did not verify; nothing deleted."); return 5; }
                    }
                    // Listings and the removal log go next to the report; file copies (if kept) into the backups folder.
                    var folder = noCopies ? Path.Combine(outDir, $"clean-knowledge-{stamp}") : Path.Combine(o.BackupsPath, $"knowledge-cleanup-{stamp}");
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(Path.Combine(folder, "before.tsv"), cleanup.Listing());
                    var (deleted, skipped, _) = cleanup.Apply(plan, folder, keepCopies: !noCopies);
                    File.WriteAllText(Path.Combine(folder, "after.tsv"), cleanup.Listing());
                    Console.WriteLine($"removed {deleted}, kept because changed since the plan {skipped}; listings in {folder}{(noCopies ? " (no copies kept)" : "")}");
                    return 0;
                }
                case "extract-knowledge":
                {
                    var ks = sp.GetRequiredService<Mindora.Infrastructure.Knowledge.KnowledgeService>();
                    void Show(Mindora.Infrastructure.Knowledge.ExtractionResult r)
                    {
                        Console.WriteLine($"{r.SourceRef}: {r.Outcome} · candidates {r.Candidates} · accepted {r.Accepted} · rejected {r.Rejected} · calls {r.Calls}");
                        foreach (var x in r.Records) Console.WriteLine($"  record {x.RecordId}: {x.Action}{(x.Detail is null ? "" : " (" + x.Detail + ")")}");
                        foreach (var g in r.Rejections.GroupBy(x => x.Reason)) Console.WriteLine($"  rejected ({g.Count()}): {g.Key}");
                    }
                    var ci = Array.IndexOf(rest, "--conversation");
                    if (ci >= 0 && ci + 2 < rest.Length) { Show(await ks.ExtractConversationAsync(rest[ci + 1], rest[ci + 2], ct, rest.Contains("--force"))); return 0; }
                    var si = Array.IndexOf(rest, "--source");
                    if (si >= 0 && si + 1 < rest.Length)
                    {
                        var src = store.GetSourceByIdentity(rest[si + 1].ToLowerInvariant());
                        if (src is null) { Console.Error.WriteLine("unknown source"); return 2; }
                        Show(await ks.ExtractSourceAsync(src.Id, ct, rest.Contains("--force")));
                        return 0;
                    }
                    var di = Array.IndexOf(rest, "--documents");
                    var max = di >= 0 && di + 1 < rest.Length && int.TryParse(rest[di + 1], out var m) ? m : 10;
                    var pending = ks.PendingSources();
                    Console.WriteLine($"{pending.Count} document(s) pending extraction; processing up to {max}");
                    foreach (var id in pending.Take(max))
                    {
                        try { Show(await ks.ExtractSourceAsync(id, ct)); }
                        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { Console.WriteLine($"{store.GetSource(id)?.Identity}: failed ({e.GetType().Name}: {e.Message}); recorded, the next document continues"); }
                    }
                    return 0;
                }
                case "reconciliation":
                {
                    var n = rest.Length > 0 && int.TryParse(rest[0], out var k) ? k : 30;
                    foreach (var e in Mindora.Infrastructure.Knowledge.KnowledgeReconciler.Entries(store).OrderByDescending(e => e.Id).Take(n).Reverse())
                    {
                        var rec = sp.GetRequiredService<Mindora.Infrastructure.Knowledge.KnowledgeReconciler>().Get(e.RecordId);
                        Console.WriteLine($"#{e.Id} {e.CreatedAt[..Math.Min(10, e.CreatedAt.Length)]} {e.Kind} · {rec?.Type} '{rec?.Name}'{(e.Attribute is null ? "" : " · " + e.Attribute)} · {e.Verification} · confidence {e.Confidence:0.00}");
                        if (e.PreviousInfo is not null) Console.WriteLine($"    previous: {e.PreviousInfo}  [{e.PreviousSourceRef}]");
                        Console.WriteLine($"    new:      {e.NewInfo}  [{e.SourceRef}]");
                        Console.WriteLine($"    why:      {e.Explanation}");
                        if (e.NotePath is not null) Console.WriteLine($"    note:     [[{e.NotePath[..^3]}]]");
                    }
                    return 0;
                }
                case "render-records":
                {
                    // Phase 3: record notes, Home and dashboards from the knowledge records ("## My notes" sections are kept).
                    var r = sp.GetRequiredService<Mindora.Infrastructure.Knowledge.RecordRenderer>().RenderAll();
                    Console.WriteLine(r);
                    foreach (var p in r.Paths.Take(60)) Console.WriteLine("  " + p);
                    return 0;
                }
                case "publish-transcripts":
                {
                    // Writes the evidence transcript of every captured conversation from the database (unchanged ones stay as they are).
                    var tp = sp.GetRequiredService<TranscriptPublisher>();
                    // Optional: only one conversation, "publish-transcripts <provider> <conversation id>".
                    var ids = sp.GetRequiredService<CaptureService>().Conversations()
                        .Where(c => rest.Length < 2 || (c.Item1 == rest[0] && c.Item2 == rest[1])).ToList();
                    var by = new Dictionary<string, int>();
                    foreach (var (p, id) in ids)
                    {
                        var r = tp.Publish(p, id);
                        by[r.Outcome] = by.GetValueOrDefault(r.Outcome) + 1;
                        Console.WriteLine($"{r.Outcome,-10} {p}:{id}  {r.NotePath}");
                    }
                    Console.WriteLine(string.Join(", ", by.Select(kv => $"{kv.Key} {kv.Value}")));
                    return 0;
                }
                case "inbox":
                {
                    var r = await sp.GetRequiredService<MediaInbox>().ProcessAsync(ct);
                    Console.WriteLine($"processed={r.Processed} failed={r.Failed} kept={r.Kept}");
                    Console.WriteLine(await sp.GetRequiredService<VectorIndexer>().IndexPendingAsync(ct));
                    return 0;
                }
                case "stop":
                    return await StopAsync(o);
                case "pair":
                {
                    var token = sp.GetRequiredService<SecretStore>().GetOrCreate(Receiver.TokenSecretName, SecretStore.NewToken);
                    Console.WriteLine($"Receiver URL: http://127.0.0.1:{o.Receiver.Port}");
                    Console.WriteLine($"Token:        {token}");
                    Console.WriteLine("Paste both into the Mindora extension options page. The token is stored DPAPI-protected for this Windows user.");
                    return 0;
                }
                case "backup":
                    Console.WriteLine("backup created: " + sp.GetRequiredService<BackupService>().CreateBackup(rest.FirstOrDefault()));
                    return 0;
                case "verify-backup":
                {
                    if (rest.Length == 0) { Console.Error.WriteLine("usage: mindora verify-backup <zip>"); return 64; }
                    var (ok, msg) = sp.GetRequiredService<BackupService>().Verify(rest[0]);
                    Console.WriteLine(msg);
                    return ok ? 0 : 5;
                }
                case "restore":
                {
                    if (rest.Length == 0) { Console.Error.WriteLine("usage: mindora restore <zip>"); return 64; }
                    if (HealthService.PortOpen(o.Receiver.Port) && !rest.Contains("--force"))
                    {
                        Console.Error.WriteLine("The Mindora worker appears to be running (receiver port open). Stop it first (scripts\\stop.ps1) or pass --force.");
                        return 6;
                    }
                    Console.WriteLine(sp.GetRequiredService<BackupService>().Restore(rest[0]));
                    return 0;
                }
                case "verify":
                {
                    var integrity = store.Db.IntegrityCheck();
                    var stats = store.Stats();
                    var vectors = sp.GetRequiredService<QdrantVectorStore>();
                    var vecCount = await vectors.IsAvailableAsync(ct) ? await vectors.CountAsync(ct) : -1;
                    Console.WriteLine($"integrity_check: {integrity}");
                    Console.WriteLine($"chunks: {stats["chunks"]}, vectors_synced (sqlite): {stats["vectors_synced"]}, vectors in qdrant: {(vecCount < 0 ? "unreachable" : vecCount)}");
                    Console.WriteLine($"queue: {JsonSerializer.Serialize(store.JobCounts())}");
                    foreach (var f in store.FailedJobs(10)) Console.WriteLine($"  failed job {f.Kind} {f.DedupeKey}: {f.LastError}");
                    Console.WriteLine($"unresolved wikilinks: {store.BrokenLinks(5000).Count}");
                    return integrity == "ok" ? 0 : 7;
                }
                case "eval":
                    return await Mindora.App.Evaluation.EvalCommands.EvalAsync(rest, sp, ct);
                case "mcp-rpc":
                {
                    // Development aid: one MCP JSON-RPC message against this data path, printed as JSON (no HTTP, no worker).
                    if (rest.Length == 0) { Console.Error.WriteLine("usage: mindora mcp-rpc <json-rpc message>"); return 2; }
                    var server = new McpServer(sp.GetRequiredService<Mindora.Core.Retrieval.QueryEngine>(), sp.GetRequiredService<Mindora.Infrastructure.Data.Store>(), sp.GetRequiredService<Mindora.Core.Options.MindoraOptions>(), sp.GetService<RetrievalTools>());
                    var message = rest[0].StartsWith("@") ? await File.ReadAllTextAsync(rest[0][1..], ct) : rest[0];
                    var reply = await server.HandleAsync(message, ct);
                    Console.WriteLine(reply?.ToJsonString() ?? "(notification: no reply)");
                    return 0;
                }
                case "explain":
                    return await Mindora.App.Evaluation.EvalCommands.ExplainAsync(rest, sp, ct);
                case "audit-vault":
                    return WriteAudit(sp, o, rest);
                case "coverage-report":
                {
                    var outIdx = Array.IndexOf(rest, "--out");
                    var dir = outIdx >= 0 && outIdx + 1 < rest.Length ? rest[outIdx + 1] : Path.Combine(o.DataPath, "reports");
                    Directory.CreateDirectory(dir);
                    var cov = sp.GetRequiredService<Mindora.Infrastructure.Quality.CoverageReport>().Run();
                    var md = Path.Combine(dir, $"coverage-{DateTime.Now:yyyyMMdd-HHmmss}.md");
                    File.WriteAllText(md, Mindora.Infrastructure.Quality.CoverageReport.ToMarkdown(cov));
                    File.WriteAllText(Path.ChangeExtension(md, ".json"), Mindora.Infrastructure.Quality.CoverageReport.ToJson(cov));
                    Console.WriteLine($"files: {cov.Files.Sum(f => f.OnDisk)} on disk, {cov.Files.Sum(f => f.Eligible)} eligible; not registered {cov.EligibleButNotRegistered.Count}; failed {cov.Failed.Count}; chunks without embedding {cov.ChunksWithoutEmbedding}");
                    Console.WriteLine($"graph: edges resolved {cov.Graph.EdgesResolved}, unresolved {cov.Graph.EdgesUnresolved}; orphan notes {cov.Graph.OrphanNotes}, orphan documents {cov.Graph.OrphanDocuments}");
                    Console.WriteLine("report: " + md);
                    return 0;
                }
                case "repair-knowledge":
                {
                    Console.WriteLine($"vault: {o.VaultPath}  knowledge folder: {o.Publishing.KnowledgeFolder}  publishing: {(o.Publishing.Enabled ? "on" : "OFF")}");
                    if (!o.Publishing.Enabled)
                    {
                        Console.Error.WriteLine("Publishing is off, so no note can be written. Turn it on first (scripts\\set-publishing.ps1).");
                        return 2;
                    }
                    // Bring the registry up to date first: new exclusions (third-party docs) leave search, changed files are re-read.
                    var pre = await sp.GetRequiredService<PortfolioSync>().ReconcileAsync(ct);
                    Console.WriteLine("scan: " + pre.Scan);
                    var outcomes = new SortedDictionary<string, int>();
                    var dp = sp.GetRequiredService<DocumentPublisher>();
                    var docs = store.Rows("SELECT id FROM sources WHERE kind='Document' AND status IN ('Chunked','Indexed') AND linked_to_source_id IS NULL ORDER BY id", r => r.GetInt64(0));
                    var failures = new List<string>();
                    foreach (var id in docs)
                    {
                        DocumentPublishResult r;
                        try { r = dp.Publish(id, refreshRelated: true); }
                        catch (IOException ex)
                        {
                            // One locked note must not stop the repair of the others; it is reported and retried by the next run.
                            outcomes["failed"] = outcomes.GetValueOrDefault("failed") + 1;
                            failures.Add($"document {id}: {ex.Message}");
                            Console.WriteLine($"document {id}: FAILED - {ex.Message}");
                            continue;
                        }
                        outcomes[r.Outcome] = outcomes.GetValueOrDefault(r.Outcome) + 1;
                        if (r.Outcome is not ("unchanged" or "skipped" or "covered")) Console.WriteLine($"document {id}: {r.Outcome} {r.NotePath} - {r.Reason}");
                    }
                    var pub = sp.GetRequiredService<ConversationPublisher>();
                    List<(string, string)> convs;
                    using (var c = store.Db.Open()) convs = Db.Query(c, "SELECT provider, conversation_id FROM conversations", r => (r.GetString(0), r.GetString(1)));
                    foreach (var (p, id) in convs)
                    {
                        ConversationPublishResult r;
                        try { r = pub.Publish(p, id); }
                        catch (IOException ex)
                        {
                            outcomes["failed"] = outcomes.GetValueOrDefault("failed") + 1;
                            failures.Add($"conversation {p}:{id}: {ex.Message}");
                            Console.WriteLine($"conversation {p}:{id}: FAILED - {ex.Message}");
                            continue;
                        }
                        outcomes[r.Outcome] = outcomes.GetValueOrDefault(r.Outcome) + 1;
                        if (r.Outcome is not ("unchanged" or "skipped")) Console.WriteLine($"conversation {p}:{id}: {r.Outcome} {r.NotePath} - {r.Reason}");
                    }
                    Console.WriteLine("notes: " + string.Join(", ", outcomes.Select(kv => $"{kv.Key}={kv.Value}")));
                    Console.WriteLine("Previous versions of updated notes are listed by `mindora revisions` and can be restored with `mindora restore-revision <id>`.");
                    Console.WriteLine(await sp.GetRequiredService<VectorIndexer>().IndexPendingAsync(ct));
                    var auditExit = WriteAudit(sp, o, rest);
                    if (failures.Count > 0)
                    {
                        Console.WriteLine($"{failures.Count} note(s) could not be written and were left unchanged; run repair-knowledge again to retry them:");
                        foreach (var f in failures) Console.WriteLine("  " + f);
                        return 3;
                    }
                    return auditExit;
                }
                case "audit":
                    foreach (var a in store.RecentAudit(rest.Length > 0 && int.TryParse(rest[0], out var n2) ? n2 : 30))
                        Console.WriteLine($"{a.At} {a.Event,-26} {a.Subject} {a.Detail}");
                    return 0;
                default:
                    Console.Error.WriteLine($"Unknown command '{cmd}'.\n");
                    Console.WriteLine(Usage);
                    return 64;
            }
        }

        private static int WriteAudit(IServiceProvider sp, MindoraOptions o, string[] rest)
        {
            var outIdx = Array.IndexOf(rest, "--out");
            var dir = outIdx >= 0 && outIdx + 1 < rest.Length ? rest[outIdx + 1] : Path.Combine(o.DataPath, "reports");
            Directory.CreateDirectory(dir);
            var report = sp.GetRequiredService<Mindora.Infrastructure.Quality.VaultAudit>().Run();
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var md = Path.Combine(dir, $"vault-audit-{stamp}.md");
            File.WriteAllText(md, Mindora.Infrastructure.Quality.VaultAudit.ToMarkdown(report));
            File.WriteAllText(Path.ChangeExtension(md, ".json"), Mindora.Infrastructure.Quality.VaultAudit.ToJson(report));
            Console.WriteLine($"audited {report.MarkdownNotes} notes in {report.Root}");
            foreach (var g in report.ByCategory) Console.WriteLine($"  {Mindora.Core.Quality.NoteQuality.Describe(g.Key),-28} {g.Count(),5}  (Mindora: {g.Count(n => n.Generated)})");
            Console.WriteLine($"  links: {report.ResolvedLinks} resolve, {report.BrokenLinks.Count} broken ({report.GhostTargets.Count} missing targets); unrelated related-links: {report.QuestionableLinks.Count}");
            foreach (var v in report.NestedVaults) Console.WriteLine($"  warning: {v} was opened as a separate Obsidian vault; open {report.Root} instead.");
            Console.WriteLine("report: " + md);
            return 0;
        }

        private static async Task<int> RunHostAsync(string[] args)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddMindoraConfiguration();
            builder.Services.AddMindora(builder.Configuration);
            var o = new MindoraOptions();
            builder.Configuration.GetSection(MindoraOptions.Section).Bind(o);

            // One worker per data folder (a test instance with its own data folder can run beside the real one).
            using var mutex = new Mutex(true, InstanceName("Worker", o.DataPath), out var first);
            if (!first) { Console.Error.WriteLine("Mindora is already running for this data folder."); return 0; }
            using var stopSignal = new EventWaitHandle(false, EventResetMode.ManualReset, InstanceName("Stop", o.DataPath));
            builder.Logging.ClearProviders();
            builder.Logging.AddSimpleConsole(c => c.SingleLine = true);
            builder.Logging.AddProvider(new FileLoggerProvider(o.LogsPath, LogLevel.Information, o.Storage.LogRetentionDays));
            builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
            builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.Listen(IPAddress.Loopback, o.Receiver.Port); // loopback only, never 0.0.0.0
                k.Limits.MaxRequestBodySize = o.Receiver.MaxPayloadBytes;
                k.AddServerHeader = false;
            });
            builder.Services.AddHostedService<Worker>();
            builder.Services.Configure<HostOptions>(h => h.ShutdownTimeout = TimeSpan.FromSeconds(30));
            var app = builder.Build();
            if (o.Receiver.Enabled) app.MapReceiver();
            // "mindora stop" sets this event: a graceful shutdown (jobs finish or release their lease, SQLite closes cleanly).
            var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
            ThreadPool.RegisterWaitForSingleObject(stopSignal, (_, _) => lifetime.StopApplication(), null, Timeout.Infinite, executeOnlyOnce: true);
            // Start-up log (2026-12-13): one line when the port is bound and one with the readiness result (tools registered,
            // dependency health) once the start-up grace period ends. No secrets are logged.
            lifetime.ApplicationStarted.Register(() =>
            {
                app.Logger.LogInformation("startup: worker started, pid {Pid}, listening on 127.0.0.1:{Port}, data {Data}", Environment.ProcessId, o.Receiver.Port, o.DataPath);
                _ = Task.Run(async () =>
                {
                    for (var i = 0; i < 12; i++)
                    {
                        try
                        {
                            var r = await Readiness.CheckAsync(app.Services, lifetime.ApplicationStopping);
                            if (r.State != "STARTING" || i == 11)
                            {
                                app.Logger.LogInformation("startup: readiness {State} after {Up} s; tools [{Tools}]; {Components}", r.State, r.UptimeSeconds, string.Join(",", r.Tools),
                                    string.Join("; ", r.Components.Select(kv => kv.Key + "=" + kv.Value)));
                                return;
                            }
                        }
                        catch (Exception e) { app.Logger.LogWarning("startup: readiness check failed: {Message}", e.Message); }
                        await Task.Delay(TimeSpan.FromSeconds(10), lifetime.ApplicationStopping);
                    }
                });
            });
            var tracing = Tracing.Start(o.Observability, m => app.Logger.LogWarning("{Message}", m));
            if (tracing is not null) app.Logger.LogInformation("observability: tracing on, project {Project}, content capture {Capture}", o.Observability.ProjectName, o.Observability.CaptureContent);
            try { await app.RunAsync(); }
            catch (IOException e) when (e.InnerException is Microsoft.AspNetCore.Connections.AddressInUseException)
            {
                // Another program holds the port: say which port, exit with a distinct code (75) instead of an unhandled
                // exception. The scheduled task retries a few times; a second Mindora worker never shares the port.
                var msg = $"Mindora cannot start: 127.0.0.1:{o.Receiver.Port} is already in use by another program. Check with 'netstat -ano | findstr :{o.Receiver.Port}'.";
                Console.Error.WriteLine(msg);
                app.Logger.LogError("startup failed: {Message}", msg);
                return 75;
            }
            finally { Tracing.Stop(tracing); }
            return 0;
        }

        /// <summary>Per-user, per-data-folder name for the single-instance mutex and the stop event.</summary>
        public static string InstanceName(string kind, string dataPath) =>
            $@"Local\Mindora.{kind}.{Fingerprints.Sha256(Path.GetFullPath(dataPath).TrimEnd('\\').ToLowerInvariant())[..16]}";

        private static async Task<int> StopAsync(MindoraOptions o)
        {
            if (!EventWaitHandle.TryOpenExisting(InstanceName("Stop", o.DataPath), out var ev))
            {
                Console.WriteLine("Mindora is not running.");
                return 0;
            }
            using (ev) ev.Set();
            for (var i = 0; i < 120; i++)
            {
                if (!Mutex.TryOpenExisting(InstanceName("Worker", o.DataPath), out var m)) { Console.WriteLine("Mindora stopped."); return 0; }
                m.Dispose();
                await Task.Delay(250);
            }
            Console.Error.WriteLine("Mindora did not stop within 30 s.");
            return 1;
        }
    }
}
