using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VRThumbnailMaker.App.Thumbnails;
using VRThumbnailMaker.Core.Models;
using VRThumbnailMaker.Media.Thumbnails;

namespace VRThumbnailMaker.App.ViewModels;

public sealed partial class WorkspaceViewModel
{
    private readonly ThumbnailGenerator thumbnailGenerator = new();
    private readonly SemaphoreSlim thumbnailGate = new(1);
    private CancellationTokenSource? thumbnailPreviewRequest;
    private CancellationTokenSource? thumbnailExportRequest;
    private DispatcherTimer? outputTimer;
    private ThumbnailPreview? latestPreview;
    private int previewIndex;

    [ObservableProperty] private BitmapSource? outputImage;
    [ObservableProperty] private string outputSummary = "Choose a video to preview.";
    [ObservableProperty] private string outputStatusText = "";
    [ObservableProperty] private string outputTimes = "";
    [ObservableProperty] private double outputProgress;
    [ObservableProperty] private IReadOnlyList<string> generatedFiles = [];
    [ObservableProperty] private string? selectedGeneratedFile;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PlayOutputCommand))]
    private bool outputBusy;

    partial void OnTabChanged(int value)
    {
        if (value == 1)
        {
            CancelPlayback();
            InvalidateThumbnailPreview();
        }
        else
        {
            thumbnailPreviewRequest?.Cancel();
            outputTimer?.Stop();
        }
    }

    private static ThumbnailOptions GetThumbnailOptions(OutputOption option)
    {
        var aspect = option.Aspect?.Split(':');
        if (aspect is not { Length: 2 } ||
            !double.TryParse(aspect[0], NumberStyles.Float, CultureInfo.CurrentCulture, out var width) ||
            !double.TryParse(aspect[1], NumberStyles.Float, CultureInfo.CurrentCulture, out var height) || width <= 0 || height <= 0)
            throw new ArgumentException("Enter an aspect such as 16:9.");
        var kind = option.Type switch
        {
            "sheet" => ThumbnailKind.Sheet,
            "slideshow" => ThumbnailKind.Slideshow,
            "preview" => ThumbnailKind.Clips,
            "grid" => ThumbnailKind.MotionGrid,
            _ => throw new ArgumentException("Unknown output type.")
        };
        return new(kind, option.Width, option.Height, option.Cols, option.Rows, width / height, option.Gap, option.Margin,
            option.Background, option.Timestamps, option.VideoInfo, option.Quality, option.Loop,
            kind == ThumbnailKind.Slideshow ? option.SceneCount : option.ClipCount,
            option.SceneMilliseconds, option.Fps, kind == ThumbnailKind.MotionGrid ? option.MotionSeconds : option.ClipSeconds,
            option.ExcludeStart, option.ExcludeEnd, kind == ThumbnailKind.Sheet
                ? option.SavePng ? AnimationFormat.Png : AnimationFormat.WebP : option.Format,
            option.Codec, option.EncoderDevice, option.Encoder ?? "Automatic",
            option.IsBitrate ? "Bitrate" : "Quality", option.VideoQuality, option.Bitrate, option.Speed, option.GifColors, option.GifDither);
    }

    private IReadOnlyList<DecodeBackend> ThumbnailBackends(GpuAdapter? adapter)
    {
        var choices = Settings.Acceleration switch
        {
            "CPU" => new[] { DecodeBackend.Cpu },
            "NVDEC" => [DecodeBackend.Nvdec, DecodeBackend.Cpu],
            "D3D11VA" => [DecodeBackend.D3D11Va, DecodeBackend.Cpu],
            "Quick Sync" => [DecodeBackend.QuickSync, DecodeBackend.Cpu],
            _ => (adapter?.PreferredBackends ?? [DecodeBackend.Cpu]).ToArray()
        };
        return choices.Where(choice => choice != DecodeBackend.Cpu || Settings.CpuFallback ||
            Settings.Acceleration == "CPU").ToArray();
    }

    private async Task<ThumbnailRun> RunThumbnailsAsync(string source, IReadOnlyList<ThumbnailDestination> destinations,
        VrOptions correction, bool preview, string collision, CancellationToken token)
    {
        var adapter = ChosenAdapter;
        var choices = ThumbnailBackends(adapter);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(Settings.TimeoutSeconds, 1, 600));
        var fallback = Settings.CpuFallback;
        var dispatcher = Application.Current.Dispatcher;
        var progress = new Progress<ThumbnailProgress>(value =>
        {
            if (closed || token.IsCancellationRequested || (preview && OutputBusy)) return;
            if (!preview && value.CompletedPath is { } path && !GeneratedFiles.Contains(path))
            {
                GeneratedFiles = [.. GeneratedFiles, path];
                SelectedGeneratedFile ??= path;
            }
            if (!preview && (value.Message.Contains("unavailable. Trying", StringComparison.Ordinal) ||
                value.IsOutputNotice))
                AddLog("Info", Path.GetFileName(source), value.Message);
            OutputStatusText = value.Message;
            OutputProgress = value.Percent;
        });
        await thumbnailGate.WaitAsync(token);
        try
        {
            return await RunThumbnailStaAsync(() => thumbnailGenerator.Run(source, destinations,
                metadata => CreateTransform(correction, metadata), choices, adapter, timeout, preview, collision,
                path => dispatcher.Invoke(() => !token.IsCancellationRequested && MessageBox.Show(Application.Current.MainWindow,
                    $"Replace the existing output?\n{path}", "Output collision", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes), progress, token,
                encoders: options => VRThumbnailMaker.Media.Encoding.AnimationEncoder.Available(options.Codec, options.EncoderDevice,
                    fallback || options.Encoder != "Automatic"),
                projectionSignature: preview ? null : CreateProjectionSignature(correction)));
        }
        finally { thumbnailGate.Release(); }
    }

    private static Task<ThumbnailRun> RunThumbnailStaAsync(Func<ThumbnailRun> render)
    {
        var completion = new TaskCompletionSource<ThumbnailRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                ThumbnailRun result;
                try { result = render(); }
                finally
                {
                    // DrawingVisual and RenderTargetBitmap create per-thread WPF resources.
                    Dispatcher.FromThread(Thread.CurrentThread)?.InvokeShutdown();
                }
                completion.SetResult(result);
            }
            catch (OperationCanceledException error) { completion.SetCanceled(error.CancellationToken); }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true, Name = "Thumbnail composition" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private void InvalidateThumbnailPreview()
    {
        thumbnailPreviewRequest?.Cancel();
        outputTimer?.Stop();
        if (Tab != 1 || closed) return;
        latestPreview = null;
        OutputImage = null;
        OutputTimes = "";
        if (OutputBusy) return;
        OutputSummary = SelectedMedia is { } selected
            ? $"{selected.Name} · {CurrentOutput.Width}×{CurrentOutput.Height}"
            : "Choose a video to preview.";
        OutputStatusText = SelectedMedia is null ? "" : "Press Preview to load video frames.";
        OutputProgress = 0;
    }

    private bool CanPlayOutput() => SelectedMedia is not null && !OutputBusy;

    [RelayCommand(CanExecute = nameof(CanPlayOutput))]
    private async Task PlayOutputAsync()
    {
        if (SelectedMedia is not { } selected || OutputBusy || closed || Tab != 1) return;
        if (latestPreview is not null)
        {
            StartOutputPlayback();
            return;
        }
        using var request = new CancellationTokenSource();
        thumbnailPreviewRequest = request;
        var token = request.Token;
        try
        {
            OutputSummary = $"{selected.Name} · {CurrentOutput.Width}×{CurrentOutput.Height} output";
            OutputStatusText = "Preparing preview…";
            var correction = Correction.Copy();
            var run = await RunThumbnailsAsync(selected.Path, [new(GetThumbnailOptions(CurrentOutput), null)],
                correction, true, "Skip", token);
            if (token.IsCancellationRequested || closed || Tab != 1) return;
            latestPreview = run.Preview!;
            previewIndex = 0;
            OutputImage = latestPreview.Images[0];
            var plan = latestPreview.Plan;
            var seconds = plan.Frames.Sum(frame => (long)frame.DurationMilliseconds) / 1000d;
            OutputSummary = $"{selected.Name} · {plan.Width}×{plan.Height} preview / {plan.Options.Width}×{plan.Options.Height} output" +
                (seconds > 0 ? $" · {seconds:0.###} s · {plan.Frames.Count} frames" : "") +
                $"\n{correction.Eye} · {correction.Projection} · FOV {correction.Fov:0.#}° · Yaw {correction.Yaw:0.#}° · Pitch {correction.Pitch:0.#}° · Roll {correction.Roll:0.#}°";
            if (plan.Options.Kind != ThumbnailKind.Sheet)
                OutputSummary += "\n" + Localization.UiLanguage.Text("Preview before encoding. Open the generated file to check compression or palette.");
            OutputTimes = string.Join("  ·  ", latestPreview.Positions.Take(20).Select(value => value.ToString(@"hh\:mm\:ss\.fff")));
            if (latestPreview.Positions.Count > 20) OutputTimes += $"  … +{latestPreview.Positions.Count - 20}";
            OutputStatusText = $"Ready · {run.Backend} · {run.Samples} extracted, {run.Reused} reused";
            OutputProgress = 100;
            StartOutputPlayback();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested && !closed)
            {
                OutputStatusText = error.Message;
                AddLog("Error", selected.Name, error.Message);
            }
        }
        finally { if (ReferenceEquals(thumbnailPreviewRequest, request)) thumbnailPreviewRequest = null; }
    }

    private void StartOutputPlayback()
    {
        if (latestPreview is not { Images.Count: > 1 } preview) return;
        OutputImage = preview.Images[previewIndex];
        if (outputTimer is null)
        {
            outputTimer = new DispatcherTimer(DispatcherPriority.Background);
            outputTimer.Tick += AdvanceOutput;
        }
        outputTimer.Interval = TimeSpan.FromMilliseconds(preview.Plan.Frames[previewIndex].DurationMilliseconds);
        outputTimer.Start();
    }

    private void AdvanceOutput(object? sender, EventArgs args)
    {
        if (latestPreview is not { } preview) { outputTimer?.Stop(); return; }
        if (previewIndex + 1 == preview.Images.Count)
        {
            previewIndex = 0;
            if (!preview.Plan.Options.Loop)
            {
                outputTimer?.Stop();
                OutputImage = preview.Images[^1];
                return;
            }
        }
        else previewIndex++;
        OutputImage = preview.Images[previewIndex];
        outputTimer!.Interval = TimeSpan.FromMilliseconds(preview.Plan.Frames[previewIndex].DurationMilliseconds);
    }

    [RelayCommand] private void PauseOutput() => outputTimer?.Stop();

    [RelayCommand]
    private async Task GenerateThumbnailsAsync()
    {
        if (SelectedMedia is not { } selected || closed) return;
        thumbnailPreviewRequest?.Cancel();
        outputTimer?.Stop();
        CancelPlayback();
        using var request = new CancellationTokenSource();
        thumbnailExportRequest = request;
        OutputBusy = true;
        GeneratedFiles = [];
        SelectedGeneratedFile = null;
        OutputProgress = 0;
        OutputStatusText = "Preparing output…";
        var clock = Stopwatch.StartNew();
        try
        {
            var snapshot = Settings.Copy();
            var correction = Correction.Copy();
            var outputs = Enumerable.Range(0, snapshot.Outputs.Length).Where(i => snapshot.Outputs[i].Enabled)
                .Select(i =>
                {
                    var target = Resolve(selected.Path, i, correction, snapshot);
                    return new ThumbnailDestination(GetThumbnailOptions(target.Settings), target.Path);
                }).ToArray();
            var run = await RunThumbnailsAsync(selected.Path, outputs, correction, false, snapshot.Collision, request.Token);
            GeneratedFiles = run.Files.Select(file => file.Path).ToArray();
            SelectedGeneratedFile = GeneratedFiles.FirstOrDefault();
            OutputProgress = 100;
            OutputStatusText = run.Backend is null ? "Existing outputs skipped." : $"Saved {GeneratedFiles.Count}/{outputs.Length} · {run.Backend}";
            AddLog("Info", selected.Name, $"{OutputStatusText} · {clock.Elapsed.TotalSeconds:F2}s total · {run.ExtractTime.TotalSeconds:F2}s extraction · {run.Samples} frames · {run.Reused} reused · {run.ReadBytes:N0} AVIO bytes");
            foreach (var file in run.Files)
                AddLog("Info", Path.GetFileName(file.Path), $"{file.Encoder} · {file.Bytes:N0} bytes · {file.WriteTime.TotalSeconds:F2}s write · {file.Path}");
            if (GeneratedFiles.Count > 0) selected.OutputStatus = $"{GeneratedFiles.Count} matching output(s)";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { OutputStatusText = "Canceled · completed files were kept"; }
        catch (Exception error)
        {
            OutputStatusText = error.Message;
            AddLog("Error", selected.Name, error.Message);
        }
        finally
        {
            OutputBusy = false;
            thumbnailExportRequest = null;
        }
    }

    [RelayCommand] private void CancelThumbnailOutput() => thumbnailExportRequest?.Cancel();

    [RelayCommand]
    private void OpenThumbnailFile() => OpenThumbnailPath(SelectedGeneratedFile);

    [RelayCommand]
    private void OpenThumbnailFolder() => OpenThumbnailPath(SelectedGeneratedFile is { } file ? Path.GetDirectoryName(file) : null);

    private void OpenThumbnailPath(string? path)
    {
        if (path is null) return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        { OutputStatusText = error.Message; }
    }
}
