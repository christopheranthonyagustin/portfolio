using Mindora.Core.Model;
using Mindora.Core.Obsidian;
using Mindora.Core.Text;

namespace Mindora.Tests.Unit;

public class FingerprintTests
{
    [Fact]
    public void Formatting_only_differences_share_a_fingerprint()
    {
        var a = "# Title\r\n\r\nThe **build** uses .NET 10.\r\n";
        var b = "#  Title\n\nThe build   uses .NET 10.\n\n";
        Assert.Equal(Fingerprints.ContentFingerprint(a), Fingerprints.ContentFingerprint(b));
    }

    [Fact]
    public void Meaningful_changes_change_the_fingerprint()
    {
        Assert.NotEqual(Fingerprints.ContentFingerprint("The build uses .NET 10."), Fingerprints.ContentFingerprint("The build uses .NET 8."));
        Assert.NotEqual(Fingerprints.ContentFingerprint("Deploy on Friday."), Fingerprints.ContentFingerprint("Do not deploy on Friday."));
    }

    [Fact]
    public void Sha256_is_stable_and_hex()
    {
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", Fingerprints.Sha256("abc"));
    }

    [Fact]
    public void Jaccard_of_near_duplicates_is_high_and_of_unrelated_text_low()
    {
        var a = "Mindora indexes the Obsidian vault and captures AI conversations into Markdown notes with provenance.";
        var b = "Mindora indexes the Obsidian vault and captures AI conversations into Markdown notes with full provenance.";
        var c = "Bananas are an excellent source of potassium and are grown in tropical climates around the world.";
        Assert.True(Fingerprints.Jaccard(Fingerprints.Shingles(a), Fingerprints.Shingles(b)) > 0.7);
        Assert.True(Fingerprints.Jaccard(Fingerprints.Shingles(a), Fingerprints.Shingles(c)) < 0.05);
    }

    [Fact]
    public void SimHash_is_close_for_similar_text()
    {
        var a = string.Join(' ', Enumerable.Range(0, 60).Select(i => "word" + i));
        var b = a + " extra";
        var c = string.Join(' ', Enumerable.Range(0, 60).Select(i => "other" + i));
        Assert.True(Fingerprints.HammingDistance(Fingerprints.SimHash(a), Fingerprints.SimHash(b)) < Fingerprints.HammingDistance(Fingerprints.SimHash(a), Fingerprints.SimHash(c)));
    }

    [Fact]
    public void Facts_and_negations_are_extracted()
    {
        var f = Fingerprints.Facts("Released v2.3 on 2026-11-10 with 45% faster builds.");
        Assert.Contains("2.3", f);
        Assert.Contains("2026-11-10", f);
        Assert.Contains("45%", f);
        Assert.Equal(1, Fingerprints.NegationCount("We do not use Kubernetes."));
    }

    [Fact]
    public void Cosine_of_identical_vectors_is_one()
    {
        float[] v = [0.1f, 0.2f, 0.3f];
        Assert.Equal(1.0, Fingerprints.Cosine(v, v), 5);
    }
}

public class ChunkerTests
{
    [Fact]
    public void Splits_by_heading_and_keeps_heading_path()
    {
        var md = "# Project\n\nIntro paragraph with enough words to stand on its own as a chunk of text for testing purposes here.\n\n## Setup\n\n" +
                 string.Join("\n\n", Enumerable.Range(0, 10).Select(i => $"Setup step {i} explains how to configure the system in considerable detail so the chunk grows.")) +
                 "\n\n## Usage\n\nRun the command `mindora scan` to ingest notes into the index and search them later on demand.";
        var chunks = new Chunker(400, 120).ChunkMarkdown(md);
        Assert.True(chunks.Count >= 3);
        Assert.Contains(chunks, c => c.Section == "Project > Setup");
        Assert.Contains(chunks, c => c.Section == "Project > Usage" || (c.Section ?? "").StartsWith("Project"));
        Assert.All(chunks, c => Assert.True(c.Text.Length <= 400 + 60));
        Assert.Equal(Enumerable.Range(0, chunks.Count), chunks.Select(c => c.Ordinal));
    }

    [Fact]
    public void Does_not_split_inside_code_fences_or_treat_code_comments_as_headings()
    {
        var md = "## Script\n\n```bash\n# not a heading\necho hello\n```\n\nAfter the code block there is a sentence that explains it.";
        var chunks = new Chunker(1800, 10).ChunkMarkdown(md);
        Assert.Single(chunks);
        Assert.Contains("# not a heading", chunks[0].Text);
        Assert.Equal("Script", chunks[0].Section);
    }

    [Fact]
    public void Very_long_paragraphs_are_hard_split_on_sentences()
    {
        var para = string.Join(" ", Enumerable.Range(0, 200).Select(i => $"Sentence number {i} is here."));
        var chunks = new Chunker(500, 50).ChunkMarkdown(para);
        Assert.True(chunks.Count > 5);
        Assert.All(chunks, c => Assert.True(c.Text.Length <= 500));
    }

    [Fact]
    public void Segments_keep_page_and_sheet_provenance()
    {
        var chunks = new Chunker(1800, 10).ChunkSegments([
            new ExtractedSegment("Page one text about budgets and plans for the quarter.", null, 1),
            new ExtractedSegment("| a | b |\n| --- | --- |\n| 1 | 2 |", "Sheet1", null, "Sheet1")
        ]);
        Assert.Contains(chunks, c => c.Page == 1);
        Assert.Contains(chunks, c => c.Sheet == "Sheet1");
    }

    [Fact]
    public void Overlap_is_added_only_when_configured()
    {
        var text = string.Join("\n\n", Enumerable.Range(0, 20).Select(i => $"Paragraph {i} has some words about topic {i} and more words."));
        var none = new Chunker(300, 50, 0).ChunkMarkdown(text);
        var with = new Chunker(300, 50, 60).ChunkMarkdown(text);
        Assert.DoesNotContain(none, c => c.Text.StartsWith("…"));
        Assert.Contains(with.Skip(1), c => c.Text.StartsWith("…"));
    }
}

public class ObsidianParserTests
{
    private const string Note = """
        ---
        title: Jarvis Home
        tags: [home, automation]
        aliases:
          - JARVIS
        status: active
        ---
        # Jarvis Home

        Links to [[Mindora]] and [[Projects/Infra/Network|the network]] and ![[diagram.png]].
        Heading link [[Track#Roadmap]]. A #inline-tag and a web [link](https://example.com).

        ```
        [[not-a-link]] #not-a-tag
        ```
        """;

    [Fact]
    public void Parses_frontmatter_tags_aliases_links_embeds_and_headings()
    {
        var n = ObsidianParser.Parse(Note, "Jarvis Home");
        Assert.Equal("Jarvis Home", n.Title);
        Assert.Equal("active", n.Frontmatter["status"]);
        Assert.Contains("home", n.Tags);
        Assert.Contains("automation", n.Tags);
        Assert.Contains("inline-tag", n.Tags);
        Assert.DoesNotContain("not-a-tag", n.Tags);
        Assert.Contains("JARVIS", n.Aliases);
        Assert.Contains(n.Links, l => l.Target == "Mindora" && !l.IsEmbed);
        Assert.Contains(n.Links, l => l.Target == "Projects/Infra/Network" && l.Alias == "the network");
        Assert.Contains(n.Links, l => l.Target == "diagram.png" && l.IsEmbed);
        Assert.Contains(n.Links, l => l.Target == "Track" && l.Heading == "Roadmap");
        Assert.DoesNotContain(n.Links, l => l.Target == "not-a-link");
        Assert.Contains("https://example.com", n.MarkdownLinks);
        Assert.Single(n.Headings);
    }

    [Fact]
    public void Raw_text_is_preserved_exactly()
    {
        var n = ObsidianParser.Parse(Note);
        Assert.Equal(Note, n.RawText);
        Assert.Equal(Note, n.FrontmatterBlock + n.Body);
    }

    [Fact]
    public void Invalid_yaml_is_kept_verbatim_and_flagged()
    {
        var text = "---\ntitle: [unclosed\n---\nBody";
        var n = ObsidianParser.Parse(text);
        Assert.False(n.FrontmatterValid);
        Assert.Equal(text, n.FrontmatterBlock + n.Body);
    }

    [Fact]
    public void Note_without_frontmatter_uses_h1_or_file_name()
    {
        Assert.Equal("Heading", ObsidianParser.Parse("# Heading\ntext").Title);
        Assert.Equal("file", ObsidianParser.Parse("plain text", "file").Title);
    }
}
