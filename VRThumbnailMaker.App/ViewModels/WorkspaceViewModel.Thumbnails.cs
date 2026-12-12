using System.Diagnostics;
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
    private CancellationTokenSource? snapshotRestore;
    private (string Path, string Type)? activePreviewKey;
    [ObservableProperty] private bool showSavedGallery;
    private bool ViewingActivePreview => !ShowSavedGallery && Tab == 1 && activePreviewKey is { } key &&
        SelectedMedia?.Path == key.Path && CurrentOutput.Type == key.Type;
    [ObservableProperty] private bool previewRunning;
    [ObservableProperty] private string previewJobName = "";
    [ObservableProperty] private string previewJobStatus = "";
    [ObservableProperty] private double previewJobPercent;
    private CancellationTokenSource? thumbnailExportRequest;
    private string? runningCollision;
    public string DisplayedCollision => runningCollision ?? Settings.Collision;
    private DispatcherTimer? outputTimer;
    private ThumbnailPreview? latestPreview;
    private readonly Dictionary<(string Path, string Type), PreviewSnapshot> snapshots = [];
    private PreviewSnapshot? displayedSnapshot;
    private int previewIndex;

    [ObservableProperty] private BitmapSource? outputImage;
    [ObservableProperty] private string outputSummary = "Choose a video to preview.";
    [ObservableProperty] private string outputStatusText = "";
    [ObservableProperty] private string outputTimes = "";
    [ObservableProperty] private double outputProgress;
    [ObservableProperty] private IReadOnlyList<string> generatedFiles = [];
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenThumbnailFileCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleSavedGalleryCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenThumbnailFolderCommand))]
    private string? selectedGeneratedFile;
    private readonly Dictionary<string, HashSet<string>> savedOutputPaths = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? outputLookup;
    private string? listedSource;
    [ObservableProperty] private string existingOutputStatus = "";

    private void RememberOutput(string source, string path)
    {
        if (!savedOutputPaths.TryGetValue(source, out var paths))
            savedOutputPaths[source] = paths = new(StringComparer.OrdinalIgnoreCase);
        paths.Add(path);
    }

    private async void RefreshExistingOutputs()
    {
        outputLookup?.Cancel();
        var media = SelectedMedia;
        if (listedSource != media?.Path)
        {
            ShowSavedGallery = false;
            listedSource = media?.Path;
            SelectedGeneratedFile = null;
            GeneratedFiles = [];
            ExistingOutputStatus = "";
        }
        if (closed || Tab != 1 || media is not { Sample: false }) return;
        using var request = new CancellationTokenSource();
        outputLookup = request;
        try
        {
            await Task.Delay(180, request.Token);
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Settings.Outputs.Length; i++)
            {
                try { paths.Add(Resolve(media.Path, i, Correction, Settings).Path); }
                catch (Exception error) when (error is ArgumentException or PathTooLongException or NotSupportedException) { }
            }
            if (savedOutputPaths.TryGetValue(media.Path, out var saved)) paths.UnionWith(saved);
            foreach (var job in Jobs.Where(job => string.Equals(job.Source, media.Path, StringComparison.OrdinalIgnoreCase)))
                foreach (var output in job.Outputs)
                    paths.Add(output.ResultPath ?? output.Path);
            paths.Remove(media.Path);
            var files = await Task.Run(() => paths.Where(path =>
            {
                request.Token.ThrowIfCancellationRequested();
                return File.Exists(path);
            }).ToArray(), request.Token);
            if (request.IsCancellationRequested || closed) return;
            var preferred = SelectedGeneratedFile;
            if (!GeneratedFiles.SequenceEqual(files, StringComparer.OrdinalIgnoreCase)) GeneratedFiles = files;
            if (files.Length == 0) ShowSavedGallery = false;
            SelectedGeneratedFile = files.Contains(preferred, StringComparer.OrdinalIgnoreCase) ? preferred : files.FirstOrDefault();
            ExistingOutputStatus = files.Length == 0 ? "No matching files found" : "";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (outputLookup == request) outputLookup = null; }
    }
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PlayOutputCommand))]
    private bool outputBusy;

    partial void OnTabChanged(int value)
    {
        if (value == 4) _ = OpenOrganizerAsync();
        RefreshExistingOutputs();
        if (value == 1)
        {
            CancelPlayback();
            InvalidateThumbnailPreview();
        }
        else
        {
            snapshotRestore?.Cancel();
            outputTimer?.Stop();
        }
    }

    private static ThumbnailOptions GetThumbnailOptions(OutputOption option)
    {
        if (!OutputOption.TryGetAspect(option.Aspect, out var cellAspect))
            throw new ArgumentException("Enter an aspect such as 16:9.");
        if (option.AutoSizeStatus.Length != 0)
            throw new ArgumentException(Localization.UiLanguage.Text(option.AutoSizeStatus));
        var kind = option.Type switch
        {
            "sheet" => ThumbnailKind.Sheet,
            "slideshow" => ThumbnailKind.Slideshow,
            "preview" => ThumbnailKind.Clips,
            "grid" => ThumbnailKind.MotionGrid,
            _ => throw new ArgumentException("Unknown output type.")
        };
        return new(kind, option.Width, option.Height, option.Cols, option.Rows, cellAspect, option.Gap, option.Margin,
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
            if (closed || token.IsCancellationRequested) return;
            if (preview)
            {
                if (thumbnailPreviewRequest?.Token != token) return;
                PreviewJobPercent = value.Percent;
                if (value.ReadBytes is long bytes)
                    PreviewJobStatus = Localization.UiLanguage.Format("Source read {0:N2} MiB", bytes / 1048576d);
                if (ViewingActivePreview && !OutputBusy)
                {
                    OutputStatusText = PreviewJobStatus;
                    OutputProgress = value.Percent;
                }
                return;
            }
            if (value.CompletedPath is { } path)
            {
                RememberOutput(source, path);
                if (SelectedMedia?.Path == source) RefreshExistingOutputs();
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

    private async void InvalidateThumbnailPreview()
    {

        snapshotRestore?.Cancel();
        outputTimer?.Stop();
        if (Tab != 1 || closed) return;
        if (ViewingActivePreview && !OutputBusy)
        {
            OutputStatusText = PreviewJobStatus;
            OutputProgress = PreviewJobPercent;
        }
        if (SelectedMedia is { } media && snapshots.TryGetValue((media.Path, CurrentOutput.Type), out var snapshot))
        {
            if (latestPreview is null || displayedSnapshot != snapshot)
            {
                OutputImage = null;
                latestPreview = null;
                displayedSnapshot = null;
                using var restore = new CancellationTokenSource();
                snapshotRestore = restore;
                try
                {
                    var loaded = await Task.Run(() => snapshot.Load(restore.Token), restore.Token);
                    if (restore.IsCancellationRequested || closed) return;
                    latestPreview = loaded;
                    displayedSnapshot = snapshot;
                    previewIndex = snapshot.FrameIndex;
                    OutputImage = loaded.Images[previewIndex];
                }
                catch (OperationCanceledException) when (restore.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    if (!restore.IsCancellationRequested) OutputStatusText = error.Message;
                    return;
                }
                finally { if (snapshotRestore == restore) snapshotRestore = null; }
            }
            OutputSummary = snapshot.Summary;
            OutputTimes = snapshot.Times;
            if (!OutputBusy && !ViewingActivePreview) { OutputStatusText = "Last generated preview"; OutputProgress = 100; }
            return;
        }
        displayedSnapshot = null;
        latestPreview = null;
        OutputImage = null;
        OutputTimes = "";
        if (OutputBusy) return;
        OutputSummary = SelectedMedia is { } selected
            ? $"{selected.Name} · {CurrentOutput.Width}×{CurrentOutput.Height}"
            : "Choose a video to preview.";
        if (ViewingActivePreview) return;
        OutputStatusText = SelectedMedia is null ? "" : "Press Preview to load video frames.";
        OutputProgress = 0;
    }

    private bool CanPlayOutput() => SelectedMedia is not null && !OutputBusy;

    [RelayCommand(CanExecute = nameof(CanPlayOutput))]
    private async Task PlayOutputAsync()
    {
        if (SelectedMedia is not { } selected || OutputBusy || closed || Tab != 1) return;

        snapshotRestore?.Cancel();
        outputTimer?.Stop();
        ShowSavedGallery = false;
        var key = (selected.Path, CurrentOutput.Type);
        using var request = new CancellationTokenSource();
        thumbnailPreviewRequest = request;
        activePreviewKey = key;
        PreviewJobPercent = 0;
        PreviewJobName = selected.Name + " · " + Localization.UiLanguage.Text(CurrentOutput.Title);
        PreviewJobStatus = Localization.UiLanguage.Text("Preparing preview…");
        PreviewRunning = true;
        var token = request.Token;
        try
        {
            OutputSummary = $"{selected.Name} · {CurrentOutput.Width}×{CurrentOutput.Height} output";
            OutputStatusText = "Preparing preview…";
            var correction = Correction.Copy();
            var run = await RunThumbnailsAsync(selected.Path, [new(GetThumbnailOptions(CurrentOutput), null)],
                correction, true, "Skip", token);
            if (token.IsCancellationRequested || closed) return;
            var generated = run.Preview!;
            var snapshot = await Task.Run(() => new PreviewSnapshot(generated, token), token);
            if (token.IsCancellationRequested || closed) { snapshot.Dispose(); return; }
            if (snapshots.Remove(key, out var previous)) previous.Dispose();
            var plan = generated.Plan;
            var seconds = plan.Frames.Sum(frame => (long)frame.DurationMilliseconds) / 1000d;
            snapshot.Summary = $"{selected.Name} · {plan.Width}×{plan.Height} preview / {plan.Options.Width}×{plan.Options.Height} output" +
                (seconds > 0 ? $" · {seconds:0.###} s · {plan.Frames.Count} frames" : "") +
                $"\n{correction.Eye} · {correction.Projection} · FOV {correction.Fov:0.#}° · Yaw {correction.Yaw:0.#}° · Pitch {correction.Pitch:0.#}° · Roll {correction.Roll:0.#}°";
            if (plan.Options.Kind != ThumbnailKind.Sheet)
                snapshot.Summary += "\n" + Localization.UiLanguage.Text("Preview before encoding. Open the generated file to check compression or palette.");
            snapshot.Times = string.Join("  ·  ", generated.Positions.Take(20).Select(value => value.ToString(@"hh\:mm\:ss\.fff")));
            if (generated.Positions.Count > 20) snapshot.Times += $"  … +{generated.Positions.Count - 20}";
            snapshot.Summary += "\n" + Localization.UiLanguage.Format("Preview cache {0:N2} MiB", snapshot.ByteLength / 1048576d);
            snapshots[key] = snapshot;
            if (!ViewingActivePreview) return;
            snapshotRestore?.Cancel();
            displayedSnapshot = snapshot;
            latestPreview = generated;
            previewIndex = 0;
            OutputImage = generated.Images[0];
            OutputSummary = snapshot.Summary;
            OutputTimes = snapshot.Times;
            if (!OutputBusy)
            {
                OutputStatusText = $"Ready · {run.Backend} · {run.Samples} extracted, {run.Reused} reused";
                OutputProgress = 100;
            }
            StartOutputPlayback();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!closed && !OutputBusy && SelectedMedia?.Path == key.Path && CurrentOutput.Type == key.Type)
                OutputStatusText = "Preview stopped";
        }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested && !closed)
            {
                if (!OutputBusy && SelectedMedia?.Path == key.Path && CurrentOutput.Type == key.Type) OutputStatusText = error.Message;
                AddLog("Error", selected.Name, error.Message);
            }
        }
        finally { thumbnailPreviewRequest = null; activePreviewKey = null; PreviewRunning = false; }
    }

    [RelayCommand] private void StopPreview() => thumbnailPreviewRequest?.Cancel();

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
                if (displayedSnapshot is { } ended) ended.FrameIndex = preview.Images.Count - 1;
                return;
            }
        }
        else previewIndex++;
        OutputImage = preview.Images[previewIndex];
        if (displayedSnapshot is { } snapshot) snapshot.FrameIndex = previewIndex;
        outputTimer!.Interval = TimeSpan.FromMilliseconds(preview.Plan.Frames[previewIndex].DurationMilliseconds);
    }

    [RelayCommand]
    private void PauseOutput()
    {
        if (outputTimer?.IsEnabled == true) outputTimer.Stop();
        else StartOutputPlayback();
    }

    [RelayCommand]
    private async Task GenerateThumbnailsAsync()
    {
        if (SelectedMedia is not { } selected || closed) return;
        outputTimer?.Stop();
        CancelPlayback();
        using var request = new CancellationTokenSource();
        thumbnailExportRequest = request;
        OutputBusy = true;
        OutputProgress = 0;
        OutputStatusText = "Preparing output…";
        var clock = Stopwatch.StartNew();
        try
        {
            var snapshot = Settings.Copy();
            runningCollision = snapshot.Collision;
            OnPropertyChanged(nameof(DisplayedCollision));
            var correction = Correction.Copy();
            var outputs = Enumerable.Range(0, snapshot.Outputs.Length).Where(i => snapshot.Outputs[i].Enabled)
                .Select(i =>
                {
                    var target = Resolve(selected.Path, i, correction, snapshot);
                    return new ThumbnailDestination(GetThumbnailOptions(target.Settings), target.Path);
                }).ToArray();
            var policies = outputs.Select(output => output.Path!).Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(path => path, _ => snapshot.Collision, StringComparer.OrdinalIgnoreCase);
            var decisions = await Views.OutputConflictWindow.ConfirmAsync(policies, () => !closed, request.Token);
            if (decisions is null)
            {
                OutputStatusText = "Generation canceled";
                return;
            }
            if (decisions.Count > 0)
            {
                runningCollision = decisions.Values.First();
                OnPropertyChanged(nameof(DisplayedCollision));
                outputs = outputs.Select(output => output with { Collision = decisions.GetValueOrDefault(output.Path!) }).ToArray();
            }
            var run = await RunThumbnailsAsync(selected.Path, outputs, correction, false, snapshot.Collision, request.Token);
            foreach (var file in run.Files) RememberOutput(selected.Path, file.Path);
            OutputProgress = 100;
            OutputStatusText = run.Backend is null ? "Existing outputs skipped." : $"Saved {run.Files.Count}/{outputs.Length} · {run.Backend}";
            AddLog("Info", selected.Name, $"{OutputStatusText} · {clock.Elapsed.TotalSeconds:F2}s total · {run.ExtractTime.TotalSeconds:F2}s extraction · {run.Samples} frames · {run.Reused} reused · {run.ReadBytes:N0} AVIO bytes");
            foreach (var file in run.Files)
                AddLog("Info", Path.GetFileName(file.Path), $"{file.Encoder} · {file.Bytes:N0} bytes · {file.WriteTime.TotalSeconds:F2}s write · {file.Path}");
            if (run.Files.Count > 0) selected.OutputStatus = $"{run.Files.Count} matching output(s)";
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
            runningCollision = null;
            OnPropertyChanged(nameof(DisplayedCollision));
            RefreshExistingOutputs();
        }
    }

    [RelayCommand] private void CancelThumbnailOutput() => thumbnailExportRequest?.Cancel();

    [RelayCommand(CanExecute = nameof(CanOpenThumbnail))]
    private void ToggleSavedGallery()
    {
        ShowSavedGallery = !ShowSavedGallery;
        if (ShowSavedGallery) outputTimer?.Stop();
        else InvalidateThumbnailPreview();
    }

    [RelayCommand(CanExecute = nameof(CanOpenThumbnail))]
    private Task OpenThumbnailFileAsync() => OpenThumbnailPath(SelectedGeneratedFile);

    [RelayCommand(CanExecute = nameof(CanOpenThumbnail))]
    private Task OpenThumbnailFolderAsync() => OpenThumbnailPath(SelectedGeneratedFile is { } file ? Path.GetDirectoryName(file) : null);

    private bool CanOpenThumbnail() => SelectedGeneratedFile is not null;

    private async Task OpenThumbnailPath(string? path)
    {
        if (path is null) return;
        try { await Task.Run(() => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose()); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        { OutputStatusText = error.Message; }
    }
}
