using VRThumbnailMaker.Core.Models;

namespace VRThumbnailMaker.Media.Decoding;

public sealed record FrameReadResult(VideoMetadata Metadata, BgraFrame Frame, DecodeBackend Backend, string DecoderName,
    long BytesRead, bool RetainedOnGpu, long Sequence);

public sealed class FrameReader : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private VideoSession? session;
    private Selection? selection;
    private bool disposed;
    private bool transportFailed;
    private long sequence;

    private sealed record Selection(string Path, GpuAdapter? Adapter, DecodeBackend First, bool Automatic, bool CpuFallback, TimeSpan Timeout);

    public async Task<FrameReadResult> ReadAsync(string path, TimeSpan position, GpuAdapter? adapter, DecodeBackend first,
        bool automatic, bool cpuFallback, TimeSpan timeout, Action<string>? report = null, CancellationToken token = default,
        FrameSeekMode seekMode = FrameSeekMode.AtOrAfter)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var frameSequence = ++sequence;
            var request = new Selection(path, adapter, first, automatic, cpuFallback, timeout);
            if (selection != request)
            {
                Reset();
                selection = request;
            }
            var preference = automatic ? adapter?.PreferredBackends ?? [DecodeBackend.Cpu] : [first, DecodeBackend.Cpu];
            var candidates = preference.Where(backend => backend != DecodeBackend.Cpu || cpuFallback || (!automatic && first == DecodeBackend.Cpu))
                .Distinct().ToArray();
            if (candidates.Length == 0) throw new NotSupportedException("No decoder is available with CPU fallback disabled.");

            Exception? last = null;
            var start = session is null ? 0 : Math.Max(0, Array.IndexOf(candidates, session.Backend));
            for (var index = start; index < candidates.Length; index++)
            {
                var backend = candidates[index];
                try
                {
                    session ??= await VideoSession.OpenAsync(path, backend, adapter, timeout, token).ConfigureAwait(false);
                    if (!transportFailed && backend is DecodeBackend.Nvdec or DecodeBackend.D3D11Va)
                    {
                        try
                        {
                            var original = new VrTransform(StereoEye.None, VrProjection.None, 90, 0, 0, 0);
                            var video = session.Metadata.Video;
                            var scale = Math.Min(1, Math.Min(1280d / Math.Max(1, video.Width), 720d / Math.Max(1, video.Height)));
                            var width = Math.Max(1, (int)(video.Width * scale));
                            var height = Math.Max(1, (int)(video.Height * scale));
                            var native = backend == DecodeBackend.Nvdec
                                ? session.ExtractProjectedNvdecAsync(position, original, width, height, token, seekMode)
                                : session.ExtractProjectedD3D11Async(position, original, width, height, token, seekMode);
                            var source = await native.ConfigureAwait(false);
                            return new(session.Metadata, source, backend, session.DecoderName, session.BytesRead, true, frameSequence);
                        }
                        catch (Exception error) when (error is NotSupportedException or InvalidOperationException or
                            SharpGen.Runtime.SharpGenException or DllNotFoundException or EntryPointNotFoundException)
                        {
                            transportFailed = true;
                            report?.Invoke($"{backend} GPU transfer unavailable: {error.Message} Using the BGRA transfer path.");
                        }
                    }
                    var frame = await session.ExtractAsync(position, seekMode, 1280, 720, token).ConfigureAwait(false);
                    return new(session.Metadata, frame, backend, session.DecoderName, session.BytesRead, false, frameSequence);
                }
                catch (OperationCanceledException)
                {
                    Reset();
                    throw;
                }
                catch (Exception error) when (backend != DecodeBackend.Cpu && error is
                    IOException and not FileNotFoundException or NotSupportedException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
                {
                    last = error;
                    Reset();
                    var next = index + 1 < candidates.Length ? $"Trying {candidates[index + 1]}." : "No alternate decoder is enabled.";
                    report?.Invoke($"{backend}: {error.Message} {next}");
                }
                catch
                {
                    Reset();
                    throw;
                }
            }
            throw new InvalidOperationException("No configured decoder could extract a frame.", last);
        }
        finally { gate.Release(); }
    }

    public async Task<BgraFrame> ProjectRetainedAsync(FrameReadResult frame, VrTransform transform, int width, int height, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!frame.RetainedOnGpu || session is null || frame.Sequence != sequence)
                throw new InvalidOperationException("The requested GPU frame has been superseded.");
            return await session.ProjectRetainedAsync(transform, width, height, token).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    public async Task PlayAsync(FrameReadResult initial, TimeSpan start, Func<double> speed, Func<VrTransform> transform,
        Func<BgraFrame, VrTransform, BgraFrame> projectCpu, Action<FrameReadResult, BgraFrame> present, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (session is null || initial.Sequence != sequence)
                throw new InvalidOperationException("Select a video before playing.");
            await session.PlayAsync(start, speed, initial.RetainedOnGpu, transform, projectCpu,
                (original, corrected, bytes) => present(initial with { Frame = original, BytesRead = bytes }, corrected), token)
                .ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    public async Task ReleaseAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Reset();
            sequence++;
        }
        finally { gate.Release(); }
    }

    private void Reset()
    {
        session?.Dispose();
        session = null;
        transportFailed = false;
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            disposed = true;
            Reset();
        }
        finally { gate.Release(); }
    }
}
