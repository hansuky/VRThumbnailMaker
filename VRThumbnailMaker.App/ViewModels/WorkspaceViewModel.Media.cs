using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using VRThumbnailMaker.Core.Models;
using VRThumbnailMaker.Infrastructure.Hardware;
using VRThumbnailMaker.Media.Decoding;
using VRThumbnailMaker.Media.FFmpeg;
using VRThumbnailMaker.Media.Rendering;

namespace VRThumbnailMaker.App.ViewModels;

public sealed partial class WorkspaceViewModel
{
    private readonly FrameReader reader = new();
    private readonly SemaphoreSlim renderGate = new(1, 1);
    private CancellationTokenSource? frameRequest;
    private CancellationTokenSource? renderRequest;
    private D3D11VrRenderer? renderer;
    private volatile bool previewUsesWarp;
    private GpuAdapter? renderAdapter;
    private BgraFrame? uploaded;
    private FrameReadResult? currentFrame;
    private bool mediaReady;
    private bool closed;

    [ObservableProperty] private IReadOnlyList<GpuAdapter> adapters = [];
    [ObservableProperty] private IReadOnlyList<DecoderCapability> decoderCapabilities = [];
    [ObservableProperty] private string videoProcessingStatus = "Detecting FFmpeg and DXGI…";
    [ObservableProperty] private string decoderStatus = "—";
    [ObservableProperty] private string renderStatus = "—";
    [ObservableProperty] private BitmapSource? sourceFrame;
    [ObservableProperty] private BitmapSource? projectedFrame;
    [ObservableProperty] private string frameStatus = "Select a video";
    [ObservableProperty] private string mediaDetails = "";

    partial void OnFrameStatusChanged(string value) => OnPropertyChanged(nameof(PreviewLabel));
    public string SourceHeading => SelectedMedia?.Sample == true ||
        currentFrame?.Metadata.Video.Tags.GetValueOrDefault("stereo_layout_code") == "1" ? "SOURCE · SBS" : "SOURCE";

    internal static string AdapterLabel(GpuAdapter adapter) => $"Adapter {adapter.Index} · {adapter.Name}";

    internal async Task InitializeMediaAsync()
    {
        FfmpegRuntime.Message += OnNativeLog;
        try
        {
            Adapters = await Task.Run(DxgiAdapters.Enumerate);
            OnPropertyChanged(nameof(GpuName));
            if (closed) return;
            foreach (var adapter in Adapters)
                AddLog("Info", "DXGI", $"{AdapterLabel(adapter)} · {adapter.DedicatedBytes / (1024d * 1024 * 1024):F1} GiB dedicated");
        }
        catch (Exception error)
        {
            if (!closed) AddLog("Error", "DXGI", error.Message);
        }
        try
        {
            var runtime = await Task.Run(FfmpegRuntime.Initialize);
            if (closed) return;
            DecoderCapabilities = await Task.Run(() => VRThumbnailMaker.Media.Decoding.DecoderCapabilities.Probe(Adapters));
            if (closed) return;
            mediaReady = true;
            var active = DecoderCapabilities.Where(capability => capability.DeviceReady).Select(capability => capability.Backend).Distinct();
            VideoProcessingStatus = $"FFmpeg {runtime.Version} · ready devices: {string.Join(", ", active.Prepend(DecodeBackend.Cpu))}";
            AddLog("Info", "FFmpeg", $"{VideoProcessingStatus} · libwebp: {runtime.Webp} · build: {string.Join(", ", runtime.DeviceTypes)}");
            foreach (var capability in DecoderCapabilities)
                AddLog(capability.DeviceReady ? "Info" : "Error", capability.Adapter.Name,
                    $"{capability.Backend}: {capability.DeviceError ?? $"device ready · codec candidates {string.Join(", ", capability.CompiledCodecs)}"}");
            RequestFrame(immediate: true);
            await Task.Run(VRThumbnailMaker.Media.Encoding.AnimationEncoder.Detect);
            if (!closed)
                foreach (var output in Settings.Outputs) output.RefreshEncoders();
        }
        catch (Exception error) when (error is IOException or DllNotFoundException or InvalidOperationException or EntryPointNotFoundException or BadImageFormatException or PlatformNotSupportedException)
        {
            if (closed) return;
            VideoProcessingStatus = error.Message;
            FrameStatus = "FFmpeg unavailable · see Log";
            AddLog("Error", "FFmpeg", error.Message);
        }
    }

    private GpuAdapter? ChosenAdapter => Adapters.FirstOrDefault(adapter =>
        Settings.Gpu == AdapterLabel(adapter) || Settings.Gpu == $"Adapter {adapter.Index}") ??
        Adapters.FirstOrDefault(adapter => adapter.VendorId == 0x10DE) ?? Adapters.FirstOrDefault();

    private void OnNativeLog(int severity, string message) =>
        PostMediaLog(severity <= 16 ? "Error" : "Info", "FFmpeg", message);

    private void PostMediaLog(string level, string source, string message)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!closed) AddLog(level, source, message);
        }));
    }

    private void ClearFrame()
    {
        CancelPlayback();
        playbackFallback = null;
        frameRequest?.Cancel();
        renderRequest?.Cancel();
        currentFrame = null;
        OnPropertyChanged(nameof(ViewportTransform));
        OnPropertyChanged(nameof(EyeResolution));
        SourceFrame = null;
        ProjectedFrame = null;
        DecoderStatus = "—";
        RenderStatus = "—";
        MediaDetails = "";
        OnPropertyChanged(nameof(SourceHeading));
        OnPropertyChanged(nameof(Duration));
        OnPropertyChanged(nameof(DurationText));
    }

    private async void RequestFrame(bool immediate = false, bool forceExact = false, FrameSeekMode? mode = null)
    {
        if (closed || !mediaReady || SelectedMedia is not { Sample: false } item) return;
        frameRequest?.Cancel();
        renderRequest?.Cancel();
        using var request = new CancellationTokenSource();
        frameRequest = request;
        var token = request.Token;
        try
        {
            if (!immediate) await Task.Delay(180, token);
            FrameStatus = "Reading frame…";
            var first = Settings.Acceleration switch
            {
                "NVDEC" => DecodeBackend.Nvdec,
                "D3D11VA" => DecodeBackend.D3D11Va,
                "Quick Sync" => DecodeBackend.QuickSync,
                _ => DecodeBackend.Cpu
            };
            var adapter = ChosenAdapter;
            if (Settings.Gpu != "Automatic adapter" &&
                !Adapters.Any(info => Settings.Gpu == AdapterLabel(info) || Settings.Gpu == $"Adapter {info.Index}"))
                AddLog("Info", "DXGI", $"Configured adapter {Settings.Gpu} is unavailable. Using {adapter?.Name ?? "CPU"}.");
            var result = await reader.ReadAsync(item.Path, TimeSpan.FromSeconds(Seek), adapter, playbackFallback ?? first,
                playbackFallback is null && Settings.Acceleration == "Automatic", Settings.CpuFallback,
                TimeSpan.FromSeconds(Math.Clamp(Settings.TimeoutSeconds, 1, 600)),
                message => PostMediaLog("Info", "Decoder fallback", message), token,
                mode ?? (FastSeek && !forceExact ? FrameSeekMode.Keyframe : FrameSeekMode.AtOrAfter));
            if (token.IsCancellationRequested || closed || item != SelectedMedia) return;
            currentFrame = result;
            OnPropertyChanged(nameof(ViewportTransform));
            OnPropertyChanged(nameof(EyeResolution));
            OnPropertyChanged(nameof(SourceHeading));
            SourceFrame = ToBitmap(result.Frame);
            var stream = result.Metadata.Video;
            var summary = $"{stream.Width} × {stream.Height} · {stream.Codec} {stream.BitDepth}-bit · {result.Metadata.Duration:hh\\:mm\\:ss}";
            item.SetVideoDetails($"{summary} · {stream.FramesPerSecond:0.##} fps · {result.Metadata.FileSize / 1048576d:N1} MiB");
            var audio = result.Metadata.Streams.Where(value => value.Kind == "AUDIO")
                .Select(value => $"{value.Codec} {value.Channels}ch {value.SampleRate:N0} Hz");
            var tier = MediaItem.ResolutionTier(stream.Width, stream.Height);
            MediaDetails = (tier.Length > 0 ? tier + " · " : "") + $"{summary} · {result.Metadata.FileSize / (1024d * 1024):N1} MiB\n" +
                $"{stream.Profile ?? "—"} · {stream.FramesPerSecond:0.##} fps · {stream.PixelFormat ?? "—"} · {result.Metadata.BitRate / 1000:N0} kb/s\n" +
                $"Color {stream.ColorSpace ?? "—"} / {stream.ColorRange ?? "—"} · Rotation {stream.Rotation?.ToString("0.##") ?? "—"}\n" +
                $"Audio · {string.Join(", ", audio.DefaultIfEmpty("—"))}";
            DecoderStatus = $"{result.Backend} ({result.DecoderName})";
            FrameStatus = $"PTS {result.Frame.Timestamp:hh\\:mm\\:ss\\.fff} · single frame";
            OnPropertyChanged(nameof(Duration));
            OnPropertyChanged(nameof(DurationText));
            SetPlayhead(result.Frame.Timestamp.TotalSeconds);
            if (immediate) AddLog("Info", item.Name, $"{item.Details} · {DecoderStatus} · {result.BytesRead:N0} AVIO bytes");
            RequestProjection();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested && !closed)
            {
                FrameStatus = "Frame extraction failed · see Log";
                AddLog("Error", item.Name, error.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(frameRequest, request)) frameRequest = null;
        }
    }

    private async void RequestProjection()
    {
        Volatile.Write(ref playbackTransform, ViewportTransform);
        if (IsPlaying) return;
        if (closed || currentFrame is not { } result) return;
        renderRequest?.Cancel();
        using var request = new CancellationTokenSource();
        renderRequest = request;
        var token = request.Token;
        try
        {
            await Task.Delay(40, token);
            var transform = ViewportTransform;
            var size = transform.PreviewSize;
            var adapter = ChosenAdapter;
            var projected = result.RetainedOnGpu
                ? await reader.ProjectRetainedAsync(result, transform, size.Width, size.Height, token)
                : await Task.Run(() => DrawFrame(result.Frame, transform, adapter, token), token);
            if (token.IsCancellationRequested || closed || !ReferenceEquals(currentFrame, result)) return;
            ProjectedFrame = ToBitmap(projected);
            RenderStatus = DescribePreviewRenderer(result.RetainedOnGpu);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested && !closed)
            {
                ProjectedFrame = null;
                RenderStatus = "Unavailable · see Log";
                AddLog("Error", "Direct3D 11", error.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(renderRequest, request)) renderRequest = null;
        }
    }

    public string EyeResolution
    {
        get
        {
            if (currentFrame?.Metadata.Video is not { } stream) return "";
            return ViewportTransform.Mapping?.Layout switch
            {
                StereoLayout.SideBySide => Localization.UiLanguage.Format("SBS · per eye {0} × {1} px", stream.Width / 2, stream.Height),
                StereoLayout.TopBottom => Localization.UiLanguage.Format("Top-bottom · per eye {0} × {1} px", stream.Width, stream.Height / 2),
                _ => ""
            };
        }
    }

    public VrTransform ViewportTransform => CreateTransform(Correction, currentFrame?.Metadata);

    private static VrTransform CreateTransform(VrOptions correction, VideoMetadata? metadata)
    {
        var stereo = metadata?.Video.Tags.GetValueOrDefault("stereo_layout_code");
        var layout = correction.StereoLayout switch
        {
            "Mono" => StereoLayout.Mono,
            "Top-Bottom" => StereoLayout.TopBottom,
            "SBS" => StereoLayout.SideBySide,
            _ when stereo == "2" => StereoLayout.TopBottom,
            _ when stereo == "1" || correction.Eye is "Left" or "Right" => StereoLayout.SideBySide,
            _ => StereoLayout.Mono
        };
        var eye = correction.Eye switch
        {
            "Left" => StereoEye.Left,
            "Right" => StereoEye.Right,
            "Auto" when layout != StereoLayout.Mono => StereoEye.Left,
            _ => StereoEye.None
        };
        var projection = correction.Projection switch
        {
            "Fisheye 180°" => VrProjection.EquidistantFisheye180,
            "Equirectangular 180°" => VrProjection.Equirectangular180,
            _ => VrProjection.None
        };
        var input = Enum.TryParse<InputProjection>(correction.InputMode, out var inputMode) ? inputMode : InputProjection.Legacy;
        var output = Enum.TryParse<OutputProjection>(correction.OutputMode, out var outputMode) ? outputMode : OutputProjection.Legacy;
        var rightLens = eye == StereoEye.Right && layout != StereoLayout.Mono && correction.UseRightLens;
        var spherical = metadata?.Video.Tags.GetValueOrDefault("spherical_projection_code");
        var autoEquirectangular = correction.InputMode == "Auto" && spherical is "0" or "3";
        if (autoEquirectangular) input = InputProjection.Equirectangular;
        if (correction.InputMode == "Auto" && !autoEquirectangular) projection = VrProjection.None;
        var cube = input is InputProjection.Cubemap or InputProjection.Eac;
        var sourceHorizontal = cube ? 360 : autoEquirectangular ? spherical == "0" ? 360 : 180 : correction.SourceHorizontal;
        var sourceVertical = cube || autoEquirectangular ? 180 : correction.SourceVertical;
        var useSourceFov = output == OutputProjection.Equirectangular && correction.UseSourceFov;
        var limit = output switch
        {
            OutputProjection.Rectilinear => 179,
            OutputProjection.Cylindrical or OutputProjection.Equirectangular => 360,
            _ => VrTransform.MaximumHorizontalFov
        };
        return new(eye, projection, Math.Clamp(useSourceFov ? sourceHorizontal : correction.Fov, 20, limit), correction.Yaw, correction.Pitch, correction.Roll,
            correction.WideView, correction.PreviewAspect switch
            {
                "4:3" => 4d / 3, "3:4" => 3d / 4, "1:1" => 1, "9:16" => 9d / 16, "21:9" => 21d / 9, _ => 16d / 9
            }, correction.CenterMagnification, correction.EdgeStretchCorrection,
            correction.EdgeMode == "Radial" ? EdgeStretchMode.Radial : EdgeStretchMode.Horizontal,
            new(layout, input, output, sourceHorizontal, sourceVertical, useSourceFov ? sourceVertical : correction.OutputVertical, correction.PaniniDistance,
                correction.VerticalCompression, Math.Clamp(rightLens ? correction.RightLensCenterX : correction.LensCenterX, 0, 1),
                Math.Clamp(rightLens ? correction.RightLensCenterY : correction.LensCenterY, 0, 1),
                Math.Clamp(rightLens ? correction.RightLensRadius : correction.LensRadius, .01, 1), Math.Clamp(correction.MaskLeft, 0, .49),
                Math.Clamp(correction.MaskTop, 0, .49), Math.Clamp(correction.MaskRight, 0, .49),
                Math.Clamp(correction.MaskBottom, 0, .49)));
    }

    private static string CreateProjectionSignature(VrOptions correction) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            Version = 1, correction.InputMode, correction.StereoLayout, correction.Eye, correction.UseSourceFov,
            Transform = CreateTransform(correction, null)
        });

    private BgraFrame DrawFrame(BgraFrame frame, VrTransform transform, GpuAdapter? adapter, CancellationToken token)
    {
        renderGate.Wait(token);
        try
        {
            if (renderer is null || renderAdapter != adapter)
            {
                renderer?.Dispose();
                renderer = null;
                uploaded = null;
                try
                {
                    renderer = new D3D11VrRenderer(adapter);
                    previewUsesWarp = false;
                }
                catch (SharpGen.Runtime.SharpGenException)
                {
                    renderer = new D3D11VrRenderer(null, useWarp: true);
                    previewUsesWarp = true;
                }
                renderAdapter = adapter;
            }
            if (!ReferenceEquals(uploaded, frame))
            {
                renderer.Upload(frame);
                uploaded = frame;
            }
            var size = transform.PreviewSize;
            try { return renderer.Render(transform, size.Width, size.Height); }
            catch
            {
                renderer.Dispose();
                renderer = null;
                uploaded = null;
                throw;
            }
        }
        finally { renderGate.Release(); }
    }

    private string DescribePreviewRenderer(bool retainedOnGpu) => retainedOnGpu ? "D3D11 HLSL · GPU surface → preview"
        : previewUsesWarp ? "D3D11 WARP · CPU" : "D3D11 HLSL · BGRA upload";

    private static BitmapSource ToBitmap(BgraFrame frame)
    {
        var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null, frame.Pixels, frame.Stride);
        bitmap.Freeze();
        return bitmap;
    }

    internal async Task CloseMediaAsync()
    {
        closed = true;
        StopCatalogWatchers();
        catalogRequest?.Cancel();
        await catalogTask;
        if (catalogLoaded)
        {
            try { await SaveCatalogAsync(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { AddLog("Error", "File organizer", error.Message); }
        }
        libraryWatcher?.Dispose();
        outputLookup?.Cancel();
        snapshotRestore?.Cancel();
        thumbnailPreviewRequest?.Cancel();
        thumbnailExportRequest?.Cancel();
        outputTimer?.Stop();
        foreach (var snapshot in snapshots.Values) snapshot.Dispose();
        snapshots.Clear();
        CancelPlayback();
        FfmpegRuntime.Message -= OnNativeLog;
        frameRequest?.Cancel();
        renderRequest?.Cancel();
        scanCancellation?.Cancel();
        libraryProbes.Cancel();
        await reader.DisposeAsync();
        if (PlayOutputCommand.ExecutionTask is { } previewTask) await previewTask;
        await thumbnailGate.WaitAsync();
        thumbnailGate.Release();
        await renderGate.WaitAsync();
        try { renderer?.Dispose(); }
        finally { renderGate.Release(); }
    }
}
