using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using VRThumbnailMaker.App.Localization;
using VRThumbnailMaker.Core.Models;
using VRThumbnailMaker.Media.Decoding;
using VRThumbnailMaker.Media.Encoding;
using VRThumbnailMaker.Media.Thumbnails;

namespace VRThumbnailMaker.App.Thumbnails;

internal sealed record ThumbnailDestination(ThumbnailOptions Options, string? Path, string? Collision = null, string? TemporaryPath = null);
internal sealed record ThumbnailOutcome(string Path, string State, string? ResultPath = null, Exception? Failure = null, ThumbnailFile? File = null);
internal sealed record ThumbnailProgress(double Percent, string Message, string? CompletedPath = null, bool IsOutputNotice = false, long? ReadBytes = null);
internal sealed record ThumbnailPreview(ThumbnailPlan Plan, IReadOnlyList<BitmapSource> Images, IReadOnlyList<TimeSpan> Positions);
internal sealed record ThumbnailFile(string Path, long Bytes, TimeSpan WriteTime, string Encoder, string? Fallback);
internal sealed record ThumbnailRun(ThumbnailPreview? Preview, IReadOnlyList<ThumbnailFile> Files, DecodeBackend? Backend, int Samples,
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
        Action<ThumbnailOutcome>? outputChanged = null, Func<string, bool>? reserved = null,
        Func<ThumbnailOptions, IReadOnlyList<string>>? encoders = null, string? projectionSignature = null)
    {
        void ReportSkipped(string path, ThumbnailOptions options)
        {
            if (CheckOutputSignature(source, path, options, projectionSignature, save: false) is { } message)
                progress.Report(new(0, $"{Path.GetFileName(path)} · {UiLanguage.Text(message)}", IsOutputNotice: true));
            outputChanged?.Invoke(new(path, "Skipped"));
        }

        if (outputs.Count == 0) throw new ArgumentException("Select at least one output.");
        ValidatePaths(source, outputs, preview);
        if (!preview)
        {
            var pending = new List<ThumbnailDestination>();
            foreach (var output in outputs)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var policy = output.Collision ?? collision;
                    if (policy is "Skip" or "Overwrite" && File.Exists(output.Path))
                    {
                        if (!IsExistingOutput(output.Path!, output.Options))
                            throw new IOException("The destination is a link, an unrelated video, or a damaged output.");
                        if (policy == "Skip")
                        {
                            ReportSkipped(output.Path!, output.Options);
                            continue;
                        }
                    }
                    pending.Add(output);
                }
                catch (Exception error) when (outputChanged is not null && error is IOException or UnauthorizedAccessException)
                {
                    outputChanged(new(output.Path!, "Failed", Failure: error));
                }
            }
            if (pending.Count == 0) return new(null, [], null, 0, 0, 0, TimeSpan.Zero);
            outputs = pending;
        }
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
                            progress.Report(new(65d * spool.Count / unique.Length, $"Extracting {spool.Count}/{unique.Length} frames · {backend}", ReadBytes: preview ? video.BytesRead : null));
                    }, token, (bad, resumed) => progress.Report(new(65d * spool.Count / unique.Length,
                        UiLanguage.Format("Damaged video: replaced sample {0:g} with frame {1:g}.", bad, resumed), IsOutputNotice: true))).GetAwaiter().GetResult();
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
                        if (images.Count % 8 == 0 || images.Count == plan.Frames.Count)
                            progress.Report(new(65 + 30d * images.Count / plan.Frames.Count, "Composing preview", ReadBytes: video.BytesRead));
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
                        written = Save(plan, metadata, spool, source, path, valid[index].TemporaryPath, policy, ask, token, reserved,
                            encoders, reason => progress.Report(new(65, reason)));
                        if (written is not null)
                        {
                            CheckOutputSignature(source, written.Path, plan.Options, projectionSignature, save: true);
                            outputChanged?.Invoke(new(path, "Completed", written.Path, File: written));
                        }
                        else if (policy == "Ask") outputChanged?.Invoke(new(path, "Awaiting decision"));
                        else ReportSkipped(path, plan.Options);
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
            var extension = "." + entry.Options.Extension;
            if (!Path.GetExtension(target).Equals(extension, StringComparison.OrdinalIgnoreCase) ||
                target.Equals(Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase) || !paths.Add(target))
                throw new ArgumentException($"Unsafe or duplicate output destination: {target}");
        }
    }

    private static ThumbnailFile? Save(ThumbnailPlan plan, VideoMetadata metadata, FrameSpool spool, string source,
        string path, string? temporaryPath, string collision, Func<string, bool> ask, CancellationToken token, Func<string, bool>? reserved,
        Func<ThumbnailOptions, IReadOnlyList<string>>? encoders, Action<string> fallback)
    {
        if (collision == "Skip" && IsExistingOutput(path, plan.Options)) return null;
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporary = temporaryPath ?? Path.Combine(directory, $".vrtm-{Guid.NewGuid():N}.tmp");
        var clock = Stopwatch.StartNew();
        var temporaryCreated = false;
        try
        {
            long bytes;
            string encoder;
            var fallbackReasons = new List<string>();
            IEnumerable<WebpFrame> Frames()
            {
                foreach (var canvas in plan.Frames)
                {
                    token.ThrowIfCancellationRequested();
                    yield return new(ThumbnailComposer.Pixels(ThumbnailComposer.Compose(plan, canvas, metadata, spool.Read)),
                        canvas.DurationMilliseconds);
                }
            }
            if (plan.Options.Kind != ThumbnailKind.Sheet && plan.Options.Format != AnimationFormat.WebP)
            {
                using (File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { temporaryCreated = true; }
                if (plan.Options.Format == AnimationFormat.Mp4) AnimationEncoder.Detect();
                encoder = AnimationEncoder.Encode(temporary, plan, Frames, encoders?.Invoke(plan.Options) ?? [], reason =>
                {
                    fallbackReasons.Add(reason);
                    fallback(reason);
                }, token);
                if (!IsExistingOutput(temporary, plan.Options)) throw new InvalidDataException("Encoded animation is invalid.");
                using var file = File.Open(temporary, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                bytes = file.Length;
                file.Flush(true);
            }
            else
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                temporaryCreated = true;
                if (plan.Options.Kind == ThumbnailKind.Sheet)
                {
                    var png = plan.Options.Format == AnimationFormat.Png;
                    encoder = png ? "WIC PNG" : "WIC JPEG";
                    BitmapEncoder imageEncoder = png ? new PngBitmapEncoder()
                        : new JpegBitmapEncoder { QualityLevel = Math.Max(1, plan.Options.Quality) };
                    imageEncoder.Frames.Add(BitmapFrame.Create(ThumbnailComposer.Compose(plan, plan.Frames[0], metadata, spool.Read)));
                    imageEncoder.Save(file);
                    file.Position = 0;
                    BitmapDecoder decoder = png
                        ? new PngBitmapDecoder(file, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad)
                        : new JpegBitmapDecoder(file, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    var decoded = decoder.Frames[0];
                    if (decoded.PixelWidth != plan.Width || decoded.PixelHeight != plan.Height)
                        throw new InvalidDataException("Unexpected contact sheet dimensions.");
                }
                else
                {
                    encoder = "libwebp";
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
                    if (exists && !IsExistingOutput(candidate, plan.Options))
                        throw new IOException("The destination is a link, an unrelated video, or a damaged output.");
                    if (exists && collision == "Skip") return null;
                    if (exists && !allowReplace) throw new IOException("Unknown file collision policy.");
                    if (Path.GetFullPath(candidate).Equals(Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Output would replace a source path.");
                    try { File.Move(temporary, candidate, overwrite: exists); }
                    catch (IOException) when (!exists && File.Exists(candidate))
                    {
                        if (collision == "Rename") continue;
                        if (collision == "Ask" || collision == "Skip" && IsExistingOutput(candidate, plan.Options)) return null;
                        throw;
                    }
                    return new(candidate, bytes, clock.Elapsed, encoder,
                        fallbackReasons.Count > 0 ? string.Join(Environment.NewLine, fallbackReasons) : null);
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

    private static string? CheckOutputSignature(string source, string path, ThumbnailOptions options, string? projection, bool save)
    {
        if (projection is null) return null;
        static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VRThumbnailMaker", "OutputSignatures");
            var entry = Path.Combine(directory, Hash(Path.GetFullPath(path).ToUpperInvariant()));
            var output = new FileInfo(path);
            var prefix = $"{output.Length}|{output.LastWriteTimeUtc.Ticks}|";
            var input = new FileInfo(source);
            var current = prefix + Hash(JsonSerializer.Serialize(new
            {
                Source = input.FullName.ToUpperInvariant(), input.Length, input.LastWriteTimeUtc, Options = options, Projection = projection
            }));
            if (!save)
            {
                if (!File.Exists(entry)) return "Output settings unknown";
                var previous = File.ReadAllText(entry);
                if (!previous.StartsWith(prefix, StringComparison.Ordinal)) return "Output settings unknown";
                return previous == current ? null : "Output settings changed";
            }
            Directory.CreateDirectory(directory);
            var temporary = entry + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temporary, current);
                File.Move(temporary, entry, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!save) return "Output settings unknown";
        }
        return null;
    }

    internal static bool IsExistingOutput(string path, ThumbnailOptions options)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[12];
        if (options.Kind == ThumbnailKind.Sheet)
        {
            try
            {
                if (options.Format == AnimationFormat.Png)
                    return new PngBitmapDecoder(file, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand).Frames.Count == 1;
                if (file.Length < 4 || file.ReadByte() != 0xff || file.ReadByte() != 0xd8) return false;
                file.Seek(-2, SeekOrigin.End);
                if (file.ReadByte() != 0xff || file.ReadByte() != 0xd9) return false;
                file.Position = 0;
                return new JpegBitmapDecoder(file, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand).Frames.Count == 1;
            }
            catch (Exception error) when (error is FileFormatException or NotSupportedException) { return false; }
        }
        if (options.Format == AnimationFormat.Gif)
        {
            try
            {
                if (file.Length < 14) return false;
                file.Seek(-1, SeekOrigin.End);
                if (file.ReadByte() != 0x3b) return false;
                file.Position = 0;
                return new GifBitmapDecoder(file, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand).Frames.Count > 0;
            }
            catch (Exception error) when (error is FileFormatException or NotSupportedException) { return false; }
        }
        if (options.Format == AnimationFormat.Mp4) return IsGeneratedMp4(file);
        if (!(file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length &&
            header[..4].SequenceEqual("RIFF"u8) && header[8..].SequenceEqual("WEBP"u8) &&
            BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) == file.Length - 8)) return false;
        var animation = false;
        var frames = false;
        Span<byte> chunk = stackalloc byte[8];
        while (file.Position < file.Length)
        {
            if (file.ReadAtLeast(chunk, chunk.Length, throwOnEndOfStream: false) != chunk.Length) return false;
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            var end = file.Position + size + (size & 1);
            if (end > file.Length) return false;
            animation |= chunk[..4].SequenceEqual("ANIM"u8) && size == 6;
            frames |= chunk[..4].SequenceEqual("ANMF"u8) && size > 16;
            file.Position = end;
        }
        return animation && frames;
    }

    internal static bool IsGeneratedMp4(Stream file)
    {
        Span<byte> header = stackalloc byte[8];
        var branded = false;
        var media = false;
        var generated = false;
        while (file.Position < file.Length)
        {
            if (file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length) return false;
            var size = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (size < 8 || size - 8 > file.Length - file.Position) return false;
            var end = file.Position + size - 8;
            if (header[4..].SequenceEqual("ftyp"u8)) branded = true;
            if (header[4..].SequenceEqual("mdat"u8) && size > 8) media = true;
            if (!media && header[4..].SequenceEqual("moov"u8) && size <= 8 * 1024 * 1024)
            {
                var bytes = new byte[size - 8];
                file.ReadExactly(bytes);
                generated = bytes.AsSpan().IndexOf("VRThumbnailMaker animation"u8) >= 0;
            }
            file.Position = end;
        }
        return branded && media && generated && file.Position == file.Length;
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
