using VRThumbnailMaker.Core.Models;
using VRThumbnailMaker.Media.Rendering;

namespace VRThumbnailMaker.Media.Decoding;

public readonly record struct ThumbnailSample(TimeSpan Time, int Width, int Height);

public sealed unsafe partial class VideoSession
{
    public Task ExtractThumbnailsAsync(IReadOnlyList<ThumbnailSample> samples, VrTransform transform, GpuAdapter? adapter,
        Action<ThumbnailSample, BgraFrame> accept, CancellationToken token) => Task.Run(() => Run(token, () =>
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
                Decode(pts =>
                {
                    activeBudget!.CancelAfter(timeout);
                    if (pts + TimeSpan.FromTicks(1) < target || pts < ordered[index].Time && index > start)
                        return false;

                    BgraFrame? source = null;
                    var gpuPrepared = false;
                    while (index < end && (pts >= ordered[index].Time || index == start))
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
                });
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
