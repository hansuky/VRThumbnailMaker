using System.IO;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VRThumbnailMaker.App.Localization;
using VRThumbnailMaker.App.Thumbnails;
using VRThumbnailMaker.Core.Models;
using VRThumbnailMaker.Infrastructure.Caching;

namespace VRThumbnailMaker.App.ViewModels;

public sealed partial class WorkspaceViewModel
{
    private readonly QueueStore queueStore = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VRThumbnailMaker", "queue.sqlite"));
    private readonly Dictionary<QueueItem, CancellationTokenSource> activeJobs = [];
    private readonly SemaphoreSlim queueGpu = new(1);
    private Task queueRun = Task.CompletedTask;
    private Task queueSave = Task.CompletedTask;
    private readonly List<LogEntry> newQueueLogs = [];
    private readonly HashSet<QueueItem> processingJobs = [];
    private readonly HashSet<QueueItem> gpuWaiters = [];
    private readonly HashSet<QueueItem> networkJobs = [];
    private bool restoredQueue;
    [ObservableProperty] private bool includeFailedOnResume;
    [ObservableProperty] private bool checkingQueue;
    [ObservableProperty] private string queueAction = "";
    [ObservableProperty] private string retryAction = "";
    [ObservableProperty] private string queueActivity = "";
    [ObservableProperty] private bool showRetry;
    [ObservableProperty] private bool showResumeOptions;
    [ObservableProperty] private bool canRunQueue;
    private bool queuePaused;
    private bool queueClosing;
    private bool queueRecovering;

    [ObservableProperty] private bool queueReady;
    [ObservableProperty] private double queueProgress;
    [ObservableProperty] private string queueSummary = "";
    [ObservableProperty] private QueueOutput? selectedQueueOutput;
    [ObservableProperty] private bool queueBusy;
    [ObservableProperty] private bool queueAddBusy;

    public bool HasActiveQueue => activeJobs.Count > 0 || QueueBusy;

    internal async Task RestoreQueueAsync()
    {
        queueRecovering = true;
        try
        {
            var payload = await Task.Run(queueStore.Load);
            if (payload is not null)
            {
                foreach (var job in JsonSerializer.Deserialize<QueueItem[]>(payload) ?? [])
                {
                    foreach (var output in job.Outputs.Where(output => output.Status is "Preparing" or "Running" or "Pausing" or "Cancelling"))
                    {
                        output.Status = "Interrupted";
                        output.Progress = 0;
                    }
                    Recompute(job);
                    Jobs.Add(job);
                }
            }
            foreach (var entry in await Task.Run(queueStore.LoadLog))
                if (JsonSerializer.Deserialize<LogEntry>(entry) is { } log && Logs.Count < 1000)
                    Logs.Add(log);
            restoredQueue = Jobs.Any(job => job.Outputs.Any(o => o.Status is "Pending" or "Interrupted" or "Paused"));
            QueueReady = true;
        }
        catch (Exception error)
        {
            AddLog("Error", "Queue", $"Queue database could not be loaded: {error.Message}");
            Status = "Queue database unavailable · see Log";
        }
        finally { queueRecovering = false; QueueChanged(); }
    }

    private static string QueueTemporaryPath(QueueItem job, QueueOutput output) =>
        Path.Combine(Path.GetDirectoryName(output.Path)!, $".vrtm-{job.Id:N}-{job.Outputs.ToList().IndexOf(output)}.tmp");

    private async Task SaveQueueAsync()
    {
        if (!QueueReady || queueRecovering) return;
        var previous = queueSave;
        // Capture observable state on the Dispatcher. SQLite I/O stays on a worker.
        var payload = JsonSerializer.Serialize(Jobs.ToArray());
        var events = newQueueLogs.Select(entry => JsonSerializer.Serialize(entry)).ToArray();
        newQueueLogs.Clear();
        queueSave = SaveAsync();
        await queueSave;

        async Task SaveAsync()
        {
            await previous;
            try
            {
                await Task.Run(() =>
                {
                    queueStore.Save(payload);
                    queueStore.AppendLog(events);
                });
            }
            catch (Exception error) { AddLog("Error", "Queue", $"Queue persistence failed: {error.Message}"); }
        }
    }

    private void RecordQueueLog(string level, string subject, string message)
    {
        if (message.Length > 4096) message = message[..4096];
        AddLog(level, subject, message);
        newQueueLogs.Add(Logs[0]);
    }

    private bool ApplyQueuedCorrection()
    {
        var editable = Jobs.Where(job => !activeJobs.ContainsKey(job) && job.Outputs.All(output => output.Status == "Pending")).ToArray();
        if (editable.Length == 0) return false;
        var destinations = Jobs.Except(editable).SelectMany(job => job.Outputs.SelectMany(output =>
            new[] { output.Path, output.ResultPath ?? output.Path }))
            .Concat(Jobs.Select(job => job.Source)).Concat(Media.Select(item => item.Path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var paths = new Dictionary<QueueOutput, string>();
        try
        {
            foreach (var job in editable)
                foreach (var output in job.Outputs)
                {
                    var name = new NamingRule { Pattern = output.Pattern }.Resolve(job.Source, output.Settings, Correction, job.Registered.LocalDateTime);
                    var destination = Path.Combine(Path.GetDirectoryName(output.Path)!, name);
                    if (!destinations.Add(destination)) throw new ArgumentException($"Conflicting destination: {destination}");
                    paths.Add(output, destination);
                }
        }
        catch (ArgumentException error)
        {
            Status = error.Message;
            return false;
        }
        foreach (var job in editable) job.Correction = Correction.Copy();
        foreach (var (output, path) in paths) output.SetPath(path);
        _ = SaveQueueAsync();
        return true;
    }

    [RelayCommand]
    private async Task AddQueueFolderAsync(string? scope)
    {
        if (queueClosing || QueueAddBusy || !QueueReady) return;
        if (scope == "filtered") { Enqueue(MediaView.OfType<MediaItem>().ToArray()); return; }
        if (libraryRoot is not { } root) return;
        QueueAddBusy = true;
        try
        {
            var items = await Task.Run(() => Directory.EnumerateFiles(root, "*", new EnumerationOptions
            {
                RecurseSubdirectories = scope == "recursive",
                IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).Where(path => VideoExtensions.Contains(Path.GetExtension(path))).Select(path =>
            {
                var item = new MediaItem(path, "");
                try
                {
                    var file = new FileInfo(path);
                    item.Identity = (file.Length, file.LastWriteTimeUtc.Ticks);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                return item;
            }).ToArray());
            if (string.Equals(root, libraryRoot, StringComparison.OrdinalIgnoreCase)) Enqueue(items);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status = error.Message;
            AddLog("Error", root, error.Message);
        }
        finally { QueueAddBusy = false; }
    }

    [RelayCommand]
    private async Task StartQueueAsync(string? mode)
    {
        if (queueClosing || !QueueReady || CheckingQueue) return;
        if (QueueBusy)
        {
            if (!queuePaused && mode != "failed") PauseQueue();
            return;
        }

        var failedOnly = mode == "failed";
        bool Eligible(QueueOutput output) => failedOnly ? output.Status == "Failed" :
            output.Status is "Pending" or "Paused" or "Interrupted" || IncludeFailedOnResume && output.Status == "Failed";
        var pending = Jobs.SelectMany(job => job.Outputs.Where(Eligible)
            .Select(output => (Job: job, Output: output, Path: output.Path))).ToArray();
        if (pending.Length == 0) return;
        CheckingQueue = true;
        QueueChanged();
        try
        {
            var policies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in pending)
                policies[entry.Path] = entry.Output.CollisionOverride ?? entry.Job.Collision;
            var decisions = await Views.OutputConflictWindow.ConfirmAsync(policies, () => !queueClosing && !closed);
            if (decisions is null || queueClosing || closed) return;

            HashSet<QueueOutput>? scope = failedOnly ? [] : null;
            foreach (var entry in pending)
            {
                if (!Eligible(entry.Output) || entry.Output.Path != entry.Path || !Jobs.Contains(entry.Job)) continue;
                if (decisions.TryGetValue(entry.Path, out var policy)) entry.Output.CollisionOverride = policy;
                if (entry.Output.Status is "Interrupted" or "Failed") ResetForRetry(entry.Output);
                else entry.Output.Status = "Pending";
                scope?.Add(entry.Output);
                Recompute(entry.Job);
            }
            queuePaused = false;
            if (!failedOnly) restoredQueue = false;
            IncludeFailedOnResume = false;
            queueRun = RunQueueAsync(scope);
        }
        finally { CheckingQueue = false; QueueChanged(); }
    }
    [RelayCommand]
    private void PauseQueue()
    {
        if (!QueueBusy || queueClosing) return;
        queuePaused = true;
        foreach (var job in Jobs)
        {
            if (activeJobs.ContainsKey(job) && job.Status != "Cancelling") job.Status = "Pausing";
            foreach (var output in job.Outputs.Where(output => output.Status == "Pending")) output.Status = "Paused";
            if (!activeJobs.ContainsKey(job)) Recompute(job);
        }
        QueueChanged();
        _ = SaveQueueAsync();
    }

    [RelayCommand]
    private void CancelQueue(string? scope)
    {
        if (scope == "selected")
        {
            if (SelectedJob is { } selected) Cancel(selected);
        }
        else
        {
            queuePaused = true;
            foreach (var job in Jobs) Cancel(job);
        }
        QueueChanged();
        _ = SaveQueueAsync();
    }

    private void Cancel(QueueItem job)
    {
        if (activeJobs.TryGetValue(job, out var cancellation))
        {
            job.Status = "Cancelling";
            cancellation.Cancel();
        }
        else
        {
            foreach (var output in job.Outputs.Where(output => output.Status is "Pending" or "Paused" or "Awaiting decision"))
                output.Status = "Cancelled";
            Recompute(job);
        }
    }

    [RelayCommand]
    private void RetryQueue(string? scope)
    {
        if (SelectedJob is not { } job || activeJobs.ContainsKey(job) || queueClosing) return;
        IEnumerable<QueueOutput> targets = job.Outputs;
        if (scope == "output")
            targets = targets.Where(output => ReferenceEquals(output, SelectedQueueOutput));
        foreach (var target in targets.Where(target => target.Status is "Failed" or "Interrupted" or "Cancelled"))
        {
            ResetForRetry(target);
        }
        Recompute(job);
        QueueChanged();
        _ = SaveQueueAsync();
    }

    [RelayCommand]
    private void ResolveQueueCollision(string policy)
    {
        if (SelectedJob is not { } job || SelectedQueueOutput is not { Status: "Awaiting decision" } output ||
            !job.Outputs.Contains(output) || activeJobs.ContainsKey(job) || queueClosing) return;
        output.CollisionOverride = policy;
        output.Status = policy == "Skip" ? "Skipped" : "Pending";
        output.Progress = policy == "Skip" ? 100 : 0;
        Recompute(job);
        QueueChanged();
        _ = SaveQueueAsync();
    }

    [RelayCommand]
    private void ClearQueue()
    {
        foreach (var job in Jobs.Where(job => job.Status is "Completed" or "Skipped" or "Cancelled").ToArray())
            Jobs.Remove(job);
        QueueChanged();
        _ = SaveQueueAsync();
    }

    [RelayCommand]
    private void MoveQueue(string direction)
    {
        if (SelectedJob is not { Status: "Pending" or "Paused" } job) return;
        var start = Jobs.IndexOf(job);
        var end = start + (direction == "up" ? -1 : 1);
        if (end < 0 || end >= Jobs.Count || Jobs[end].Status is not ("Pending" or "Paused")) return;
        Jobs.Move(start, end);
        _ = SaveQueueAsync();
    }

    internal async Task CloseQueueAsync(bool finish)
    {
        queueClosing = true;
        if (!finish) CancelQueue("all");
        await queueRun;
        await SaveQueueAsync();
    }

    private static void ResetForRetry(QueueOutput target)
    {
        target.RetryRequested = true;
        target.Status = "Pending";
        target.Progress = 0;
        target.Error = null;
        target.Started = null;
        target.Finished = null;
    }

    private async Task RunQueueAsync(HashSet<QueueOutput>? scope)
    {
        QueueBusy = true;
        var running = new Dictionary<QueueItem, (Task Task, bool Network)>();
        try
        {
            while (true)
            {
                if (!queuePaused)
                {
                    var settings = Settings.Copy();
                    var capacity = Math.Clamp(settings.Concurrency, 1, 8);
                    var networkCapacity = Math.Clamp(settings.NetworkConcurrency, 1, capacity);
                    var waiting = Jobs.Where(job => job.Status == "Pending" && !running.ContainsKey(job) &&
                        (scope is null || job.Outputs.Any(o => o.Status == "Pending" && scope.Contains(o)))).ToArray();
                    if (waiting.Length > 0 && running.Count < capacity)
                    {
                        var network = await Task.Run(() => waiting.ToDictionary(job => job, IsNetworkJob));
                        foreach (var job in waiting)
                        {
                            if (running.Count >= capacity || queuePaused) break;
                            if (!Jobs.Contains(job) || job.Status != "Pending") continue;
                            if (network[job] && running.Values.Count(value => value.Network) >= networkCapacity) continue;
                            if (network[job]) networkJobs.Add(job);
                            running.Add(job, (RunQueueJobAsync(job, settings, network[job], scope), network[job]));
                        }
                    }
                }
                if (running.Count == 0) break;
                await Task.WhenAny(running.Values.Select(entry => entry.Task));
                foreach (var job in running.Where(pair => pair.Value.Task.IsCompleted).Select(pair => pair.Key).ToArray())
                {
                    await running[job].Task;
                    running.Remove(job);
                }
            }
        }
        catch (Exception error)
        {
            AddLog("Error", "Queue", error.Message);
            foreach (var job in running.Keys.ToArray()) Cancel(job);
            try { await Task.WhenAll(running.Values.Select(value => value.Task)); }
            catch (Exception cleanup) { AddLog("Error", "Queue", cleanup.Message); }
        }
        finally { QueueBusy = false; QueueChanged(); }
    }

    private static bool IsNetworkJob(QueueItem job) =>
        IsNetworkPath(job.Source) || job.Outputs.Any(output => IsNetworkPath(output.Path));

    private static bool IsNetworkPath(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        try { return new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network; }
        catch (IOException) { return true; }
    }

    private async Task RunQueueJobAsync(QueueItem job, UserSettings settings, bool network, HashSet<QueueOutput>? scope)
    {
        using var cancellation = new CancellationTokenSource();
        activeJobs.Add(job, cancellation);
        var token = cancellation.Token;
        var outputs = job.Outputs.Where(output => output.Status == "Pending" && (scope is null || scope.Contains(output))).ToArray();
        foreach (var output in outputs)
        {
            output.Status = "Preparing";
            output.Started = DateTimeOffset.Now;
            output.Finished = null;
        }
        job.Started = DateTimeOffset.Now;
        job.Finished = null;
        job.Status = "Preparing";
        QueueChanged();
        var subject = $"{job.Id} · {job.Source}";
        var adapter = ChosenAdapter;
        var backends = ThumbnailBackends(adapter);
        var gpu = backends.Any(backend => backend != DecodeBackend.Cpu) || adapter is not null;
        var gpuAcquired = false;
        try
        {
            await SaveQueueAsync();
            RecordQueueLog("Info", subject, "Preparing");
            if (gpu)
            {
                job.Stage = "Waiting for GPU slot";
                gpuWaiters.Add(job);
                QueueChanged();
                await queueGpu.WaitAsync(token);
                gpuWaiters.Remove(job);
                gpuAcquired = true;
            }
            processingJobs.Add(job);
            job.Stage = UiLanguage.Text("Preparing");
            QueueChanged();
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    var identity = await Task.Run(() =>
                    {
                        var file = new FileInfo(job.Source);
                        return (file.Length, file.LastWriteTimeUtc.Ticks);
                    }, token);
                    if (job.SourceSize is long size && (size != identity.Length || job.SourceStamp != identity.Ticks))
                        throw new InvalidDataException("The source file changed after processing started. Register it again.");
                    job.SourceSize = identity.Length;
                    job.SourceStamp = identity.Ticks;
                    var destinations = new List<ThumbnailDestination>();
                    foreach (var output in outputs.Where(output => output.Status == "Preparing"))
                    {
                        try
                        {
                            var options = GetThumbnailOptions(output.Settings);
                            var policy = output.CollisionOverride ?? job.Collision;
                            if (policy == "Ask" && await Task.Run(() => File.Exists(output.Path), token))
                            {
                                output.Status = "Awaiting decision";
                                RecordQueueLog("Info", subject, $"{output.Settings.Type} · Awaiting decision · {output.Path}");
                                continue;
                            }
                            var temporary = QueueTemporaryPath(job, output);
                            if (job.Retries > 0 || output.RetryRequested)
                                await Task.Run(() => DeleteQueueTemporary(temporary), token);
                            destinations.Add(new(options, output.Path, policy, temporary));
                        }
                        catch (Exception error) when (error is ArgumentException or UnauthorizedAccessException ||
                            error is IOException && (!network || !IsTransientQueueError(error)))
                        {
                            output.Error = error.Message;
                            output.Status = "Failed";
                            RecordQueueLog("Error", subject, $"{output.Settings.Type} · {output.Path} · {error.Message}");
                        }
                    }
                    if (destinations.Count == 0) break;
                    var dispatcher = Application.Current.Dispatcher;
                    var refresh = Stopwatch.StartNew();
                    var progress = new Progress<ThumbnailProgress>(value =>
                    {
                        if (!activeJobs.ContainsKey(job)) return;
                        var fallback = value.Message.Contains("unavailable. Trying", StringComparison.Ordinal);
                        if (value.IsOutputNotice)
                            RecordQueueLog("Info", subject, value.Message);
                        if (!fallback && value.CompletedPath is null && refresh.ElapsedMilliseconds < 100) return;
                        refresh.Restart();
                        job.Stage = value.Message;
                        job.Elapsed = (DateTimeOffset.Now - job.Started!.Value).ToString(@"hh\:mm\:ss");
                        job.Progress = Math.Max(job.Progress, (int)value.Percent);
                        QueueChanged();
                        if (fallback) RecordQueueLog("Info", subject, value.Message);
                    });
                    if (!token.IsCancellationRequested) job.Status = queuePaused ? "Pausing" : "Running";
                    Exception? retry = null;
                    var reserved = Jobs.SelectMany(item => item.Outputs).SelectMany(output => new[] { output.Path, output.ResultPath ?? output.Path })
                        .Concat(Jobs.Select(item => item.Source)).Concat(Media.Select(item => item.Path))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var result = await RunThumbnailStaAsync(() => new ThumbnailGenerator().Run(job.Source, destinations,
                        metadata => CreateTransform(job.Correction, metadata), backends, adapter,
                        TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 1, 600)), false, job.Collision, _ => false, progress, token,
                        outcome => dispatcher.Invoke(() =>
                        {
                            var output = outputs.First(item => item.Path == outcome.Path);
                            var transient = outcome.Failure is { } failure && network && IsTransientQueueError(failure) &&
                                attempt < Math.Clamp(settings.Retries, 0, 10);
                            if (transient) retry ??= outcome.Failure;
                            output.Status = transient ? "Preparing" : outcome.State;
                            output.ResultPath = outcome.ResultPath;
                            if (SelectedMedia?.Path == job.Source && outcome.State is ("Completed" or "Skipped"))
                                RefreshExistingOutputs();
                            output.Error = outcome.Failure?.Message;
                            output.ActualEncoder = outcome.File?.Encoder;
                            output.EncoderFallback = outcome.File?.Fallback;
                            output.ResultBytes = outcome.File?.Bytes;
                            output.EncodingSeconds = outcome.File?.WriteTime.TotalSeconds;
                            output.Progress = outcome.State is "Completed" or "Skipped" ? 100 : 0;
                            QueueChanged();
                            RecordQueueLog(outcome.Failure is null ? "Info" : "Error", subject,
                                $"{output.Settings.Type} · {outcome.State} · {outcome.ResultPath ?? output.Error ?? outcome.Path}");
                            if (outcome.State != "Running") _ = SaveQueueAsync();
                        }), reserved.Contains, options => VRThumbnailMaker.Media.Encoding.AnimationEncoder.Available(
                            options.Codec, options.EncoderDevice, settings.CpuFallback || options.Encoder != "Automatic"),
                        CreateProjectionSignature(job.Correction)));
                    RecordQueueLog("Info", subject, $"{result.Backend} · {result.Samples} frames · {result.Reused} reused · {result.ReadBytes:N0} source bytes");
                    if (retry is not null) throw retry;
                    break;
                }
                catch (Exception error) when (network && !token.IsCancellationRequested && IsTransientQueueError(error) &&
                    attempt < Math.Clamp(settings.Retries, 0, 10))
                {
                    job.Retries++;
                    job.Stage = $"Network retry {job.Retries} · {error.Message}";
                    RecordQueueLog("Error", subject, job.Stage);
                    await SaveQueueAsync();
                    await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(settings.RetryDelay, 0, 300)), token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            foreach (var output in outputs.Where(output => output.Status is "Preparing" or "Running")) output.Status = "Cancelled";
            RecordQueueLog("Info", subject, "Cancelled");
        }
        catch (Exception error)
        {
            foreach (var output in outputs.Where(output => output.Status is "Preparing" or "Running"))
            {
                output.Error = error.Message;
                output.Status = "Failed";
            }
            RecordQueueLog("Error", subject, error.Message);
        }
        finally
        {
            if (gpuAcquired) queueGpu.Release();
            processingJobs.Remove(job);
            gpuWaiters.Remove(job);
            networkJobs.Remove(job);
            activeJobs.Remove(job);
            job.Finished = DateTimeOffset.Now;
            foreach (var output in outputs)
                output.Finished ??= job.Finished;
            job.Elapsed = (job.Finished.Value - job.Started!.Value).ToString(@"hh\:mm\:ss");
            Recompute(job);
            job.Stage = "";
            RecordQueueLog("Info", subject, $"{job.Status} · {job.Elapsed}");
            QueueChanged();
            await SaveQueueAsync();
        }
    }

    private static void DeleteQueueTemporary(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("The queue temporary path is not a regular file.");
        File.Delete(path);
    }

    private static bool IsTransientQueueError(Exception error) =>
        error is TimeoutException || error is IOException && (error.HResult & 0xffff) is 53 or 54 or 59 or 64 or 67 or 121 or 1231 or 1232 or 1460 ||
        error.InnerException is { } inner && IsTransientQueueError(inner);

    private static void Recompute(QueueItem job)
    {
        var states = job.Outputs.Select(output => output.Status).ToArray();
        if (states.Length == 0) return;
        job.Progress = (int)job.Outputs.Average(output => output.Progress);
        job.Status = states.Contains("Pending") ? "Pending"
            : states.Contains("Paused") ? "Paused"
            : states.Contains("Awaiting decision") ? "Awaiting decision"
            : states.Contains("Interrupted") ? "Interrupted"
            : states.All(state => state == "Skipped") ? "Skipped"
            : states.All(state => state is "Completed" or "Skipped") ? "Completed"
            : states.Any(state => state is "Completed" or "Skipped") ? "PartiallyCompleted"
            : states.Contains("Failed") ? "Failed"
            : "Cancelled";
    }

    private void QueueChanged()
    {
        var counts = Jobs.GroupBy(job => job.Status).ToDictionary(group => group.Key, group => group.Count());
        QueueProgress = Jobs.Count == 0 ? 0 : Jobs.Average(job => job.Progress);
        var pending = counts.GetValueOrDefault("Pending") + counts.GetValueOrDefault("Paused");
        var completed = Jobs.Where(job => job.Status == "Completed" && job.Started.HasValue && job.Finished.HasValue).TakeLast(20).ToArray();
        var eta = "N/A";
        if (QueueBusy && !queuePaused && completed.Length >= 3)
        {
            var remainingWork = pending + activeJobs.Keys.Sum(job => 1 - job.Progress / 100d);
            var seconds = completed.Average(job => (job.Finished!.Value - job.Started!.Value).TotalSeconds) * remainingWork;
            if (seconds > 0 && seconds < TimeSpan.MaxValue.TotalSeconds) eta = TimeSpan.FromSeconds(seconds).ToString(@"d\.hh\:mm\:ss");
        }
        var failed = Jobs.Sum(j => j.Outputs.Count(o => o.Status == "Failed"));
        var remaining = Jobs.Count(j => j.Outputs.Any(o => o.Status is "Pending" or "Interrupted" or "Paused"));
        var resuming = restoredQueue || queuePaused || Jobs.Any(j => j.Status is "Interrupted" or "Paused");
        QueueAction = QueueBusy ? UiLanguage.Text(queuePaused ? "Pausing" : "Ⅱ Pause") :
            resuming && remaining > 0 ? UiLanguage.Format("Resume {0} video(s)", remaining) : UiLanguage.Text("▶ Start");
        CanRunQueue = QueueReady && !CheckingQueue && (QueueBusy ? !queuePaused : remaining > 0);
        ShowRetry = failed > 0 && !QueueBusy;
        RetryAction = UiLanguage.Format("Retry {0} failed output(s)", failed);
        ShowResumeOptions = resuming && ShowRetry && remaining > 0;
        QueueActivity = UiLanguage.Format("Processing {0}", processingJobs.Count);
        if (gpuWaiters.Count > 0) QueueActivity += " · " + UiLanguage.Format("Waiting for GPU {0}", gpuWaiters.Count);
        if (networkJobs.Count > 0) QueueActivity += " · " + UiLanguage.Format("Network videos {0}/{1}", networkJobs.Count, Math.Min(Settings.Concurrency, Settings.NetworkConcurrency));
        if (restoredQueue)
        {
            var interrupted = Jobs.Count(j => j.Outputs.Any(o => o.Status == "Interrupted"));
            QueueActivity = UiLanguage.Format("Restored queue · {0} interrupted video(s)", interrupted) + " · " + QueueActivity;
        }
        QueueSummary = UiLanguage.Format("{0} total · {1} pending · {2} active · {3} completed · {4} failed/partial · {5} skipped · ETA {6}",
            Jobs.Count, pending, processingJobs.Count,
            counts.GetValueOrDefault("Completed"), counts.GetValueOrDefault("Failed") + counts.GetValueOrDefault("PartiallyCompleted"),
            counts.GetValueOrDefault("Skipped"), eta);
    }
}
