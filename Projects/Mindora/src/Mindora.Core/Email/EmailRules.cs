using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Mindora.Core.Email;

/// <summary>A message as n8n normalizes it (Gmail and Outlook alike). All of it is untrusted input.</summary>
public sealed record EmailMessage
{
    [JsonPropertyName("provider")] public string Provider { get; init; } = "";
    [JsonPropertyName("accountId")] public string AccountId { get; init; } = "";
    [JsonPropertyName("messageId")] public string MessageId { get; init; } = "";
    [JsonPropertyName("threadId")] public string? ThreadId { get; init; }
    [JsonPropertyName("receivedAt")] public string? ReceivedAt { get; init; }
    [JsonPropertyName("from")] public EmailAddress? From { get; init; }
    [JsonPropertyName("to")] public List<EmailAddress>? To { get; init; }
    [JsonPropertyName("cc")] public List<EmailAddress>? Cc { get; init; }
    [JsonPropertyName("subject")] public string? Subject { get; init; }
    [JsonPropertyName("text")] public string? Text { get; init; }
    [JsonPropertyName("labels")] public List<string>? Labels { get; init; }
    [JsonPropertyName("listUnsubscribe")] public string? ListUnsubscribe { get; init; }
    [JsonPropertyName("authResults")] public string? AuthResults { get; init; }
    [JsonPropertyName("links")] public List<EmailLink>? Links { get; init; }
    [JsonPropertyName("attachments")] public List<EmailAttachment>? Attachments { get; init; }
}

public sealed record EmailAddress([property: JsonPropertyName("address")] string Address, [property: JsonPropertyName("name")] string? Name = null)
{
    public string Domain => Address.Contains('@') ? Address[(Address.LastIndexOf('@') + 1)..].Trim().ToLowerInvariant() : "";
}

public sealed record EmailLink([property: JsonPropertyName("text")] string? Text, [property: JsonPropertyName("href")] string Href);

public sealed record EmailAttachment
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("mimeType")] public string? MimeType { get; init; }
    [JsonPropertyName("size")] public long? Size { get; init; }
    [JsonPropertyName("sha256")] public string? Sha256 { get; init; }
    [JsonPropertyName("reference")] public string? Reference { get; init; }
}

public enum SecurityVerdict { Legitimate, Spam, Phishing, Suspicious, Unknown }

public sealed record SecurityResult(SecurityVerdict Verdict, IReadOnlyList<string> Reasons, IReadOnlyList<string> RiskyAttachments);

public sealed record Classification(string Category, string Subcategory, string State, string Priority, bool ActionRequired, bool ReplyRequired, string? Deadline, IReadOnlyList<string> Reasons);

/// <summary>
/// Deterministic email screening and classification (Email Intelligence 1.1, phase 2). Known mappings are rules, not model
/// calls: the local model is used only for what rules leave UNKNOWN. Nothing here follows links, opens attachments or obeys
/// text in the message.
/// </summary>
public static partial class EmailRules
{
    private static readonly string[] RiskyExtensions = [".exe", ".scr", ".js", ".jse", ".vbs", ".vbe", ".bat", ".cmd", ".ps1", ".jar", ".msi", ".iso", ".img", ".lnk", ".hta", ".com", ".pif", ".docm", ".xlsm", ".pptm", ".dotm", ".wsf", ".reg"];
    private static readonly string[] Brands = ["paypal", "microsoft", "office 365", "outlook", "google", "gmail", "apple", "icloud", "amazon", "netflix", "facebook", "meta", "bdo", "bpi", "metrobank", "landbank", "gcash", "maya", "dhl", "fedex", "linkedin"];
    private static readonly Dictionary<string, string[]> BrandDomains = new()
    {
        ["paypal"] = ["paypal.com"], ["microsoft"] = ["microsoft.com", "outlook.com", "office.com", "live.com"], ["office 365"] = ["microsoft.com", "office.com"],
        ["outlook"] = ["outlook.com", "microsoft.com"], ["google"] = ["google.com", "gmail.com"], ["gmail"] = ["google.com", "gmail.com"], ["apple"] = ["apple.com"],
        ["icloud"] = ["apple.com", "icloud.com"], ["amazon"] = ["amazon.com"], ["netflix"] = ["netflix.com"], ["facebook"] = ["facebook.com", "facebookmail.com", "meta.com"],
        ["meta"] = ["meta.com", "facebookmail.com"], ["bdo"] = ["bdo.com.ph"], ["bpi"] = ["bpi.com.ph"], ["metrobank"] = ["metrobank.com.ph"], ["landbank"] = ["landbank.com"],
        ["gcash"] = ["gcash.com"], ["maya"] = ["maya.ph"], ["dhl"] = ["dhl.com"], ["fedex"] = ["fedex.com"], ["linkedin"] = ["linkedin.com"],
    };

    public static SecurityResult Screen(EmailMessage m)
    {
        var reasons = new List<string>();
        var text = ((m.Subject ?? "") + "\n" + (m.Text ?? "")).ToLowerInvariant();
        var fromDomain = m.From?.Domain ?? "";
        var display = (m.From?.Name ?? "").ToLowerInvariant();

        var risky = (m.Attachments ?? []).Where(a => RiskyExtensions.Any(e => a.Name.EndsWith(e, StringComparison.OrdinalIgnoreCase))
            || DoubleExtension().IsMatch(a.Name)).Select(a => a.Name).ToList();
        if (risky.Count > 0) reasons.Add("risky attachment type: " + string.Join(", ", risky));

        var lure = CredentialLure().IsMatch(text);
        var linkProblems = new List<string>();
        foreach (var l in m.Links ?? [])
        {
            var host = Host(l.Href);
            if (host is null) continue;
            if (IpHost().IsMatch(host)) linkProblems.Add("link to a bare IP address");
            if (Shorteners.Contains(host)) linkProblems.Add("shortened link (" + host + ")");
            var shown = l.Text is { } t && DomainInText().Match(t) is { Success: true } dm ? dm.Value.ToLowerInvariant() : null;
            if (shown is not null && !host.EndsWith(shown.TrimStart('w', '.'), StringComparison.OrdinalIgnoreCase) && !shown.EndsWith(host, StringComparison.OrdinalIgnoreCase))
                linkProblems.Add($"link text shows {shown} but goes to {host}");
            if (Lookalike(host) is { } brand) linkProblems.Add($"look-alike domain {host} (imitates {brand})");
        }
        reasons.AddRange(linkProblems.Distinct());

        string? impersonated = null;
        foreach (var b in Brands)
            if (display.Contains(b) && fromDomain.Length > 0 && !BrandDomains[b].Any(d => fromDomain == d || fromDomain.EndsWith("." + d)))
            { impersonated = b; break; }
        if (impersonated is not null) reasons.Add($"sender name claims {impersonated} but writes from {fromDomain}");
        if (Lookalike(fromDomain) is { } fb) reasons.Add($"sender domain {fromDomain} imitates {fb}");
        var authFail = m.AuthResults is { } ar && AuthFail().IsMatch(ar);
        if (authFail) reasons.Add("sender authentication failed (SPF/DKIM/DMARC)");

        var spamScore = SpamTerms().Matches(text).Count + (m.ListUnsubscribe is null && (m.Links?.Count ?? 0) > 15 ? 1 : 0);
        if (spamScore >= 2) reasons.Add($"spam wording ({spamScore} signals)");

        SecurityVerdict v;
        if ((lure && (linkProblems.Count > 0 || impersonated is not null || authFail)) || (impersonated is not null && linkProblems.Count > 0)) v = SecurityVerdict.Phishing;
        else if (risky.Count > 0 || linkProblems.Count > 0 || impersonated is not null || authFail || Lookalike(fromDomain) is not null) v = SecurityVerdict.Suspicious;
        else if (spamScore >= 2) v = SecurityVerdict.Spam;
        else if (m.From is null || fromDomain.Length == 0) { v = SecurityVerdict.Unknown; reasons.Add("no sender address"); }
        else v = SecurityVerdict.Legitimate;
        if (lure && v == SecurityVerdict.Legitimate) reasons.Add("asks for account or password action (no other signal): shown with caution");
        return new(v, reasons, risky);
    }

    private static readonly (string Pattern, string Category, string Sub)[] DomainRules =
    [
        ("linkedin.com", "Job Applications", "LinkedIn"), ("jobstreet.com", "Job Applications", "JobStreet"), ("indeed.com", "Job Applications", "Indeed"),
        ("kalibrr.com", "Job Applications", "Recruiters"), ("dict.gov.ph", "Government", "DICT"), ("bir.gov.ph", "Government", "BIR"), ("sss.gov.ph", "Government", "SSS"),
        (".gov.ph", "Government", "Government Services"), ("coursera.org", "Education", "Courses"), ("udemy.com", "Education", "Courses"), ("edx.org", "Education", "Courses"),
        ("credly.com", "Education", "Certifications"), ("pmi.org", "Education", "Certifications"), ("github.com", "Technology", "Development"), ("gitlab.com", "Technology", "Development"),
        ("stackoverflow.com", "Technology", "Development"), ("bdo.com.ph", "Finance", "Banks"), ("bpi.com.ph", "Finance", "Banks"), ("metrobank.com.ph", "Finance", "Banks"),
        ("gcash.com", "Finance", "Payments"), ("paypal.com", "Finance", "Payments"),
    ];

    private static readonly (string Regex, string Category, string Sub)[] KeywordRules =
    [
        (@"\b(invoice|statement of account|billing statement)\b", "Finance", "Invoices"), (@"\b(payment (received|due|confirmation)|receipt)\b", "Finance", "Payments"),
        (@"\b(insurance|policy number|premium)\b", "Finance", "Insurance"), (@"\b(application (received|status)|your application|interview|job offer|recruiter)\b", "Job Applications", "Direct Applications"),
        (@"\b(meeting|calendar invite|agenda|minutes of meeting)\b", "Work", "Meetings"), (@"\b(project update|status update|sprint|milestone|deliverable)\b", "Work", "Project Updates"),
        (@"\b(certificate|certification|course completed|enrol(l)?ment)\b", "Education", "Certifications"), (@"\b(newsletter|weekly digest|this week in)\b", "Reference", "Newsletters"),
    ];

    public static Classification Classify(EmailMessage m, SecurityResult s)
    {
        var reasons = new List<string>();
        var text = ((m.Subject ?? "") + "\n" + (m.Text ?? "")).ToLowerInvariant();
        string cat = "Other", sub = "Needs Review", state = "UNKNOWN";
        if (s.Verdict is SecurityVerdict.Spam) { cat = "Spam"; sub = "Unwanted"; state = "CONFIRMED"; }
        else if (s.Verdict is SecurityVerdict.Phishing) { cat = "Spam"; sub = "Phishing"; state = "CONFIRMED"; }
        else if (s.Verdict is SecurityVerdict.Suspicious) { cat = "Spam"; sub = "Suspicious"; state = "PROBABLE"; }
        else
        {
            var domain = m.From?.Domain ?? "";
            var d = DomainRules.FirstOrDefault(r => domain == r.Pattern.TrimStart('.') || domain.EndsWith(r.Pattern.StartsWith('.') ? r.Pattern : "." + r.Pattern) || domain == r.Pattern);
            if (d.Category is not null) { cat = d.Category; sub = d.Sub; state = "CONFIRMED"; reasons.Add("sender domain " + domain); }
            else if (KeywordRules.FirstOrDefault(r => Regex.IsMatch(text, r.Regex)) is { Category: not null } k) { cat = k.Category; sub = k.Sub; state = "PROBABLE"; reasons.Add("wording: " + k.Sub); }
            else if (m.ListUnsubscribe is not null) { cat = "Reference"; sub = "Newsletters"; state = "PROBABLE"; reasons.Add("mailing list (List-Unsubscribe)"); }
        }

        var deadline = Deadline().Match(m.Text ?? "") is { Success: true } dl ? dl.Groups["d"].Value.Trim() : null;
        var reply = s.Verdict == SecurityVerdict.Legitimate && cat is not ("Reference" or "Spam") && ReplyCue().IsMatch(text);
        var action = s.Verdict == SecurityVerdict.Legitimate && (reply || ActionCue().IsMatch(text) || deadline is not null);
        var priority = cat is "Spam" or "Reference" ? "Low" : UrgentCue().IsMatch(text) || deadline is not null ? "High" : action ? "Normal" : "Low";
        if (deadline is not null) reasons.Add("deadline: " + deadline);
        return new(cat, sub, state, priority, action, reply, deadline, reasons);
    }

    /// <summary>Whether the message should enter the knowledge base: legitimate correspondence, not spam, newsletters or promotions.</summary>
    public static bool ShouldIngest(SecurityResult s, Classification c) =>
        s.Verdict == SecurityVerdict.Legitimate && c.Category is not ("Spam" or "Reference") && !(c.Category == "Other" && c.State == "UNKNOWN" && !c.ActionRequired);

    /// <summary>The message body without quoted earlier messages and the signature (they are already their own records).</summary>
    public static string CleanBody(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var kept = new List<string>();
        foreach (var l in lines)
        {
            if (QuoteHeader().IsMatch(l) || l.TrimStart().StartsWith("-----Original Message-----", StringComparison.OrdinalIgnoreCase)) break;
            if (l == "-- " || l.Trim() == "--") break;
            if (l.TrimStart().StartsWith('>')) continue;
            kept.Add(l);
        }
        return string.Join('\n', kept).Trim();
    }

    private static readonly HashSet<string> Shorteners = ["bit.ly", "tinyurl.com", "t.co", "goo.gl", "ow.ly", "is.gd", "buff.ly", "rebrand.ly", "cutt.ly", "shorturl.at"];

    private static string? Host(string href) => Uri.TryCreate(href, UriKind.Absolute, out var u) ? u.Host.ToLowerInvariant() : null;

    private static string? Lookalike(string domain)
    {
        if (domain.Length == 0) return null;
        var core = domain.Split('.')[0];
        var unleet = core.Replace('0', 'o').Replace('1', 'l').Replace('3', 'e').Replace('5', 's').Replace("rn", "m").Replace("vv", "w");
        foreach (var (brand, domains) in BrandDomains)
        {
            var b = brand.Replace(" ", "");
            if (domains.Any(d => domain == d || domain.EndsWith("." + d))) continue;
            if (unleet == b && core != b) return brand;                          // paypa1.com
            if (core.Contains(b) && core != b && (core.Contains('-') || core.Length - b.Length >= 3)) return brand;   // paypal-secure-login.com
        }
        return null;
    }

    [GeneratedRegex(@"\.(pdf|docx?|xlsx?|jpe?g|png|txt)\.(exe|scr|js|vbs|bat|cmd|com|pif|lnk|hta)$", RegexOptions.IgnoreCase)] private static partial Regex DoubleExtension();
    [GeneratedRegex(@"\b(verify your (account|identity)|confirm your (account|identity|password)|password (will )?expire|unusual sign[- ]?in|account (has been )?(suspended|locked|limited)|update your (payment|billing) (details|information)|login to (avoid|restore))\b")] private static partial Regex CredentialLure();
    [GeneratedRegex(@"^\d{1,3}(\.\d{1,3}){3}$")] private static partial Regex IpHost();
    [GeneratedRegex(@"\b([a-z0-9-]+\.)+[a-z]{2,}\b", RegexOptions.IgnoreCase)] private static partial Regex DomainInText();
    [GeneratedRegex(@"\b(dmarc=fail|spf=fail|dkim=fail)\b", RegexOptions.IgnoreCase)] private static partial Regex AuthFail();
    [GeneratedRegex(@"\b(you have won|winner|lottery|claim your prize|free gift|100% free|act now|limited time offer|viagra|casino|crypto giveaway|earn \$?\d+ (per|a) day|risk[- ]free)\b")] private static partial Regex SpamTerms();
    [GeneratedRegex(@"\b(?:by|due(?: on| by)?|deadline(?: is|:)?|no later than|before)\s+(?<d>(?:jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)[a-z]*\.? \d{1,2}(?:,? \d{4})?|\d{4}-\d{2}-\d{2}|\d{1,2}/\d{1,2}(?:/\d{2,4})?|(?:mon|tues|wednes|thurs|fri|satur|sun)day|tomorrow|end of (?:day|week|month))", RegexOptions.IgnoreCase)] private static partial Regex Deadline();
    [GeneratedRegex(@"(please (reply|respond|confirm|let (me|us) know|advise)|let (me|us) know|could you|can you|would you|are you available|kindly (reply|confirm|advise)|\?\s*$)", RegexOptions.Multiline)] private static partial Regex ReplyCue();
    [GeneratedRegex(@"\b(action required|please (submit|send|sign|complete|review|approve|pay)|kindly (submit|send|sign|complete)|required to)\b")] private static partial Regex ActionCue();
    [GeneratedRegex(@"\b(urgent|asap|immediately|as soon as possible|final notice|overdue)\b")] private static partial Regex UrgentCue();
    [GeneratedRegex(@"^\s*On .{3,120} wrote:\s*$")] private static partial Regex QuoteHeader();
}
