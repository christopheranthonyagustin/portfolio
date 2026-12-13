using Mindora.Core.Evaluation;
using Mindora.Core.Model;
using Mindora.Core.Retrieval;
using Mindora.Core.Text;
using Xunit;

namespace Mindora.Tests.Unit;

/// <summary>Retrieval quality framework: metric math, judgments, dataset guard, chunking strategies, context assembly, fusion options.</summary>
public class RetrievalQualityTests
{
    private static JudgedRanking Ranking(int[] grades, params int[][] matches) =>
        new(matches.Select(m => (IReadOnlyList<int>)m).ToList(), grades);

    [Fact]
    public void Metrics_match_hand_computed_values()
    {
        // Ranks: 1 miss, 2 satisfies judgment 0 (grade 3), 3 miss, 4 satisfies judgment 1 (grade 2).
        var r = Ranking([3, 2], [], [0], [], [1]);
        var m = RankingMetrics.Compute(r);
        Assert.Equal(1.0, m.Recall5, 6);
        Assert.Equal(1.0, m.Recall10, 6);
        Assert.Equal(0.4, m.Precision5, 6);
        Assert.Equal(0.2, m.Precision10, 6);
        Assert.Equal(1.0, m.HitRate5, 6);
        Assert.Equal(0.5, m.Mrr10, 6);
        Assert.Equal((1.0 / 2 + 2.0 / 4) / 2, m.AveragePrecision, 6);
        var dcg = 7 / Math.Log2(3) + 3 / Math.Log2(5);
        var ideal = 7 / Math.Log2(2) + 3 / Math.Log2(3);
        Assert.Equal(dcg / ideal, m.Ndcg10, 6);
    }

    [Fact]
    public void Metrics_credit_each_judgment_once_and_handle_empty_rankings()
    {
        // The same judgment satisfied by two chunks counts once for recall/NDCG but both chunks are relevant for precision.
        var r = Ranking([3, 3], [0], [0]);
        Assert.Equal(0.5, RankingMetrics.RecallAt(r, 5), 6);
        Assert.Equal(0.4, RankingMetrics.PrecisionAt(r, 5), 6);
        Assert.Equal(1.0 / (1 + 1 / Math.Log2(3)), RankingMetrics.NdcgAt(r, 10), 6);

        var empty = Ranking([2]);
        var m = RankingMetrics.Compute(empty);
        Assert.All(m.Values, v => Assert.Equal(0, v));
        Assert.Equal(0, RankingMetrics.RecallAt(Ranking([], [0]), 5));
    }

    [Fact]
    public void Metric_summary_reports_mean_and_confidence_interval()
    {
        var s = MetricSummary.Of("all", [RankingMetrics.Compute(Ranking([3], [0])), RankingMetrics.Compute(Ranking([3], [], [0]))]);
        Assert.Equal(2, s.Queries);
        Assert.Equal(0.75, s.Mean["MRR@10"], 6);
        Assert.True(s.Ci95["MRR@10"] > 0);
    }

    [Fact]
    public void Judgment_matches_on_source_section_and_normalized_phrase()
    {
        var j = new Judgment { Source = @"Notes\Homelab\Backup Strategy.md", Section = "Schedule", Contains = "nightly at 02:00", Grade = 3 };
        Assert.Equal("file:notes/homelab/backup strategy.md", j.SourceIdentity);
        Assert.True(j.Required);
        Assert.True(j.IsSatisfiedBy("file:notes/homelab/backup strategy.md", "Backup Strategy > Schedule", "Backups run NIGHTLY at 02:00 from the NAS."));
        Assert.False(j.IsSatisfiedBy("file:notes/other.md", "Backup Strategy > Schedule", "Backups run nightly at 02:00."));
        Assert.False(j.IsSatisfiedBy("file:notes/homelab/backup strategy.md", "Backup Strategy > Retention", "Backups run nightly at 02:00."));
        Assert.False(j.IsSatisfiedBy("file:notes/homelab/backup strategy.md", "Backup Strategy > Schedule", "Backups run weekly."));
        Assert.Equal("conv:abc", new Judgment { Source = "conv:abc" }.SourceIdentity);
    }

    [Fact]
    public void Judgment_section_is_found_in_a_merged_chunk_heading()
    {
        // Small sections merged under their common parent keep their own headings in the text.
        var j = new Judgment { Source = "a.md", Section = "Schedule", Contains = "02:00" };
        Assert.True(j.IsSatisfiedBy("file:a.md", "Backup Strategy", "Intro.\n\n**Schedule**\nRuns at 02:00."));
        Assert.True(j.IsSatisfiedBy("file:a.md", null, "## Schedule\nRuns at 02:00."));
        Assert.False(j.IsSatisfiedBy("file:a.md", "Backup Strategy", "The schedule is at 02:00 (not a heading)."));
    }

    [Fact]
    public void Dataset_validation_requires_changelog_justification_and_consistent_queries()
    {
        var d = new BenchmarkDataset
        {
            Id = "t", Version = "1.0.0", Corpus = "vault",
            Changelog = [new ChangelogEntry { Version = "0.9.0", Justification = "" }],
            Queries =
            [
                new BenchmarkQuery { Id = "a", Query = "x", Type = QueryTypes.Negative, Relevant = [new Judgment { Source = "a.md" }] },
                new BenchmarkQuery { Id = "a", Query = "y", Type = QueryTypes.Semantic },
            ]
        };
        var problems = d.Validate();
        Assert.Contains(problems, p => p.Contains("no entry for version 1.0.0"));
        Assert.Contains(problems, p => p.Contains("no justification"));
        Assert.Contains(problems, p => p.Contains("duplicate query id"));
        Assert.Contains(problems, p => p.Contains("must not have judgments"));
        Assert.Contains(problems, p => p.Contains("no relevance judgments"));
    }

    [Fact]
    public void Guard_refuses_changed_expectations_under_the_same_version()
    {
        var dir = Directory.CreateTempSubdirectory("mindora-bench-").FullName;
        try
        {
            var path = Path.Combine(dir, "b.json");
            File.WriteAllText(path, """
                { "id": "t", "version": "1.0.0", "corpus": "vault",
                  "changelog": [ { "version": "1.0.0", "date": "2026-12-06", "justification": "initial" } ],
                  "queries": [ { "id": "q1", "query": "backup time", "type": "keyword", "relevant": [ { "source": "a.md", "contains": "02:00", "grade": 3 } ] } ] }
                """);
            var first = BenchmarkDataset.Load(path);
            Assert.Null(BenchmarkGuard.CheckUnchanged(first, []));
            Assert.Null(BenchmarkGuard.CheckUnchanged(first, [first.ContentHash]));

            File.WriteAllText(path, File.ReadAllText(path).Replace("02:00", "03:00"));
            var edited = BenchmarkDataset.Load(path);
            Assert.NotEqual(first.ContentHash, edited.ContentHash);
            Assert.Contains("changed after it was used", BenchmarkGuard.CheckUnchanged(edited, [first.ContentHash]));
        }
        finally { Directory.Delete(dir, true); }
    }

    private const string SampleNote = """
        # Home Lab

        ## Network

        The network is split into VLANs. VLAN 10 is trusted, VLAN 30 isolates IoT devices and VLAN 40 is for guests.

        ## Backups

        Backups run nightly at 02:00 with restic. Snapshots are pruned every Sunday.

        ```bash
        restic forget --keep-daily 30
        ```

        ## Ports

        | Service | Port |
        |---|---|
        | Grafana | 3000 |
        | Prometheus | 9090 |
        | Loki | 3100 |
        """;

    [Theory]
    [InlineData("fixed")]
    [InlineData("recursive")]
    [InlineData("structure")]
    [InlineData("markdown-section")]
    [InlineData("paragraph")]
    [InlineData("conversation")]
    [InlineData("table-aware")]
    [InlineData("parent-child")]
    public void Every_strategy_keeps_all_content_within_the_size_limit(string strategy)
    {
        var cfg = new ChunkingConfig(strategy, 200, 50, 0);
        var s = ChunkingStrategies.Create(cfg);
        Assert.Equal(strategy, s.Name);
        var chunks = s.ChunkMarkdown(SampleNote);
        Assert.NotEmpty(chunks);
        var all = Fingerprints.Normalize(string.Join(" ", chunks.Select(c => c.Text)));
        foreach (var fact in new[] { "VLAN 30 isolates IoT devices", "nightly at 02:00", "restic forget", "Prometheus", "9090" })
            Assert.Contains(Fingerprints.Normalize(fact), all);
        Assert.All(chunks, c => Assert.True(c.Text.Length <= cfg.MaxChars + 40, $"{strategy}: chunk of {c.Text.Length} chars"));
        Assert.Equal(Enumerable.Range(0, chunks.Count), chunks.Select(c => c.Ordinal));
        if (strategy != "fixed") Assert.All(chunks, c => Assert.False(string.IsNullOrEmpty(c.Section), $"{strategy}: chunk without section"));
    }

    [Fact]
    public void All_strategies_are_listed_and_invalid_configs_are_refused()
    {
        Assert.Equal(8, ChunkingStrategies.All.Count());
        Assert.Throws<ArgumentException>(() => ChunkingStrategies.Create(new ChunkingConfig("unknown")));
        Assert.Throws<ArgumentException>(() => ChunkingStrategies.Create(new ChunkingConfig("structure", 50)));
        Assert.Throws<ArgumentException>(() => ChunkingStrategies.Create(new ChunkingConfig("structure", 1000, 200, 600)));
    }

    [Fact]
    public void Structure_chunker_keeps_the_first_heading_of_merged_small_sections()
    {
        var chunks = ChunkingStrategies.Create(new ChunkingConfig()).ChunkMarkdown("# Doc\n\n## Alpha\n\nshort alpha text\n\n## Beta\n\nshort beta text\n");
        var c = Assert.Single(chunks);
        Assert.Equal("Doc", c.Section);
        Assert.Contains("**Alpha**", c.Text);
        Assert.Contains("**Beta**", c.Text);
        Assert.True(c.Text.IndexOf("**Alpha**", StringComparison.Ordinal) < c.Text.IndexOf("short alpha", StringComparison.Ordinal));
    }

    [Fact]
    public void Table_aware_strategy_repeats_the_header_in_every_row_group()
    {
        var rows = string.Join("\n", Enumerable.Range(1, 60).Select(i => $"| service-{i:00} | {8000 + i} | host-{i % 5} |"));
        var md = "# Ports\n\n| Service | Port | Host |\n|---|---|---|\n" + rows + "\n";
        var chunks = ChunkingStrategies.Create(new ChunkingConfig("table-aware", 600, 100, 0)).ChunkMarkdown(md);
        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c => Assert.Contains("| Service | Port | Host |", c.Text));
        var joined = string.Join("\n", chunks.Select(c => c.Text));
        Assert.All(Enumerable.Range(1, 60), i => Assert.Contains($"service-{i:00}", joined));
    }

    [Fact]
    public void Conversation_strategy_keeps_an_exchange_together()
    {
        var conv = "# Chat\n\n**User** · turn 1\n\nHow do I restart the NAS?\n\n**Assistant** · turn 2\n\nUse the power menu and choose restart.\n\n"
                 + "**User** · turn 3\n\nAnd the router?\n\n**Assistant** · turn 4\n\nHold the reset button for ten seconds.\n";
        var chunks = ChunkingStrategies.Create(new ChunkingConfig("conversation", 120, 20, 0)).ChunkMarkdown(conv);
        Assert.Contains(chunks, c => c.Text.Contains("restart the NAS") && c.Text.Contains("power menu"));
        Assert.Contains(chunks, c => c.Text.Contains("the router") && c.Text.Contains("reset button"));
    }

    private static RetrievedChunk Chunk(long id, long source, string text, string? section = "S", double score = 1) =>
        new() { ChunkId = id, SourceId = source, Text = text, SourceUri = $"file:s{source}.md", Title = $"S{source}", Section = section, Score = score };

    [Fact]
    public void Context_assembly_respects_the_budget_and_reports_decisions()
    {
        var ev = new[] { Chunk(1, 1, new string('a', 400)), Chunk(2, 2, new string('b', 400)), Chunk(3, 3, new string('c', 400)) };
        var ctx = ContextAssembler.Assemble(ev, new ContextOptions(CharBudget: 900));
        Assert.Equal([1L, 2L], ctx.Chunks.Select(c => c.ChunkId));
        Assert.Equal(800, ctx.CharsUsed);
        Assert.Equal(200, ctx.EstimatedTokens);
        Assert.Contains(ctx.Decisions, d => d.ChunkId == 3 && d.Outcome == "omitted");
        // The first chunk is always kept, even when it alone exceeds the budget.
        Assert.Single(ContextAssembler.Assemble([Chunk(9, 9, new string('z', 2000))], new ContextOptions(CharBudget: 100)).Chunks);
    }

    [Fact]
    public void Context_dedup_drops_redundant_chunks_but_keeps_conflicting_sources()
    {
        const string text = "Backups run nightly at 02:00 from the Synology NAS using restic and are copied offsite to a bucket every morning.";
        var dup = ContextAssembler.Assemble([Chunk(1, 1, text), Chunk(2, 1, text + " ")], new ContextOptions(DedupThreshold: 0.6));
        Assert.Single(dup.Chunks);
        Assert.Contains(dup.Decisions, d => d.ChunkId == 2 && d.Outcome == "dropped");

        var conflict = ContextAssembler.Assemble([Chunk(1, 1, text), Chunk(2, 2, text.Replace("02:00", "23:00"))], new ContextOptions(DedupThreshold: 0.5));
        Assert.Equal(2, conflict.Chunks.Count);

        var off = ContextAssembler.Assemble([Chunk(1, 1, text), Chunk(2, 1, text + " ")], new ContextOptions());
        Assert.Equal(2, off.Chunks.Count);
    }

    [Fact]
    public void Context_parent_expansion_replaces_a_chunk_by_its_section_once()
    {
        var parent = Chunk(100, 1, "Intro sentence. Child one text. Child two text.", "Sec");
        var ev = new[] { Chunk(1, 1, "Child one text.", "Sec"), Chunk(2, 1, "Child two text.", "Sec") };
        var ctx = ContextAssembler.Assemble(ev, new ContextOptions(ParentExpansion: true), _ => parent);
        var c = Assert.Single(ctx.Chunks);
        Assert.Equal(parent.Text, c.Text);
        Assert.Contains(ctx.Decisions, d => d.ChunkId == 1 && d.Outcome == "expanded");
        Assert.Contains(ctx.Decisions, d => d.ChunkId == 2 && d.Outcome == "dropped");
    }

    [Fact]
    public void Rrf_is_weighted_and_deterministic_on_ties()
    {
        var dense = new List<RetrievedChunk> { Chunk(1, 1, "a"), Chunk(2, 2, "b") };
        var lexical = new List<RetrievedChunk> { Chunk(2, 2, "b"), Chunk(1, 1, "a") };
        var tie = Fusion.ReciprocalRank([dense, lexical], 60);
        Assert.Equal([1L, 2L], tie.Select(c => c.ChunkId));
        Assert.All(tie, c => Assert.NotNull(c.FusedScore));

        var lexicalHeavy = Fusion.ReciprocalRank([dense, lexical], 60, [1.0, 2.0]);
        Assert.Equal(2, lexicalHeavy[0].ChunkId);
    }

    [Fact]
    public void Linear_fusion_and_rerank_options_behave_as_documented()
    {
        var dense = new List<RetrievedChunk> { Chunk(1, 1, "a", score: 0.9), Chunk(2, 2, "b", score: 0.8), Chunk(4, 4, "d", score: 0.1) };
        var lexical = new List<RetrievedChunk> { Chunk(2, 2, "b", score: 12), Chunk(3, 3, "c", score: 3) };
        var linear = Fusion.LinearCombination(dense, lexical, 1, 1);
        Assert.Equal(4, linear.Count);
        Assert.Equal(2, linear[0].ChunkId); // high in both lists: 0.875 + 1
        Assert.Equal(1.875, linear[0].Score, 6);
        Assert.Equal(new long[] { 2, 1, 3, 4 }, linear.Select(c => c.ChunkId)); // chunks 3 and 4 both score 0; ties by id

        var none = Fusion.Rerank("q", linear, Fusion.NoReranker);
        Assert.Equal(linear.Select(c => c.ChunkId), none.Select(c => c.ChunkId));
        Assert.Equal(1.0, none[0].Score, 6);
        Assert.All(none, c => Assert.InRange(c.Score, 0, 1));

        var many = Enumerable.Range(1, 10).Select(i => Chunk(i, i, $"chunk {i}", score: 1.0 / i)).ToList();
        var shallow = Fusion.Rerank("chunk 10", many, Fusion.HeuristicReranker, depth: 3);
        Assert.Equal(new long[] { 4, 5, 6, 7, 8, 9, 10 }, shallow.Skip(3).Select(c => c.ChunkId));
    }

    [Fact]
    public void Vector_integrity_and_pair_evaluation_detect_problems()
    {
        var v = VectorIntegrity.Check([[1f, 0f], [0f, 1f], [float.NaN, 0f], [0f, 0f, 0f], [1f, 0f]]);
        Assert.Equal(5, v.Vectors);
        Assert.Equal(2, v.Dimensions.Count);
        Assert.Equal(1, v.NonFinite);
        Assert.Equal(1, v.Zero);
        Assert.Equal(1, v.DuplicateVectors);

        var pos = new SimilarityPair { A = "a", B = "b", Label = "positive" };
        var neg = new SimilarityPair { A = "a", B = "c", Label = "negative" };
        var good = PairEvaluation.Of("m", "all", [new PairScore(pos, 0.9), new PairScore(neg, 0.2)]);
        Assert.Equal(1.0, good.Auc, 6);
        Assert.True(good.Margin > 0.5);
        var bad = PairEvaluation.Of("m", "all", [new PairScore(pos, 0.2), new PairScore(neg, 0.9)]);
        Assert.Equal(0.0, bad.Auc, 6);
        Assert.NotEmpty(bad.Misordered);
    }
}
