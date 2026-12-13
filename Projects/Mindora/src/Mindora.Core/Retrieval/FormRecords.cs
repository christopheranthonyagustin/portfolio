using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Mindora.Core.Model;

namespace Mindora.Core.Retrieval;

/// <summary>One answered field of a filled-in form, with the evidence number ([n]) it was read from.</summary>
public sealed record FormField(string Label, string Value, int N);

/// <summary>A group of fields that describe one thing on a form: one employer, one referee, one address.</summary>
public sealed class FormRecord
{
    public string Section { get; init; } = "";
    public string Document { get; init; } = "";
    public long SourceId { get; init; }
    public List<FormField> Fields { get; } = [];

    public FormField? Field(string key) => Fields.FirstOrDefault(f => FormRecords.Key(f.Label) == key && f.Value.Length > 0);
    public bool Has(string key) => Fields.Any(f => FormRecords.Key(f.Label) == key);

    /// <summary>What the record is about: the employer, school, person or street it starts with.</summary>
    public string Name => (Field("name of company") ?? Field("name of institution") ?? Field("name") ?? Field("number / street / village") ?? Fields.FirstOrDefault(f => f.Value.Length > 0))?.Value ?? "";

    public string Kind =>
        Has("name of company") || Has("dates of employment") ? "employment"
        : Has("relation / affiliation") || Has("employer") ? "reference"
        : Has("name of institution") || Has("dates attended") ? "education"
        : Has("number / street / village") || Has("years of stay") ? "address"
        : "other";
}

/// <summary>
/// Reads a filled-in form (a job application, a personal data sheet) as label/value fields grouped into records, from
/// the text the PDF extractor writes: a line of labels ("Contact No. | Best Time to Call") followed by a line of values,
/// sections in capitals ("EMPLOYMENT HISTORY"), and a new record where a label comes round again ("Name of Company").
/// Answers built from these fields are deterministic: the 2026-12-08 evaluation showed the local model mixing the
/// neighbouring employer's row into an answer, giving up on long form pages, and answering differently from run to run.
/// </summary>
public static partial class FormRecords
{
    /// <summary>Field labels of common personal and HR forms (normalized: lower case, no format hint, no trailing ':' or '?').</summary>
    private static readonly HashSet<string> Labels = new(StringComparer.Ordinal)
    {
        "name", "last name", "first name", "middle name", "suffix", "maiden name / other name", "maiden name", "other name", "nationality",
        "email address", "email", "date of birth", "sex", "gender", "civil status", "contact no.", "contact number", "other contact no. / email address",
        "best time to call", "position applied for", "date filed", "number / street / village", "barangay", "state / city / province", "state / city",
        "province", "city", "country", "postal code", "zip code", "years of stay", "name of institution", "name in school records",
        "educational attainment", "graduated", "dates attended", "date of graduation", "honors / awards received", "professor / teacher's name",
        "course of study", "student no.", "name of company", "employee id no.", "status of employment", "dates of employment",
        "most recent job title", "job title", "position", "department", "supervisor's name", "supervisor", "reason for leaving",
        "job responsibilities", "responsibilities", "salary", "employer", "relation / affiliation", "relationship", "date of examination",
        "place of examination", "date of validity", "license number", "conferment", "address", "signature", "date", "telephone", "mobile number",
    };

    public static string Key(string label)
    {
        var s = FormatHint().Replace(label.Replace('’', '\'').Replace('‘', '\''), " ");
        s = Spaces().Replace(s, " ").Trim().TrimEnd(':', '?', ' ').ToLowerInvariant();
        return s;
    }

    private static bool IsLabelCell(string cell)
    {
        var c = cell.Trim();
        if (c.Length == 0 || c.Contains("___")) return false;
        var key = Key(c);
        if (key.Length > 60) return false;
        if (Labels.Contains(key)) return true;
        // An unlisted question on the form ("Graduated?", "Can we contact your current employer?").
        return c.Length <= 90 && (c.EndsWith('?') || FormatHint().Replace(c, "").TrimEnd().EndsWith('?')) && !c.Any(char.IsDigit);
    }

    private static bool IsHeading(string line)
    {
        if (line.Contains(" | ")) return false;
        var first = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        var letters = first.Where(char.IsLetter).ToList();
        return letters.Count >= 5 && letters.All(char.IsUpper) && !first.Any(char.IsDigit);
    }

    /// <summary>Instructions and blank prompts on the form: never a value.</summary>
    private static bool IsNoise(string line) =>
        line.Contains("___") || line == "From | To" || line.StartsWith("List information", StringComparison.OrdinalIgnoreCase) || line.StartsWith("Please ", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("If ", StringComparison.Ordinal) && line.TrimEnd().EndsWith(':');

    private static string[] Cells(string line) => line.Split(" | ").Select(c => c.Trim()).Where(c => c.Length > 0).ToArray();

    /// <summary>The records of every source in <paramref name="context"/> that reads as a form. [n] is the context position.</summary>
    public static List<FormRecord> Read(IReadOnlyList<RetrievedChunk> context)
    {
        var result = new List<FormRecord>();
        foreach (var source in context.Select((c, i) => (C: c, N: i + 1)).Where(x => x.C.Kind is SourceKind.Document).GroupBy(x => x.C.SourceId))
        {
            var lines = source.OrderBy(x => x.C.Page ?? 0).ThenBy(x => x.C.ChunkId)
                .SelectMany(x => x.C.Text.Split('\n').Select(l => (Text: l.Trim(), x.N))).Where(l => l.Text.Length > 0).ToList();
            var title = PageSuffix().Replace(source.First().C.Title, "");
            result.AddRange(Parse(lines, title, source.Key));
        }
        return result;
    }

    public static List<FormRecord> Parse(IReadOnlyList<(string Text, int N)> lines, string document, long sourceId = 0)
    {
        var records = new List<FormRecord>();
        var section = "";
        FormRecord? current = null;
        var open = new List<int>();          // fields (indexes in current.Fields) still waiting for their value, left to right
        var alone = new HashSet<int>();      // fields whose label stood alone on its line
        (string[] Cells, int N, int Index)? loose = null;    // a value line no label claimed (a value printed above its label)
        var footers = Footers(lines);

        void Start()
        {
            if (current is not null && current.Fields.Any(f => f.Value.Length > 0)) records.Add(current);
            current = new FormRecord { Section = section, Document = document, SourceId = sourceId };
            open = [];
            alone = [];
        }
        void Set(int i, string value, int n) => current!.Fields[i] = current.Fields[i] with { Value = value, N = n };

        for (var k = 0; k < lines.Count; k++)
        {
            var (text, n) = lines[k];
            if (IsHeading(text)) { section = text; Start(); loose = null; continue; }
            if (IsNoise(text) || footers.Contains(text)) continue;
            var cells = Cells(text);
            var labelRun = cells.TakeWhile(IsLabelCell).Count();
            if (labelRun > 0)
            {
                var labels = cells.Take(labelRun).ToArray();
                // The record's first label coming round again starts the next record ("Name of Company", "Name"). Another
                // label may appear twice in one record ("Contact No." of the company, then of the supervisor); while it is
                // still empty, it is the same field.
                if (current is null || current.Fields.Count > 0 && current.Fields[0].Value.Length > 0 && labels.Any(x => Key(x) == Key(current.Fields[0].Label))) Start();
                var added = new List<int>();
                foreach (var label in labels)
                {
                    var same = current!.Fields.FindIndex(g => Key(g.Label) == Key(label) && g.Value.Length == 0);
                    if (same < 0) { current.Fields.Add(new FormField(FormatHint().Replace(label, "").Trim(), "", n)); same = current.Fields.Count - 1; }
                    added.Add(same);
                }
                if (added.Count == 1) alone.Add(added[0]);
                var values = cells.Skip(labelRun).ToArray();
                if (values.Length > 0)
                {
                    // "Signature | Date | 11/28/2026": the values on a label line belong to its last labels.
                    var take = Math.Min(values.Length, added.Count);
                    for (var v = 0; v < take; v++) Set(added[added.Count - take + v], values[values.Length - take + v], n);
                    open = [];
                    continue;
                }
                // A value printed above its label ("Analyst | 11/28/2026" over "Position Applied For | Date Filed"), when no value follows below.
                var next = k + 1 < lines.Count ? lines[k + 1].Text : null;
                var nextIsValue = next is not null && !IsHeading(next) && !IsNoise(next) && !IsLabelCell(Cells(next).FirstOrDefault() ?? "");
                if (loose is { } l && l.Index == k - 1 && l.Cells.Length == added.Count && !nextIsValue)
                {
                    for (var v = 0; v < added.Count; v++) Set(added[v], l.Cells[v], l.N);
                    loose = null;
                    open = [];
                    continue;
                }
                open = added;
                continue;
            }
            if (current is null) { loose = (cells, n, k); continue; }
            if (open.Count > 0)
            {
                // Values fill the waiting labels left to right; extra cells stay with the last label ("From 01/2025 | To Present").
                for (var v = 0; v < open.Count && v < cells.Length; v++)
                    Set(open[v], v == open.Count - 1 ? string.Join(" | ", cells.Skip(v)) : cells[v], n);
                open = [];
                continue;
            }
            // A line no label claims: a long answer whose label got no value yet ("Job Responsibilities" read before
            // "Department" in a two-column block), or the page footer, which nothing claims and is dropped.
            var prose = cells.Length == 1 && text.Split(' ').Length >= 6 && text.EndsWith('.');
            var empty = Enumerable.Range(0, current.Fields.Count).Where(i => current.Fields[i].Value.Length == 0 && alone.Contains(i)).ToList();
            var target = prose
                ? empty.Where(i => Responsibilities().IsMatch(current.Fields[i].Label)).Select(i => (int?)i).LastOrDefault()
                : empty.Where(i => !Responsibilities().IsMatch(current.Fields[i].Label)).Select(i => (int?)i).LastOrDefault();
            if (target is { } t) Set(t, text, n);
            else loose = (cells, n, k);
        }
        Start();
        // The printed choices of a field nobody marked ("Regular | Contractual | Probationary") are the same under every
        // record: they are the form, not an answer.
        foreach (var g in records.SelectMany(r => r.Fields.Select((f, i) => (r, f, i))).Where(x => x.f.Value.Contains(" | ") && FromTo().IsMatch(x.f.Value) == false)
                     .GroupBy(x => (Key(x.f.Label), x.f.Value)).Where(g => g.Count() >= 2))
            foreach (var (r, f, i) in g) r.Fields[i] = f with { Value = "" };
        return records;
    }

    /// <summary>Lines at the top or bottom of two or more pages or chunks: the page header and footer.</summary>
    private static HashSet<string> Footers(IReadOnlyList<(string Text, int N)> lines)
    {
        var edge = new List<(string Text, int N)>();
        foreach (var g in lines.GroupBy(l => l.N))
        {
            var list = g.ToList();
            edge.AddRange(list.Take(1));
            edge.AddRange(list.Skip(Math.Max(1, list.Count - 4)));
        }
        return edge.GroupBy(e => e.Text).Where(g => g.Select(x => x.N).Distinct().Count() >= 2).Select(g => g.Key).ToHashSet();
    }

    // ---------------------------------------------------------------- answers

    private static readonly (string Key, Regex Ask)[] FieldQuestions =
    [
        ("reason for leaving", new(@"\b(why did i (leave|quit)|reasons? for leaving|why .*\b(left|leave)\b|leave|left|leaving)\b", RegexOptions.IgnoreCase)),
        ("supervisor's name", new(@"\b(supervisor|reported to|report to|boss|line manager)\b", RegexOptions.IgnoreCase)),
        ("salary", new(@"\b(salary|paid|pay|earn(ed)?|compensation|income)\b", RegexOptions.IgnoreCase)),
        ("dates of employment", new(@"\b(employment (period|dates?)|from when|when to when|how long|when did i (work|start|join)|dates? of employment|period of employment)\b", RegexOptions.IgnoreCase)),
        ("most recent job title", new(@"\b(job title|what was my (role|position|title) at|my (role|position|title) at)\b", RegexOptions.IgnoreCase)),
        ("name of institution", new(@"\b(university|college|school|institution|stud(y|ied))\b", RegexOptions.IgnoreCase)),
        ("position applied for", new(@"\b(appl(y|ied)|application)\b.*\b(position|role|job)\b|\b(position|role|job)\b.*\b(appl(y|ied)|application)\b", RegexOptions.IgnoreCase)),
    ];

    /// <summary>A deterministic answer from form fields, or null when the question is not about a field the context's forms hold.</summary>
    public static (string Text, List<string> Flags)? TryAnswer(string query, IReadOnlyList<RetrievedChunk> context)
    {
        var records = Read(context);
        if (records.Count == 0) return null;
        var q = Words(query);

        if (Overlap().IsMatch(query))
        {
            var jobs = records.Where(r => r.Kind == "employment" && Period(r) is not null).ToList();
            var named = jobs.Where(r => Names(r, q, records)).ToList();
            var set = named.Count >= 2 ? named : named.Count == 1 ? jobs : [];
            if (set.Count >= 2) return OverlapAnswer(set, named.Count == 1 ? named[0] : null, context);
        }
        if (References().Match(query) is { Success: true })
        {
            var refs = records.Where(r => r.Kind == "reference").ToList();
            if (Regex.IsMatch(query, @"\bprofessional\b", RegexOptions.IgnoreCase)) refs = refs.Where(r => r.Section.Contains("PROFESSIONAL", StringComparison.OrdinalIgnoreCase)).ToList();
            else if (Regex.IsMatch(query, @"\b(character|personal)\b", RegexOptions.IgnoreCase)) refs = refs.Where(r => r.Section.Contains("CHARACTER", StringComparison.OrdinalIgnoreCase) || r.Section.Contains("PERSONAL REF", StringComparison.OrdinalIgnoreCase)).ToList();
            if (refs.Count > 0) return (List($"The {(refs.All(r => r.Section.Contains("PROFESSIONAL", StringComparison.OrdinalIgnoreCase)) ? "professional references" : "references")} listed on {refs[0].Document}:", refs, ["employer", "job title", "relation / affiliation"]), []);
        }
        if (Addresses().IsMatch(query))
        {
            var places = records.Where(r => r.Kind == "address").ToList();
            var country = places.Select(r => (r, c: r.Field("country")?.Value ?? "")).Where(x => x.c.Length > 0 && q.Contains(x.c.Split(' ')[0].ToLowerInvariant())).Select(x => x.r).ToList();
            if (country.Count > 0) places = country;
            if (places.Count > 0) return (List($"The addresses listed on {places[0].Document}:", places, ["country", "postal code", "years of stay"]), []);
        }
        foreach (var (key, ask) in FieldQuestions)
        {
            if (!ask.IsMatch(query)) continue;
            var holders = records.Where(r => r.Field(key) is not null).ToList();
            if (holders.Count == 0) continue;
            var named = holders.Where(r => Names(r, q, records)).ToList();
            var chosen = named.Count == 1 ? named[0] : holders.Count == 1 && named.Count == 0 && !NamesAnyOther(records, q) ? holders[0] : null;
            if (chosen is null) continue;
            var f = chosen.Field(key)!;
            var who = chosen.Kind is "employment" or "education" && chosen.Name.Length > 0 && Key(f.Label) is not ("name of institution" or "name of company") ? $" at {chosen.Name}" : "";
            var sb = new StringBuilder($"From {chosen.Document}:\n- {f.Label}{who}: {Plain(f.Value)} [{f.N}]");
            var flags = new List<string>();
            if (key == "dates of employment") Compare(chosen, context, sb, flags);
            return (sb.ToString(), flags);
        }
        return null;
    }

    private static string List(string header, List<FormRecord> records, string[] details)
    {
        var sb = new StringBuilder(header);
        foreach (var r in records)
        {
            var parts = details.Select(d => r.Field(d)).Where(f => f is not null && f.Value.Length > 0 && f.Value != r.Name).Select(f => Plain(f!.Value));
            var line = string.Join(", ", parts);
            sb.Append("\n- ").Append(r.Name).Append(line.Length > 0 ? " (" + line + ")" : "").Append(" [").Append(r.Fields.First(f => f.Value.Length > 0).N).Append(']');
        }
        return sb.ToString();
    }

    private static (string, List<string>) OverlapAnswer(List<FormRecord> jobs, FormRecord? focus, IReadOnlyList<RetrievedChunk> context)
    {
        var sb = new StringBuilder($"From {jobs[0].Document}:");
        foreach (var j in jobs) sb.Append($"\n- {j.Name}: {Plain(j.Field("dates of employment")!.Value)} [{j.Field("dates of employment")!.N}]");
        var flags = new List<string>();
        var found = false;
        for (var a = 0; a < jobs.Count; a++)
            for (var b = a + 1; b < jobs.Count; b++)
            {
                if (focus is not null && jobs[a] != focus && jobs[b] != focus) continue;
                var (s1, e1) = Period(jobs[a])!.Value;
                var (s2, e2) = Period(jobs[b])!.Value;
                var from = s1 > s2 ? s1 : s2;
                var to = e1 < e2 ? e1 : e2;
                if (from > to) continue;
                found = true;
                sb.Append($"\nYes, these periods overlap: {jobs[a].Name} and {jobs[b].Name} were both held from {Show(from)} to {Show(to)}.");
                flags.Add($"overlapping employment: '{jobs[a].Name}' {Show(s1)}-{Show(e1)} and '{jobs[b].Name}' {Show(s2)}-{Show(e2)} ({jobs[a].Document})");
            }
        if (!found) sb.Append("\nNo: the employment periods on the form do not overlap.");
        else sb.Append("\nFlagged for your review: both records are kept exactly as stated on the form; neither is changed or reconciled.");
        return (sb.ToString(), flags);
    }

    /// <summary>
    /// The same employer's dates in other documents (a CV): agreement is said, a disagreement is flagged with both versions
    /// cited. Nothing is reconciled: the form and the other document both stay as they are.
    /// </summary>
    private static void Compare(FormRecord job, IReadOnlyList<RetrievedChunk> context, StringBuilder sb, List<string> flags)
    {
        if (Period(job) is not { } form) return;
        var name = NameTokens(job.Name).ToList();
        if (name.Count == 0) return;
        var bySource = new Dictionary<long, (string Title, List<int> Ns, List<(DateOnly S, DateOnly E)> Ranges)>();
        for (var i = 0; i < context.Count; i++)
        {
            var c = context[i];
            if (c.SourceId == job.SourceId || c.Kind is SourceKind.GeneratedNote or SourceKind.ConversationTurn) continue;
            var lower = c.Text.ToLowerInvariant();
            foreach (var tok in name.Take(1))
                for (var at = lower.IndexOf(tok, StringComparison.Ordinal); at >= 0; at = lower.IndexOf(tok, at + tok.Length, StringComparison.Ordinal))
                {
                    var window = c.Text.Substring(at, Math.Min(250, c.Text.Length - at));
                    // An employer line ("ACECOM TECHNOLOGIES PTE. LTD. | Singapore April 2015 - ..."), not a project that names the company.
                    if (!CompanySuffix().IsMatch(window[..Math.Min(80, window.Length)])) continue;
                    if (MonthRange().Match(window) is not { Success: true } m || ParseRange(m) is not { } r) continue;
                    if (!bySource.TryGetValue(c.SourceId, out var e)) bySource[c.SourceId] = e = (PageSuffix().Replace(c.Title, ""), [], []);
                    if (!e.Ns.Contains(i + 1)) e.Ns.Add(i + 1);
                    if (!e.Ranges.Contains(r)) e.Ranges.Add(r);
                }
        }
        foreach (var (title, ns, ranges) in bySource.Values)
        {
            var merged = Merge(ranges);
            var cites = string.Join("", ns.Distinct().Select(n => $"[{n}]"));
            var listed = string.Join(" and ", ranges.OrderBy(r => r.S).Select(r => $"{Month(r.S)} - {Month(r.E)}"));
            var agrees = merged.Count == 1 && SameMonth(merged[0].S, form.S) && SameMonth(merged[0].E, form.E);
            if (agrees)
                sb.Append($"\n- {title} gives {listed} for {job.Name} {cites}; together that is the same period, so the documents agree.");
            else
            {
                sb.Append($"\n- Flagged: {title} gives {listed} for {job.Name} {cites}, which differs from the form ({Month(form.S)} - {Month(form.E)}). Both are kept as stated; neither is changed or reconciled.");
                flags.Add($"'{job.Document}' vs '{title}': dates at {job.Name}");
            }
        }
    }

    private static List<(DateOnly S, DateOnly E)> Merge(List<(DateOnly S, DateOnly E)> ranges)
    {
        var merged = new List<(DateOnly S, DateOnly E)>();
        foreach (var r in ranges.OrderBy(r => r.S))
            if (merged.Count > 0 && r.S <= merged[^1].E.AddMonths(1).AddDays(1)) merged[^1] = (merged[^1].S, r.E > merged[^1].E ? r.E : merged[^1].E);
            else merged.Add(r);
        return merged;
    }

    private static bool SameMonth(DateOnly a, DateOnly b) => a.Year == b.Year && a.Month == b.Month;
    private static string Month(DateOnly d) => d == DateOnly.MaxValue ? "present" : d.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
    private static string Show(DateOnly d) => d == DateOnly.MaxValue ? "present" : d.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture);

    private static (DateOnly S, DateOnly E)? ParseRange(Match m)
    {
        static int? MonthOf(string s) => s.Length < 3 ? null : Array.FindIndex(CultureInfo.InvariantCulture.DateTimeFormat.AbbreviatedMonthNames, x => x.Length > 0 && s.StartsWith(x, StringComparison.OrdinalIgnoreCase)) + 1 is > 0 and var i ? i : null;
        var sm = MonthOf(m.Groups["m1"].Value) ?? 1;
        var start = new DateOnly(int.Parse(m.Groups["y1"].Value), sm, 1);
        if (m.Groups["y2"].Success)
        {
            var em = MonthOf(m.Groups["m2"].Value) ?? 12;
            var end = new DateOnly(int.Parse(m.Groups["y2"].Value), em, 1);
            return (start, end.AddMonths(1).AddDays(-1));
        }
        return (start, DateOnly.MaxValue);
    }

    /// <summary>"From 02/18/2025 | To 10/08/2026", "From 01/2025 | To Present".</summary>
    public static (DateOnly S, DateOnly E)? Period(FormRecord r)
    {
        var v = r.Field("dates of employment")?.Value ?? r.Field("years of stay")?.Value ?? r.Field("dates attended")?.Value;
        if (v is null || FromTo().Match(v) is not { Success: true } m) return null;
        static DateOnly? D(string s, bool end)
        {
            var p = s.Split('/');
            if (p.Length == 3 && int.TryParse(p[0], out var mo) && int.TryParse(p[1], out var d) && int.TryParse(p[2], out var y) && mo is >= 1 and <= 12 && d is >= 1 and <= 31)
                return new DateOnly(y, mo, Math.Min(d, DateTime.DaysInMonth(y, mo)));
            if (p.Length == 2 && int.TryParse(p[0], out mo) && int.TryParse(p[1], out y) && mo is >= 1 and <= 12)
                return end ? new DateOnly(y, mo, DateTime.DaysInMonth(y, mo)) : new DateOnly(y, mo, 1);
            return null;
        }
        var s = D(m.Groups[1].Value, false);
        var e = m.Groups[2].Value.Equals("present", StringComparison.OrdinalIgnoreCase) ? DateOnly.MaxValue : D(m.Groups[2].Value, true);
        return s is { } a && e is { } b ? (a, b) : null;
    }

    private static string Plain(string value) => FromTo().Replace(value, m => $"from {m.Groups[1].Value} to {m.Groups[2].Value}").Replace(" | ", ", ");

    private static readonly HashSet<string> Generic = new(StringComparer.Ordinal)
    {
        "pte", "ltd", "inc", "llc", "corp", "corporation", "company", "co", "the", "and", "of", "technologies", "technology", "international",
        "group", "solutions", "services", "limited", "university", "college", "school", "innovations", "systems", "holdings",
    };

    private static IEnumerable<string> NameTokens(string name) => Words(name).Where(w => (w.Length >= 3 || w.Any(char.IsDigit)) && !Generic.Contains(w));

    /// <summary>
    /// The question names this record ("AceCom", "S1 International Logistics"): by a word of its name that no other record
    /// of its kind has, so "Example" in three employers' names picks none of them.
    /// </summary>
    private static bool Names(FormRecord r, HashSet<string> q, List<FormRecord> all)
    {
        if (r.Name.Length == 0) return false;
        var others = all.Where(o => o != r && o.Kind == r.Kind).SelectMany(o => NameTokens(o.Name)).ToHashSet();
        return NameTokens(r.Name).Where(t => !others.Contains(t)).Any(q.Contains);
    }

    private static bool NamesAnyOther(List<FormRecord> records, HashSet<string> q) => records.Any(r => r.Kind is "employment" or "education" && Names(r, q, records));

    private static HashSet<string> Words(string s) => WordRegex().Matches(s.ToLowerInvariant()).Select(m => m.Value).ToHashSet();

    /// <summary>A note in brackets after a label: "(MM/DD/YYYY)", "(if applicable)", "(Post-Graduate / College / ...)".</summary>
    [GeneratedRegex(@"\s*\([^)]*\)")] private static partial Regex FormatHint();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@"\b(pte|ltd|inc|llc|corp|corporation|gmbh|plc|b\.v|limited)\b", RegexOptions.IgnoreCase)] private static partial Regex CompanySuffix();
    [GeneratedRegex(@"\s+p\.\d+$")] private static partial Regex PageSuffix();
    [GeneratedRegex(@"responsibilit|duties|description|remarks", RegexOptions.IgnoreCase)] private static partial Regex Responsibilities();
    [GeneratedRegex(@"[a-z0-9]+")] private static partial Regex WordRegex();
    [GeneratedRegex(@"\b(overlap\w*|same time|concurrent\w*|simultaneous\w*|at once|in parallel)\b", RegexOptions.IgnoreCase)] private static partial Regex Overlap();
    [GeneratedRegex(@"\b(references?|referees?)\b", RegexOptions.IgnoreCase)] private static partial Regex References();
    [GeneratedRegex(@"\b(address(es)?|lived|live|resided|reside|residen(ce|tial))\b", RegexOptions.IgnoreCase)] private static partial Regex Addresses();
    [GeneratedRegex(@"From\s+(\d{1,2}/(?:\d{1,2}/)?\d{4})\s*(?:\|\s*)?To\s+(\d{1,2}/(?:\d{1,2}/)?\d{4}|Present)", RegexOptions.IgnoreCase)] private static partial Regex FromTo();
    [GeneratedRegex(@"(?:(?<m1>Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)[a-z]*\.?\s+)?(?<y1>(?:19|20)\d\d)\s*(?:-|–|—|to)\s*(?:(?:(?<m2>Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)[a-z]*\.?\s+)?(?<y2>(?:19|20)\d\d)|present|current|now)", RegexOptions.IgnoreCase)] private static partial Regex MonthRange();
}
