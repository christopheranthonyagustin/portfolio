using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace Mindora.Core.Obsidian;

public sealed record WikiLink(string Target, string? Heading, string? Alias, bool IsEmbed, string Raw);

public sealed record Heading(int Level, string Text, int Line);

/// <summary>Parsed Obsidian note. The original text is kept verbatim so it can be written back unchanged.</summary>
public sealed class ObsidianNote
{
    public required string RawText { get; init; }
    /// <summary>Exact frontmatter block including the --- fences and trailing newline, or empty.</summary>
    public string FrontmatterBlock { get; init; } = "";
    public string Body { get; init; } = "";
    public Dictionary<string, object?> Frontmatter { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public bool FrontmatterValid { get; init; } = true;
    public List<string> Tags { get; init; } = [];
    public List<string> Aliases { get; init; } = [];
    public List<WikiLink> Links { get; init; } = [];
    public List<string> MarkdownLinks { get; init; } = [];
    public List<Heading> Headings { get; init; } = [];
    public string? Title { get; init; }
    public string? MindoraId => Frontmatter.TryGetValue("mindora_id", out var v) ? v?.ToString() : null;
}

public static partial class ObsidianParser
{
    public static ObsidianNote Parse(string text, string? fileNameWithoutExtension = null)
    {
        var raw = text;
        var fmBlock = "";
        var body = text;
        var fm = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var fmValid = true;

        var m = FrontmatterRegex().Match(text);
        if (m.Success)
        {
            fmBlock = m.Value;
            body = text[m.Length..];
            try
            {
                var yaml = new YamlStream();
                yaml.Load(new StringReader(m.Groups["yaml"].Value));
                if (yaml.Documents.Count > 0 && yaml.Documents[0].RootNode is YamlMappingNode map)
                    foreach (var (k, v) in map.Children)
                        fm[((YamlScalarNode)k).Value ?? ""] = Convert(v);
            }
            catch (Exception)
            {
                fmValid = false; // keep the block verbatim, never rewrite invalid YAML
            }
        }

        var tags = new List<string>();
        tags.AddRange(ListValues(fm, "tags").Concat(ListValues(fm, "tag")).Select(t => t.TrimStart('#')));
        var bodyNoCode = StripCode(body);
        foreach (Match t in InlineTag().Matches(bodyNoCode))
            tags.Add(t.Groups["tag"].Value);

        var aliases = ListValues(fm, "aliases").Concat(ListValues(fm, "alias")).ToList();

        var links = new List<WikiLink>();
        foreach (Match l in WikiLinkRegex().Matches(bodyNoCode))
        {
            var target = l.Groups["target"].Value.Trim();
            string? heading = null;
            var hashIdx = target.IndexOf('#');
            if (hashIdx >= 0)
            {
                heading = target[(hashIdx + 1)..];
                target = target[..hashIdx];
            }
            links.Add(new WikiLink(target, heading, l.Groups["alias"].Success ? l.Groups["alias"].Value : null,
                l.Groups["embed"].Value == "!", l.Value));
        }

        var mdLinks = MdLinkRegex().Matches(bodyNoCode).Select(x => x.Groups["url"].Value).ToList();

        var headings = new List<Heading>();
        var lines = body.Split('\n');
        var inFence = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.TrimStart().StartsWith("```") || line.TrimStart().StartsWith("~~~")) inFence = !inFence;
            if (inFence) continue;
            var h = HeadingRegex().Match(line);
            if (h.Success) headings.Add(new Heading(h.Groups["hashes"].Value.Length, h.Groups["text"].Value.Trim(), i));
        }

        var title = fm.TryGetValue("title", out var tv) && tv is string ts && ts.Length > 0
            ? ts
            : headings.FirstOrDefault(h => h.Level == 1)?.Text ?? fileNameWithoutExtension;

        return new ObsidianNote
        {
            RawText = raw,
            FrontmatterBlock = fmBlock,
            Body = body,
            Frontmatter = fm,
            FrontmatterValid = fmValid,
            Tags = tags.Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Aliases = aliases.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Links = links,
            MarkdownLinks = mdLinks,
            Headings = headings,
            Title = title
        };
    }

    /// <summary>Removes fenced and inline code so tags/links inside code are not treated as real.</summary>
    public static string StripCode(string body)
    {
        var s = FencedCode().Replace(body, m => new string('\n', m.Value.Count(c => c == '\n')));
        return InlineCode().Replace(s, "");
    }

    private static object? Convert(YamlNode node) => node switch
    {
        YamlScalarNode s => s.Value,
        YamlSequenceNode seq => seq.Children.Select(Convert).ToList(),
        YamlMappingNode map => map.Children.ToDictionary(kv => ((YamlScalarNode)kv.Key).Value ?? "", kv => Convert(kv.Value)),
        _ => null
    };

    private static IEnumerable<string> ListValues(Dictionary<string, object?> fm, string key)
    {
        if (!fm.TryGetValue(key, out var v) || v is null) return [];
        return v switch
        {
            string s => s.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            IEnumerable<object?> list => list.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0),
            _ => []
        };
    }

    [GeneratedRegex(@"\A(?:﻿)?---[ \t]*\r?\n(?<yaml>[\s\S]*?)\r?\n---[ \t]*(?:\r?\n|\z)")]
    private static partial Regex FrontmatterRegex();

    [GeneratedRegex(@"(?<embed>!?)\[\[(?<target>[^\]|\r\n]+)(?:\|(?<alias>[^\]\r\n]+))?\]\]")]
    private static partial Regex WikiLinkRegex();

    [GeneratedRegex(@"(?<!\!)\[[^\]\r\n]*\]\((?<url>[^)\s]+)(?:\s+""[^""]*"")?\)")]
    private static partial Regex MdLinkRegex();

    [GeneratedRegex(@"(?:^|(?<=\s))#(?<tag>[\p{L}_][\p{L}\p{N}_/\-]*)", RegexOptions.Multiline)]
    private static partial Regex InlineTag();

    [GeneratedRegex(@"^(?<hashes>#{1,6})\s+(?<text>.+?)\s*#*\s*$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^(```|~~~)[\s\S]*?^\1[^\n]*$", RegexOptions.Multiline)]
    private static partial Regex FencedCode();

    [GeneratedRegex(@"`[^`\r\n]+`")]
    private static partial Regex InlineCode();
}
