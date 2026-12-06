using FFmpeg.AutoGen;
using VRThumbnailMaker.Media.FFmpeg;
using VRThumbnailMaker.Media.Thumbnails;

namespace VRThumbnailMaker.Media.Encoding;

public static unsafe class AnimationEncoder
{
    private static readonly Lazy<IReadOnlyDictionary<(string Codec, bool Gpu), IReadOnlyList<string>>> Capabilities =
        new(ProbeAvailable);

    public static void Detect() => _ = Capabilities.Value;

    private static IReadOnlyDictionary<(string Codec, bool Gpu), IReadOnlyList<string>> ProbeAvailable()
    {
        var detected = new Dictionary<(string Codec, bool Gpu), IReadOnlyList<string>>();
        foreach (var codec in new[] { "H.264", "HEVC", "AV1" })
            foreach (var gpu in new[] { true, false })
                detected[(codec, gpu)] = Probe(codec, gpu);
        return detected;
    }

    public static string[] Available(string codec, string device, bool cpuFallback)
    {
        if (!Capabilities.IsValueCreated) return [];
        var detected = Capabilities.Value;
        var gpu = detected.GetValueOrDefault((codec, true)) ?? [];
        var cpu = detected.GetValueOrDefault((codec, false)) ?? [];
        return device switch
        {
            "GPU" => gpu.ToArray(),
            "CPU" => cpu.ToArray(),
            _ => cpuFallback ? [.. gpu, .. cpu] : gpu.ToArray()
        };
    }
    private static string[] Names(string codec, bool gpu) => (codec, gpu) switch
    {
        ("H.264", true) => ["h264_nvenc", "h264_qsv", "h264_amf"],
        ("HEVC", true) => ["hevc_nvenc", "hevc_qsv", "hevc_amf"],
        ("AV1", true) => ["av1_nvenc", "av1_qsv", "av1_amf"],
        ("H.264", false) => ["libx264", "libopenh264"],
        ("HEVC", false) => ["libx265"],
        ("AV1", false) => ["libsvtav1", "libaom-av1"],
        _ => []
    };

    public static IReadOnlyList<string> Probe(string codec, bool gpu)
    {
        FfmpegRuntime.Initialize();
        var ready = new List<string>();
        foreach (var name in Names(codec, gpu))
        {
            try
            {
                const int width = 320;
                const int height = 180;
                using var encoder = new Encoder(name, width, height, 12, false, "Quality", 23, 2000, "Balanced");
                var sample = new Core.Models.BgraFrame(width, height, TimeSpan.Zero, new byte[width * height * 4]);
                for (var frame = 0; frame < 6; frame++) encoder.Write(sample, frame, 1, 256, "None");
                encoder.Flush();
                if (encoder.PacketCount > 0) ready.Add(name);
            }
            catch (Exception error) when (error is NotSupportedException or InvalidOperationException or IOException) { }
        }
        return ready;
    }

    public static string Encode(string path, ThumbnailPlan plan, Func<IEnumerable<WebpFrame>> frames,
        IReadOnlyList<string> availableEncoders, Action<string> fallback, CancellationToken token)
    {
        var options = plan.Options;
        var gif = options.Format == AnimationFormat.Gif;
        if (!gif && (plan.Width % 2 != 0 || plan.Height % 2 != 0))
            throw new ArgumentException("MP4 width and height must be even.");
        if (gif ? options.GifColors is < 16 or > 256 : options.Fps is < 1 or > 60 ||
            (options.RateMode == "Bitrate" ? options.Bitrate is < 100 or > 100000 : options.VideoQuality is < 0 or > 51))
            throw new ArgumentException("Check FPS, video quality, bitrate and GIF color count.");
        var requested = options.Encoder == "Automatic" ? availableEncoders
            : availableEncoders.Where(name => name == options.Encoder).ToArray();
        IReadOnlyList<string> candidates = gif ? ["gif"] : requested;
        var total = plan.Frames.Sum(frame => (long)frame.DurationMilliseconds);
        if (total > 600_000) throw new ArgumentException("GIF and MP4 previews are limited to ten minutes.");
        Exception? lastError = null;
        foreach (var name in candidates)
        {
            token.ThrowIfCancellationRequested();
            Encoder encoder;
            try
            {
                encoder = new(name, plan.Width, plan.Height, gif ? Math.Clamp(options.Fps, 1, 60) : options.Fps, gif, options.RateMode,
                    options.VideoQuality, options.Bitrate, options.Speed);
            }
            catch (Exception error) when (error is NotSupportedException or InvalidOperationException or IOException)
            {
                lastError = error;
                fallback($"{name} unavailable. Trying another encoder. {error.Message}");
                continue;
            }
            try
            {
                using var owned = encoder;
                encoder.Open(path, options.Loop);
                long elapsed = 0;
                long ticks = 0;
                long lastDuration = 0;
                foreach (var frame in frames())
                {
                    token.ThrowIfCancellationRequested();
                    elapsed += frame.DurationMilliseconds;
                    var end = gif ? Math.Max(ticks + 1, (elapsed + 5) / 10)
                        : Math.Max(ticks + 1, (elapsed * options.Fps + 500) / 1000);
                    if (gif)
                        encoder.Write(frame.Image, ticks, end - ticks, options.GifColors, options.GifDither);
                    else
                        for (var position = ticks; position < end; position++)
                        {
                            token.ThrowIfCancellationRequested();
                            encoder.Write(frame.Image, position, 1, 0, "");
                        }
                    lastDuration = end - ticks;
                    ticks = end;
                }
                encoder.Flush();
                token.ThrowIfCancellationRequested();
                if (gif) _ = ffmpeg.av_opt_set_int(encoder.container->priv_data, "final_delay", lastDuration, 0);
                FfmpegRuntime.Check(ffmpeg.av_write_trailer(encoder.container), "Finalize animation");
                return name;
            }
            catch (CodecFailure error) when (!gif)
            {
                lastError = error;
                fallback($"{name} unavailable. Trying another encoder. {error.Message}");
            }
        }
        throw new NotSupportedException("No available encoder can create this output.", lastError);
    }

    private sealed class CodecFailure(string message, Exception cause) : IOException(message, cause);

    private static void CheckCodec(int code, string operation)
    {
        try { FfmpegRuntime.Check(code, operation); }
        catch (IOException error) { throw new CodecFailure(error.Message, error); }
    }

    private sealed class Encoder : IDisposable
    {
        internal AVFormatContext* container;
        private AVCodecContext* codec;
        private AVFrame* frame;
        private AVPacket* packet;
        private AVStream* stream;
        private SwsContext* converter;
        private readonly bool gif;
        private readonly int initialStride;
        internal int PacketCount { get; private set; }

        internal Encoder(string name, int width, int height, int fps, bool gif, string mode, int quality, int bitrate, string speed)
        {
            this.gif = gif;
            FfmpegRuntime.Initialize();
            var definition = ffmpeg.avcodec_find_encoder_by_name(name);
            if (definition == null) throw new NotSupportedException($"FFmpeg encoder is missing: {name}");
            try
            {
                codec = ffmpeg.avcodec_alloc_context3(definition);
                frame = ffmpeg.av_frame_alloc();
                packet = ffmpeg.av_packet_alloc();
                if (codec == null || frame == null || packet == null) throw new OutOfMemoryException();
                codec->width = width;
                codec->height = height;
                codec->time_base = new() { num = 1, den = gif ? 100 : fps };
                codec->framerate = new() { num = fps, den = 1 };
                codec->thread_count = 2;
                codec->pix_fmt = gif ? AVPixelFormat.AV_PIX_FMT_PAL8 :
                    name.EndsWith("_qsv", StringComparison.Ordinal) ? AVPixelFormat.AV_PIX_FMT_NV12 : AVPixelFormat.AV_PIX_FMT_YUV420P;
                if (!gif)
                {
                    codec->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
                    codec->gop_size = fps * 2;
                    if (mode == "Bitrate" || name == "libopenh264") codec->bit_rate = bitrate * 1000L;
                    else
                    {
                        if (name.EndsWith("_nvenc", StringComparison.Ordinal))
                            _ = ffmpeg.av_opt_set(codec->priv_data, "rc", "vbr", 0);
                        if (name.EndsWith("_amf", StringComparison.Ordinal))
                        {
                            _ = ffmpeg.av_opt_set(codec->priv_data, "rc", "cqp", 0);
                            _ = ffmpeg.av_opt_set_int(codec->priv_data, "qp_i", quality, 0);
                            _ = ffmpeg.av_opt_set_int(codec->priv_data, "qp_p", quality, 0);
                        }
                        var key = name.EndsWith("_nvenc", StringComparison.Ordinal) ? "cq" : "crf";
                        if (ffmpeg.av_opt_set_int(codec->priv_data, key, quality, 0) < 0)
                        {
                            codec->global_quality = quality;
                            codec->flags |= ffmpeg.AV_CODEC_FLAG_QSCALE;
                        }
                    }
                    var preset = name.EndsWith("_nvenc", StringComparison.Ordinal)
                        ? speed == "Fast" ? "p2" : speed == "Slow" ? "p6" : "p4"
                        : name == "libsvtav1" ? speed == "Fast" ? "10" : speed == "Slow" ? "6" : "8"
                        : speed == "Fast" ? "veryfast" : speed == "Slow" ? "slow" : "medium";
                    _ = ffmpeg.av_opt_set(codec->priv_data, "preset", preset, 0);
                    if (name.EndsWith("_amf", StringComparison.Ordinal))
                        _ = ffmpeg.av_opt_set(codec->priv_data, "quality", speed == "Fast" ? "speed" : speed == "Slow" ? "quality" : "balanced", 0);
                    if (name == "libx265") _ = ffmpeg.av_opt_set(codec->priv_data, "x265-params", "pools=2:log-level=error", 0);
                    if (name == "libsvtav1") _ = ffmpeg.av_opt_set(codec->priv_data, "svtav1-params", "lp=2", 0);
                    if (name == "libaom-av1") _ = ffmpeg.av_opt_set_int(codec->priv_data, "cpu-used",
                        speed == "Fast" ? 8 : speed == "Slow" ? 4 : 6, 0);
                }
                FfmpegRuntime.Check(ffmpeg.avcodec_open2(codec, definition, null), $"Open {name}");
                frame->width = width;
                frame->height = height;
                frame->format = (int)codec->pix_fmt;
                // Match the native alignment used when av_frame_make_writable replaces a retained frame.
                FfmpegRuntime.Check(ffmpeg.av_frame_get_buffer(frame, 0), "Allocate animation frame");
                initialStride = frame->linesize[0];
                if (!gif)
                    converter = ffmpeg.sws_getContext(width, height, AVPixelFormat.AV_PIX_FMT_BGRA, width, height, codec->pix_fmt,
                        ffmpeg.SWS_BILINEAR, null, null, null);
                if (!gif && converter == null) throw new NotSupportedException("Cannot convert pixels for the selected encoder.");
            }
            catch { Dispose(); throw; }
        }

        internal void Open(string path, bool loop)
        {
            AVFormatContext* output = null;
            FfmpegRuntime.Check(ffmpeg.avformat_alloc_output_context2(&output, null, gif ? "gif" : "mp4", path), "Allocate animation container");
            container = output;
            stream = ffmpeg.avformat_new_stream(container, null);
            if (stream == null) throw new OutOfMemoryException();
            stream->time_base = codec->time_base;
            FfmpegRuntime.Check(ffmpeg.avcodec_parameters_from_context(stream->codecpar, codec), "Set video stream parameters");
            if (codec->codec_id == AVCodecID.AV_CODEC_ID_HEVC)
                stream->codecpar->codec_tag = (uint)('h' | 'v' << 8 | 'c' << 16 | '1' << 24);
            FfmpegRuntime.Check(ffmpeg.avio_open(&output->pb, path, ffmpeg.AVIO_FLAG_WRITE), "Open animation output");
            AVDictionary* options = null;
            try
            {
                if (gif) ffmpeg.av_dict_set(&options, "loop", loop ? "0" : "-1", 0);
                else
                {
                    ffmpeg.av_dict_set(&options, "movflags", "+faststart", 0);
                    ffmpeg.av_dict_set(&output->metadata, "comment", "VRThumbnailMaker animation", 0);
                }
                FfmpegRuntime.Check(ffmpeg.avformat_write_header(container, &options), "Write animation header");
            }
            finally { ffmpeg.av_dict_free(&options); }
        }

        internal void Write(Core.Models.BgraFrame input, long pts, long duration, int colors, string dither)
        {
            if (input.Width != frame->width || input.Height != frame->height ||
                input.Pixels.Length != checked(input.Stride * input.Height))
                throw new InvalidDataException("Frame dimensions or pixel data do not match the animation encoder.");
            FfmpegRuntime.Check(ffmpeg.av_frame_make_writable(frame), "Make animation frame writable");
            // FFmpeg 7.1 GIF keeps its palette-remapping buffer across frames.
            if (gif && (frame->linesize[0] != initialStride || initialStride < input.Width || frame->data[1] == null))
                throw new InvalidDataException("The GIF palette frame layout changed during encoding.");
            if (gif) GifPalette.Map(input, frame, colors, dither == "Bayer");
            else
            {
                fixed (byte* pixels = input.Pixels)
                {
                    byte_ptrArray4 data = default;
                    int_array4 lines = default;
                    data[0] = pixels; lines[0] = input.Stride;
                    FfmpegRuntime.Check(ffmpeg.sws_scale(converter, data, lines, 0, input.Height, frame->data, frame->linesize), "Convert animation frame");
                }
            }
            frame->pts = pts;
            frame->duration = duration;
            CheckCodec(ffmpeg.avcodec_send_frame(codec, frame), "Send animation frame");
            Drain();
        }

        internal void Flush()
        {
            CheckCodec(ffmpeg.avcodec_send_frame(codec, null), "Flush animation encoder");
            Drain();
        }

        private void Drain()
        {
            while (true)
            {
                var code = ffmpeg.avcodec_receive_packet(codec, packet);
                if (code == ffmpeg.AVERROR(11) || code == ffmpeg.AVERROR_EOF) return;
                CheckCodec(code, "Receive animation packet");
                try
                {
                    PacketCount++;
                    if (stream == null) continue;
                    if (!gif && packet->duration <= 0) packet->duration = 1;
                    ffmpeg.av_packet_rescale_ts(packet, codec->time_base, stream->time_base);
                    packet->stream_index = stream->index;
                    FfmpegRuntime.Check(ffmpeg.av_interleaved_write_frame(container, packet), "Write animation packet");
                }
                finally { ffmpeg.av_packet_unref(packet); }
            }
        }

        public void Dispose()
        {
            if (container != null)
            {
                var output = container;
                if (output->pb != null) ffmpeg.avio_closep(&output->pb);
                ffmpeg.avformat_free_context(output);
            }
            if (converter != null) ffmpeg.sws_freeContext(converter);
            var ownedCodec = codec;
            var ownedFrame = frame;
            var ownedPacket = packet;
            ffmpeg.av_packet_free(&ownedPacket);
            ffmpeg.av_frame_free(&ownedFrame);
            ffmpeg.avcodec_free_context(&ownedCodec);
        }
    }
}
