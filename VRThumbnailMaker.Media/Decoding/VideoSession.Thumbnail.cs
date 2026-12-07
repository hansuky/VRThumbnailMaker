using VRThumbnailMaker.Core.Models;
using VRThumbnailMaker.Media.Rendering;

namespace VRThumbnailMaker.Media.Decoding;

public readonly record struct ThumbnailSample(TimeSpan Time, int Width, int Height);

public sealed unsafe partial class VideoSession
{
    public Task ExtractThumbnailsAsync(IReadOnlyList<ThumbnailSample> samples, VrTransform transform, GpuAdapter? adapter,
        Action<ThumbnailSample, BgraFrame> accept, CancellationToken token, Action<TimeSpan, TimeSpan>? recovered = null) => Task.Run(() => Run(token, () =>
    {
        var ordered = samples.Distinct().OrderBy(x => x.Time).ToArray();
        D3D11VrRenderer? upload = null;
        var native = Backend is DecodeBackend.Nvdec or DecodeBackend.D3D11Va;
        try
        {
            for (var start = 0; start < ordered.Length;)
            {
                var end = start + 1;
                while (end < ordered.Length && ordered[end].Time - ordered[end - 1].Time <= TimeSpan.FromMilliseconds(700))
                    end++;

                var index = start;
                var target = Seek(ordered[start].Time);
                bool Consume(TimeSpan pts, bool substitute = false)
                {
                    activeBudget!.CancelAfter(timeout);
                    if (!substitute && (pts + TimeSpan.FromTicks(1) < target || pts < ordered[index].Time && index > start))
                        return false;

                    BgraFrame? source = null;
                    var gpuPrepared = false;
                    var first = index;
                    while (index < end && (pts >= ordered[index].Time || index == start || substitute && ordered[index].Time == ordered[first].Time))
                    {
                        var key = ordered[index++];
                        activeToken.ThrowIfCancellationRequested();
                        BgraFrame output;
                        if (native)
                        {
                            if (gpuPrepared)
                            {
                                output = RenderThumbnailSurface(transform, key.Width, key.Height);
                            }
                            else
                            {
                                output = Backend == DecodeBackend.Nvdec
                                    ? ProjectCudaFrame(pts, transform, key.Width, key.Height)
                                    : ProjectD3D11Frame(pts, transform, key.Width, key.Height);
                                gpuPrepared = true;
                            }
                        }
                        else
                        {
                            if (source is null)
                            {
                                source = ConvertFrame(pts, 8192, 8192);
                                upload ??= CreateThumbnailRenderer(adapter);
                                upload.Upload(source);
                            }
                            output = upload!.Render(transform, key.Width, key.Height);
                        }
                        accept(key, output);
                    }
                    return index == end;
                }
                while (index < end)
                {
                    try
                    {
                        Decode(pts => Consume(pts), identifyInvalidPackets: true);
                        break;
                    }
                    catch (InvalidVideoPacket)
                    {
                        var requested = ordered[index].Time;
                        RecoverThumbnail(requested, pts =>
                        {
                            Consume(pts, substitute: true);
                            recovered?.Invoke(requested, pts);
                        });
                    }
                }
                // A container can report a duration beyond its last video PTS.
                if (index < end)
                {
                    while (index < end)
                    {
                        var key = ordered[index++];
                        var output = DecodeAt(Metadata.Duration ?? key.Time, FrameSeekMode.Previous, pts =>
                        {
                            if (native) return Backend == DecodeBackend.Nvdec
                                ? ProjectCudaFrame(pts, transform, key.Width, key.Height)
                                : ProjectD3D11Frame(pts, transform, key.Width, key.Height);
                            upload ??= CreateThumbnailRenderer(adapter);
                            upload.Upload(ConvertFrame(pts, 8192, 8192));
                            return upload.Render(transform, key.Width, key.Height);
                        });
                        accept(key, output);
                    }
                }
                start = end;
            }
            return true;
        }
        finally { upload?.Dispose(); }
    }), token);

    private void RecoverThumbnail(TimeSpan requested, Action<TimeSpan> accept)
    {
        // Seek independently so a damaged GOP cannot poison subsequent decode attempts.
        foreach (var offset in new[] { 2, 0, -2, 4, -4, 8, -8, 12, -12 })
        {
            activeToken.ThrowIfCancellationRequested();
            Seek(requested + TimeSpan.FromSeconds(offset));
            var found = false;
            try
            {
                Decode(pts =>
                {
                    if ((pts - requested).Duration() <= TimeSpan.FromSeconds(12))
                    {
                        accept(pts);
                        found = true;
                    }
                    return true;
                }, identifyInvalidPackets: true);
            }
            catch (InvalidVideoPacket) { continue; }
            if (found) return;
        }
        throw new InvalidDataException($"No decodable frame within 12 seconds of {requested}.");
    }
    private BgraFrame RenderThumbnailSurface(VrTransform transform, int width, int height)
    {
        if (Backend == DecodeBackend.Nvdec) return nativeRenderer!.Render(transform, width, height);
        var native = GetD3D11Context();
        native->Lock(native->LockContext);
        try { return nativeRenderer!.Render(transform, width, height); }
        finally { native->Unlock(native->LockContext); }
    }

    private static D3D11VrRenderer CreateThumbnailRenderer(GpuAdapter? adapter)
    {
        try { return new(adapter); }
        catch (SharpGen.Runtime.SharpGenException) { return new(null, useWarp: true); }
    }
}
