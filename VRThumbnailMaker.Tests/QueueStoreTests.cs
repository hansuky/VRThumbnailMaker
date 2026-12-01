using VRThumbnailMaker.Infrastructure.Caching;

namespace VRThumbnailMaker.Tests;

public sealed class QueueStoreTests
{
    [Fact]
    public void ReopenedQueueReturnsOnlyTheLatestSnapshot()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"VrtmQueueTest-{Guid.NewGuid():N}");
        var path = Path.Combine(directory, "queue.sqlite");
        try
        {
            var store = new QueueStore(path);
            Assert.Null(store.Load());
            store.Save("""[{"status":"Pending"}]""");
            Assert.Equal("""[{"status":"Pending"}]""", new QueueStore(path).Load());
            store.Save("""[{"status":"Completed"}]""");
            Assert.Equal("""[{"status":"Completed"}]""", new QueueStore(path).Load());
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
