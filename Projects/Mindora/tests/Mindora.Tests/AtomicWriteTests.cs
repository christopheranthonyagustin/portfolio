using Mindora.Infrastructure.Publishing;

namespace Mindora.Tests;

/// <summary>
/// Regression for the real-vault repair of 2026-12-06: "Unable to remove the file to be replaced" when another program
/// (Obsidian, Windows Search, antivirus) briefly held a note open while Mindora replaced it.
/// </summary>
public class AtomicWriteTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mindora-atomic-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public async Task A_note_held_open_for_a_moment_is_still_replaced()
    {
        var path = Path.Combine(_dir, "note.md");
        File.WriteAllText(path, "old");
        // Like a reader that does not allow deletion: File.Replace fails while this handle is open.
        var holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = Task.Run(async () => { await Task.Delay(400); holder.Dispose(); });

        VaultWriter.AtomicWrite(path, "new");
        await release;

        Assert.Equal("new", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".mindora-tmp"));
    }

    [Fact]
    public void A_note_that_stays_locked_is_left_unchanged_and_no_temp_file_remains()
    {
        var path = Path.Combine(_dir, "locked.md");
        File.WriteAllText(path, "original");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var ex = Assert.Throws<IOException>(() => VaultWriter.AtomicWrite(path, "new"));
            Assert.Contains("left unchanged", ex.Message);
        }
        Assert.Equal("original", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".mindora-tmp"));
    }
}
