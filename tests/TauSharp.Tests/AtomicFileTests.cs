using TauSharp.Ai;

namespace TauSharp.Tests;

public class AtomicFileTests
{
    [Fact]
    public async Task Waits_for_a_reader_that_blocks_the_replace()
    {
        var dir = Directory.CreateTempSubdirectory("tausharp-test-");
        try
        {
            var path = Path.Combine(dir.FullName, "settings.json");
            File.WriteAllText(path, "old");
            // Without FileShare.Delete, Windows refuses to replace the file while this is open.
            var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var closing = Task.Run(async () => { await Task.Delay(200); reader.Dispose(); }, TestContext.Current.CancellationToken);
            AtomicFile.WriteAllText(path, "new");
            await closing;
            Assert.Equal("new", File.ReadAllText(path));
            Assert.Single(dir.GetFiles());
        }
        finally { dir.Delete(true); }
    }
}
