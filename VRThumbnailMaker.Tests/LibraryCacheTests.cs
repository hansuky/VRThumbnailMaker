using VRThumbnailMaker.Infrastructure.Caching;

namespace VRThumbnailMaker.Tests;

public sealed class LibraryCacheTests
{
    [Fact]
    public void CacheValidatesSizeAndModificationTime()
    {
        var directory = Path.Combine(Path.GetTempPath(), "VrtmCacheTest-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new LibraryCache(directory, 1);
            cache.Write(@"C:\media\clip.mp4", 100, 200, "H.264", [1, 2, 3]);
            var result = new LibraryCache(directory, 1).Read(@"c:\MEDIA\clip.mp4", 100, 200);
            Assert.NotNull(result);
            Assert.Equal("H.264", result.Value.Details);
            Assert.Equal(new byte[] { 1, 2, 3 }, result.Value.Preview);
            Assert.Null(cache.Read(@"C:\media\clip.mp4", 101, 200));
            Assert.Null(cache.Read(@"C:\media\clip.mp4", 100, 201));
            Assert.True(cache.SizeBytes() > 0);
            cache.Write(@"C:\media\large.mp4", 100, 201, "Too large", new byte[1024 * 1024]);
            Assert.Null(cache.Read(@"C:\media\large.mp4", 100, 201));
            cache.Clear();
            Assert.Equal(0L, cache.SizeBytes());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                foreach (var file in Directory.EnumerateFiles(directory))
                    File.Delete(file);
                Directory.Delete(directory);
            }
        }
    }
}
