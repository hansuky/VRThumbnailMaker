using VRThumbnailMaker.Media.Decoding;

namespace VRThumbnailMaker.Media.Thumbnails;

public enum ThumbnailKind { Sheet, Slideshow, Clips, MotionGrid }
public enum AnimationFormat { WebP, Gif, Mp4, Png }

public sealed record ThumbnailOptions(ThumbnailKind Kind, int Width, int Height, int Columns, int Rows, double CellAspect,
    int Gap, int Margin, string Background, bool Timestamps, bool VideoInfo, int Quality, bool Loop,
    int Count, int SceneMilliseconds, int Fps, double ClipSeconds, double ExcludeStart, double ExcludeEnd,
    AnimationFormat Format = AnimationFormat.WebP, string Codec = "H.264", string EncoderDevice = "Automatic",
    string Encoder = "Automatic", string RateMode = "Quality", int VideoQuality = 23, int Bitrate = 2000,
    string Speed = "Balanced", int GifColors = 256, string GifDither = "Bayer")
{
    public string Extension => Kind == ThumbnailKind.Sheet && Format != AnimationFormat.Png ? "jpg" : Format.ToString().ToLowerInvariant();
}

public readonly record struct ThumbnailCell(ThumbnailSample Sample, int X, int Y);
public sealed record ThumbnailCanvas(IReadOnlyList<ThumbnailCell> Cells, int DurationMilliseconds);
public sealed record ThumbnailPlan(ThumbnailOptions Options, int Width, int Height, int Header, IReadOnlyList<ThumbnailCanvas> Frames)
{
    public static ThumbnailPlan Create(ThumbnailOptions options, TimeSpan duration, bool preview)
    {
        var grid = options.Kind is ThumbnailKind.Sheet or ThumbnailKind.MotionGrid;
        var animated = options.Kind != ThumbnailKind.Sheet;
        var motion = options.Kind is ThumbnailKind.Clips or ThumbnailKind.MotionGrid;
        if (!preview && animated && options.Format == AnimationFormat.Mp4 &&
            (options.Width % 2 != 0 || options.Height % 2 != 0))
            throw new ArgumentException("MP4 width and height must be even.");
        var columns = grid ? options.Columns : 1;
        var rows = grid ? options.Rows : 1;
        if (options.Width is < 32 or > 8192 || options.Height is < 32 or > 8192 ||
            (long)options.Width * options.Height > 34_000_000 ||
            columns < 1 || rows < 1 || (long)columns * rows > 4096 ||
            !double.IsFinite(options.CellAspect) || options.CellAspect is < .1 or > 10 ||
            options.Gap is < 0 or > 4096 || options.Margin is < 0 or > 4096 || options.Quality is < 0 or > 100)
            throw new ArgumentException("Check output dimensions, grid, aspect, spacing and quality.");
        if (!double.IsFinite(options.ExcludeStart) || !double.IsFinite(options.ExcludeEnd) ||
            options.ExcludeStart < 0 || options.ExcludeEnd < 0 ||
            options.ExcludeStart + options.ExcludeEnd >= duration.TotalSeconds)
            throw new ArgumentException("The selected time range must be inside the video.");

        var count = grid ? columns * rows : options.Count;
        if (count is < 1 or > 4096 || (options.Kind == ThumbnailKind.Slideshow && options.SceneMilliseconds is < 1 or > 600_000) ||
            (motion && (options.Fps is < 1 or > 60 || !double.IsFinite(options.ClipSeconds) || options.ClipSeconds is <= 0 or > 120)))
            throw new ArgumentException("Check the scene count, duration and frame rate.");

        var range = duration.TotalSeconds - options.ExcludeStart - options.ExcludeEnd;
        var clip = motion ? Math.Min(options.ClipSeconds, range) : 0;
        var perClip = motion ? Math.Max(1, (int)Math.Ceiling(clip * options.Fps - 1e-8)) : 1;
        var frameCount = options.Kind switch
        {
            ThumbnailKind.Sheet => 1,
            ThumbnailKind.MotionGrid => perClip,
            _ => checked(count * perClip)
        };
        if (frameCount > 7200 || (long)frameCount * (grid ? count : 1) > 65_536)
            throw new ArgumentException("Too many output frames or cells. Reduce resolution, duration, grid or FPS.");

        var scale = preview ? Math.Min(1, Math.Min(960d / Math.Max(options.Width, options.Height),
            Math.Sqrt(48 * 1024 * 1024d / (4d * options.Width * options.Height * frameCount)))) : 1;
        var width = Math.Max(1, (int)Math.Round(options.Width * scale));
        var height = Math.Max(1, (int)Math.Round(options.Height * scale));
        var gap = grid ? (int)Math.Round(options.Gap * scale) : 0;
        var margin = grid ? (int)Math.Round(options.Margin * scale) : 0;
        var header = grid && options.VideoInfo ? Math.Max(10, (int)Math.Round(Math.Clamp(options.Height / 20, 24, 80) * scale)) : 0;
        var areaWidth = width - 2 * margin - (columns - 1) * gap;
        var areaHeight = height - header - 2 * margin - (rows - 1) * gap;
        if (areaWidth < columns || areaHeight < rows) throw new ArgumentException("Grid cells do not fit the output.");
        var slots = new (int X, int Y, int W, int H)[grid ? count : 1];
        for (var i = 0; i < slots.Length; i++)
        {
            var column = i % columns;
            var row = i / columns;
            var w = (column + 1) * areaWidth / columns - column * areaWidth / columns;
            var h = (row + 1) * areaHeight / rows - row * areaHeight / rows;
            var fitWidth = Math.Max(1, Math.Min(w, (int)Math.Round(h * options.CellAspect)));
            var fitHeight = Math.Max(1, Math.Min(h, (int)Math.Round(fitWidth / options.CellAspect)));
            slots[i] = (margin + column * (areaWidth / columns + gap) + column * (areaWidth % columns) / columns + (w - fitWidth) / 2,
                header + margin + row * (areaHeight / rows + gap) + row * (areaHeight % rows) / rows + (h - fitHeight) / 2,
                fitWidth, fitHeight);
        }

        double Start(int segment)
        {
            if (!motion) return options.ExcludeStart + range * (segment + .5) / count;
            return options.ExcludeStart + (range - clip) * (segment + .5) / count;
        }

        ThumbnailCell Cell(int slot, int segment, int frame)
        {
            var geometry = slots[slot];
            var seconds = Start(segment) + (motion ? frame / (double)options.Fps : 0);
            return new(new(TimeSpan.FromSeconds(Math.Round(seconds, 7)), geometry.W, geometry.H), geometry.X, geometry.Y);
        }

        var frames = new List<ThumbnailCanvas>(frameCount);
        for (var i = 0; i < frameCount; i++)
        {
            var cells = grid ? Enumerable.Range(0, count).Select(slot => Cell(slot, slot, i)).ToArray()
                : [Cell(0, i / perClip, i % perClip)];
            var offset = i % perClip;
            int ms = !animated ? 0 : !motion ? options.SceneMilliseconds :
                Math.Max(1, (int)Math.Round(Math.Min(clip, (offset + 1d) / options.Fps) * 1000) -
                    (int)Math.Round(offset * 1000d / options.Fps));
            frames.Add(new(cells, ms));
        }
        return new(options, width, height, header, frames);
    }
}
