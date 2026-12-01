using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VRThumbnailMaker.Core.Models;

namespace VRThumbnailMaker.App.ViewModels;

public sealed partial class WorkspaceViewModel
{
    private CancellationTokenSource? playbackRequest;
    private bool updatingPlayhead;
    private VrTransform? playbackTransform;
    private bool seekDragging;
    private double playbackRate = 1;
    private DecodeBackend? playbackFallback;

    [ObservableProperty] private bool isPlaying;
    [ObservableProperty] private double playbackSpeed = 1;
    [ObservableProperty] private string seekText = "";
    [ObservableProperty] private bool fastSeek;
    [ObservableProperty] private string playbackMetrics = "FPS N/A · AVIO N/A";
    public double[] PlaybackSpeeds { get; } = [.25, .5, 1, 1.5, 2, 4];
    public string[] PreviewAspects => VrOptions.PreviewAspects;
    public string GpuName => ChosenAdapter?.Name ?? "GPU N/A";
    partial void OnPlaybackSpeedChanged(double value) => Volatile.Write(ref playbackRate, value is >= .25 and <= 4 ? value : 1);

    [RelayCommand]
    private async Task PlayVideoAsync()
    {
        if (closed || currentFrame is not { } initial || SelectedMedia is not { } item || frameRequest is not null)
            return;

        using var request = new CancellationTokenSource();
        playbackRequest = request;
        var token = request.Token;
        renderRequest?.Cancel();
        var adapter = ChosenAdapter;
        var dispatcher = Application.Current.Dispatcher;
        var clock = Stopwatch.StartNew();
        using var process = Process.GetCurrentProcess();
        var cpuTime = process.TotalProcessorTime;
        var displayed = 0;
        var lastBytes = initial.BytesRead;
        Volatile.Write(ref playbackTransform, ViewportTransform);
        IsPlaying = true;
        FrameStatus = "Playing · video only";
        try
        {
            var start = Duration > 0 && Seek >= Duration - 0.001 ? 0 : Seek;
            await reader.PlayAsync(initial, TimeSpan.FromSeconds(start), () => Volatile.Read(ref playbackRate),
                () => Volatile.Read(ref playbackTransform)!,
                (frame, transform) => DrawFrame(frame, transform, adapter, token),
                (frame, projected) =>
                {
                    var sourceImage = ToBitmap(frame.Frame);
                    var correctedImage = ToBitmap(projected);
                    dispatcher.Invoke(() =>
                    {
                        if (closed || item != SelectedMedia ||
                            (token.IsCancellationRequested && (seekDragging || frameRequest is not null))) return;
                        currentFrame = frame;
                        SourceFrame = sourceImage;
                        ProjectedFrame = correctedImage;
                        SetPlayhead(frame.Frame.Timestamp.TotalSeconds);
                        RenderStatus = frame.RetainedOnGpu ? "D3D11 HLSL · GPU surface → preview" : "D3D11 HLSL · BGRA upload";
                        displayed++;
                        if (clock.Elapsed.TotalSeconds >= 1)
                        {
                            var elapsed = clock.Elapsed.TotalSeconds;
                            process.Refresh();
                            var currentCpu = process.TotalProcessorTime;
                            var cpu = (currentCpu - cpuTime).TotalSeconds * 100 / elapsed / Environment.ProcessorCount;
                            PlaybackMetrics = $"{displayed / elapsed:F1} FPS · CPU {cpu:F1}% · AVIO {(frame.BytesRead - lastBytes) / elapsed / 1024:F0} KiB/s";
                            cpuTime = currentCpu;
                            lastBytes = frame.BytesRead;
                            displayed = 0;
                            clock.Restart();
                        }
                    }, DispatcherPriority.Render);
                }, token);
            if (ReferenceEquals(playbackRequest, request) && item == SelectedMedia)
            {
                if (Duration > 0) SetPlayhead(Duration);
                FrameStatus = "End of video";
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!closed && !token.IsCancellationRequested && item == SelectedMedia)
            {
                FrameStatus = "Playback failed · seek to retry";
                AddLog("Error", item.Name, error.Message);
                var decoderFailure = error is InvalidOperationException or NotSupportedException or SharpGen.Runtime.SharpGenException ||
                    error.Message.StartsWith("Decode frame", StringComparison.Ordinal) ||
                    error.Message.StartsWith("Send video packet", StringComparison.Ordinal);
                if (decoderFailure && initial.Backend != DecodeBackend.Cpu)
                {
                    playbackFallback = initial.Backend == DecodeBackend.Nvdec && Settings.Acceleration == "Automatic" &&
                        DecoderCapabilities.Any(x => x.Adapter == adapter && x.Backend == DecodeBackend.D3D11Va && x.DeviceReady)
                        ? DecodeBackend.D3D11Va : Settings.CpuFallback ? DecodeBackend.Cpu : null;
                }
                if (playbackFallback is { } fallback && fallback != initial.Backend)
                {
                    AddLog("Info", item.Name, $"Playback fallback · {fallback}");
                    await reader.ReleaseAsync();
                    if (item == SelectedMedia && !closed && !token.IsCancellationRequested)
                        RequestFrame(immediate: true, forceExact: true);
                }
            }
        }
        finally
        {
            if (ReferenceEquals(playbackRequest, request))
            {
                playbackRequest = null;
                IsPlaying = false;
                PlaybackMetrics = "FPS N/A · AVIO N/A";
                if (token.IsCancellationRequested && !closed && item == SelectedMedia && frameRequest is null)
                {
                    FrameStatus = "Paused";
                    RequestProjection();
                }
            }
        }
    }

    [RelayCommand] private void PauseVideo() => CancelPlayback();

    [RelayCommand]
    private void StopVideo() => SeekNow(0);

    [RelayCommand]
    private void PreviousFrame() => Step(-1);

    [RelayCommand]
    private void NextFrame() => Step(1);

    private void Step(int direction)
    {
        if (currentFrame is not { } frame) return;
        if (direction > 0)
            SeekNow(frame.Frame.Timestamp.TotalSeconds + 0.000002);
        else
        {
            CancelPlayback();
            SetPlayhead(frame.Frame.Timestamp.TotalSeconds);
            RequestFrame(immediate: true, mode: FrameSeekMode.Previous);
        }
    }

    [RelayCommand]
    private void SeekToTime()
    {
        if (double.TryParse(SeekText, NumberStyles.Float, CultureInfo.CurrentCulture, out var seconds) && double.IsFinite(seconds))
            SeekNow(seconds);
        else if (TimeSpan.TryParse(SeekText, CultureInfo.CurrentCulture, out var time))
            SeekNow(time.TotalSeconds);
        else
            FrameStatus = "Enter seconds or hh:mm:ss.fff.";
    }

    private void SeekNow(double seconds)
    {
        CancelPlayback();
        SetPlayhead(Duration > 0 ? Math.Clamp(seconds, 0, Duration) : Math.Max(0, seconds));
        RequestFrame(immediate: true, forceExact: true);
    }

    private void SetPlayhead(double position)
    {
        updatingPlayhead = true;
        try { Seek = position; }
        finally { updatingPlayhead = false; }
    }

    private void CancelPlayback() => playbackRequest?.Cancel();

    internal void StartSeekDrag()
    {
        seekDragging = true;
        CancelPlayback();
        frameRequest?.Cancel();
    }

    internal void FinishSeekDrag()
    {
        seekDragging = false;
        RequestFrame(immediate: true);
    }
}
