using Mindora.Core;

namespace Mindora.Infrastructure.Ingestion;

public sealed class ExtractorRegistry(IEnumerable<IExtractor> extractors)
{
    private readonly Dictionary<string, IExtractor> _byExt = extractors
        .SelectMany(e => e.Extensions.Select(x => (x, e)))
        .GroupBy(p => p.x, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.First().e, StringComparer.OrdinalIgnoreCase);

    public IExtractor? For(string path) => _byExt.GetValueOrDefault(Path.GetExtension(path));
    public IReadOnlyCollection<string> SupportedExtensions => _byExt.Keys;
}
