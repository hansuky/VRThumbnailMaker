using System.Buffers.Binary;
using System.Diagnostics;
using VRThumbnailMaker.Core.Models;
using VRThumbnailMaker.Infrastructure.Hardware;
using VRThumbnailMaker.Media.Decoding;
using VRThumbnailMaker.Media.Encoding;
using VRThumbnailMaker.Media.FFmpeg;
using VRThumbnailMaker.Media.Rendering;
using VRThumbnailMaker.Media.Thumbnails;
using Xunit;

namespace VRThumbnailMaker.Tests;

[CollectionDefinition("Native media serial", DisableParallelization = true)]
public sealed class NativeMediaCollection;

[Collection("Native media serial")]
public sealed class NativeMediaIntegrationTests(ITestOutputHelper output)
{
    [Fact]
    public void ExpandedProjectionSelectsTopBottomEyeAndRendersTheBackHemisphere()
    {
        const int width = 128, height = 128;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var offset = (y * width + x) * 4;
            pixels[offset] = (byte)(y < height / 2 ? 32 : 192);
            pixels[offset + 1] = (byte)(x < 16 || x >= width - 16 ? 235 : 45);
            pixels[offset + 3] = 255;
        }
        using var renderer = new D3D11VrRenderer(null, useWarp: true);
        renderer.Upload(new(width, height, TimeSpan.Zero, pixels));
        foreach (var projection in new[] { OutputProjection.Rectilinear, OutputProjection.Cylindrical, OutputProjection.Panini, OutputProjection.Equirectangular })
        {
            var mapping = new ProjectionMapping(StereoLayout.TopBottom, InputProjection.Equirectangular, projection, 360, 180);
            var view = new VrTransform(StereoEye.Right, VrProjection.None, 130, 175, 0, 0, Mapping: mapping);
            var frame = renderer.Render(view, 100, 100);
            var center = (50 * frame.Width + 50) * 4;
            Assert.InRange(frame.Pixels[center], 191, 193);
            Assert.InRange(frame.Pixels[center + 1], 234, 236);
            var masked = renderer.Render(view with { Mapping = mapping with { MaskRight = .1 } }, 100, 100);
            Assert.Equal(0, masked.Pixels[center]);
        }
    }

    [Theory]
    [InlineData(InputProjection.Cubemap, 1, 1)]
    [InlineData(InputProjection.Eac, 1, 0)]
    public void CubemapRendersTheVerifiedFrontFace(InputProjection input, int frontColumn, int frontRow)
    {
        const int width = 96, height = 64;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var offset = (y * width + x) * 4;
            pixels[offset] = (byte)(x / 32 == frontColumn && y / 32 == frontRow ? 210 : 30);
            pixels[offset + 3] = 255;
        }
        var view = new VrTransform(StereoEye.None, VrProjection.None, 60, 0, 0, 0,
            Mapping: new(StereoLayout.Mono, input, OutputProjection.Rectilinear));
        using var renderer = new D3D11VrRenderer(null, useWarp: true);
        renderer.Upload(new(width, height, TimeSpan.Zero, pixels));
        var frame = renderer.Render(view, 64, 64);
        Assert.Equal(210, frame.Pixels[(32 * 64 + 32) * 4]);
        var ray = System.Numerics.Vector3.Normalize(new(.2f, .3f, 1));
        var uv = ProjectionGeometry.InputUv(view, ray, new(width, height));
        Assert.NotNull(uv);
        var inverse = ProjectionGeometry.InputRay(view, uv.Value, new(width, height));
        Assert.NotNull(inverse);
        Assert.InRange(System.Numerics.Vector3.Distance(ray, inverse.Value), 0, .0001f);
    }

    [Theory]
    [InlineData(InputProjection.Equidistant, 220, 100, true)]
    [InlineData(InputProjection.Equisolid, 220, 100, true)]
    [InlineData(InputProjection.Stereographic, 220, 100, true)]
    [InlineData(InputProjection.Orthographic, 180, 100, false)]
    public void FisheyeUsesItsAngularCoverageAndMask(InputProjection input, double sourceFov, double yaw, bool visible)
    {
        var pixels = Enumerable.Repeat((byte)200, 96 * 96 * 4).ToArray();
        var source = new BgraFrame(96, 96, TimeSpan.Zero, pixels);
        var mapping = new ProjectionMapping(StereoLayout.Mono, input, OutputProjection.Panini, sourceFov, sourceFov);
        var transform = new VrTransform(StereoEye.None, VrProjection.None, 130, yaw, 0, 0, Mapping: mapping);
        using var warp = new D3D11VrRenderer(null, useWarp: true);
        warp.Upload(source);
        var cpu = warp.Render(transform, 65, 65);
        Assert.Equal(visible ? 200 : 0, cpu.Pixels[(32 * 65 + 32) * 4]);
        if (DxgiAdapters.Enumerate().FirstOrDefault() is not { } adapter) return;
        using var direct = new D3D11VrRenderer(adapter);
        direct.Upload(source);
        var gpu = direct.Render(transform, 65, 65);
        var differingPixels = Enumerable.Range(0, 65 * 65).Count(i => Math.Abs(cpu.Pixels[i * 4] - gpu.Pixels[i * 4]) > 1);
        Assert.InRange(differingPixels, 0, 4);
    }

    [Theory(Skip = "Set VRTM_TEST_FIXTURES and VRTM_FFMPEG_DIR.", SkipUnless = nameof(HasFixtures))]
    [InlineData(AnimationFormat.Gif, "gif", "", 128)]
    [InlineData(AnimationFormat.Gif, "gif", "", 159)]
    [InlineData(AnimationFormat.Mp4, "h264", "H.264")]
    [InlineData(AnimationFormat.Mp4, "hevc", "HEVC")]
    [InlineData(AnimationFormat.Mp4, "av1", "AV1")]
    public async Task AnimationEncodingProducesSeekableVideo(AnimationFormat format, string expectedCodec, string codec, int width = 128)
    {
        var token = TestContext.Current.CancellationToken;
        IReadOnlyList<string> names = format == AnimationFormat.Gif ? [] : AnimationEncoder.Probe(codec, gpu: false);
        if (format == AnimationFormat.Mp4 && names.Count == 0) Assert.Skip($"No working software encoder for {codec}.");
        var options = new ThumbnailOptions(ThumbnailKind.Slideshow, width, 128, 1, 1, 1, 0, 0, "#000000",
            false, false, 90, true, 3, 200, 10, 1, 0, 0, format, codec);
        var plan = ThumbnailPlan.Create(options, TimeSpan.FromSeconds(3), preview: false);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + "." + options.Extension);
        IEnumerable<WebpFrame> Frames()
        {
            foreach (var color in new byte[] { 30, 100, 220 })
            {
                var pixels = new byte[width * 128 * 4];
                for (var index = 0; index < pixels.Length; index += 4)
                {
                    pixels[index + 1] = color;
                    pixels[index + 3] = 255;
                }
                yield return new(new(width, 128, TimeSpan.Zero, pixels), 200);
            }
        }
        try
        {
            var failures = new List<string>();
            var candidates = codec == "H.264" ? new[] { "vrtm_missing_encoder" }.Concat(names).ToArray() : names;
            var encoder = AnimationEncoder.Encode(path, plan, Frames, candidates, failures.Add, token);
            if (codec == "H.264")
            {
                Assert.Single(failures);
                Assert.Equal(names[0], encoder);
            }
            output.WriteLine($"{format} {encoder}: {new FileInfo(path).Length} bytes");
            if (format == AnimationFormat.Mp4)
            {
                var bytes = File.ReadAllBytes(path);
                var index = bytes.AsSpan().IndexOf("moov"u8);
                Assert.True(index >= 0 && index < bytes.AsSpan().IndexOf("mdat"u8), "Fast Start places moov before mdat.");
            }
            using var video = await VideoSession.OpenAsync(path, DecodeBackend.Cpu, null, TimeSpan.FromSeconds(15), token);
            Assert.Equal(expectedCodec, video.Metadata.Video.Codec);
            Assert.Single(video.Metadata.Streams);
            Assert.Equal(width, video.Metadata.Video.Width);
            Assert.Equal(128, video.Metadata.Video.Height);
            Assert.InRange(video.Metadata.Duration!.Value.TotalSeconds, .59, .61);
            var early = await video.ExtractAsync(TimeSpan.Zero, FrameSeekMode.AtOrAfter, width, 128, token);
            var late = await video.ExtractAsync(TimeSpan.FromSeconds(.4), FrameSeekMode.AtOrAfter, width, 128, token);
            Assert.True(late.Pixels[1] > early.Pixels[1] + 70);
        }
        finally { File.Delete(path); }
    }
    private static string? Fixtures => Environment.GetEnvironmentVariable("VRTM_TEST_FIXTURES");
    private static string? NetworkVideo => Environment.GetEnvironmentVariable("VRTM_TEST_NAS_VIDEO");
    public static bool HasFixtures => OperatingSystem.IsWindows() && !string.IsNullOrEmpty(Fixtures);
    public static bool HasNas => OperatingSystem.IsWindows() && !string.IsNullOrEmpty(NetworkVideo);

    [Fact(Skip = "Set VRTM_TEST_FIXTURES and VRTM_FFMPEG_DIR.", SkipUnless = nameof(HasFixtures))]
    public async Task CpuMetadataSeekClipAndCancellation()
    {
        var runtime = FfmpegRuntime.Initialize();
        output.WriteLine($"{runtime.Version}; {runtime.License}; devices: {string.Join(", ", runtime.DeviceTypes)}");
        var path = Path.Combine(Fixtures!, "검증 영상 & SBS #1.mp4");
        var clock = Stopwatch.StartNew();
        using var video = await VideoSession.OpenAsync(path, DecodeBackend.Cpu, null, TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        output.WriteLine($"Open+probe {clock.Elapsed.TotalMilliseconds:F1} ms / {video.BytesRead:N0} bytes");
        Assert.Equal(new FileInfo(path).Length, video.Metadata.FileSize);
        Assert.Equal("h264", video.Metadata.Video.Codec);
        Assert.Equal(640, video.Metadata.Video.Width);
        Assert.Equal(8, video.Metadata.Video.BitDepth);
        Assert.Contains(video.Metadata.Streams, stream => stream.Kind == "AUDIO");
        var position = TimeSpan.FromSeconds(2.2);
        BgraFrame exact = await video.ExtractAsync(position, FrameSeekMode.AtOrAfter, 320, 180, TestContext.Current.CancellationToken);
        var nearby = await video.ExtractAsync(position, FrameSeekMode.Keyframe, 320, 180, TestContext.Current.CancellationToken);
        Assert.InRange(exact.Timestamp.TotalSeconds, 2.2, 2.24);
        Assert.InRange(nearby.Timestamp.TotalSeconds, 1.9, 2.01);
        var previous = await video.ExtractAsync(exact.Timestamp, FrameSeekMode.Previous, 320, 180, TestContext.Current.CancellationToken);
        Assert.InRange(previous.Timestamp.TotalSeconds, 2.16, 2.17);
        Assert.Equal(320 * 160 * 4, exact.Pixels.Length);
        var frames = new List<TimeSpan>();
        await video.ExtractManyAsync([TimeSpan.Zero, position], FrameSeekMode.AtOrAfter, 320, 180, frame => frames.Add(frame.Timestamp), TestContext.Current.CancellationToken);
        Assert.Equal(2, frames.Count);
        frames.Clear();
        await video.ExtractClipAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 5, 320, 180, frame => frames.Add(frame.Timestamp), TestContext.Current.CancellationToken);
        Assert.Equal(5, frames.Count);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => video.ExtractAsync(position, FrameSeekMode.AtOrAfter, 320, 180, canceled.Token));
        using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var delivered = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => video.ExtractClipAsync(TimeSpan.Zero, TimeSpan.FromSeconds(2), 20, 320, 180, _ =>
        {
            if (++delivered == 2) interrupted.Cancel();
        }, interrupted.Token));
        Assert.Equal(2, delivered);
        Assert.Equal(exact.Timestamp, (await video.ExtractAsync(position, FrameSeekMode.AtOrAfter,
            320, 180, TestContext.Current.CancellationToken)).Timestamp);
    }

    [Theory(Skip = "Set VRTM_TEST_FIXTURES and VRTM_FFMPEG_DIR.", SkipUnless = nameof(HasFixtures))]
    [InlineData("검증 영상 & SBS #1.mp4", "h264", 8)]
    [InlineData("hevc10.mp4", "hevc", 10)]
    [InlineData("av1-10.mp4", "av1", 10)]
    [InlineData("hevc-8k-10.mp4", "hevc", 10)]
    public async Task CompareCpuNvdecAndD3D11Va(string fixture, string codec, int bits)
    {
        var adapter = DxgiAdapters.Enumerate().FirstOrDefault(item => item.VendorId == 0x10DE);
        if (adapter is null) Assert.Skip("NVIDIA DXGI adapter unavailable.");
        output.WriteLine($"DXGI #{adapter!.Index}: {adapter.Name}, vendor={adapter.VendorId:X4}, device={adapter.DeviceId:X4}, LUID={adapter.Luid:X16}, {adapter.DedicatedBytes:N0} dedicated bytes");
        var path = Path.Combine(Fixtures!, fixture);
        foreach (var backend in new[] { DecodeBackend.Cpu, DecodeBackend.Nvdec, DecodeBackend.D3D11Va })
        {
            var clock = Stopwatch.StartNew();
            using var video = await VideoSession.OpenAsync(path, backend, adapter, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            var openMs = clock.Elapsed.TotalMilliseconds;
            Assert.Equal(codec, video.Metadata.Video.Codec);
            Assert.Equal(bits, video.Metadata.Video.BitDepth);
            var position = TimeSpan.FromSeconds(0.55);
            _ = await video.ExtractAsync(position, FrameSeekMode.AtOrAfter, 640, 360, TestContext.Current.CancellationToken);
            var readBefore = video.BytesRead;
            clock.Restart();
            for (var i = 0; i < 5; i++)
            {
                var frame = await video.ExtractAsync(TimeSpan.FromSeconds(0.15 + 0.11 * i), FrameSeekMode.AtOrAfter, 640, 360, TestContext.Current.CancellationToken);
                Assert.Contains(frame.Pixels, b => b != 0);
            }
            output.WriteLine($"{fixture} {backend}: open {openMs:F1} ms, 5 Seek+BGRA mean {clock.Elapsed.TotalMilliseconds / 5:F1} ms, AVIO {video.BytesRead - readBefore:N0} bytes");
            {
                using var cpuRenderer = backend == DecodeBackend.Cpu ? new D3D11VrRenderer(adapter) : null;
                var transform = new VrTransform(StereoEye.Left, VrProjection.Equirectangular180, 90, 0, 0, 0);
                async Task<BgraFrame> Project(TimeSpan time)
                {
                    var token = TestContext.Current.CancellationToken;
                    if (backend == DecodeBackend.D3D11Va)
                        return await video.ExtractProjectedD3D11Async(time, transform, 640, 320, token);
                    if (backend == DecodeBackend.Nvdec)
                        return await video.ExtractProjectedNvdecAsync(time, transform, 640, 320, token);
                    var frame = await video.ExtractAsync(time, FrameSeekMode.AtOrAfter, 8192, 8192, token);
                    cpuRenderer!.Upload(frame);
                    return cpuRenderer.Render(transform, 640, 320);
                }
                _ = await Project(position);
                clock.Restart();
                for (var i = 0; i < 5; i++)
                {
                    var projected = await Project(TimeSpan.FromSeconds(0.15 + 0.11 * i));
                    Assert.Contains(projected.Pixels.Where((_, index) => index % 4 != 3), value => value > 25);
                }
                output.WriteLine($"{fixture} {backend} → GPU texture → HLSL → 640×320 readback: {clock.Elapsed.TotalMilliseconds / 5:F1} ms mean");
            }
        }
    }

    [Fact(Skip = "Set VRTM_TEST_FIXTURES and VRTM_FFMPEG_DIR.", SkipUnless = nameof(HasFixtures))]
    public async Task PreviewAndThumbnailUseTheSameProjectionAtMatchingSizeAndTime()
    {
        var adapter = DxgiAdapters.Enumerate().FirstOrDefault(item => item.VendorId == 0x10DE);
        if (adapter is null) Assert.Skip("NVIDIA DXGI adapter unavailable.");
        var token = TestContext.Current.CancellationToken;
        using var video = await VideoSession.OpenAsync(Path.Combine(Fixtures!, "hevc10.mp4"), DecodeBackend.Nvdec,
            adapter, TimeSpan.FromSeconds(15), token);
        var time = TimeSpan.FromSeconds(.55);
        var correction = new VrTransform(StereoEye.Right, VrProjection.EquidistantFisheye180, 130, 7, 11, 5,
            CenterMagnification: 120, EdgeStretchCorrection: 45, EdgeMode: EdgeStretchMode.Radial);
        var preview = await video.ExtractProjectedNvdecAsync(time, correction, 320, 180, token);
        BgraFrame? result = null;
        await video.ExtractThumbnailsAsync([new(time, 320, 180)], correction, adapter, (_, frame) => result = frame, token);
        Assert.NotNull(result);
        Assert.Equal(preview.Timestamp, result.Timestamp);
        Assert.Equal(preview.Pixels, result.Pixels);
    }

    [Fact(Skip = "Set VRTM_TEST_FIXTURES and VRTM_FFMPEG_DIR.", SkipUnless = nameof(HasFixtures))]
    public async Task RetainedGpuFrameCanBeReprojected()
    {
        var adapter = DxgiAdapters.Enumerate().FirstOrDefault(item => item.VendorId == 0x10DE);
        if (adapter is null) Assert.Skip("NVIDIA DXGI adapter unavailable.");
        await using var reader = new FrameReader();
        var path = Path.Combine(Fixtures!, "hevc10.mp4");
        var token = TestContext.Current.CancellationToken;
        var original = await reader.ReadAsync(path, TimeSpan.FromSeconds(.25), adapter, DecodeBackend.Nvdec,
            automatic: true, cpuFallback: true, TimeSpan.FromSeconds(15), token: token);
        Assert.True(original.RetainedOnGpu);
        var setting = new VrTransform(StereoEye.Left, VrProjection.EquidistantFisheye180, 90, 0, 0, 0);
        var first = await reader.ProjectRetainedAsync(original, setting, 320, 180, token);
        var second = await reader.ProjectRetainedAsync(original, setting with { Yaw = 25 }, 320, 180, token);
        Assert.Equal(original.Frame.Timestamp, first.Timestamp);
        Assert.Equal(first.Timestamp, second.Timestamp);
        Assert.False(first.Pixels.SequenceEqual(second.Pixels));
    }

    [Fact(Skip = "Set VRTM_TEST_FIXTURES and VRTM_FFMPEG_DIR.", SkipUnless = nameof(HasFixtures))]
    public async Task DecoderFallbackReleasesInputAcrossRepeatedSessions()
    {
        var token = TestContext.Current.CancellationToken;
        var path = Path.Combine(Fixtures!, "hevc10.mp4");
        var size = new FileInfo(path).Length;
        var modified = File.GetLastWriteTimeUtc(path);
        var process = Process.GetCurrentProcess();
        var messages = new List<string>();
        var adapter = new GpuAdapter(0, "Unavailable CUDA test adapter", 0x10DE, 0, 0, ulong.MaxValue);
        var before = process.PrivateMemorySize64;
        for (var index = 0; index < 10; index++)
        {
            await using (var reader = new FrameReader())
            {
                var frame = await reader.ReadAsync(path, TimeSpan.FromSeconds(0.5), adapter, DecodeBackend.Nvdec,
                    automatic: false, cpuFallback: true, TimeSpan.FromSeconds(15), messages.Add, token);
                Assert.Equal(DecodeBackend.Cpu, frame.Backend);
            }
            using var exclusiveRead = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            Assert.Equal(size, exclusiveRead.Length);
        }
        Assert.Equal(modified, File.GetLastWriteTimeUtc(path));
        Assert.Equal(10, messages.Count);
        Assert.All(messages, message => Assert.Contains("Trying Cpu", message));
        process.Refresh();
        output.WriteLine($"10 open/decode/dispose iterations, process private bytes {before:N0} → {process.PrivateMemorySize64:N0}; exclusive read succeeded after each close.");
    }

    [Fact(Skip = "Set VRTM_TEST_FIXTURES and VRTM_FFMPEG_DIR.", SkipUnless = nameof(HasFixtures))]
    public void GpuProjectionAndAnimatedWebp()
    {
        var adapter = DxgiAdapters.Enumerate().FirstOrDefault(item => item.VendorId == 0x10DE);
        if (adapter is null) Assert.Skip("NVIDIA DXGI adapter unavailable.");
        var bytes = new byte[64 * 32 * 4];
        for (var y = 0; y < 32; y++)
            for (var x = 0; x < 64; x++)
            {
                var offset = (y * 64 + x) * 4;
                bytes[offset] = (byte)(x < 32 ? x * 6 : 224);
                bytes[offset + 1] = (byte)(y * 7);
                bytes[offset + 2] = (byte)(x < 32 ? 224 : 16);
                bytes[offset + 3] = 255;
            }
        var image = new BgraFrame(64, 32, TimeSpan.Zero, bytes);
        using var renderer = new D3D11VrRenderer(adapter);
        renderer.Upload(image);
        var left = renderer.Render(new(StereoEye.Left, VrProjection.None, 90, 0, 0, 0), 32, 32);
        var right = renderer.Render(new(StereoEye.Right, VrProjection.None, 90, 0, 0, 0), 32, 32);
        Assert.True(left.Pixels[2] > 200);
        Assert.True(right.Pixels[0] > 200);
        var vr = new VrTransform(StereoEye.Left, VrProjection.Equirectangular180, 90, 0, 0, 0);
        foreach (var projection in new[] { VrProjection.Equirectangular180, VrProjection.EquidistantFisheye180 })
        {
            var aimed = vr with { Projection = projection, Yaw = 15, Pitch = 18, Roll = 10 };
            var wide = renderer.Render(aimed with { HorizontalFov = 125 }, 65, 37);
            var narrow = renderer.Render(aimed with { HorizontalFov = 40 }, 65, 37);
            var center = (18 * wide.Width + 32) * 4;
            Assert.Equal(wide.Pixels[center..(center + 4)], narrow.Pixels[center..(center + 4)]);
            var wideView = renderer.Render(aimed with { HorizontalFov = 40, WideView = true }, 65, 37);
            Assert.Equal(narrow.Pixels[center..(center + 4)], wideView.Pixels[center..(center + 4)]);
            Assert.False(narrow.Pixels.SequenceEqual(wideView.Pixels));
            var magnified = renderer.Render(aimed with { HorizontalFov = 40, CenterMagnification = 160 }, 65, 37);
            Assert.Equal(narrow.Pixels[center..(center + 4)], magnified.Pixels[center..(center + 4)]);
            Assert.False(narrow.Pixels.SequenceEqual(magnified.Pixels));
            // Corner pixel centers are just inside the fixed sampling boundary.
            Assert.InRange(Math.Abs(narrow.Pixels[1] - magnified.Pixels[1]), 0, 1);
        }
        var wideRectilinear = vr with { HorizontalFov = 150 };
        var stretched = renderer.Render(wideRectilinear, 257, 129);
        var compressed = renderer.Render(wideRectilinear with { EdgeStretchCorrection = 100 }, 257, 129);
        var middle = 64 * stretched.Stride + 128 * 4;
        var offCenter = middle + 64 * 4;
        var edge = middle + 128 * 4;
        Assert.Equal(stretched.Pixels[middle], compressed.Pixels[middle]);
        Assert.True(compressed.Pixels[offCenter] < stretched.Pixels[offCenter]);
        Assert.InRange(Math.Abs(stretched.Pixels[edge] - compressed.Pixels[edge]), 0, 1);
        var radial = renderer.Render(wideRectilinear with { EdgeStretchCorrection = 100, EdgeMode = EdgeStretchMode.Radial }, 257, 129);
        var aboveCenter = 32 * stretched.Stride + 128 * 4 + 1;
        var topEdge = 128 * 4 + 1;
        var diagonal = 32 * stretched.Stride + 192 * 4;
        Assert.Equal(stretched.Pixels[aboveCenter], compressed.Pixels[aboveCenter]);
        Assert.True(radial.Pixels[aboveCenter] > stretched.Pixels[aboveCenter]);
        Assert.True(radial.Pixels[diagonal] < stretched.Pixels[diagonal]);
        Assert.Equal(stretched.Pixels[middle..(middle + 4)], radial.Pixels[middle..(middle + 4)]);
        Assert.InRange(Math.Abs(stretched.Pixels[topEdge] - radial.Pixels[topEdge]), 0, 1);
        foreach (var useWideView in new[] { false, true })
        {
            var extended = vr with { HorizontalFov = 200, WideView = useWideView };
            Assert.Equal(100 * Math.PI / 180, extended.WideHalfAngleRadians, 10);
            var frame = renderer.Render(extended, 257, 129);
            Assert.Equal(stretched.Pixels[middle..(middle + 4)], frame.Pixels[middle..(middle + 4)]);
            Assert.Equal(new byte[] { 0, 0, 0, 255 }, frame.Pixels[edge..(edge + 4)]);
        }
        var equirect = renderer.Render(vr, 48, 32);
        var fisheye = renderer.Render(vr with { Projection = VrProjection.EquidistantFisheye180, Yaw = 22, Pitch = 12, Roll = 10 }, 48, 32);
        Assert.False(equirect.Pixels.SequenceEqual(fisheye.Pixels));
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++)
            _ = renderer.Render(vr with { Yaw = i }, 640, 360);
        output.WriteLine($"D3D11 HLSL draw + 640x360 readback (20 draws, first resize included): {clock.Elapsed.TotalMilliseconds / 20:F2} ms mean");
        var still = WebpEncoder.EncodeStill(left, 85);
        Assert.Equal("RIFF"u8.ToArray(), still[..4]);
        using var animation = new MemoryStream();
        clock.Restart();
        WebpEncoder.EncodeAnimation(animation, 32, 32, [new(left, 125), new(right, 375)], 85, 3, TestContext.Current.CancellationToken);
        var encoded = animation.ToArray();
        output.WriteLine($"Animated WebP: {encoded.Length} bytes, {clock.Elapsed.TotalMilliseconds:F2} ms");
        Assert.Equal((uint)(encoded.Length - 8), BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(4, 4)));
        Assert.Equal((ushort)3, BinaryPrimitives.ReadUInt16LittleEndian(encoded.AsSpan(42, 2)));
        var offset1 = 44;
        var offset2 = offset1 + 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(offset1 + 4, 4));
        Assert.Equal("ANMF"u8.ToArray(), encoded[offset1..(offset1 + 4)]);
        Assert.Equal("ANMF"u8.ToArray(), encoded[offset2..(offset2 + 4)]);
        Assert.Equal(125, ReadUInt24(encoded, offset1 + 20));
        Assert.Equal(375, ReadUInt24(encoded, offset2 + 20));
        File.WriteAllBytes(Path.Combine(Fixtures!, "phase3-animation.webp"), encoded);
        File.WriteAllBytes(Path.Combine(Fixtures!, "phase3-static.webp"), still);
    }

    [Fact(Skip = "Set VRTM_TEST_NAS_VIDEO.", SkipUnless = nameof(HasNas))]
    public async Task DirectNasSeek()
    {
        var watch = Stopwatch.StartNew();
        using var video = await VideoSession.OpenAsync(NetworkVideo!, DecodeBackend.Cpu, null, TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        var openMs = watch.Elapsed.TotalMilliseconds;
        var duration = video.Metadata.Duration ?? throw new InvalidOperationException("Network verification requires a known duration.");
        watch.Restart();
        var frame = await video.ExtractAsync(duration * .7, FrameSeekMode.AtOrAfter, 640, 360, TestContext.Current.CancellationToken);
        Assert.True(frame.Width > 0);
        output.WriteLine($"NAS direct, file {video.Metadata.FileSize:N0} bytes; AVIO read {video.BytesRead:N0} bytes, open {openMs:F1} ms, seek+frame {watch.Elapsed.TotalMilliseconds:F1} ms");
        Assert.True(video.BytesRead < video.Metadata.FileSize, "The fixture must be large enough to validate partial reads.");
    }

    private static int ReadUInt24(byte[] bytes, int offset) => bytes[offset] | bytes[offset + 1] << 8 | bytes[offset + 2] << 16;
}
