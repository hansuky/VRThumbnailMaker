using VRThumbnailMaker.Media.Thumbnails;

namespace VRThumbnailMaker.Tests;

public sealed class ThumbnailPlanTests
{
    private static ThumbnailOptions Options(ThumbnailKind kind) =>
        new(kind, 640, 360, 2, 1, 16d / 9, 0, 0, "#101318", true, false, 90, true, 2, 100, 8, .6, .25, .25);

    [Fact]
    public void ClipsAndMotionGridShareSamplePositionsAndTiming()
    {
        var length = TimeSpan.FromSeconds(4);
        var clips = ThumbnailPlan.Create(Options(ThumbnailKind.Clips) with { Width = 320, Height = 180 }, length, false);
        var grid = ThumbnailPlan.Create(Options(ThumbnailKind.MotionGrid) with { Height = 180 }, length, false);
        Assert.Equal(10, clips.Frames.Count);
        Assert.Equal(5, grid.Frames.Count);
        for (var cell = 0; cell < 2; cell++)
        for (var index = 0; index < 5; index++)
        {
            Assert.Equal(grid.Frames[index].Cells[cell].Sample, clips.Frames[cell * 5 + index].Cells[0].Sample);
            Assert.Equal(grid.Frames[index].DurationMilliseconds, clips.Frames[cell * 5 + index].DurationMilliseconds);
        }
        Assert.Equal(600, grid.Frames.Sum(frame => frame.DurationMilliseconds));
        Assert.Equal(1200, clips.Frames.Sum(frame => frame.DurationMilliseconds));
    }

    [Fact]
    public void PreviewPreservesSourcePositionsAndDurationWhenScaled()
    {
        var options = Options(ThumbnailKind.MotionGrid) with { Width = 1920, Height = 1080 };
        var full = ThumbnailPlan.Create(options, TimeSpan.FromSeconds(4), false);
        var preview = ThumbnailPlan.Create(options, TimeSpan.FromSeconds(4), true);
        Assert.True(preview.Width < full.Width);
        Assert.Equal(full.Frames.Select(frame => frame.DurationMilliseconds), preview.Frames.Select(frame => frame.DurationMilliseconds));
        Assert.Equal(full.Frames.SelectMany(frame => frame.Cells).Select(cell => cell.Sample.Time),
            preview.Frames.SelectMany(frame => frame.Cells).Select(cell => cell.Sample.Time));
    }

    [Fact]
    public void RejectsInvalidGridAndTrimsShortClips()
    {
        Assert.Throws<ArgumentException>(() => ThumbnailPlan.Create(Options(ThumbnailKind.Sheet) with { Columns = 50_000 },
            TimeSpan.FromSeconds(4), false));
        var shortClip = ThumbnailPlan.Create(Options(ThumbnailKind.Clips) with { ExcludeStart = 0, ExcludeEnd = 0 },
            TimeSpan.FromMilliseconds(80), false);
        Assert.Equal(2, shortClip.Frames.Count);
        Assert.All(shortClip.Frames, frame => Assert.Equal(80, frame.DurationMilliseconds));
    }
}
