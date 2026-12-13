using Mindora.Infrastructure.Data;
using Mindora.Infrastructure.Ingestion;

namespace Mindora.Tests.Integration;

public class KnownEntityTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    [Fact]
    public async Task Project_folder_names_count_as_personal_entities()
    {
        _env.WriteNote("Projects/Zephyr/notes/design.md", "# Design\nThe service listens on port 8080 and stores data in SQLite.");
        await _env.Get<IngestionPipeline>().ScanAsync(default);
        var store = _env.Get<Store>();
        Assert.True(store.TitleOrAliasMentioned("What port does Zephyr use?"));
        Assert.False(store.TitleOrAliasMentioned("What is a vector database?"));
    }
}
