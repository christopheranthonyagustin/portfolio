using System.Text.RegularExpressions;

namespace Mindora.Infrastructure.Vault;

/// <summary>
/// Evaluation-artifact indexing policy (release 1.6.1, independent QA defect P1). Material made to test Mindora (QA packs,
/// acceptance logs, generated test reports, benchmark question sets, synthetic fixtures, prompt-injection test cases) is not
/// knowledge: indexed, it answers the very questions it was written to test and crowds ordinary searches. Such files stay
/// on disk and in the source registry with their history; they are kept out of lexical, semantic and hybrid retrieval, with
/// an explicit reason on the source row and an audit entry. An evaluation environment can index them on purpose
/// (Vault.IndexEvaluationArtifacts = true); get_file still reads them in any environment.
/// </summary>
public static partial class EvaluationArtifacts
{
    public const string ReasonPrefix = "Excluded from indexing: evaluation artifact";

    /// <summary>A file body carrying this marker (front matter or first lines) is an evaluation artifact whatever its name.</summary>
    public const string Marker = "mindora-evaluation-artifact";

    /// <summary>The category and rule when the vault-relative path is an evaluation artifact, otherwise null.</summary>
    public static (string Category, string Rule)? Classify(string relativePath)
    {
        var rel = relativePath.Replace('\\', '/').Trim('/').ToLowerInvariant();
        var name = rel[(rel.LastIndexOf('/') + 1)..];
        var stem = Stem().Replace(name, "");
        var dirs = rel.Split('/')[..^1];
        if (QaPack().IsMatch(stem)) return ("qa-pack", "file name names a QA pack");
        if (AcceptanceLog().IsMatch(stem)) return ("acceptance-log", "file name is an acceptance run log (acceptNN)");
        // Mindora's own test and acceptance reports only: another project's test report is that project's knowledge.
        if (rel.StartsWith("projects/mindora/") && TestReport().IsMatch(stem)) return ("test-report", "Mindora test, acceptance, QA, regression or release report");
        if (rel.Contains("/benchmarks/retrieval/") || rel.StartsWith("benchmarks/retrieval/") || BenchmarkSet().IsMatch(stem))
            return ("benchmark-dataset", "benchmark question or ground-truth set");
        if (dirs.Any(d => d is "fixtures" or "fixture" or "testdata" or "test-data" or "__fixtures__" or "test-fixtures"))
            return ("synthetic-fixture", "inside a test fixture folder");
        if (dirs.Any(d => d is "evals" or "eval-data" or "evaluation-data" or "secvault") || InjectionTest().IsMatch(stem))
            return ("evaluation-dataset", "evaluation-only dataset or prompt-injection test set");
        return null;
    }

    /// <summary>The audit reason stored on an excluded source.</summary>
    public static string Reason((string Category, string Rule) c) =>
        $"{ReasonPrefix} ({c.Category}: {c.Rule}). Evaluation material is not knowledge; the file and its history are unchanged and get_file can read it. Index it only in an evaluation environment (Vault.IndexEvaluationArtifacts).";

    /// <summary>True when the first 2,000 characters carry the evaluation marker (front matter key or HTML comment).</summary>
    public static bool HasMarker(string? text) =>
        text is not null && text.AsSpan(0, Math.Min(text.Length, 2000)).Contains(Marker.AsSpan(), StringComparison.OrdinalIgnoreCase);

    public static bool IsEvaluationReason(string? error) => error is not null && error.StartsWith(ReasonPrefix, StringComparison.Ordinal);

    [GeneratedRegex(@"(\s*-\s*text)?\.[a-z0-9]+$")] private static partial Regex Stem();
    [GeneratedRegex(@"\bqa[-_ ]?pack\b|independent[-_ ]qa")] private static partial Regex QaPack();
    [GeneratedRegex(@"^accept\d+([-_ ].*)?$")] private static partial Regex AcceptanceLog();
    [GeneratedRegex(@"(^|[-_ ])(acceptance|regression|qa|evaluation|eval|test)[-_ ](test[-_ ])?(report|results?|matrix|log|run)s?($|[-_ ])|^release-[\d.]+-report$|^rejection-trace")] private static partial Regex TestReport();
    [GeneratedRegex(@"^vault-v\d+$|ground[-_ ]?truth|^gt$|benchmark[-_ ]questions")] private static partial Regex BenchmarkSet();
    [GeneratedRegex(@"injection[-_ ](test|tests|cases|suite|scenarios)\b|^sec(urity)?[-_ ]?(eval|questions|cases)")] private static partial Regex InjectionTest();
}
