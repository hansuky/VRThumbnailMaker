using System.Buffers.Binary;
using FFmpeg.AutoGen;
using VRThumbnailMaker.Core.Models;
using VRThumbnailMaker.Media.FFmpeg;

namespace VRThumbnailMaker.Media.Encoding;

public sealed record WebpFrame(BgraFrame Image, int DurationMilliseconds);

public static unsafe class WebpEncoder
{
    public static byte[] EncodeStill(BgraFrame image, int quality)
    {
        using var encoder = new FrameEncoder(image.Width, image.Height, quality);
        return encoder.Encode(image);
    }

    public static void EncodeAnimation(Stream destination, int width, int height, IEnumerable<WebpFrame> frames, int quality,
        ushort loopCount, CancellationToken token = default)
    {
        if (!destination.CanSeek || !destination.CanWrite || destination.Position != 0 || destination.Length != 0)
            throw new ArgumentException("Animated WebP requires an empty, seekable writable stream.", nameof(destination));
        using var encoder = new FrameEncoder(width, height, quality);
        using var writer = new BinaryWriter(destination, System.Text.Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(0u);
        writer.Write("WEBP"u8);
        writer.Write("VP8X"u8);
        writer.Write(10u);
        writer.Write(2u); // Animation feature, alpha is set after encoding.
        WriteUInt24(writer, width - 1);
        WriteUInt24(writer, height - 1);
        writer.Write("ANIM"u8);
        writer.Write(6u);
        writer.Write(0u);
        writer.Write(loopCount);

        var frameCount = 0;
        var alpha = false;
        foreach (var frame in frames)
        {
            token.ThrowIfCancellationRequested();
            if (frame.DurationMilliseconds is < 1 or > 0xFFFFFF) throw new ArgumentOutOfRangeException(nameof(frames));
            var bytes = encoder.Encode(frame.Image);
            var payload = GetImageChunks(bytes, ref alpha);
            if (destination.Position + 24 + payload.Length > uint.MaxValue)
                throw new IOException("Animated WebP exceeds its RIFF size limit.");

            writer.Write("ANMF"u8);
            writer.Write(checked(16u + (uint)payload.Length));
            WriteUInt24(writer, 0);
            WriteUInt24(writer, 0);
            WriteUInt24(writer, width - 1);
            WriteUInt24(writer, height - 1);
            WriteUInt24(writer, frame.DurationMilliseconds);
            writer.Write((byte)2); // No blending, full canvas replacement.
            writer.Write(payload);
            frameCount++;
        }
        if (frameCount == 0) throw new ArgumentException("At least one frame is required.", nameof(frames));
        token.ThrowIfCancellationRequested();
        var length = destination.Position;
        destination.Position = 4;
        writer.Write(checked((uint)(length - 8)));
        if (alpha)
        {
            destination.Position = 20;
            writer.Write((byte)0x12);
        }
        destination.Position = length;
    }

    private static ReadOnlySpan<byte> GetImageChunks(byte[] encoded, ref bool alpha)
    {
        var bytes = encoded.AsSpan();
        if (bytes.Length < 20 || !bytes[..4].SequenceEqual("RIFF"u8) || !bytes.Slice(8, 4).SequenceEqual("WEBP"u8))
            throw new InvalidDataException("libwebp did not return a WebP RIFF image.");
        var start = -1;
        for (var cursor = 12; cursor + 8 <= bytes.Length;)
        {
            var tag = bytes.Slice(cursor, 4);
            var size = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(cursor + 4, 4)));
            var end = checked(cursor + 8 + size + (size & 1));
            if (end > bytes.Length) throw new InvalidDataException("Truncated WebP image chunk.");
            if (tag.SequenceEqual("ALPH"u8))
            {
                alpha = true;
                start = cursor;
            }
            else if (tag.SequenceEqual("VP8 "u8) || tag.SequenceEqual("VP8L"u8))
            {
                if (tag.SequenceEqual("VP8L"u8) && size >= 5 && (bytes[cursor + 12] & 0x10) != 0) alpha = true;
                return bytes[(start < 0 ? cursor : start)..end];
            }
            else
            {
                start = -1;
            }
            cursor = end;
        }
        throw new InvalidDataException("WebP image payload is missing.");
    }

    private static void WriteUInt24(BinaryWriter writer, int value)
    {
        writer.Write((byte)value);
        writer.Write((byte)(value >> 8));
        writer.Write((byte)(value >> 16));
    }

    private sealed class FrameEncoder : IDisposable
    {
        private AVCodecContext* context;
        private AVFrame* frame;
        private AVPacket* packet;
        private long index;

        public FrameEncoder(int width, int height, int quality)
        {
            if (width is < 1 or > 16383 || height is < 1 or > 16383) throw new ArgumentOutOfRangeException(nameof(width));
            if (quality is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(quality));
            FfmpegRuntime.Initialize();
            var codec = ffmpeg.avcodec_find_encoder_by_name("libwebp");
            if (codec == null) throw new NotSupportedException("FFmpeg was built without libwebp.");
            try
            {
                context = ffmpeg.avcodec_alloc_context3(codec);
                frame = ffmpeg.av_frame_alloc();
                packet = ffmpeg.av_packet_alloc();
                if (context == null || frame == null || packet == null) throw new OutOfMemoryException();
                context->width = width;
                context->height = height;
                context->time_base = new() { num = 1, den = 1000 };
                context->pix_fmt = AVPixelFormat.AV_PIX_FMT_BGRA;
                FfmpegRuntime.Check(ffmpeg.av_opt_set_double(context->priv_data, "quality", quality, 0), "Set WebP quality");
                FfmpegRuntime.Check(ffmpeg.avcodec_open2(context, codec, null), "Open libwebp encoder");
                frame->width = width;
                frame->height = height;
                frame->format = (int)context->pix_fmt;
                FfmpegRuntime.Check(ffmpeg.av_frame_get_buffer(frame, 32), "Allocate WebP input");
            }
            catch { Dispose(); throw; }
        }

        public byte[] Encode(BgraFrame input)
        {
            if (input.Width != context->width || input.Height != context->height ||
                input.Pixels.Length != checked(input.Stride * input.Height))
                throw new ArgumentException("Frame dimensions or data do not match the encoder.", nameof(input));
            FfmpegRuntime.Check(ffmpeg.av_frame_make_writable(frame), "Make WebP input writable");
            for (var row = 0; row < input.Height; row++)
                input.Pixels.AsSpan(row * input.Stride, input.Stride).CopyTo(new Span<byte>(frame->data[0] + row * frame->linesize[0], input.Stride));
            frame->pts = index++;
            FfmpegRuntime.Check(ffmpeg.avcodec_send_frame(context, frame), "Send WebP frame");
            FfmpegRuntime.Check(ffmpeg.avcodec_receive_packet(context, packet), "Encode WebP frame");
            try { return new ReadOnlySpan<byte>(packet->data, packet->size).ToArray(); }
            finally { ffmpeg.av_packet_unref(packet); }
        }

        public void Dispose()
        {
            var ownedPacket = packet;
            var ownedFrame = frame;
            var ownedContext = context;
            if (ownedPacket != null) ffmpeg.av_packet_free(&ownedPacket);
            if (ownedFrame != null) ffmpeg.av_frame_free(&ownedFrame);
            if (ownedContext != null) ffmpeg.avcodec_free_context(&ownedContext);
            packet = null; frame = null; context = null;
        }
    }
}
