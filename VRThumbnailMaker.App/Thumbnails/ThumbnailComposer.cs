using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VRThumbnailMaker.Core.Models;
using VRThumbnailMaker.Media.Decoding;
using VRThumbnailMaker.Media.Thumbnails;

namespace VRThumbnailMaker.App.Thumbnails;

internal static class ThumbnailComposer
{
    public static BitmapSource Image(BgraFrame frame)
    {
        var image = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null, frame.Pixels, frame.Stride);
        image.Freeze();
        return image;
    }

    public static BitmapSource Compose(ThumbnailPlan plan, ThumbnailCanvas canvas, VideoMetadata video,
        Func<ThumbnailSample, BgraFrame> read)
    {
        if (ColorConverter.ConvertFromString(plan.Options.Background) is not Color color)
            throw new ArgumentException("Invalid background color.");
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.Black, null, new Rect(0, 0, plan.Width, plan.Height));
            drawing.DrawRectangle(new SolidColorBrush(color), null, new Rect(0, 0, plan.Width, plan.Height));
            if (plan.Header > 0)
            {
                var media = video.Video;
                var name = $"{Path.GetFileName(video.Path)}  ·  {video.Duration:hh\\:mm\\:ss}  ·  {media.Width}×{media.Height}  ·  {media.Codec}  ·  {media.FramesPerSecond:0.##} fps  ·  {video.FileSize / 1048576d:N1} MiB";
                DrawText(drawing, name, new Rect(0, 0, plan.Width, plan.Header), Math.Max(8, plan.Header / 2d), false);
            }
            foreach (var cell in canvas.Cells)
            {
                var frame = read(cell.Sample);
                var bounds = new Rect(cell.X, cell.Y, cell.Sample.Width, cell.Sample.Height);
                drawing.DrawImage(Image(frame), bounds);
                if (plan.Options.Timestamps && bounds.Width >= 40 && bounds.Height >= 14)
                    DrawText(drawing, frame.Timestamp.ToString(@"hh\:mm\:ss\.fff"), bounds,
                        Math.Clamp(bounds.Width / 18, 8, 22), true);
            }
        }
        var bitmap = new RenderTargetBitmap(plan.Width, plan.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static void DrawText(DrawingContext context, string text, Rect bounds, double size, bool bottom)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), size, Brushes.White, 1)
        {
            MaxTextWidth = Math.Max(1, bounds.Width - 6), MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis
        };
        var x = bounds.X + 3;
        var y = bottom ? Math.Max(bounds.Y, bounds.Bottom - formatted.Height - 3) : bounds.Y + (bounds.Height - formatted.Height) / 2;
        if (bottom)
            context.DrawRectangle(new SolidColorBrush(Color.FromArgb(185, 0, 0, 0)), null,
                new Rect(x - 2, y, Math.Min(bounds.Width - 2, formatted.Width + 4), formatted.Height));
        context.DrawText(formatted, new Point(x, y));
    }

    public static BgraFrame Pixels(BitmapSource image)
    {
        var stride = checked(image.PixelWidth * 4);
        var pixels = new byte[checked(stride * image.PixelHeight)];
        image.CopyPixels(pixels, stride, 0);
        return new(image.PixelWidth, image.PixelHeight, TimeSpan.Zero, pixels);
    }
}
