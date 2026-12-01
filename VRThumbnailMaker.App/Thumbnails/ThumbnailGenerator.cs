using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Windows.Media.Imaging;
using VRThumbnailMaker.Core.Models;
using VRThumbnailMaker.Media.Decoding;
using VRThumbnailMaker.Media.Encoding;
using VRThumbnailMaker.Media.Thumbnails;

namespace VRThumbnailMaker.App.Thumbnails;

internal sealed record ThumbnailDestination(ThumbnailOptions Options, string? Path, string? Collision = null, string? TemporaryPath = null);
internal sealed record ThumbnailOutcome(string Path, string State, string? ResultPath = null, Exception? Failure = null);
internal sealed record ThumbnailProgress(double Percent, string Message, string? CompletedPath = null);
internal sealed record ThumbnailPreview(ThumbnailPlan Plan, IReadOnlyList<BitmapSource> Images, IReadOnlyList<TimeSpan> Positions);
internal sealed record ThumbnailFile(string Path, long Bytes, TimeSpan WriteTime);
internal sealed record ThumbnailRun(ThumbnailPreview? Preview, IReadOnlyList<ThumbnailFile> Files, DecodeBackend Backend, int Samples,
    int Reused, long ReadBytes, TimeSpan ExtractTime);

internal sealed class ThumbnailGenerator
{
    private const long SpoolLimit = 2L * 1024 * 1024 * 1024;
    private static readonly object[] DestinationGates = Enumerable.Range(0, 128).Select(_ => new object()).ToArray();
    private readonly Dictionary<ThumbnailSample, BgraFrame> previewCache = [];
    private (string Path, long Size, long Stamp, VrTransform Transform, DecodeBackend Backend, ulong? Adapter)? previewKey;
    private long previewBytes;

    public ThumbnailRun Run(string source, IReadOnlyList<ThumbnailDestination> outputs, Func<VideoMetadata, VrTransform> transform,
        IReadOnlyList<DecodeBackend> backends, GpuAdapter? adapter, TimeSpan timeout, bool preview, string collision,
        Func<string, bool> ask, IProgress<ThumbnailProgress> progress, CancellationToken token,
        Action<ThumbnailOutcome>? outputChanged = null, Func<string, bool>? reserved = null)
    {
        if (outputs.Count == 0) throw new ArgumentException("Select at least one output.");
        ValidatePaths(source, outputs, preview);
        Exception? lastError = null;
        for (var i = 0; i < backends.Count; i++)
        {
            var backend = backends[i];
            token.ThrowIfCancellationRequested();
            VideoSession? video = null;
            try
            {
                video = VideoSession.OpenAsync(source, backend, adapter, timeout, token).GetAwaiter().GetResult();
                using var spool = new FrameSpool();
                var metadata = video.Metadata;
                var correction = transform(metadata);
                var duration = metadata.Duration ?? throw new InvalidDataException("The video duration is unavailable.");
                var valid = new List<ThumbnailDestination>();
                var prepared = new List<ThumbnailPlan>();
                foreach (var output in outputs)
                {
                    try
                    {
                        if (System.Windows.Media.ColorConverter.ConvertFromString(output.Options.Background) is not System.Windows.Media.Color)
                            throw new ArgumentException("Enter a valid background color.");
                        prepared.Add(ThumbnailPlan.Create(output.Options, duration, preview));
                        valid.Add(output);
                    }
                    catch (Exception error) when (outputChanged is not null && error is ArgumentException or FormatException or OverflowException)
                    {
                        outputChanged(new(output.Path!, "Failed", Failure: error));
                    }
                }
                var plans = prepared.ToArray();
                var requests = plans.SelectMany(plan => plan.Frames).SelectMany(canvas => canvas.Cells).Select(cell => cell.Sample).ToArray();
                var unique = requests.Distinct().ToArray();
                if (unique.Sum(key => (long)key.Width * key.Height * 4) > SpoolLimit)
                    throw new ArgumentException("The selected outputs need over 2 GiB of temporary processed frames. Reduce output size, FPS or duration.");
                var watch = Stopwatch.StartNew();
                if (preview)
                {
                    var key = (source, metadata.FileSize, File.GetLastWriteTimeUtc(source).Ticks, correction, backend, adapter?.Luid);
                    if (previewKey != key)
                    {
                        previewKey = key;
                        previewCache.Clear();
                        previewBytes = 0;
                    }
                    foreach (var sample in unique)
                        if (previewCache.TryGetValue(sample, out var cached)) spool.Add(sample, cached);
                }
                var missing = unique.Where(sample => !spool.Contains(sample)).ToArray();
                try
                {
                    if (missing.Length > 0)
                    video.ExtractThumbnailsAsync(missing, correction, adapter, (sample, frame) =>
                    {
                        spool.Add(sample, frame);
                        if (preview && previewBytes + frame.Pixels.Length <= 64 * 1024 * 1024)
                        {
                            previewCache[sample] = frame;
                            previewBytes += frame.Pixels.Length;
                        }
                        if (spool.Count % 8 == 0 || spool.Count == unique.Length)
                            progress.Report(new(65d * spool.Count / unique.Length, $"Extracting {spool.Count}/{unique.Length} frames · {backend}"));
                    }, token).GetAwaiter().GetResult();
                }
                catch (Exception error) when (backend != DecodeBackend.Cpu && i + 1 < backends.Count && CanFallback(error))
                {
                    lastError = error;
                    progress.Report(new(0, $"{backend} unavailable. Trying {backends[i + 1]}…"));
                    continue;
                }
                watch.Stop();
                if (preview)
                {
                    var plan = plans[0];
                    var images = new List<BitmapSource>(plan.Frames.Count);
                    var positions = new List<TimeSpan>();
                    foreach (var canvas in plan.Frames)
                    {
                        token.ThrowIfCancellationRequested();
                        images.Add(ThumbnailComposer.Compose(plan, canvas, metadata, spool.Read));
                        foreach (var cell in canvas.Cells) positions.Add(spool.Timestamp(cell.Sample));
                    }
                    return new(new(plan, images, positions.Distinct().Order().ToArray()), [], backend, missing.Length,
                        requests.Length - missing.Length, video.BytesRead, watch.Elapsed);
                }

                var files = new List<ThumbnailFile>();
                for (var index = 0; index < valid.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var path = valid[index].Path!;
                    var plan = plans[index];
                    progress.Report(new(65 + 35d * index / outputs.Count, $"Writing {Path.GetFileName(path)}"));
                    outputChanged?.Invoke(new(path, "Running"));
                    ThumbnailFile? written;
                    try
                    {
                        var policy = valid[index].Collision ?? collision;
                        written = Save(plan, metadata, spool, source, path, valid[index].TemporaryPath, policy, ask, token, reserved);
                        outputChanged?.Invoke(written is not null ? new(path, "Completed", written.Path)
                            : new(path, policy == "Ask" ? "Awaiting decision" : "Skipped"));
                    }
                    catch (Exception error) when (outputChanged is not null && error is not OperationCanceledException)
                    {
                        outputChanged(new(path, "Failed", Failure: error));
                        continue;
                    }
                    if (written is not null)
                    {
                        files.Add(written);
                        progress.Report(new(65 + 35d * (index + 1) / outputs.Count, $"Saved {Path.GetFileName(written.Path)}", written.Path));
                    }
                }
                return new(null, files, backend, missing.Length, requests.Length - missing.Length, video.BytesRead, watch.Elapsed);
            }
            catch (Exception error) when (video is null && backend != DecodeBackend.Cpu && i + 1 < backends.Count && CanFallback(error))
            {
                lastError = error;
                progress.Report(new(0, $"{backend} unavailable. Trying {backends[i + 1]}…"));
            }
            finally { video?.Dispose(); }
        }
        throw new InvalidOperationException("No decoder could process the selected video.", lastError);
    }

    private static bool CanFallback(Exception error) => error is NotSupportedException or InvalidOperationException or
        SharpGen.Runtime.SharpGenException or DllNotFoundException or EntryPointNotFoundException ||
        error is IOException && error is not FileNotFoundException && error is not DirectoryNotFoundException;

    private static void ValidatePaths(string source, IReadOnlyList<ThumbnailDestination> outputs, bool preview)
    {
        if (preview) return;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in outputs)
        {
            var target = Path.GetFullPath(entry.Path ?? throw new ArgumentException("No output path."));
            var extension = entry.Options.Kind == ThumbnailKind.Sheet ? ".jpg" : ".webp";
            if (!Path.GetExtension(target).Equals(extension, StringComparison.OrdinalIgnoreCase) ||
                target.Equals(Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase) || !paths.Add(target))
                throw new ArgumentException($"Unsafe or duplicate output destination: {target}");
        }
    }

    private static ThumbnailFile? Save(ThumbnailPlan plan, VideoMetadata metadata, FrameSpool spool, string source,
        string path, string? temporaryPath, string collision, Func<string, bool> ask, CancellationToken token, Func<string, bool>? reserved)
    {
        if (collision == "Skip" && IsExistingOutput(path, plan.Options.Kind)) return null;
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporary = temporaryPath ?? Path.Combine(directory, $".vrtm-{Guid.NewGuid():N}.tmp");
        var clock = Stopwatch.StartNew();
        var temporaryCreated = false;
        try
        {
            long bytes;
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                temporaryCreated = true;
                if (plan.Options.Kind == ThumbnailKind.Sheet)
                {
                    var jpeg = new JpegBitmapEncoder { QualityLevel = Math.Max(1, plan.Options.Quality) };
                    jpeg.Frames.Add(BitmapFrame.Create(ThumbnailComposer.Compose(plan, plan.Frames[0], metadata, spool.Read)));
                    jpeg.Save(file);
                    file.Position = 0;
                    var decoded = new JpegBitmapDecoder(file, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                    if (decoded.PixelWidth != plan.Width || decoded.PixelHeight != plan.Height)
                        throw new InvalidDataException("Unexpected JPEG output dimensions.");
                }
                else
                {
                    IEnumerable<WebpFrame> Frames()
                    {
                        foreach (var canvas in plan.Frames)
                        {
                            token.ThrowIfCancellationRequested();
                            yield return new(ThumbnailComposer.Pixels(ThumbnailComposer.Compose(plan, canvas, metadata, spool.Read)),
                                canvas.DurationMilliseconds);
                        }
                    }
                    WebpEncoder.EncodeAnimation(file, plan.Width, plan.Height, Frames(), plan.Options.Quality,
                        plan.Options.Loop ? (ushort)0 : (ushort)1, token);
                    ValidateWebp(file, plan);
                }
                bytes = file.Length;
                file.Flush(true);
            }
            for (var suffix = 0; ; suffix++)
            {
                token.ThrowIfCancellationRequested();
                var candidate = suffix == 0 ? path : Path.Combine(directory,
                    $"{Path.GetFileNameWithoutExtension(path)} ({suffix}){Path.GetExtension(path)}");
                if (suffix != 0 && reserved?.Invoke(candidate) == true) continue;
                // A question can enter the Dispatcher and must be asked outside the commit lock.
                var allowReplace = collision == "Overwrite" || collision == "Ask" && File.Exists(candidate) && ask(candidate);
                var gate = DestinationGates[(StringComparer.OrdinalIgnoreCase.GetHashCode(candidate) & int.MaxValue) % DestinationGates.Length];
                lock (gate)
                {
                    token.ThrowIfCancellationRequested();
                    var exists = File.Exists(candidate);
                    if (exists && collision == "Rename") continue;
                    if (exists && collision == "Ask" && !allowReplace) return null;
                    if (exists && !IsExistingOutput(candidate, plan.Options.Kind))
                        throw new IOException("The destination is a link or is not a recognized output image.");
                    if (exists && collision == "Skip") return null;
                    if (exists && !allowReplace) throw new IOException("Unknown file collision policy.");
                    if (Path.GetFullPath(candidate).Equals(Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Output would replace a source path.");
                    try { File.Move(temporary, candidate, overwrite: exists); }
                    catch (IOException) when (!exists && File.Exists(candidate))
                    {
                        if (collision == "Rename") continue;
                        if (collision == "Ask" || collision == "Skip" && IsExistingOutput(candidate, plan.Options.Kind)) return null;
                        throw;
                    }
                    return new(candidate, bytes, clock.Elapsed);
                }
            }
        }
        finally
        {
            if (temporaryCreated)
            {
                try { File.Delete(temporary); }
                catch (IOException) when (token.IsCancellationRequested) { }
            }
        }
    }

    internal static bool IsExistingOutput(string path, ThumbnailKind kind)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[12];
        if (kind == ThumbnailKind.Sheet)
        {
            if (file.Length < 4 || file.ReadByte() != 0xff || file.ReadByte() != 0xd8) return false;
            file.Seek(-2, SeekOrigin.End);
            return file.ReadByte() == 0xff && file.ReadByte() == 0xd9;
        }
        return file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length &&
            header[..4].SequenceEqual("RIFF"u8) && header[8..].SequenceEqual("WEBP"u8) &&
            BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) == file.Length - 8;
    }

    private static void ValidateWebp(Stream file, ThumbnailPlan plan)
    {
        Span<byte> header = stackalloc byte[12];
        file.Position = 0;
        file.ReadExactly(header);
        if (!header[..4].SequenceEqual("RIFF"u8) || !header[8..].SequenceEqual("WEBP"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != file.Length - 8)
            throw new InvalidDataException("Invalid WebP header.");
        Span<byte> chunk = stackalloc byte[8];
        Span<byte> data = stackalloc byte[16];
        var frames = 0;
        var dimensionsVerified = false;
        var loopVerified = false;
        while (file.Position < file.Length)
        {
            file.ReadExactly(chunk);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            var end = file.Position + size + (size & 1);
            if (end > file.Length) throw new InvalidDataException("Truncated WebP chunk.");
            if (chunk[..4].SequenceEqual("VP8X"u8) && size == 10)
            {
                file.ReadExactly(data[..10]);
                dimensionsVerified = (data[0] & 2) != 0 && UInt24(data[4..]) + 1 == plan.Width && UInt24(data[7..]) + 1 == plan.Height;
            }
            if (chunk[..4].SequenceEqual("ANIM"u8) && size == 6)
            {
                file.ReadExactly(data[..6]);
                loopVerified = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]) == (plan.Options.Loop ? 0 : 1);
            }
            if (chunk[..4].SequenceEqual("ANMF"u8) && size >= 16)
            {
                file.ReadExactly(data);
                if (frames >= plan.Frames.Count || UInt24(data[12..]) != plan.Frames[frames++].DurationMilliseconds)
                    throw new InvalidDataException("Incorrect WebP frame timing.");
            }
            file.Position = end;
        }
        if (frames != plan.Frames.Count || !dimensionsVerified || !loopVerified)
            throw new InvalidDataException("Incorrect WebP dimensions, loop count or number of frames.");
    }

    private static int UInt24(ReadOnlySpan<byte> value) => value[0] | value[1] << 8 | value[2] << 16;

    private sealed class FrameSpool : IDisposable
    {
        private readonly FileStream stream = new(Path.Combine(Path.GetTempPath(), $"vrtm-frames-{Guid.NewGuid():N}.tmp"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 8192, FileOptions.DeleteOnClose);
        private readonly Dictionary<ThumbnailSample, (long Position, TimeSpan Time)> frames = [];
        public int Count => frames.Count;
        public bool Contains(ThumbnailSample key) => frames.ContainsKey(key);
        public TimeSpan Timestamp(ThumbnailSample key) => frames[key].Time;
        public void Add(ThumbnailSample key, BgraFrame frame)
        {
            stream.Position = stream.Length;
            frames.Add(key, (stream.Position, frame.Timestamp));
            stream.Write(frame.Pixels);
        }
        public BgraFrame Read(ThumbnailSample key)
        {
            var entry = frames[key];
            stream.Position = entry.Position;
            var pixels = new byte[checked(key.Width * key.Height * 4)];
            stream.ReadExactly(pixels);
            return new(key.Width, key.Height, entry.Time, pixels);
        }
        public void Dispose() => stream.Dispose();
    }
}
