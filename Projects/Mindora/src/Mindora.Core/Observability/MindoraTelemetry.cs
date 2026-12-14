using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Mindora.Core.Model;

namespace Mindora.Core.Observability;

/// <summary>
/// Optional OpenTelemetry tracing of the answer pipeline (Arize Phoenix investigation, 2026-12-14).
/// <para>Spans are created with <see cref="System.Diagnostics.ActivitySource"/>, the .NET OpenTelemetry API. Without a listener
/// (tracing disabled, the default) <see cref="ActivitySource.StartActivity(string, ActivityKind)"/> returns null and every helper
/// here does nothing: no allocation of attribute values, no network, no change to what the pipeline computes. The exporter is
/// configured only in the app (<c>Observability.Enabled</c>); this assembly references no OpenTelemetry package.</para>
/// <para>Attribute names follow the OpenInference semantic conventions that Phoenix reads (<c>openinference.span.kind</c>,
/// <c>input.value</c>, <c>output.value</c>, <c>llm.*</c>, <c>retrieval.documents.N.document.*</c>), plus <c>mindora.*</c> attributes
/// for pipeline facts OpenInference has no name for.</para>
/// <para>Privacy: question, answer and passage text are recorded only when <see cref="CaptureContent"/> is true (meant for the
/// synthetic Orion evaluation corpus). Recorded text is truncated and passed through <see cref="TelemetryRedaction"/> either way;
/// ids, counts, scores, timings, stages and source URIs are recorded always.</para>
/// </summary>
public static class MindoraTelemetry
{
    public const string SourceName = "Mindora.Rag";
    public static readonly ActivitySource Source = new(SourceName, "1.0.0");

    /// <summary>Record question, answer and passage text (truncated, redacted). Off unless the app sets it from configuration.</summary>
    public static bool CaptureContent { get; set; }

    /// <summary>Longest text value recorded in one attribute.</summary>
    public static int MaxContentChars { get; set; } = 1000;

    /// <summary>Most retrieval documents recorded per retrieval span.</summary>
    public const int MaxDocuments = 10;

    // OpenInference span kinds.
    public const string Chain = "CHAIN", Retriever = "RETRIEVER", Reranker = "RERANKER", Llm = "LLM", Embedding = "EMBEDDING", Guardrail = "GUARDRAIL", Evaluator = "EVALUATOR";

    /// <summary>True when something listens (tracing enabled and sampling this trace).</summary>
    public static bool Active => Source.HasListeners();

    public static Activity? Start(string name, string spanKind)
    {
        var a = Source.StartActivity(name, ActivityKind.Internal);
        a?.SetTag("openinference.span.kind", spanKind);
        return a;
    }

    /// <summary>A child span for a stage that already ran and was timed by the code itself (retrieval stages measure their own
    /// durations): it is created with the measured start and end, so no stopwatch is added to the stage.</summary>
    public static void Completed(string name, string spanKind, DateTime startUtc, double durationMs, Action<Activity>? tags = null)
    {
        if (!Active) return;
        var a = Source.StartActivity(name, ActivityKind.Internal, Activity.Current?.Context ?? default, startTime: startUtc);
        if (a is null) return;
        a.SetTag("openinference.span.kind", spanKind);
        a.SetTag("mindora.duration_ms", Math.Round(durationMs, 1));
        try { tags?.Invoke(a); } catch (Exception) { /* telemetry never breaks the pipeline */ }
        a.SetEndTime(startUtc.AddMilliseconds(Math.Max(0, durationMs)));
        a.Stop();
    }

    /// <summary>Text for an input/output attribute: null unless content capture is on; truncated and redacted.</summary>
    public static string? Content(string? text)
    {
        if (!CaptureContent || string.IsNullOrEmpty(text)) return null;
        var t = text.Length <= MaxContentChars ? text : text[..MaxContentChars] + " …[truncated]";
        return TelemetryRedaction.Redact(t);
    }

    public static void SetContent(this Activity a, string key, string? text)
    {
        if (Content(text) is { } v) a.SetTag(key, v);
    }

    /// <summary>OpenInference retrieval documents: id, score and source always; content only with capture on.</summary>
    public static void SetDocuments(this Activity a, string prefix, IReadOnlyList<RetrievedChunk> docs)
    {
        a.SetTag("mindora." + prefix + ".count", docs.Count);
        for (var i = 0; i < Math.Min(MaxDocuments, docs.Count); i++)
        {
            var d = docs[i];
            var p = $"{prefix}.{i}.document";
            a.SetTag(p + ".id", "chunk:" + d.ChunkId.ToString(CultureInfo.InvariantCulture));
            a.SetTag(p + ".score", Math.Round(d.Score, 4));
            a.SetTag(p + ".metadata", $"{{\"source\":\"{Json(d.SourceUri)}\",\"title\":\"{Json(TelemetryRedaction.Redact(d.Title))}\",\"status\":\"{d.Status}\",\"kind\":\"{d.Kind}\",\"retriever\":\"{Json(d.Retriever ?? "")}\"}}");
            if (Content(d.Text) is { } c) a.SetTag(p + ".content", c);
        }
    }

    /// <summary>Records a failure on the span: status, exception type and a redacted message (no stack trace, no content).</summary>
    public static void Fail(this Activity? a, Exception e)
    {
        if (a is null) return;
        a.SetStatus(ActivityStatusCode.Error, e.GetType().Name);
        a.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection
        {
            ["exception.type"] = e.GetType().FullName,
            ["exception.message"] = TelemetryRedaction.Redact(e.Message.Length > 300 ? e.Message[..300] : e.Message)
        }));
    }

    private static string Json(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
}

/// <summary>Removes secrets and personal identifiers from text before it becomes a span attribute.</summary>
public static partial class TelemetryRedaction
{
    public const string Marker = "[REDACTED]";

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var t = BearerToken().Replace(text, "Bearer " + Marker);
        t = KeyValueSecret().Replace(t, m => m.Groups["k"].Value + m.Groups["sep"].Value + Marker);
        t = ProviderKey().Replace(t, Marker);
        t = Email().Replace(t, Marker);
        t = LongSecret().Replace(t, Marker);
        return t;
    }

    [GeneratedRegex(@"\bBearer\s+[A-Za-z0-9\-._~+/=]{8,}", RegexOptions.IgnoreCase)] private static partial Regex BearerToken();
    [GeneratedRegex(@"(?<k>\b(?:api[_-]?key|apikey|token|secret|password|passwd|pwd|client[_-]?secret|authorization|access[_-]?key)\b)(?<sep>\s*[:=]\s*[""']?)[^\s""',;]{3,}", RegexOptions.IgnoreCase)] private static partial Regex KeyValueSecret();
    [GeneratedRegex(@"\b(?:sk|pk|rk|ghp|gho|ghs|xox[abp])[-_][A-Za-z0-9\-_]{12,}\b")] private static partial Regex ProviderKey();
    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b")] private static partial Regex Email();
    // Long opaque strings (base64/hex tokens, DPAPI blobs): 40+ characters with letters and digits and no spaces.
    [GeneratedRegex(@"\b(?=[A-Za-z0-9+/=_\-]*\d)(?=[A-Za-z0-9+/=_\-]*[A-Za-z])[A-Za-z0-9+/=_\-]{40,}\b")] private static partial Regex LongSecret();
}
