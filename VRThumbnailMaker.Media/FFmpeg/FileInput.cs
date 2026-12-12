using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace VRThumbnailMaker.Media.FFmpeg;

internal sealed unsafe class FileInput : IDisposable
{
    private const int BufferSize = 64 * 1024;
    private readonly FileStream stream;
    private readonly byte[] buffer = new byte[BufferSize];
    private readonly avio_alloc_context_read_packet readCallback;
    private readonly avio_alloc_context_seek seekCallback;
    private readonly AVIOInterruptCB_callback interruptCallback;
    private AVIOContext* context;
    private CancellationToken token;
    private ExceptionDispatchInfo? failure;
    public long Length { get; }
    public long BytesRead { get; private set; }

    public FileInput(string path)
    {
        stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
        try
        {
            Length = stream.Length;
            readCallback = Read;
            seekCallback = Seek;
            interruptCallback = Interrupt;
            var nativeBuffer = (byte*)ffmpeg.av_malloc(BufferSize);
            if (nativeBuffer == null) throw new OutOfMemoryException();
            context = ffmpeg.avio_alloc_context(nativeBuffer, BufferSize, 0, null, readCallback, null, seekCallback);
            if (context == null)
            {
                ffmpeg.av_free(nativeBuffer);
                throw new OutOfMemoryException();
            }
            // avio_alloc_context marks the stream seekable from its seek callback.
            // Do not assign later AVIOContext fields: native unsigned long is 32-bit on Windows.
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public void Attach(AVFormatContext* format)
    {
        format->pb = context;
        format->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
        format->interrupt_callback.callback = interruptCallback;
    }

    public void Begin(CancellationToken operation)
    {
        token = operation;
        failure = null;
    }

    public void Check(int result, string operation)
    {
        token.ThrowIfCancellationRequested();
        failure?.Throw();
        FfmpegRuntime.Check(result, operation);
    }

    private int Interrupt(void* _) => token.IsCancellationRequested ? 1 : 0;

    private int Read(void* _, byte* destination, int size)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var count = stream.ReadAsync(buffer.AsMemory(0, Math.Min(size, buffer.Length)), token).AsTask().GetAwaiter().GetResult();
            if (count == 0) return ffmpeg.AVERROR_EOF;
            Marshal.Copy(buffer, 0, (IntPtr)destination, count);
            BytesRead += count;
            return count;
        }
        catch (Exception error)
        {
            failure = ExceptionDispatchInfo.Capture(error);
            return error is OperationCanceledException ? ffmpeg.AVERROR_EXIT : ffmpeg.AVERROR(5);
        }
    }

    private long Seek(void* _, long offset, int whence)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if ((whence & ffmpeg.AVSEEK_SIZE) != 0) return Length;
            var origin = whence & ~ffmpeg.AVSEEK_FORCE;
            if (origin < 0 || origin > 2) return ffmpeg.AVERROR(22);
            return stream.Seek(offset, (SeekOrigin)origin);
        }
        catch (Exception error)
        {
            failure = ExceptionDispatchInfo.Capture(error);
            return error is OperationCanceledException ? ffmpeg.AVERROR_EXIT : ffmpeg.AVERROR(5);
        }
    }

    public void Dispose()
    {
        if (context != null)
        {
            var owned = context;
            context = null;
            ffmpeg.av_freep(&owned->buffer); // FFmpeg may have replaced the original buffer.
            ffmpeg.avio_context_free(&owned);
        }
        stream.Dispose();
    }
}
