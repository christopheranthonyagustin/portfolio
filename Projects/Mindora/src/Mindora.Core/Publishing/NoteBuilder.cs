using System.Text;
using Mindora.Core.Model;

namespace Mindora.Core.Publishing;

/// <summary>Builds Obsidian-compatible Markdown with YAML frontmatter. Values are quoted safely.</summary>
public sealed class NoteBuilder
{
    private readonly List<(string Key, object Value)> _fm = [];
    private readonly StringBuilder _body = new();

    public NoteBuilder Front(string key, object? value)
    {
        if (value is null) return this;
        if (value is string s && s.Length == 0) return this;
        _fm.Add((key, value));
        return this;
    }

    public NoteBuilder H1(string text) { _body.Append("# ").Append(OneLine(text)).Append("\n\n"); return this; }
    public NoteBuilder H2(string text) { _body.Append("## ").Append(OneLine(text)).Append("\n\n"); return this; }
    public NoteBuilder H3(string text) { _body.Append("### ").Append(OneLine(text)).Append("\n\n"); return this; }
    public NoteBuilder Para(string text) { if (!string.IsNullOrWhiteSpace(text)) _body.Append(text.Trim()).Append("\n\n"); return this; }
    public NoteBuilder Callout(string type, string title, string text)
    {
        _body.Append("> [!").Append(type).Append("] ").Append(OneLine(title)).Append('\n');
        foreach (var line in text.Trim().Split('\n')) _body.Append("> ").Append(line.TrimEnd('\r')).Append('\n');
        _body.Append('\n');
        return this;
    }
    public NoteBuilder Bullets(IEnumerable<string> items)
    {
        var any = false;
        foreach (var i in items.Where(i => !string.IsNullOrWhiteSpace(i))) { _body.Append("- ").Append(i.Trim()).Append('\n'); any = true; }
        if (any) _body.Append('\n');
        return this;
    }
    public NoteBuilder Raw(string md) { _body.Append(md.TrimEnd()).Append("\n\n"); return this; }

    public string Build()
    {
        var sb = new StringBuilder("---\n");
        foreach (var (k, v) in _fm)
        {
            switch (v)
            {
                case IEnumerable<string> list:
                    var items = list.ToList();
                    if (items.Count == 0) { sb.Append(k).Append(": []\n"); break; }
                    sb.Append(k).Append(":\n");
                    foreach (var i in items) sb.Append("  - ").Append(Yaml(i)).Append('\n');
                    break;
                case bool b: sb.Append(k).Append(": ").Append(b ? "true" : "false").Append('\n'); break;
                case int or long or double: sb.Append(k).Append(": ").Append(v).Append('\n'); break;
                default: sb.Append(k).Append(": ").Append(Yaml(v.ToString() ?? "")).Append('\n'); break;
            }
        }
        sb.Append("---\n\n").Append(_body.ToString().TrimEnd()).Append('\n');
        return sb.ToString();
    }

    public static string Yaml(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ").Replace("\r", "") + "\"";
    private static string OneLine(string s) => s.Replace('\n', ' ').Replace('\r', ' ').Trim();

    public static string StatusLabel(EvidenceStatus s) => s switch
    {
        EvidenceStatus.AiGeneratedSuggestion => "AI-generated suggestion",
        _ => s.ToString()
    };

    /// <summary>Wikilink-safe file name (Obsidian forbids []#^|\/:*?"&lt;&gt;).</summary>
    public static string SafeFileName(string title, int max = 90)
    {
        var bad = "[]#^|\\/:*?\"<>".ToCharArray();
        var s = new string(title.Select(c => bad.Contains(c) || char.IsControl(c) ? ' ' : c).ToArray());
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim().TrimEnd('.');
        if (s.Length > max) s = s[..max].Trim();
        return s.Length == 0 ? "Untitled" : s;
    }
}
