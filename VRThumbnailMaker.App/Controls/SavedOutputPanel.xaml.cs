using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VRThumbnailMaker.App.Localization;
using VRThumbnailMaker.App.Thumbnails;
using VRThumbnailMaker.Core.Models;
using VRThumbnailMaker.Media.Decoding;

namespace VRThumbnailMaker.App.Controls;

public partial class SavedOutputPanel : UserControl
{
    private CancellationTokenSource? playback;
    private static readonly VrTransform Original = new(StereoEye.None, VrProjection.None, 90, 0, 0, 0);

    public SavedOutputPanel()
    {
        InitializeComponent();
        Loaded += (_, _) => Refresh();
        Unloaded += (_, _) => Stop();
        DataContextChanged += (_, _) => Refresh();
        IsVisibleChanged += (_, _) => Refresh();
    }

    private void Stop()
    {
        playback?.Cancel();
        playback = null;
        Surface.Frame = null;
    }

    private async void Refresh()
    {
        Stop();
        if (!IsLoaded || !IsVisible || DataContext is not string path) return;
        FileLabel.Text = Path.GetFileName(path);
        Notice.Text = UiLanguage.Text("Loading saved output…");
        using var request = new CancellationTokenSource();
        playback = request;
        var token = request.Token;
        void Present(BitmapSource image)
        {
            Dispatcher.Invoke(() =>
            {
                if (token.IsCancellationRequested) return;
                Surface.Frame = image;
                Notice.Text = "";
            });
        }

        try
        {
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension is ".gif" or ".mp4")
            {
                await Task.Run(async () =>
                {
                    await using var reader = new FrameReader();
                    var timeout = TimeSpan.FromSeconds(30);
                    var initial = await reader.ReadAsync(path, TimeSpan.Zero, null, DecodeBackend.Cpu, false, true, timeout, token: token);
                    do
                    {
                        await reader.PlayAsync(initial, TimeSpan.Zero, () => 1, () => Original, (frame, _) => frame,
                            (_, frame) => Present(ThumbnailComposer.Image(frame)), token);
                        await Task.Delay(16, token);
                    } while (!token.IsCancellationRequested);
                }, token);
            }
            else await Task.Run(() => ShowImage(path, extension == ".webp", Present, token), token);
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception error) { Notice.Text = error.Message; }
        finally { if (playback == request) playback = null; }
    }

    private static void ShowImage(string path, bool webp, Action<BitmapSource> present, CancellationToken token)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var delays = webp ? ReadWebpDelays(stream, token) : [];
        stream.Position = 0;
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
        var count = decoder.Frames.Count;
        if (delays.Count > 1 && count != delays.Count)
            throw new NotSupportedException(UiLanguage.Text("The installed WebP decoder cannot play this animation."));
        do
        {
            for (var i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var frame = new FormatConvertedBitmap(decoder.Frames[i], PixelFormats.Pbgra32, null, 0);
                var bitmap = new WriteableBitmap(frame);
                bitmap.Freeze();
                present(bitmap);
                if (count == 1) return;
                if (token.WaitHandle.WaitOne(delays[i])) token.ThrowIfCancellationRequested();
            }
        } while (!token.IsCancellationRequested);
    }

    // WIC decodes the WebP pixels. ANMF stores each frame duration in three little-endian bytes.
    private static List<int> ReadWebpDelays(Stream stream, CancellationToken token)
    {
        List<int> delays = [];
        using var reader = new BinaryReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
        stream.Position = 12;
        while (stream.Position + 8 <= stream.Length)
        {
            token.ThrowIfCancellationRequested();
            var tag = reader.ReadUInt32();
            long length = reader.ReadUInt32();
            var end = stream.Position + length + (length & 1);
            if (end > stream.Length) throw new InvalidDataException("Truncated WebP chunk.");
            if (tag == 0x464D4E41 && length >= 16)
            {
                stream.Position += 12;
                int delay = reader.ReadByte() | reader.ReadByte() << 8 | reader.ReadByte() << 16;
                delays.Add(Math.Max(10, delay));
            }
            stream.Position = end;
        }
        return delays;
    }
}
