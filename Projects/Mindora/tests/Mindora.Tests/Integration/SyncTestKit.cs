using Mindora.Core.Model;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Ingestion;
using Mindora.Infrastructure.Sync;

namespace Mindora.Tests.Integration;

/// <summary>Helpers for the synchronization acceptance tests: distinct realistic note text, PDFs, and index consistency checks.</summary>
public static class SyncTestKit
{
    private static readonly string[] Words =
    [
        "registry", "lease", "worker", "vault", "backlink", "evidence", "planner", "snapshot", "queue", "retention", "cluster", "schema",
        "pipeline", "budget", "invoice", "harbor", "orchard", "lantern", "meadow", "granite", "compass", "ledger", "beacon", "atlas",
        "quarry", "tundra", "falcon", "willow", "summit", "canyon", "glacier", "prairie", "mosaic", "violet", "copper", "saffron",
        "anchor", "bridge", "timber", "ember", "harvest", "voyage", "signal", "fabric", "marble", "pepper", "river", "cobalt"
    ];

    /// <summary>A realistic note: one H1 and several ~1200-character sections whose text is unique to the topic.</summary>
    public static string Note(string topic, int sections = 3, string? marker = null, string frontmatter = "")
    {
        var parts = new List<string>();
        if (frontmatter.Length > 0) parts.Add("---\n" + frontmatter.TrimEnd() + "\n---");
        parts.Add($"# {topic}");
        for (var i = 1; i <= sections; i++) parts.Add($"## {topic} section {i}\n\n{Prose(topic + "|" + i, 170)}{(marker is not null && i == 1 ? " " + marker + "." : "")}");
        return string.Join("\n\n", parts) + "\n";
    }

    public static string Prose(string seed, int words)
    {
        var rnd = new Random(seed.Aggregate(17, (h, c) => unchecked(h * 31 + c)));
        var sentences = new List<string>();
        var w = 0;
        while (w < words)
        {
            var len = rnd.Next(9, 16);
            var s = string.Join(" ", Enumerable.Range(0, len).Select(_ => Words[rnd.Next(Words.Length)]));
            sentences.Add(char.ToUpperInvariant(s[0]) + s[1..] + " " + seed.Split('|')[0].ToLowerInvariant().Replace(' ', '-') + " note.");
            w += len + 2;
        }
        return string.Join(" ", sentences);
    }

    /// <summary>A text PDF with several pages of sentences (PdfPig writer), saved at the given path.</summary>
    public static string Pdf(string fullPath, string topic, int pages = 2, string? marker = null)
    {
        var tmp = Directory.CreateTempSubdirectory("mindora-pdf-").FullName;
        var pageTexts = Enumerable.Range(1, pages).Select(p =>
            string.Join("\n", Enumerable.Range(1, 6).Select(l => Prose($"{topic}|{p}|{l}", 14))) + (marker is not null && p == 1 ? "\n" + marker + " appears in this document." : "")).ToArray();
        var made = DocFixtures.Pdf(tmp, pageTexts);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.Move(made, fullPath, overwrite: true);
        Directory.Delete(tmp, true);
        return fullPath;
    }

    public static SourceRow Source(TestEnv env, string fullPath) =>
        env.Get<Store>().GetSourceByIdentity(env.Get<IngestionPipeline>().IdentityFor(fullPath)) ?? throw new Xunit.Sdk.XunitException("No source for " + fullPath);

    public static List<long> ChunkIds(TestEnv env, long sourceId) => env.Get<Store>().ChunksForSource(sourceId).Select(c => c.Id).ToList();

    /// <summary>Asserts SQLite chunks, the FTS index and the vector store hold exactly the same live content.</summary>
    public static void AssertIndexesConsistent(TestEnv env)
    {
        var store = env.Get<Store>();
        var chunkIds = store.Rows("SELECT id FROM chunks", r => r.GetInt64(0)).ToHashSet();
        var ftsIds = store.Rows("SELECT rowid FROM chunks_fts", r => r.GetInt64(0)).ToHashSet();
        Assert.Equal(chunkIds.OrderBy(x => x), ftsIds.OrderBy(x => x));
        var noVector = chunkIds.Except(env.Vectors.PointIds).ToList();
        var strayVector = env.Vectors.PointIds.Except(chunkIds).ToList();
        Assert.True(noVector.Count == 0 && strayVector.Count == 0, "chunks without vector: " + string.Join(", ", noVector.Select(id => store.Rows("SELECT s.identity || ' ' || s.status || ' sync=' || COALESCE((SELECT model FROM vector_sync v WHERE v.chunk_id=c.id), 'none') FROM chunks c JOIN sources s ON s.id=c.source_id WHERE c.id=$i", r => r.GetString(0), ("$i", id)).FirstOrDefault())) + " | vectors without chunk: " + string.Join(", ", strayVector));
        Assert.Equal(0, store.Count("SELECT COUNT(*) FROM vector_tombstones"));
        Assert.Equal(0, store.Count("SELECT COUNT(*) FROM chunks c JOIN sources s ON s.id=c.source_id WHERE s.status IN ('Missing','Deleted') OR s.linked_to_source_id IS NOT NULL"));
        var report = env.Get<SyncReport>().Build();
        foreach (var name in new[] { "Orphaned index entries", "Lexical index out of step", "Chunks without current embedding", "Stale vectors awaiting removal",
                     "Changed on disk, not yet synchronized", "New on disk, not yet registered", "Removed on disk, not yet marked missing" })
            Assert.True(report.Sections.Single(s => s.Name == name).Count == 0, $"{name}: {string.Join("; ", report.Sections.Single(s => s.Name == name).Examples)}");
    }

    public static bool Searchable(TestEnv env, string word) => env.Get<Store>().LexicalSearch(word, 5).Count > 0;
}
