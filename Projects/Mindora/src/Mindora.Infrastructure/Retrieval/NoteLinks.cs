using Mindora.Infrastructure.Conversations;
using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Vault;

namespace Mindora.Infrastructure.Retrieval;

/// <summary>
/// The Obsidian link of a cited source: <c>[[path/to/note]]</c> for a note, <c>[[path/to/file.pdf]]</c> for a document in
/// the vault, and the transcript note of the conversation for a chat turn. Null when the source is not in the vault.
/// </summary>
public sealed class NoteLinks(Store store, VaultPaths vault)
{
    public string? For(string sourceUri)
    {
        if (sourceUri.StartsWith("conv:", StringComparison.Ordinal))
        {
            var parts = sourceUri.Split(':');
            if (parts.Length < 3 || store.GetArtifactByKey(TranscriptPublisher.KeyFor(parts[1], parts[2])) is not { } art) return null;
            var label = $"{TranscriptPublisher.ProviderName(parts[1])}: {art.Title}" + (parts.Length >= 4 ? $", turn {parts[3]}" : "");
            return $"[[{Strip(art.NotePath)}|{label.Replace("|", "/").Replace("]", ")")}]]";
        }
        if (store.GetSourceByIdentity(sourceUri) is not { Path: { } p } || !vault.IsInside(p)) return null;
        return $"[[{Strip(vault.ToRelative(p))}]]";
    }

    private static string Strip(string rel) => rel.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? rel[..^3] : rel;
}
