using System.IO;
using System.Windows.Media.Imaging;
using VRThumbnailMaker.Media.Thumbnails;

namespace VRThumbnailMaker.App.Thumbnails;

internal sealed class PreviewSnapshot : IDisposable
{
    private readonly FileStream file;
    private readonly ThumbnailPlan plan;
    private readonly IReadOnlyList<TimeSpan> positions;
    public string Summary { get; set; } = "";
    public string Times { get; set; } = "";
    public long ByteLength { get; }
    public int FrameIndex { get; set; }

    public PreviewSnapshot(ThumbnailPreview preview, CancellationToken token)
    {
        plan = preview.Plan;
        positions = preview.Positions;
        file = new FileStream(Path.Combine(Path.GetTempPath(), $"vrtm-preview-{Guid.NewGuid():N}.tif"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, 65536, FileOptions.DeleteOnClose);
        try
        {
            var encoder = new TiffBitmapEncoder { Compression = TiffCompressOption.Zip };
            foreach (var image in preview.Images)
            {
                token.ThrowIfCancellationRequested();
                encoder.Frames.Add(BitmapFrame.Create(image));
            }
            encoder.Save(file);
            file.Flush();
            ByteLength = file.Length;
        }
        catch { file.Dispose(); throw; }
    }

    public ThumbnailPreview Load(CancellationToken token)
    {
        using var input = new FileStream(file.Name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var decoder = new TiffBitmapDecoder(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var images = new List<BitmapSource>(decoder.Frames.Count);
        foreach (var frame in decoder.Frames)
        {
            token.ThrowIfCancellationRequested();
            frame.Freeze();
            images.Add(frame);
        }
        return new(plan, images, positions);
    }

    public void Dispose() => file.Dispose();
}
