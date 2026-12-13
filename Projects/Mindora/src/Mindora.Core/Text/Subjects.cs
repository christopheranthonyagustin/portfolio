namespace Mindora.Core.Text;

/// <summary>
/// Whether two texts are about the same thing. Two certificates printed from one template ("Coursera - IT Security" and
/// "Coursera - Crash Course on Python") share most of their words and differ in dates, but they are two certificates,
/// not two versions of one (found on the real vault, 2026-12-07). They are different subjects when each title has a
/// distinctive word (not a number or a version) that its own text contains and the other text does not. Only texts about
/// the same subject can contradict each other or be versions of each other.
/// </summary>
public static class Subjects
{
    public static bool Same(string titleA, string textA, string titleB, string textB)
    {
        var ta = TitleWords(titleA);
        var tb = TitleWords(titleB);
        if (ta.SetEquals(tb)) return true;
        var wordsA = Fingerprints.Tokens(textA).ToHashSet();
        var wordsB = Fingerprints.Tokens(textB).ToHashSet();
        var ownA = ta.Except(tb).Any(w => wordsA.Contains(w) && !wordsB.Contains(w));
        var ownB = tb.Except(ta).Any(w => wordsB.Contains(w) && !wordsA.Contains(w));
        return !(ownA && ownB);
    }

    private static HashSet<string> TitleWords(string title) =>
        Fingerprints.Tokens(title).Where(t => t.Length >= 3 && !t.Any(char.IsDigit) && !Stop.Contains(t)).ToHashSet();

    private static readonly HashSet<string> Stop = new(StringComparer.OrdinalIgnoreCase)
        { "the", "and", "for", "with", "from", "pdf", "docx", "md", "page", "copy", "final", "draft", "version", "response", "prompt", "new", "old", "backup" };
}
