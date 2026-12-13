using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Mindora.Core;
using Mindora.Core.Evaluation;
using Mindora.Core.Model;
using Mindora.Core.Obsidian;
using Mindora.Core.Options;
using Mindora.Core.Retrieval;
using Mindora.Core.Text;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Evaluation;
using Mindora.Infrastructure.Extraction;
using Mindora.Infrastructure.Indexing;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Retrieval;

namespace Mindora.App.Evaluation;

/// <summary>CLI: <c>mindora eval …</c> and <c>mindora explain …</c>.</summary>
public static class EvalCommands
{
    public const string Usage = """
        mindora eval run [--dataset <file>] [--config <experiment.json>] [--suites lexical,dense,hybrid,hybrid-rerank,routing,rewriting,context,end-to-end]
                         [--embedder <model>|hash-baseline] [--vectors memory|qdrant] [--generator extractive|llm] [--chunk-quality]
                         [--label <text>] [--report <file.md>]
        mindora eval ab <a.json> <b.json> [--dataset <file>] [--suites …]   run two experiments on the same benchmark and compare
        mindora eval chunking [--dataset <file>] [--strategies all|a,b] [--sizes 900,1800] [--overlaps 0,200] [--report <file.md>]
        mindora eval embeddings [--dataset <file>] [--models bge-m3,hash-baseline] [--report <file.md>]
        mindora eval history [<dataset-id>]          runs, newest first (* = accepted baseline)
        mindora eval compare [<baseline-run>] [<run>]  default: accepted baseline vs latest run of the same benchmark
        mindora eval accept <run> --reason "<why>"   accept a run as the baseline for its benchmark version and experiment
        mindora eval report <run> [--report <file.md>]
        mindora explain "<query>" [--mode lexical|dense|hybrid|rerank] [--limit 10] [--show-context] [--answer] [--json]
        """;

    private static string EvalRoot(MindoraOptions o) => Path.Combine(o.DataPath, "eval");
    private static EvalHistory History(MindoraOptions o) => new(Path.Combine(EvalRoot(o), "history.db"));

    public static async Task<int> EvalAsync(string[] rest, IServiceProvider sp, CancellationToken ct)
    {
        var o = sp.GetRequiredService<MindoraOptions>();
        var sub = rest.FirstOrDefault()?.ToLowerInvariant() ?? "help";
        var args = rest.Skip(1).ToArray();
        switch (sub)
        {
            case "run":
            {
                var cfg = Arg(args, "--config") is { } c ? ExperimentConfig.Load(c, o) : ExperimentConfig.FromProduction(o);
                var outcome = await RunOneAsync(o, cfg, args, ct);
                return outcome.Regressions ? 3 : 0;
            }
            case "ab":
            {
                var files = args.TakeWhile(a => !a.StartsWith("--")).ToList();
                if (files.Count != 2) { Console.Error.WriteLine("usage: mindora eval ab <a.json> <b.json> [--dataset <file>]"); return 64; }
                var a = await RunOneAsync(o, ExperimentConfig.Load(files[0], o), args, ct);
                var b = await RunOneAsync(o, ExperimentConfig.Load(files[1], o), args, ct);
                var md = AbMarkdown(History(o), a.RunId, b.RunId);
                var path = WriteReport(o, $"ab-{a.RunId}-vs-{b.RunId}.md", md, Arg(args, "--report"));
                Console.WriteLine(md);
                Console.WriteLine($"A/B report: {path}");
                return 0;
            }
            case "chunking": return await ChunkingAsync(o, args, ct);
            case "embeddings": return await EmbeddingsAsync(sp, o, args, ct);
            case "history":
            {
                foreach (var r in History(o).Runs(50, args.FirstOrDefault()))
                    Console.WriteLine($"{(r.Accepted ? "*" : " ")} {r.Id}  {r.DatasetId} v{r.DatasetVersion}  {r.Experiment,-22} {r.Embedder}  {r.Label}{(r.Accepted ? "  (baseline: " + r.AcceptReason + ")" : "")}");
                return 0;
            }
            case "accept":
            {
                var reason = Arg(args, "--reason");
                if (args.Length == 0 || reason is null) { Console.Error.WriteLine("usage: mindora eval accept <run> --reason \"<why this is the baseline>\""); return 64; }
                var run = History(o).Run(args[0]) ?? throw new ArgumentException($"No run '{args[0]}'.");
                History(o).Accept(run.Id, reason);
                Console.WriteLine($"Accepted {run.Id} as the baseline for {run.DatasetId} v{run.DatasetVersion} / {run.Experiment}.");
                return 0;
            }
            case "compare":
            {
                var h = History(o);
                var latest = args.Length > 1 ? h.Run(args[1]) : h.Runs(1).FirstOrDefault();
                if (latest is null) { Console.Error.WriteLine("No runs yet."); return 1; }
                var baseline = args.Length > 0 ? h.Run(args[0]) : h.Baseline(latest.DatasetId, latest.DatasetVersion, latest.Experiment);
                if (baseline is null) { Console.Error.WriteLine("No accepted baseline for this benchmark version and experiment."); return 1; }
                var cmp = EvalReporting.Compare(h, baseline.Id, latest.Id);
                PrintComparison(cmp);
                return cmp.HasRegressions ? 3 : 0;
            }
            case "report":
            {
                if (args.Length == 0) { Console.Error.WriteLine("usage: mindora eval report <run>"); return 64; }
                var h = History(o);
                var run = h.Run(args[0]) ?? throw new ArgumentException($"No run '{args[0]}'.");
                var d = LoadDataset(Arg(args, "--dataset") ?? FindDatasetById(run.DatasetId));
                var baseline = h.Baseline(run.DatasetId, run.DatasetVersion, run.Experiment);
                var md = EvalReporting.Markdown(h, run.Id, d, baseline is null || baseline.Id == run.Id ? null : EvalReporting.Compare(h, baseline.Id, run.Id), null, null);
                Console.WriteLine("report: " + WriteReport(o, run.Id + ".md", md, Arg(args, "--report")));
                return 0;
            }
            default:
                Console.WriteLine(Usage);
                return sub is "help" or "--help" ? 0 : 64;
        }
    }

    public sealed record RunOutcome(string RunId, bool Regressions);

    private static async Task<RunOutcome> RunOneAsync(MindoraOptions o, ExperimentConfig cfg, string[] args, CancellationToken ct)
    {
        var d = LoadDataset(Arg(args, "--dataset") ?? DefaultDataset());
        var h = History(o);
        if (BenchmarkGuard.CheckUnchanged(d, h.KnownHashes(d.Id, d.Version)) is { } refusal) throw new InvalidOperationException(refusal);
        if (Arg(args, "--embedder") is { } emb) cfg.Embedding.Model = emb;
        if (Arg(args, "--vectors") is { } vb) cfg.Vectors.Backend = vb;
        cfg.Validate();
        var suites = (Arg(args, "--suites") ?? "all") == "all" ? Suites.All.ToHashSet() : Arg(args, "--suites")!.Split(',', StringSplitOptions.TrimEntries).ToHashSet();
        foreach (var s in suites.Where(s => !Suites.All.Contains(s))) throw new ArgumentException($"Unknown suite '{s}'.");
        var generatorMode = Arg(args, "--generator") ?? "extractive";
        var started = Db.Now();
        var runId = EvalHistory.NewRunId();
        Console.WriteLine($"run {runId}: benchmark {d.Id} v{d.Version} ({d.Queries.Count} queries), experiment '{cfg.Name}'");

        var (vault, corpusKey, fixture) = Corpus(o, d);
        using var index = await EvalIndex.OpenAsync(o, cfg, vault, corpusKey, fixture, null, ct, Console.WriteLine);
        IChatModel? chat = null;
        if (generatorMode == "llm")
        {
            chat = index.Get<IChatModel>();
            if (!await chat.IsAvailableAsync(ct)) throw new InvalidOperationException($"Chat model '{o.Ollama.ChatModel}' is not available for --generator llm.");
        }
        var result = await new BenchmarkRunner(index, d, suites, chat, Console.WriteLine).RunAsync(ct);
        var summaries = EvalReporting.Summarize(result);

        List<PairEvaluation>? pairs = null;
        if (d.SimilarityPairs.Count > 0) pairs = await PairsAsync(index.Embedder, d, ct);
        List<ChunkQualitySummary>? chunking = null;
        if (args.Contains("--chunk-quality")) chunking = await ChunkQualityAsync(o, d, [cfg.Chunking.ToConfig()], ct);

        h.Save(runId, started, Arg(args, "--label") ?? "", d, cfg, index, chat is null ? "extractive" : "llm:" + chat.Model, result, summaries,
            new { pairs = pairs?.Select(p => new { p.Model, p.Group, p.Positives, p.Negatives, p.MeanPositive, p.MeanNegative, p.Auc, p.BestAccuracy }) });
        var baseline = h.Baseline(d.Id, d.Version, cfg.Name);
        var cmp = baseline is null ? null : EvalReporting.Compare(h, baseline.Id, runId);
        var md = EvalReporting.Markdown(h, runId, d, cmp, pairs, chunking);
        var path = WriteReport(o, runId + ".md", md, Arg(args, "--report"));
        AppendHistoryMarkdown(o, h, runId, cmp);

        PrintSummary(summaries, result);
        if (cmp is not null) PrintComparison(cmp);
        else Console.WriteLine("no accepted baseline yet: mindora eval accept " + runId + " --reason \"…\"");
        Console.WriteLine($"report: {path}");
        return new(runId, cmp?.HasRegressions == true);
    }

    private static (string Vault, string CorpusKey, bool Fixture) Corpus(MindoraOptions o, BenchmarkDataset d)
    {
        if (d.Corpus == "fixture")
            return (FixtureCorpus.Materialize(d, Path.Combine(EvalRoot(o), "corpus")), $"fixture:{d.Id}:{d.ContentHash}", true);
        return (o.VaultPath, "vault:" + Path.GetFullPath(o.VaultPath).ToLowerInvariant(), false);
    }

    private static void PrintSummary(List<SuiteSummary> sums, BenchmarkResult r)
    {
        Console.WriteLine();
        foreach (var s in sums.Where(s => s.Group == "all"))
        {
            var parts = s.Mean.ContainsKey("Recall@5")
                ? QueryMetrics.Names.Select(m => $"{m} {s.Mean[m]:0.000}")
                : s.Mean.Where(kv => !kv.Key.StartsWith("latency")).Select(kv => $"{kv.Key} {kv.Value:0.000}");
            Console.WriteLine($"{s.Suite,-14} n={s.Queries,-3} {string.Join(" · ", parts)}{(s.Mean.TryGetValue("latency_ms_mean", out var l) ? $" · {l:0.0} ms" : "")}");
        }
        if (r.Issues.Count > 0) Console.WriteLine($"dataset issues: {r.Issues.Count} (see report)");
    }

    private static void PrintComparison(Comparison cmp)
    {
        if (!cmp.Comparable) { Console.WriteLine($"not comparable with baseline {cmp.BaselineRun}: {cmp.Reason}"); return; }
        Console.WriteLine(cmp.HasRegressions ? $"REGRESSIONS vs baseline {cmp.BaselineRun}:" : $"no regressions vs baseline {cmp.BaselineRun}");
        foreach (var g in cmp.Regressions) Console.WriteLine($"  {g.Suite} [{g.Group}] {g.Metric}: {g.Baseline:0.000} → {g.Current:0.000}");
        foreach (var a in cmp.Affected.Take(30)) Console.WriteLine($"  affected: {a.Suite} {a.QueryId}: {a.Change}");
    }

    private static void AppendHistoryMarkdown(MindoraOptions o, EvalHistory h, string runId, Comparison? cmp)
    {
        var path = Path.Combine(EvalRoot(o), "reports", "history.md");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path)) File.WriteAllText(path, "# Retrieval benchmark history\n\n| Run | Benchmark | Experiment | Embedding | Recall@5 | Recall@10 | MRR@10 | NDCG@10 | Evidence coverage | vs baseline |\n|---|---|---|---|---|---|---|---|---|---|\n");
        var run = h.Run(runId)!;
        var s = h.Summaries(runId);
        string V(string suite, string m) => s.FirstOrDefault(x => x.Suite == suite && x.Group == "all")?.Mean.GetValueOrDefault(m) is { } v ? v.ToString("0.000", CultureInfo.InvariantCulture) : "–";
        var vs = cmp is null ? "no baseline" : !cmp.Comparable ? "not comparable" : cmp.HasRegressions ? $"{cmp.Regressions.Count} regression(s)" : "ok";
        File.AppendAllText(path, $"| [{run.Id}]({run.Id}.md) | {run.DatasetId} v{run.DatasetVersion} | {run.Experiment} | {run.Embedder} | {V(Suites.HybridRerank, "Recall@5")} | {V(Suites.HybridRerank, "Recall@10")} | {V(Suites.HybridRerank, "MRR@10")} | {V(Suites.HybridRerank, "NDCG@10")} | {V(Suites.Context, "evidence_coverage")} | {vs} |\n");
    }

    private static string AbMarkdown(EvalHistory h, string a, string b)
    {
        var ra = h.Run(a)!; var rb = h.Run(b)!;
        var sa = h.Summaries(a).ToDictionary(s => (s.Suite, s.Group));
        var sb = new StringBuilder($"# A/B: {ra.Experiment} ({a}) vs {rb.Experiment} ({b})\n\nBenchmark {ra.DatasetId} v{ra.DatasetVersion}. Values are means over the same queries; Δ = B − A.\n\n| Suite | Group | Metric | A | B | Δ |\n|---|---|---|---|---|---|\n");
        foreach (var s in h.Summaries(b).Where(s => s.Group == "all" || s.Group.StartsWith("category:")))
        {
            if (!sa.TryGetValue((s.Suite, s.Group), out var x)) continue;
            foreach (var (m, v) in s.Mean.Where(kv => x.Mean.ContainsKey(kv.Key)))
            {
                if (s.Group != "all" && m is not ("Recall@10" or "MRR@10" or "NDCG@10" or "evidence_coverage")) continue;
                sb.AppendLine($"| {s.Suite} | {s.Group} | {m} | {x.Mean[m]:0.000} | {v:0.000} | {v - x.Mean[m]:+0.000;-0.000;0.000} |");
            }
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ chunking

    private sealed record CorpusDoc(string Identity, string Category, string Text, string? MarkdownBody, IReadOnlyList<ExtractedSegment> Segments);

    private static async Task<int> ChunkingAsync(MindoraOptions o, string[] args, CancellationToken ct)
    {
        var d = LoadDataset(Arg(args, "--dataset") ?? DefaultDataset());
        var strategies = (Arg(args, "--strategies") ?? "all") == "all" ? ChunkingStrategies.All.ToList() : Arg(args, "--strategies")!.Split(',', StringSplitOptions.TrimEntries).ToList();
        var sizes = (Arg(args, "--sizes") ?? o.Ingestion.MaxChunkChars.ToString()).Split(',').Select(int.Parse).ToList();
        var overlaps = (Arg(args, "--overlaps") ?? "0").Split(',').Select(int.Parse).ToList();
        var configs = strategies.SelectMany(s => sizes.SelectMany(z => overlaps.Select(ov => new ChunkingConfig(s, z, Math.Min(o.Ingestion.MinChunkChars, z / 4), ov)))).ToList();
        var rows = await ChunkQualityAsync(o, d, configs, ct);
        var md = "# Chunk quality\n\n" + $"Corpus: {d.Corpus} ({d.Id} v{d.Version}). {DateTime.Now:yyyy-MM-dd HH:mm}.\n\n" + EvalReporting.ChunkingMarkdown(rows);
        var path = WriteReport(o, $"chunking-{DateTime.Now:yyyyMMdd-HHmmss}.md", md, Arg(args, "--report"));
        foreach (var r in rows.Where(r => r.Group == "all"))
            Console.WriteLine($"{r.Config,-48} chunks {r.Chunks,6}  complete {r.Completeness:0.000}  redundant {r.Redundancy:0.000}  clean {r.BoundaryIntegrity:0.000}  split-code {r.SplitCodeBlocks}  headless-tables {r.HeaderlessTableFragments}  contrast {r.BoundaryContrast:+0.000;-0.000}  p50 {r.SizeChars.P50:0}");
        Console.WriteLine($"report: {path}");
        return 0;
    }

    private static async Task<List<ChunkQualitySummary>> ChunkQualityAsync(MindoraOptions o, BenchmarkDataset d, IReadOnlyList<ChunkingConfig> configs, CancellationToken ct)
    {
        var (vault, corpusKey, fixture) = Corpus(o, d);
        var cfg = ExperimentConfig.FromProduction(o);
        var data = Path.Combine(EvalRoot(o), "scratch", "chunking");
        var (sp, _, _) = EvalIndex.CreateServices(o, cfg, vault, data, "chunking", fixture, null);
        using (sp)
        {
            var pipeline = sp.GetRequiredService<IngestionPipeline>();
            var registry = sp.GetRequiredService<ExtractorRegistry>();
            var docs = new List<CorpusDoc>();
            foreach (var f in pipeline.DiscoverAll(ct))
            {
                var ex = registry.For(f.FullPath);
                if (ex is null) continue;
                var r = await ex.ExtractAsync(f.FullPath, ct);
                if (!r.Success) continue;
                var identity = pipeline.IdentityFor(f.FullPath);
                if (ex.Kind == SourceKind.VaultNote)
                {
                    var raw = await ExtractionText.ReadTextAsync(f.FullPath, ct);
                    var note = ObsidianParser.Parse(raw, Path.GetFileNameWithoutExtension(f.FullPath));
                    docs.Add(new(identity, SourceCategories.Classify(identity, ex.Kind, raw), note.Body, note.Body, []));
                }
                else docs.Add(new(identity, SourceCategories.Classify(identity, ex.Kind), r.FullText, null, r.Segments));
            }
            Console.WriteLine($"chunk quality over {docs.Count} documents ({corpusKey})");
            var rows = new List<ChunkQualitySummary>();
            foreach (var c in configs)
            {
                var strategy = ChunkingStrategies.Create(c);
                var results = docs.Select(doc =>
                {
                    var drafts = IngestionPipeline.Evaluate(doc.MarkdownBody is not null ? strategy.ChunkMarkdown(doc.MarkdownBody) : strategy.ChunkSegments(doc.Segments));
                    var headings = doc.MarkdownBody is not null ? ChunkQuality.HasHeadings(doc.MarkdownBody) : doc.Segments.Any(s => s.Section is not null || ChunkQuality.HasHeadings(s.Text));
                    var locations = doc.Segments.Any(s => s.Page is not null || s.Sheet is not null || s.Timestamp is not null);
                    return (doc.Category, Q: ChunkQuality.Measure(doc.Text, drafts, c, headings, locations));
                }).ToList();
                rows.Add(ChunkQualitySummary.Of(c.ToString(), "all", results.Select(x => x.Q).ToList()));
                foreach (var g in results.GroupBy(x => x.Category).OrderBy(g => g.Key))
                    rows.Add(ChunkQualitySummary.Of(c.ToString(), g.Key, g.Select(x => x.Q).ToList()));
            }
            return rows;
        }
    }

    // ------------------------------------------------------------------ embeddings

    private static async Task<List<PairEvaluation>> PairsAsync(IEmbeddingProvider embedder, BenchmarkDataset d, CancellationToken ct)
    {
        var texts = d.SimilarityPairs.SelectMany(p => new[] { p.A, p.B }).Distinct().ToList();
        var vectors = await embedder.EmbedAsync(texts, ct);
        var map = texts.Zip(vectors).ToDictionary(x => x.First, x => x.Second);
        var scores = d.SimilarityPairs.Select(p => new PairScore(p, PairEvaluation.Cosine(map[p.A], map[p.B]))).ToList();
        var result = new List<PairEvaluation> { PairEvaluation.Of(embedder.Model, "all", scores) };
        // Per kind: that kind's positives against all negatives.
        var negatives = scores.Where(s => s.Pair.Label == "negative").ToList();
        foreach (var kind in scores.Where(s => s.Pair.Label == "positive").Select(s => s.Pair.Kind).Distinct().Order())
            result.Add(PairEvaluation.Of(embedder.Model, "positive:" + kind, scores.Where(s => s.Pair.Label == "positive" && s.Pair.Kind == kind).Concat(negatives).ToList()));
        return result;
    }

    private static async Task<int> EmbeddingsAsync(IServiceProvider sp, MindoraOptions o, string[] args, CancellationToken ct)
    {
        var sb = new StringBuilder($"# Embedding checks\n\n{DateTime.Now:yyyy-MM-dd HH:mm}\n\n## Production index (read-only)\n\n");
        var store = sp.GetRequiredService<Store>();
        var embedder = sp.GetRequiredService<IEmbeddingProvider>();
        var qdrant = sp.GetRequiredService<QdrantVectorStore>();
        var model = embedder.Model;
        var healthy = true;

        var current = await embedder.DescribeAsync(ct);
        var stored = store.GetSetting(VectorIndexer.FingerprintKey(model));
        var dim = store.GetSetting(VectorIndexer.DimensionKey(model));
        sb.AppendLine($"- Model: `{model}`; current build: {current ?? "unknown (Ollama not reachable)"}; recorded at last indexing: {stored ?? "not recorded yet (recorded at the next indexing)"}; dimension: {(string.IsNullOrEmpty(dim) ? "not recorded" : dim)}");
        if (current is not null && stored is not null && current != stored)
        {
            healthy = false;
            sb.AppendLine("- **Incompatible model change detected**: the next indexing run re-embeds every chunk (controlled re-embedding).");
        }

        // Vector integrity of the embedding cache.
        List<(string Hash, float[] V)> cached;
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = o.DatabasePath, Mode = SqliteOpenMode.ReadOnly }.ToString()))
        {
            c.Open();
            cached = Db.Query(c, "SELECT chunk_hash, vector FROM embeddings WHERE model=$m", r =>
            {
                var blob = (byte[])r[1];
                var v = new float[blob.Length / 4];
                Buffer.BlockCopy(blob, 0, v, 0, blob.Length);
                return (r.GetString(0), v);
            }, ("$m", model));
        }
        var integrity = VectorIntegrity.Check(cached.Select(x => x.V));
        healthy &= integrity.Consistent;
        sb.AppendLine($"- Cached embeddings: {integrity.Vectors}; dimensions {string.Join(", ", integrity.Dimensions.Select(kv => $"{kv.Key}×{kv.Value}"))}; non-finite {integrity.NonFinite}; zero {integrity.Zero}; norms {integrity.Norms}; identical-vector groups {integrity.DuplicateVectors}");

        // Persistence and chunk association: every synced chunk has a cached vector for its current text, and Qdrant holds the same points.
        var chunkCount = store.Count("SELECT COUNT(*) FROM chunks");
        var synced = store.Count("SELECT COUNT(*) FROM vector_sync WHERE model=$m", ("$m", model));
        var stale = store.Count("SELECT COUNT(*) FROM vector_sync v JOIN chunks c ON c.id=v.chunk_id WHERE v.model=$m AND v.chunk_hash<>c.chunk_hash", ("$m", model));
        var noCache = store.Count("SELECT COUNT(*) FROM vector_sync v JOIN chunks c ON c.id=v.chunk_id LEFT JOIN embeddings e ON e.chunk_hash=c.chunk_hash AND e.model=$m WHERE v.model=$m AND e.chunk_hash IS NULL", ("$m", model));
        var orphanSync = store.Count("SELECT COUNT(*) FROM vector_sync v LEFT JOIN chunks c ON c.id=v.chunk_id WHERE c.id IS NULL");
        sb.AppendLine($"- Chunks {chunkCount}; synced to vectors {synced}; synced with outdated text {stale}; synced without a cached vector {noCache}; sync rows without a chunk {orphanSync}");
        healthy &= stale == 0 && orphanSync == 0;
        if (await qdrant.IsAvailableAsync(ct))
        {
            var count = await qdrant.CountAsync(ct);
            var desc = await qdrant.DescribeCollectionAsync(ct);
            sb.AppendLine($"- Qdrant collection `{qdrant.Collection}`: {count} points, dimension {desc?.Dimension}, distance {desc?.Distance}{(count != synced ? $" — **differs from {synced} synced chunks**" : "")}");
            if (count != synced) healthy = false;
            // Sample: stored point vector equals the cached vector of the chunk's text, and the payload names the chunk's source.
            List<(long Id, long Source, string Hash)> sample;
            using (var c = store.Db.Open())
                sample = Db.Query(c, "SELECT c.id, c.source_id, c.chunk_hash FROM vector_sync v JOIN chunks c ON c.id=v.chunk_id WHERE v.model=$m ORDER BY random() LIMIT 100",
                    r => (r.GetInt64(0), r.GetInt64(1), r.GetString(2)), ("$m", model));
            var points = (await qdrant.GetPointsAsync(sample.Select(s => s.Id).ToList(), ct)).ToDictionary(p => p.ChunkId);
            var cache = cached.GroupBy(x => x.Hash).ToDictionary(g => g.Key, g => g.First().V);
            int missing = 0, wrongSource = 0, wrongVector = 0;
            foreach (var s in sample)
            {
                if (!points.TryGetValue(s.Id, out var p)) { missing++; continue; }
                if (p.SourceId != s.Source) wrongSource++;
                if (cache.TryGetValue(s.Hash, out var v) && Fingerprints.Cosine(v, p.Vector) < 0.999) wrongVector++;
            }
            sb.AppendLine($"- Sample of {sample.Count} synced chunks: missing in Qdrant {missing}, wrong source payload {wrongSource}, vector differs from the cached embedding of the chunk text {wrongVector}");
            healthy &= missing == 0 && wrongSource == 0 && wrongVector == 0;
        }
        else sb.AppendLine("- Qdrant not reachable: point checks skipped.");

        // Reviewed similarity pairs, per model.
        var d = LoadDataset(Arg(args, "--dataset") ?? DefaultDataset());
        var models = (Arg(args, "--models") ?? $"{model},hash-baseline").Split(',', StringSplitOptions.TrimEntries);
        var all = new List<PairEvaluation>();
        sb.AppendLine($"\n## Similarity pairs ({d.Id} v{d.Version}: {d.SimilarityPairs.Count} pairs, review: {d.Review.Status})\n");
        foreach (var m in models)
        {
            IEmbeddingProvider e = m == "hash-baseline" ? new HashEmbedder() : m == model ? embedder
                : new OllamaEmbeddingProvider(sp.GetRequiredService<IHttpClientFactory>().CreateClient("ollama"), new OllamaOptions { BaseUrl = o.Ollama.BaseUrl, EmbeddingModel = m, EmbeddingBatchSize = o.Ollama.EmbeddingBatchSize });
            if (!await e.IsAvailableAsync(ct)) { sb.AppendLine($"- `{m}` not available in Ollama (not downloaded; Mindora never pulls models without your consent)."); continue; }
            var sw = Stopwatch.StartNew();
            all.AddRange(await PairsAsync(e, d, ct));
            sb.AppendLine($"- `{m}`: {(await e.DescribeAsync(ct)) ?? m}, {sw.Elapsed.TotalMilliseconds / Math.Max(1, d.SimilarityPairs.Count * 2):0.0} ms per text");
        }
        sb.AppendLine();
        sb.AppendLine("| Model | Group | +pairs | −pairs | mean + | mean − | margin | AUC | best threshold | accuracy |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|");
        foreach (var p in all) sb.AppendLine($"| {p.Model} | {p.Group} | {p.Positives} | {p.Negatives} | {p.MeanPositive:0.000} | {p.MeanNegative:0.000} | {p.Margin:0.000} | {p.Auc:0.000} | {p.BestThreshold:0.000} | {p.BestAccuracy:P0} |");
        sb.AppendLine();
        foreach (var p in all.Where(p => p.Group == "all"))
            foreach (var w in p.Misordered.Take(10)) sb.AppendLine($"- {p.Model}: {w.Pair.Label} {w.Pair.Kind} pair at {w.Cosine:0.000}: \"{w.Pair.A}\" / \"{w.Pair.B}\"");
        sb.AppendLine("\nSemantic retrieval with each model on the benchmark queries: `mindora eval run --embedder <model> --suites dense,hybrid-rerank` (same versioned dataset).");

        var path = WriteReport(o, $"embeddings-{DateTime.Now:yyyyMMdd-HHmmss}.md", sb.ToString(), Arg(args, "--report"));
        Console.WriteLine(sb.ToString());
        Console.WriteLine($"report: {path}");
        return healthy ? 0 : 2;
    }

    // ------------------------------------------------------------------ explain

    public static async Task<int> ExplainAsync(string[] rest, IServiceProvider sp, CancellationToken ct)
    {
        if (rest.Length == 0 || rest[0].StartsWith("--")) { Console.Error.WriteLine("usage: mindora explain \"<query>\" [--mode lexical|dense|hybrid|rerank] [--limit 10] [--show-context] [--answer] [--json]"); return 64; }
        var query = rest[0];
        var o = sp.GetRequiredService<MindoraOptions>();
        var store = sp.GetRequiredService<Store>();
        var retriever = sp.GetRequiredService<HybridRetriever>();
        var limit = int.TryParse(Arg(rest, "--limit"), out var l) ? l : 10;
        var mode = (Arg(rest, "--mode") ?? "rerank") switch
        {
            "lexical" => RetrievalMode.Lexical, "dense" => RetrievalMode.Dense, "hybrid" => RetrievalMode.Hybrid, _ => RetrievalMode.HybridRerank
        };
        var proc = Process.GetCurrentProcess();
        var cpu0 = proc.TotalProcessorTime;
        var route = QueryRouter.Route(query, store.TitleOrAliasMentioned);
        var rewritten = QueryEngine.Reformulate(query);
        var subs = QueryEngine.Decompose(query);
        var trace = await retriever.TraceAsync(query, mode, ct);
        var graded = trace.Ranked.Take(o.Retrieval.TopK).Where(c => c.Score >= o.Retrieval.MinEvidenceScore).ToList();
        var ctxOptions = new ContextOptions(o.Retrieval.ContextCharBudget, o.Retrieval.ContextDedupThreshold, o.Retrieval.ContextParentExpansion);
        var swCtx = Stopwatch.StartNew();
        var assembled = ContextAssembler.Assemble(graded, ctxOptions, retriever.ParentOf);
        var ctxMs = swCtx.Elapsed.TotalMilliseconds;
        Answer? answer = null;
        double answerMs = 0;
        if (rest.Contains("--answer"))
        {
            var sw = Stopwatch.StartNew();
            answer = await sp.GetRequiredService<QueryEngine>().AskAsync(query, ct);
            answerMs = sw.Elapsed.TotalMilliseconds;
        }
        proc.Refresh();

        var sources = new Dictionary<long, SourceRow?>();
        SourceRow? Src(long id) => sources.TryGetValue(id, out var s) ? s : sources[id] = store.GetSource(id);
        string Loc(RetrievedChunk c)
        {
            var row = store.GetChunkRow(c.ChunkId);
            var src = Src(c.SourceId);
            return $"{src?.Path ?? c.SourceUri} (v{src?.Version}, chunk #{row?.Ordinal}{(c.Section is null ? "" : " § " + c.Section)}{(c.Page is null ? "" : $", p.{c.Page}")}{(c.Sheet is null ? "" : $", sheet {c.Sheet}")})";
        }
        string Snip(string t) => (t.Length > 110 ? t[..110] + "…" : t).ReplaceLineEndings(" ");

        if (rest.Contains("--json"))
        {
            object Row(RetrievedChunk c) => new { c.ChunkId, location = Loc(c), c.Score, c.LexicalScore, c.LexicalRank, c.DenseScore, c.DenseRank, c.FusedScore, c.Retriever };
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                query, rewritten, sub_queries = subs, route = route.Strategy.ToString(), route.Reason, mode = mode.ToString(), fts_query = trace.FtsQuery,
                lexical = trace.Lexical.Take(limit).Select(Row), dense = trace.Dense.Take(limit).Select(Row), fusion = trace.FusionMethod,
                fused = trace.Fused.Take(limit).Select(Row), reranker = trace.Reranker, final = trace.Ranked.Take(limit).Select(Row),
                context = assembled.Chunks.Select(c => new { c.ChunkId, location = Loc(c), chars = c.Text.Length, text = rest.Contains("--show-context") ? c.Text : null }),
                context_decisions = assembled.Decisions, context_chars = assembled.CharsUsed, context_tokens_estimate = assembled.EstimatedTokens,
                latency_ms = new { trace.LexicalMs, trace.EmbedMs, trace.VectorSearchMs, trace.FusionMs, trace.RerankMs, context = ctxMs, answer = answerMs },
                dense_available = trace.DenseAvailable, dense_error = trace.DenseError,
                answer = answer is null ? null : new { answer.Generator, answer.InsufficientEvidence, answer.GroundingValidated, answer.Trace, citations = answer.Citations.Count }
            }, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        Console.WriteLine($"query        {query}");
        Console.WriteLine($"rewritten    {rewritten}   (keyword reformulation used by the agentic loop for gaps)");
        if (subs.Count > 1) Console.WriteLine($"sub-queries  {string.Join(" | ", subs)}");
        Console.WriteLine($"route        {route.Strategy}: {route.Reason}");
        Console.WriteLine($"mode         {mode} (production = HybridRerank){(route.Strategy is RetrievalStrategy.Hybrid ? "" : $"; note: '{route.Strategy}' adds its own steps on top, use --answer to run them")}");
        Console.WriteLine($"fts query    {trace.FtsQuery}");
        Console.WriteLine($"dense        {(trace.DenseAvailable ? $"on ({sp.GetRequiredService<IEmbeddingProvider>().Model} → {sp.GetRequiredService<IVectorStore>().Name})" : "OFF: " + trace.DenseError)}");
        void List(string title, IReadOnlyList<RetrievedChunk> list, Func<RetrievedChunk, string> score)
        {
            Console.WriteLine();
            Console.WriteLine($"{title} ({list.Count} candidates, top {Math.Min(limit, list.Count)})");
            foreach (var (c, i) in list.Take(limit).Select((c, i) => (c, i)))
                Console.WriteLine($"  {i + 1,2}. {score(c)}  {Loc(c)}\n        {Snip(c.Text)}");
        }
        if (mode != RetrievalMode.Dense) List("lexical BM25 (FTS5)", trace.Lexical, c => $"bm25 {c.LexicalScore,7:0.000}");
        if (mode != RetrievalMode.Lexical) List("dense (vector similarity)", trace.Dense, c => $"cos {c.DenseScore,6:0.000}");
        if (mode is RetrievalMode.Hybrid or RetrievalMode.HybridRerank)
            List($"fused ({trace.FusionMethod}, k={o.Retrieval.RrfK}, dense ×{o.Retrieval.DenseWeight}, lexical ×{o.Retrieval.LexicalWeight})", trace.Fused,
                c => $"fused {c.FusedScore,7:0.0000} [lex #{c.LexicalRank?.ToString() ?? "-"} dense #{c.DenseRank?.ToString() ?? "-"}]");
        List($"final order (reranker: {trace.Reranker})", trace.Ranked, c => $"score {c.Score,6:0.000} [fused {c.FusedScore:0.0000}]");
        Console.WriteLine();
        Console.WriteLine($"graded evidence: {graded.Count}/{Math.Min(o.Retrieval.TopK, trace.Ranked.Count)} of the top {o.Retrieval.TopK} at or above {o.Retrieval.MinEvidenceScore}");
        Console.WriteLine($"context: {assembled.Chunks.Count} chunk(s), {assembled.CharsUsed}/{assembled.CharBudget} chars, ~{assembled.EstimatedTokens} tokens (chars/4 estimate)");
        foreach (var dcs in assembled.Decisions) Console.WriteLine($"  {dcs.Outcome,-9} chunk {dcs.ChunkId}: {dcs.Reason}");
        if (rest.Contains("--show-context"))
        {
            Console.WriteLine();
            Console.WriteLine("final LLM context:");
            for (var i = 0; i < assembled.Chunks.Count; i++)
                Console.WriteLine($"[{i + 1}] ({assembled.Chunks[i].CitationLabel})\n{assembled.Chunks[i].Text}\n");
        }
        if (answer is not null)
        {
            Console.WriteLine();
            Console.WriteLine($"answer ({answer.Generator}, grounded {answer.GroundingValidated}, insufficient evidence {answer.InsufficientEvidence}, {answer.LlmCalls} LLM call(s)):");
            Console.WriteLine(answer.Text);
            foreach (var t in answer.Trace) Console.WriteLine("  · " + t);
        }
        Console.WriteLine();
        Console.WriteLine($"latency ms: lexical {trace.LexicalMs:0.0} · embed {trace.EmbedMs:0.0} · vector search {trace.VectorSearchMs:0.0} · fusion {trace.FusionMs:0.00} · rerank {trace.RerankMs:0.00} · context {ctxMs:0.00}{(answer is null ? "" : $" · answer {answerMs:0}")} · retrieval total {trace.TotalMs:0.0}");
        Console.WriteLine($"resources: cpu {(proc.TotalProcessorTime - cpu0).TotalMilliseconds:0} ms, working set {proc.WorkingSet64 / 1048576} MB (this process; Ollama/Qdrant run separately)");
        Console.WriteLine("nothing from this explanation is written to logs; the query is not stored.");
        return 0;
    }

    // ------------------------------------------------------------------ helpers

    private static string? Arg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static BenchmarkDataset LoadDataset(string path) =>
        BenchmarkDataset.Load(File.Exists(path) ? path : Path.Combine(BenchmarksDir(), path));

    /// <summary>Benchmarks ship next to the program (copied at build); a repository checkout is used when run from source.</summary>
    public static string BenchmarksDir()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "benchmarks", "retrieval");
        if (Directory.Exists(local)) return local;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "benchmarks", "retrieval"))) dir = dir.Parent;
        return dir is null ? local : Path.Combine(dir.FullName, "benchmarks", "retrieval");
    }

    private static string DefaultDataset() => Path.Combine(BenchmarksDir(), "fixture-v1.json");

    private static string FindDatasetById(string id) =>
        Directory.EnumerateFiles(BenchmarksDir(), "*.json").FirstOrDefault(f => { try { return BenchmarkDataset.Load(f).Id == id; } catch { return false; } })
        ?? throw new FileNotFoundException($"No benchmark with id '{id}' in {BenchmarksDir()} (pass --dataset).");

    private static string WriteReport(MindoraOptions o, string name, string markdown, string? copyTo)
    {
        var path = Path.Combine(EvalRoot(o), "reports", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, markdown, new UTF8Encoding(false));
        if (copyTo is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(copyTo))!);
            File.WriteAllText(copyTo, markdown, new UTF8Encoding(false));
            return copyTo;
        }
        return path;
    }
}
