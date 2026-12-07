using FFmpeg.AutoGen;
using System.Runtime.InteropServices;
using Vortice.DXGI;
using VRThumbnailMaker.Core.Models;
using VRThumbnailMaker.Media.FFmpeg;
using VRThumbnailMaker.Media.Rendering;

namespace VRThumbnailMaker.Media.Decoding;

public sealed unsafe partial class VideoSession : IDisposable
{
    private readonly object gate = new();
    private readonly TimeSpan timeout;
    private FileInput? input;
    private AVFormatContext* format;
    private AVCodecContext* decoder;
    private AVPacket* packet;
    private AVFrame* frame;
    private AVFrame* download;
    private SwsContext* scaler;
    private D3D11VrRenderer? nativeRenderer;
    private AVStream* stream;
    private GpuAdapter? gpuAdapter;
    private AVPixelFormat hardwareFormat = AVPixelFormat.AV_PIX_FMT_NONE;
    private AVCodecContext_get_format? selectFormat;
    private bool disposed;

    public VideoMetadata Metadata { get; private set; } = null!;
    public DecodeBackend Backend { get; }
    public string DecoderName { get; private set; } = "";
    public long BytesRead { get { lock (gate) return input?.BytesRead ?? 0; } }

    private VideoSession(DecodeBackend backend, TimeSpan timeout)
    {
        Backend = backend;
        this.timeout = timeout;
    }

    public static Task<VideoSession> OpenAsync(string path, DecodeBackend backend, GpuAdapter? adapter, TimeSpan timeout, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        return Task.Run(() =>
        {
            FfmpegRuntime.Initialize();
            var session = new VideoSession(backend, timeout);
            try
            {
                session.Run(token, () => { session.Open(Path.GetFullPath(path), adapter); return true; });
                return session;
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }, token);
    }

    private T Run<T>(CancellationToken cancellation, Func<T> action)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellation.ThrowIfCancellationRequested();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            budget.CancelAfter(timeout);
            input?.Begin(budget.Token);
            activeToken = budget.Token;
            activeBudget = budget;
            try
            {
                var result = action();
                budget.Token.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
            {
                throw new TimeoutException($"Media operation exceeded {timeout.TotalSeconds:g} seconds.", error);
            }
            finally { activeBudget = null; activeToken = default; input?.Begin(default); }
        }
    }

    private CancellationToken activeToken;
    private CancellationTokenSource? activeBudget;

    internal Task PlayAsync(TimeSpan start, Func<double> speed, bool gpu, Func<VrTransform> transform,
        Func<BgraFrame, VrTransform, BgraFrame> projectCpu, Action<BgraFrame, BgraFrame, long> present, CancellationToken token)
        => Task.Run(() => Run(token, () =>
        {
            var target = Seek(start);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            TimeSpan? first = null;
            double rate = 1;
            var source = Metadata.Video;
            var scale = Math.Min(1, Math.Min(960d / Math.Max(1, source.Width), 540d / Math.Max(1, source.Height)));
            var width = Math.Max(1, (int)(source.Width * scale));
            var height = Math.Max(1, (int)(source.Height * scale));
            var identity = new VrTransform(StereoEye.None, VrProjection.None, 90, 0, 0, 0);
            Decode(pts =>
            {
                if (pts + TimeSpan.FromTicks(1) < target) return false;
                activeBudget!.CancelAfter(timeout);
                var nextRate = speed();
                if (first is null || Math.Abs(nextRate - rate) > .0001)
                {
                    first = pts;
                    rate = nextRate;
                    clock.Restart();
                }
                var due = (pts - first.Value) / rate;
                if (clock.Elapsed - due > TimeSpan.FromMilliseconds(150)) return false;
                var wait = due - clock.Elapsed;
                if (wait > TimeSpan.Zero && activeToken.WaitHandle.WaitOne(wait))
                    activeToken.ThrowIfCancellationRequested();

                var original = !gpu ? ConvertFrame(pts, width, height) :
                    Backend == DecodeBackend.Nvdec ? ProjectCudaFrame(pts, identity, width, height)
                    : ProjectD3D11Frame(pts, identity, width, height);
                BgraFrame corrected;
                var view = transform();
                var size = view.PreviewSize;
                if (gpu && Backend == DecodeBackend.D3D11Va)
                {
                    var native = GetD3D11Context();
                    native->Lock(native->LockContext);
                    try { corrected = nativeRenderer!.Render(view, size.Width, size.Height); }
                    finally { native->Unlock(native->LockContext); }
                }
                else
                    corrected = gpu ? nativeRenderer!.Render(view, size.Width, size.Height) : projectCpu(original, view);
                present(original, corrected, input!.BytesRead);
                return false;
            });
            return true;
        }), token);

    private void Open(string path, GpuAdapter? adapter)
    {
        gpuAdapter = adapter;
        input = new FileInput(path);
        input.Begin(activeToken);
        format = ffmpeg.avformat_alloc_context();
        if (format == null) throw new OutOfMemoryException();
        input.Attach(format);
        format->probesize = 8 * 1024 * 1024;
        format->max_analyze_duration = 3 * ffmpeg.AV_TIME_BASE;
        var opened = format;
        // The file is already open through custom AVIO. Give demuxers a neutral URL for format probing.
        var result = ffmpeg.avformat_open_input(&opened, "input" + Path.GetExtension(path), null, null);
        format = opened;
        input.Check(result, "Open video");
        input.Check(ffmpeg.avformat_find_stream_info(format, null), "Read stream info");
        var index = ffmpeg.av_find_best_stream(format, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
        input.Check(index, "Select video stream");
        stream = format->streams[index];
        Metadata = ReadMetadata(path, index);

        var codec = HardwareDecoder.Find(stream->codecpar->codec_id, Backend);
        if (codec == null) throw new NotSupportedException($"No {Backend} decoder for {Metadata.Video.Codec}.");
        DecoderName = FfmpegRuntime.Text(codec->name);
        decoder = ffmpeg.avcodec_alloc_context3(codec);
        if (decoder == null) throw new OutOfMemoryException();
        FfmpegRuntime.Check(ffmpeg.avcodec_parameters_to_context(decoder, stream->codecpar), "Read codec parameters");
        decoder->pkt_timebase = stream->time_base;

        if (Backend != DecodeBackend.Cpu)
        {
            hardwareFormat = HardwareDecoder.FindPixelFormat(codec, HardwareDecoder.DeviceType(Backend));
            if (hardwareFormat == AVPixelFormat.AV_PIX_FMT_NONE)
                throw new NotSupportedException($"Decoder {DecoderName} does not expose {Backend} hardware frame output.");
            decoder->hw_device_ctx = HardwareDecoder.Create(Backend, adapter);
            selectFormat = SelectFormat;
            decoder->get_format = selectFormat;
        }
        FfmpegRuntime.Check(ffmpeg.avcodec_open2(decoder, codec, null), $"Open {DecoderName} ({Backend})");
        packet = ffmpeg.av_packet_alloc();
        frame = ffmpeg.av_frame_alloc();
        download = ffmpeg.av_frame_alloc();
        if (packet == null || frame == null || download == null) throw new OutOfMemoryException();
    }

    private AVPixelFormat SelectFormat(AVCodecContext* _, AVPixelFormat* formats)
    {
        for (var current = formats; *current != AVPixelFormat.AV_PIX_FMT_NONE; current++)
            if (*current == hardwareFormat) return hardwareFormat;
        return AVPixelFormat.AV_PIX_FMT_NONE;
    }

    private VideoMetadata ReadMetadata(string path, int index)
    {
        var streams = new List<MediaStream>();
        for (var i = 0; i < format->nb_streams; i++)
        {
            var item = format->streams[i];
            var parameters = item->codecpar;
            var isVideo = parameters->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO;
            var rate = isVideo ? ffmpeg.av_guess_frame_rate(format, item, null) : default;
            var pixel = isVideo ? (AVPixelFormat)parameters->format : AVPixelFormat.AV_PIX_FMT_NONE;
            var description = ffmpeg.av_pix_fmt_desc_get(pixel);
            var bitDepth = parameters->bits_per_raw_sample;
            if (bitDepth == 0 && description != null && description->nb_components > 0)
                bitDepth = description->comp[0].depth;
            var side = ffmpeg.av_packet_side_data_get(parameters->coded_side_data, parameters->nb_coded_side_data,
                AVPacketSideDataType.AV_PKT_DATA_DISPLAYMATRIX);
            double? rotation = side != null && side->size >= 36 ? ffmpeg.av_display_rotation_get(*(int_array9*)side->data) : null;
            if (rotation is { } angle && !double.IsFinite(angle)) rotation = null;
            var tags = new Dictionary<string, string>(FfmpegRuntime.Tags(item->metadata), StringComparer.OrdinalIgnoreCase);
            for (var sideIndex = 0; sideIndex < parameters->nb_coded_side_data; sideIndex++)
            {
                var data = parameters->coded_side_data[sideIndex];
                // FFmpeg 7.1 starts these side-data structs with a 32-bit enum.
                if (data.type == AVPacketSideDataType.AV_PKT_DATA_SPHERICAL && data.size >= sizeof(int))
                    tags["spherical_projection_code"] = (*(int*)data.data).ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (data.type == AVPacketSideDataType.AV_PKT_DATA_STEREO3D && data.size >= sizeof(int))
                    tags["stereo_layout_code"] = (*(int*)data.data).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            streams.Add(new(i, parameters->codec_type.ToString().Replace("AVMEDIA_TYPE_", ""),
                ffmpeg.avcodec_get_name(parameters->codec_id), ffmpeg.avcodec_profile_name(parameters->codec_id, parameters->profile),
                parameters->width, parameters->height, rate.den == 0 ? 0 : ffmpeg.av_q2d(rate), parameters->bit_rate,
                isVideo ? ffmpeg.av_get_pix_fmt_name(pixel) : null, bitDepth,
                isVideo ? ffmpeg.av_color_space_name(parameters->color_space) : null,
                isVideo ? ffmpeg.av_color_range_name(parameters->color_range) : null,
                parameters->sample_rate, parameters->ch_layout.nb_channels, rotation, tags));
        }
        var duration = stream->duration > 0 ? stream->duration * ffmpeg.av_q2d(stream->time_base)
            : format->duration > 0 ? format->duration / (double)ffmpeg.AV_TIME_BASE : (double?)null;
        return new(path, input!.Length, duration is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
            format->bit_rate, index, streams, FfmpegRuntime.Tags(format->metadata));
    }

    public Task<BgraFrame> ExtractAsync(TimeSpan time, FrameSeekMode mode, int maxWidth, int maxHeight, CancellationToken token = default)
        => Task.Run(() => Run(token, () => Extract(time, mode, maxWidth, maxHeight)), token);

    public Task<BgraFrame> ExtractProjectedD3D11Async(TimeSpan time, VrTransform transform, int width, int height, CancellationToken token = default,
        FrameSeekMode mode = FrameSeekMode.AtOrAfter)
        => ExtractProjectedAsync(time, transform, width, height, DecodeBackend.D3D11Va, token, mode);

    public Task<BgraFrame> ExtractProjectedNvdecAsync(TimeSpan time, VrTransform transform, int width, int height, CancellationToken token = default,
        FrameSeekMode mode = FrameSeekMode.AtOrAfter)
        => ExtractProjectedAsync(time, transform, width, height, DecodeBackend.Nvdec, token, mode);

    internal Task<BgraFrame> ProjectRetainedAsync(VrTransform transform, int width, int height, CancellationToken token)
        => Task.Run(() => Run(token, () =>
        {
            if (nativeRenderer is null) throw new InvalidOperationException("No retained GPU source frame.");
            if (Backend != DecodeBackend.D3D11Va) return nativeRenderer.Render(transform, width, height);
            var native = GetD3D11Context();
            native->Lock(native->LockContext);
            try { return nativeRenderer.Render(transform, width, height); }
            finally { native->Unlock(native->LockContext); }
        }), token);

    private Task<BgraFrame> ExtractProjectedAsync(TimeSpan time, VrTransform transform, int width, int height,
        DecodeBackend required, CancellationToken token, FrameSeekMode mode)
        => Task.Run(() => Run(token, () =>
        {
            if (Backend != required) throw new NotSupportedException($"A {required} decoder session is required.");
            return DecodeAt(time, mode, pts => Backend == DecodeBackend.D3D11Va
                ? ProjectD3D11Frame(pts, transform, width, height)
                : ProjectCudaFrame(pts, transform, width, height));
        }), token);

    private BgraFrame ProjectCudaFrame(TimeSpan pts, VrTransform transform, int width, int height)
    {
        CheckSdr();
        if (gpuAdapter is null) throw new NotSupportedException("CUDA–D3D11 sharing requires an explicit DXGI adapter.");
        var deviceContext = (AVHWDeviceContext*)decoder->hw_device_ctx->data;
        var cudaContext = *(nint*)deviceContext->hwctx; // AVCUDADeviceContext.cuda_ctx
        var decoded = (AVHWFramesContext*)frame->hw_frames_ctx->data;
        if (decoded->sw_format is not (AVPixelFormat.AV_PIX_FMT_NV12 or AVPixelFormat.AV_PIX_FMT_P010LE))
            throw new NotSupportedException($"CUDA plane format {decoded->sw_format} is not supported.");
        var (kr, kb) = frame->colorspace switch
        {
            AVColorSpace.AVCOL_SPC_BT470BG or AVColorSpace.AVCOL_SPC_SMPTE170M => (.299f, .114f),
            AVColorSpace.AVCOL_SPC_BT2020_NCL or AVColorSpace.AVCOL_SPC_BT2020_CL => (.2627f, .0593f),
            _ => (.2126f, .0722f)
        };
        try
        {
            nativeRenderer ??= new D3D11VrRenderer(gpuAdapter);
            nativeRenderer.UploadCudaPlanes(cudaContext, (nuint)frame->data[0], frame->linesize[0],
                (nuint)frame->data[1], frame->linesize[1], frame->width, frame->height,
                decoded->sw_format == AVPixelFormat.AV_PIX_FMT_P010LE, frame->color_range == AVColorRange.AVCOL_RANGE_JPEG, kr, kb, pts);
            return nativeRenderer.Render(transform, width, height);
        }
        catch
        {
            nativeRenderer?.Dispose();
            nativeRenderer = null;
            throw;
        }
    }

    private void CheckSdr()
    {
        if (frame->color_trc is AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084 or AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67)
            throw new NotSupportedException("GPU texture projection does not yet tone-map HDR input.");
    }

    private BgraFrame ProjectD3D11Frame(TimeSpan pts, VrTransform transform, int width, int height)
    {
        CheckSdr();
        var native = GetD3D11Context();
        if (frame->data[0] == null) throw new InvalidOperationException("Invalid D3D11VA decoded surface.");

        var full = frame->color_range == AVColorRange.AVCOL_RANGE_JPEG;
        var color = frame->colorspace switch
        {
            AVColorSpace.AVCOL_SPC_BT470BG or AVColorSpace.AVCOL_SPC_SMPTE170M => full
                ? ColorSpaceType.YcbcrFullG22LeftP601 : ColorSpaceType.YcbcrStudioG22LeftP601,
            AVColorSpace.AVCOL_SPC_BT2020_NCL or AVColorSpace.AVCOL_SPC_BT2020_CL => full
                ? ColorSpaceType.YcbcrFullG22LeftP2020 : ColorSpaceType.YcbcrStudioG22LeftP2020,
            _ => full ? ColorSpaceType.YcbcrFullG22LeftP709 : ColorSpaceType.YcbcrStudioG22LeftP709
        };
        native->Lock(native->LockContext);
        try
        {
            nativeRenderer ??= new D3D11VrRenderer(native->Device);
            nativeRenderer.UploadDecoderTexture((nint)frame->data[0], checked((uint)(nuint)frame->data[1]),
                frame->width, frame->height, color, pts);
            return nativeRenderer.Render(transform, width, height);
        }
        catch
        {
            nativeRenderer?.Dispose();
            nativeRenderer = null;
            throw;
        }
        finally { native->Unlock(native->LockContext); }
    }

    private D3D11VideoContextHeader* GetD3D11Context()
    {
        var deviceContext = (AVHWDeviceContext*)decoder->hw_device_ctx->data;
        var native = (D3D11VideoContextHeader*)deviceContext->hwctx;
        if (native == null || native->Device == 0 || native->Lock == null || native->Unlock == null)
            throw new InvalidOperationException("Invalid D3D11VA device.");
        return native;
    }

    // Public AVD3D11VADeviceContext prefix from FFmpeg 7.1 hwcontext_d3d11va.h.
    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11VideoContextHeader
    {
        public nint Device, DeviceContext, VideoDevice, VideoContext;
        public delegate* unmanaged[Cdecl]<void*, void> Lock, Unlock;
        public void* LockContext;
    }

    public Task ExtractManyAsync(IEnumerable<TimeSpan> positions, FrameSeekMode mode, int maxWidth, int maxHeight,
        Action<BgraFrame> consume, CancellationToken token = default)
        => Task.Run(() =>
        {
            foreach (var position in positions)
                Run(token, () => { consume(Extract(position, mode, maxWidth, maxHeight)); return true; });
        }, token);

    public Task ExtractClipAsync(TimeSpan start, TimeSpan duration, double fps, int maxWidth, int maxHeight,
        Action<BgraFrame> consume, CancellationToken token = default)
    {
        if (start < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(start));
        if (duration <= TimeSpan.Zero || TimeSpan.MaxValue - start < duration) throw new ArgumentOutOfRangeException(nameof(duration));
        if (!double.IsFinite(fps) || fps is < 1 or > 240) throw new ArgumentOutOfRangeException(nameof(fps));
        ArgumentNullException.ThrowIfNull(consume);
        return Task.Run(() => Run(token, () =>
        {
            var limit = start + duration;
            Seek(start);
            var next = start;
            var step = TimeSpan.FromSeconds(1 / fps);
            Decode((pts) =>
            {
                if (pts >= limit) return true;
                if (pts < next) return false;
                consume(ConvertFrame(pts, maxWidth, maxHeight));
                do { next += step; } while (next <= pts);
                return false;
            });
            return true;
        }), token);
    }

    private long StartPts => stream->start_time == ffmpeg.AV_NOPTS_VALUE ? 0 : stream->start_time;

    private TimeSpan Seek(TimeSpan time)
    {
        var end = Metadata.Duration;
        if (time < TimeSpan.Zero) time = TimeSpan.Zero;
        if (end.HasValue && end.Value > TimeSpan.Zero)
        {
            var last = end.Value - TimeSpan.FromSeconds(1 / Math.Max(Metadata.Video.FramesPerSecond, 1));
            if (time > last) time = last > TimeSpan.Zero ? last : TimeSpan.Zero;
        }

        var timestamp = StartPts + (long)Math.Floor(time.TotalSeconds / ffmpeg.av_q2d(stream->time_base) + 1e-7);
        input!.Check(ffmpeg.av_seek_frame(format, stream->index, timestamp, ffmpeg.AVSEEK_FLAG_BACKWARD), "Seek video");
        ffmpeg.avcodec_flush_buffers(decoder);
        return time;
    }

    private BgraFrame Extract(TimeSpan time, FrameSeekMode mode, int maxWidth, int maxHeight)
        => DecodeAt(time, mode, pts => ConvertFrame(pts, maxWidth, maxHeight));

    private BgraFrame DecodeAt(TimeSpan time, FrameSeekMode mode, Func<TimeSpan, BgraFrame> render)
    {
        if (mode == FrameSeekMode.Previous && time > TimeSpan.Zero)
        {
            Seek(time - TimeSpan.FromTicks(2));
            var prior = ffmpeg.av_frame_alloc();
            if (prior == null) throw new OutOfMemoryException();
            TimeSpan? last = null;
            try
            {
                Decode(pts =>
                {
                    if (pts + TimeSpan.FromTicks(1) >= time) return true;
                    ffmpeg.av_frame_unref(prior);
                    FfmpegRuntime.Check(ffmpeg.av_frame_ref(prior, frame), "Retain previous frame");
                    last = pts;
                    return false;
                });
                if (last is { } timestamp)
                {
                    ffmpeg.av_frame_move_ref(frame, prior);
                    try { return render(timestamp); }
                    finally { ffmpeg.av_frame_unref(frame); }
                }
            }
            finally
            {
                var owned = prior;
                ffmpeg.av_frame_free(&owned);
            }
        }

        var target = Seek(time);
        BgraFrame? result = null;
        Decode(pts =>
        {
            if (mode != FrameSeekMode.Keyframe && pts + TimeSpan.FromTicks(1) < target) return false;
            result = render(pts);
            return true;
        });
        return result ?? throw new EndOfStreamException($"No decoded frame at {target}.");
    }

    private sealed class InvalidVideoPacket() : IOException("The decoder rejected invalid video data.");

    private void Decode(Func<TimeSpan, bool> consume, bool identifyInvalidPackets = false)
    {
        try
        {
            while (true)
            {
                activeToken.ThrowIfCancellationRequested();
                var read = ffmpeg.av_read_frame(format, packet);
                if (read == ffmpeg.AVERROR_EOF)
                {
                    input!.Check(0, "Read packets");
                    FfmpegRuntime.Check(ffmpeg.avcodec_send_packet(decoder, null), "Drain decoder");
                    ReceiveFrames(consume);
                    return;
                }
                input!.Check(read, "Read packet");
                if (packet->stream_index == stream->index)
                {
                    var sent = ffmpeg.avcodec_send_packet(decoder, packet);
                    if (identifyInvalidPackets && sent == ffmpeg.AVERROR_INVALIDDATA)
                        throw new InvalidVideoPacket();
                    FfmpegRuntime.Check(sent, "Send video packet");
                    if (ReceiveFrames(consume, identifyInvalidPackets)) return;
                }
                ffmpeg.av_packet_unref(packet);
            }
        }
        finally { ffmpeg.av_packet_unref(packet); }
    }

    private bool ReceiveFrames(Func<TimeSpan, bool> consume, bool identifyInvalidPackets = false)
    {
        while (true)
        {
            activeToken.ThrowIfCancellationRequested();
            var result = ffmpeg.avcodec_receive_frame(decoder, frame);
            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) || result == ffmpeg.AVERROR_EOF) return false;
            if (identifyInvalidPackets && result == ffmpeg.AVERROR_INVALIDDATA) throw new InvalidVideoPacket();
            FfmpegRuntime.Check(result, "Decode frame");
            try
            {
                if (Backend != DecodeBackend.Cpu && ((AVPixelFormat)frame->format != hardwareFormat || frame->hw_frames_ctx == null))
                    throw new InvalidOperationException($"Decoder did not return a {Backend} hardware frame.");
                var pts = frame->best_effort_timestamp;
                if (pts != ffmpeg.AV_NOPTS_VALUE &&
                    consume(TimeSpan.FromSeconds((pts - (double)StartPts) * ffmpeg.av_q2d(stream->time_base))))
                    return true;
            }
            finally { ffmpeg.av_frame_unref(frame); }
        }
    }

    private BgraFrame ConvertFrame(TimeSpan pts, int maxWidth, int maxHeight)
    {
        if (maxWidth is < 1 or > 8192 || maxHeight is < 1 or > 8192)
            throw new ArgumentOutOfRangeException(nameof(maxWidth), "Frame limits must be 1–8192.");
        var source = frame;
        try
        {
            if (Backend != DecodeBackend.Cpu)
            {
                FfmpegRuntime.Check(ffmpeg.av_hwframe_transfer_data(download, frame, 0), "Download hardware frame");
                source = download;
            }
            var ratio = Math.Min(1, Math.Min((double)maxWidth / source->width, (double)maxHeight / source->height));
            var width = Math.Max(1, (int)(source->width * ratio));
            var height = Math.Max(1, (int)(source->height * ratio));
            scaler = ffmpeg.sws_getCachedContext(scaler, source->width, source->height, (AVPixelFormat)source->format,
                width, height, AVPixelFormat.AV_PIX_FMT_BGRA, ffmpeg.SWS_BILINEAR, null, null, null);
            if (scaler == null) throw new InvalidOperationException("Cannot create FFmpeg pixel converter.");
            var colorspace = frame->colorspace switch
            {
                AVColorSpace.AVCOL_SPC_BT709 => ffmpeg.SWS_CS_ITU709,
                AVColorSpace.AVCOL_SPC_BT2020_NCL or AVColorSpace.AVCOL_SPC_BT2020_CL => ffmpeg.SWS_CS_BT2020,
                _ => ffmpeg.SWS_CS_DEFAULT
            };
            var coefficients = *(int_array4*)ffmpeg.sws_getCoefficients(colorspace);
            FfmpegRuntime.Check(ffmpeg.sws_setColorspaceDetails(scaler, coefficients, frame->color_range == AVColorRange.AVCOL_RANGE_JPEG ? 1 : 0,
                coefficients, 1, 0, 1 << 16, 1 << 16), "Configure frame colorspace");
            var pixels = new byte[checked(width * height * 4)];
            fixed (byte* output = pixels)
            {
                byte_ptrArray4 data = default;
                int_array4 lines = default;
                data[0] = output;
                lines[0] = width * 4;
                var result = ffmpeg.sws_scale(scaler, source->data, source->linesize, 0, source->height, data, lines);
                FfmpegRuntime.Check(result, "Convert frame to BGRA");
                if (result != height) throw new IOException("FFmpeg produced an incomplete frame.");
            }
            return new(width, height, pts, pixels);
        }
        finally { ffmpeg.av_frame_unref(download); }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            nativeRenderer?.Dispose();
            if (scaler != null) ffmpeg.sws_freeContext(scaler);
            var ownedFrame = frame;
            var ownedDownload = download;
            var ownedPacket = packet;
            var ownedDecoder = decoder;
            var ownedFormat = format;
            if (ownedFrame != null) ffmpeg.av_frame_free(&ownedFrame);
            if (ownedDownload != null) ffmpeg.av_frame_free(&ownedDownload);
            if (ownedPacket != null) ffmpeg.av_packet_free(&ownedPacket);
            if (ownedDecoder != null) ffmpeg.avcodec_free_context(&ownedDecoder);
            if (ownedFormat != null) ffmpeg.avformat_close_input(&ownedFormat);
            input?.Dispose();
        }
    }
}
