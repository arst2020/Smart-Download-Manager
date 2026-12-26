using SDM.Core.Classification;
using SDM.Core.Engine;
using SDM.Core.Media;
using SDM.Core.Media.Ai;
using SDM.Core.Models;
using SDM.Core.Scheduling;
using SDM.Core.Settings;
using SDM.Core.Util;

namespace SDM.Core;

/// <summary>Options chosen in the "Add download" popup.</summary>
public sealed record AddOptions
{
    /// <summary>Destination folder; null = decide automatically after the download.</summary>
    public string? Folder { get; init; }

    /// <summary>Final file name (e.g. the standard name); null = keep the server's name.</summary>
    public string? FileName { get; init; }

    /// <summary>1, 4, 8, 16 or 32; null = settings default.</summary>
    public int? Connections { get; init; }

    public IReadOnlyDictionary<string, string>? Headers { get; init; }
    public string? PageTitle { get; init; }

    /// <summary>Wait for the scheduler's time window instead of starting now.</summary>
    public bool Scheduled { get; init; }

    /// <summary>Server file name and episode/movie key, kept so later downloads can be recognised as duplicates.</summary>
    public string? OriginalFileName { get; init; }
    public string? MediaKey { get; init; }

    /// <summary>The suggestion said "not identified" and the user kept its plain video folder.</summary>
    public bool Unidentified { get; init; }

    /// <summary>Queue id (<see cref="DownloadQueue.MainQueueId"/> when null).</summary>
    public string? QueueId { get; init; }

    /// <summary>Add to the list paused ("add to queue"); the user starts it later.</summary>
    public bool StartPaused { get; init; }
}

/// <summary>
/// Facade used by the WPF app and the CLI: queue + downloader + media advisor + file mover.
/// </summary>
public sealed class SmartDownloadService : IDisposable
{
    private readonly HttpClient _http;
    private readonly HttpClient _apiHttp;
    private readonly RateLimiter _globalLimiter = new();
    private Dictionary<string, RateLimiter> _queueLimiters = new();
    private readonly Timer _schedulerTimer;
    private readonly object _scheduleLock = new();
    private bool _windowOpen;
    private bool _finishedRaised;
    private string? _historyPath;
    private Timer? _historyTimer;
    private int _historyDirty;
    private readonly object _historyLock = new();

    public AppSettings Settings { get; private set; }
    public DownloadQueue Queue { get; }
    public ClassifierPipeline Pipeline { get; }
    public MediaAdvisor Advisor { get; }
    public FileMover Mover { get; } = new();

    public SmartDownloadService(AppSettings settings, HttpClient? http = null, Func<AiSettings, ILlmClient?>? llmFactory = null)
    {
        Settings = settings;
        _http = http ?? HttpClientFactory.Create(settings);
        _apiHttp = HttpClientFactory.CreateApiClient(settings);
        _globalLimiter.BytesPerSecond = settings.GlobalSpeedLimitKBps * 1024;

        Pipeline = new ClassifierPipeline(new IClassifier[]
        {
            new UserRuleClassifier(() => Settings.Rules),
            new EpisodeClassifier(() => Settings.EffectiveSeriesDirectory),
            new TypeClassifier(c => Settings.FolderForCategory(c)),
        });
        Advisor = new MediaAdvisor(() => Settings, _apiHttp, llmFactory);
        Queue = new DownloadQueue(RunJobAsync, settings.MaxConcurrentDownloads);
        ApplyQueues();
        Queue.JobCompleted += _ => SchedulerTick(DateTime.Now);
        Queue.JobCompleted += CountCompleted;
        _schedulerTimer = new Timer(_ => SchedulerTick(DateTime.Now), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(20));
    }

    /// <summary>The scheduled queue finished inside the window; the UI performs the action (sleep, shutdown...).</summary>
    public event Action<AfterQueueAction>? ScheduledQueueFinished;

    // ---------------------------------------------------------------- history

    /// <summary>Loads the saved list (if any) and keeps saving it while the app runs.</summary>
    public bool HistoryEnabled => _historyPath is not null;

    private readonly object _statsLock = new();
    private string? _statsPath;

    /// <summary>All-time totals shown in the status bar.</summary>
    public DownloadStats Stats { get; private set; } = new();

    /// <summary>Loads the all-time totals and keeps them up to date (call once at start).</summary>
    public void EnableStats(string? path = null)
    {
        _statsPath = path ?? DownloadStats.DefaultPath;
        Stats = DownloadStats.Load(_statsPath);
    }

    private void CountCompleted(DownloadJob job)
    {
        long size = job.Progress.Total ?? job.Progress.Downloaded;
        lock (_statsLock)
        {
            Stats.TotalBytes += Math.Max(0, size);
            Stats.TotalFiles++;
            if (_statsPath is not null) Stats.Save(_statsPath);
        }
    }

    /// <param name="restore">False when the option is switched on while the app runs: start saving, keep the current list.</param>
    public void EnableHistory(string? path = null, bool restore = true)
    {
        if (_historyPath is not null) return;
        _historyPath = path ?? DownloadHistory.DefaultPath;
        if (restore) RestoreHistory(DownloadHistory.Load(_historyPath), Settings.ResumeOnStart);

        Queue.JobAdded += job => { job.Changed += _ => MarkHistoryDirty(); MarkHistoryDirty(); };
        Queue.JobRemoved += _ => MarkHistoryDirty();
        foreach (var job in Queue.Jobs) job.Changed += _ => MarkHistoryDirty();
        _historyTimer = new Timer(_ => SaveHistoryIfDirty(), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
    }

    /// <summary>Puts saved downloads back in the list. Ones that were running continue (or wait paused).</summary>
    public void RestoreHistory(IEnumerable<DownloadRecord> records, bool resumeUnfinished)
    {
        foreach (var record in records.OrderBy(r => r.Added))
        {
            DownloadJob job;
            try { job = DownloadJob.FromRecord(record, Settings.MaxRetries); }
            catch (UriFormatException) { continue; }

            job.Status = record.Status switch
            {
                DownloadStatus.Queued or DownloadStatus.Probing or DownloadStatus.Downloading or DownloadStatus.Organizing =>
                    job.IsScheduled ? DownloadStatus.Scheduled : resumeUnfinished ? DownloadStatus.Queued : DownloadStatus.Paused,
                DownloadStatus.Scheduled when IsScheduleWindowOpen => DownloadStatus.Queued,
                var s => s
            };
            Queue.Enqueue(job);
        }
    }

    public void SaveHistory()
    {
        if (_historyPath is null || !Settings.KeepHistory) return;
        lock (_historyLock)
        {
            Interlocked.Exchange(ref _historyDirty, 0);
            try { DownloadHistory.Save(_historyPath, Queue.Jobs.Select(j => j.ToRecord())); }
            catch (IOException) { Interlocked.Exchange(ref _historyDirty, 1); } // retry next tick
        }
    }

    /// <summary>
    /// Closing the app: save the list as it is (running downloads stay "running" so they continue next
    /// start), then stop them so each writes its .sdmstate, and wait briefly for that.
    /// </summary>
    public void Shutdown(TimeSpan? wait = null)
    {
        _historyTimer?.Dispose();
        SaveHistory();
        _historyPath = null; // the stops below must not overwrite the saved statuses

        var running = Queue.Jobs.Where(j => j.Status is DownloadStatus.Probing or DownloadStatus.Downloading
            or DownloadStatus.Organizing).ToList();
        foreach (var job in running) Queue.Pause(job);
        var deadline = DateTime.UtcNow + (wait ?? TimeSpan.FromSeconds(3));
        while (DateTime.UtcNow < deadline && running.Any(j => j.Status is DownloadStatus.Probing or DownloadStatus.Downloading
                   or DownloadStatus.Organizing))
            Thread.Sleep(50);
    }

    private void MarkHistoryDirty() => Interlocked.Exchange(ref _historyDirty, 1);

    private void SaveHistoryIfDirty()
    {
        if (Volatile.Read(ref _historyDirty) == 1) SaveHistory();
    }

    /// <summary>Tests drive the scheduler with their own clock.</summary>
    internal void StopSchedulerTimer() => _schedulerTimer.Change(Timeout.Infinite, Timeout.Infinite);

    public bool IsScheduleWindowOpen
    {
        get { lock (_scheduleLock) return _windowOpen; }
    }

    public DateTime? NextScheduledStart => ScheduleWindow.NextStart(Settings.Schedule, DateTime.Now);

    /// <summary>Opens/closes the schedule window and detects the end of the scheduled queue. Public for tests.</summary>
    public void SchedulerTick(DateTime now)
    {
        var schedule = Settings.Schedule;
        bool open = ScheduleWindow.IsOpen(schedule, now);
        bool opened, closed;
        lock (_scheduleLock)
        {
            opened = open && !_windowOpen;
            closed = !open && _windowOpen;
            _windowOpen = open;
            if (opened) _finishedRaised = false;
        }

        if (opened)
        {
            ApplySpeedLimit();
            Queue.ReleaseScheduled();
        }
        else if (closed)
        {
            ApplySpeedLimit();
            if (schedule.PauseAtEnd) Queue.ParkScheduled();
        }

        if (!open) return;
        var scheduled = Queue.Jobs.Where(j => j.IsScheduled).ToList();
        bool allDone = scheduled.Count > 0 && scheduled.All(j => j.Status is DownloadStatus.Completed or DownloadStatus.Failed
                                                                 or DownloadStatus.Canceled);
        bool raise = false;
        lock (_scheduleLock)
        {
            if (allDone && !_finishedRaised) { _finishedRaised = true; raise = true; }
        }
        if (raise) ScheduledQueueFinished?.Invoke(schedule.AfterQueue);
    }

    private void ApplySpeedLimit()
    {
        long kbps = IsScheduleWindowOpen && Settings.Schedule.SpeedLimitKBps > 0
            ? Settings.Schedule.SpeedLimitKBps
            : Settings.GlobalSpeedLimitKBps;
        _globalLimiter.BytesPerSecond = kbps * 1024;
    }

    /// <summary>Applies changed settings (speed limit, concurrency, rules, AI...) to running components.</summary>
    public void UpdateSettings(AppSettings settings)
    {
        Settings = settings;
        ApplySpeedLimit();
        Queue.MaxConcurrent = settings.MaxConcurrentDownloads;
        ApplyQueues();
        SchedulerTick(DateTime.Now);
    }

    /// <summary>Adds several links at once (batch add from the clipboard).</summary>
    public IReadOnlyList<DownloadJob> AddMany(IEnumerable<(Uri Url, AddOptions Options)> items) =>
        items.Select(i => Add(i.Url, i.Options)).ToList();

    public DownloadJob Add(Uri url, AddOptions? options = null)
    {
        options ??= new AddOptions();
        var request = new DownloadRequest
        {
            Url = url,
            Directory = Settings.DownloadDirectory,
            FileName = options.FileName,
            MaxSegments = Math.Clamp(options.Connections ?? Settings.MaxSegments, 1, 32),
            MaxRetries = Settings.MaxRetries,
            Headers = options.Headers ?? new Dictionary<string, string>(),
            PageTitle = options.PageTitle,
        };
        var job = new DownloadJob(request) { ForcedFolder = options.Folder };
        job.OriginalFileName = options.OriginalFileName;
        job.MediaKey = options.MediaKey;
        job.Unidentified = options.Unidentified;
        if (!string.IsNullOrWhiteSpace(options.QueueId)) job.QueueId = options.QueueId;
        if (options.Scheduled)
        {
            job.IsScheduled = true;
            if (!IsScheduleWindowOpen) job.Status = DownloadStatus.Scheduled;
        }
        else if (options.StartPaused)
        {
            job.Status = DownloadStatus.Paused;
        }
        return Queue.Enqueue(job);
    }

    /// <summary>
    /// Downloads we already have that look like the new one: the same link, the same file name (on the server
    /// or after renaming, in the list or in the destination folder), or the same episode / movie in another
    /// quality. The newest / most relevant first; empty when there is nothing.
    /// </summary>
    public IReadOnlyList<DuplicateMatch> FindDuplicates(DuplicateQuery query)
    {
        var matches = new List<DuplicateMatch>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in new[] { query.OriginalFileName, query.TargetFileName, UrlFileName(query.Url) })
            if (!string.IsNullOrWhiteSpace(n)) names.Add(n.Trim());
        string link = Duplicates.LinkKey(query.Url);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var job in Queue.Jobs.OrderByDescending(j => j.Added))
        {
            DuplicateReason? reason =
                Duplicates.LinkKey(job.Request.Url) == link ? DuplicateReason.SameLink
                : NameOf(job).Any(names.Contains) ? DuplicateReason.SameName
                : query.MediaKey is { } key && job.MediaKey == key
                    ? (key.StartsWith("series|") ? DuplicateReason.SameEpisode : DuplicateReason.SameMovie)
                : null;
            if (reason is null) continue;

            if (job.Status == DownloadStatus.Completed)
            {
                if (job.FilePath is not { } path || !File.Exists(path)) continue; // deleted since: not a duplicate
                var info = new FileInfo(path);
                seenPaths.Add(info.FullName);
                matches.Add(new DuplicateMatch(DuplicateKind.Downloaded, reason.Value, info.FullName, info.Length, info.LastWriteTime, job));
            }
            else
            {
                matches.Add(new DuplicateMatch(DuplicateKind.InProgress, reason.Value, job.FilePath, job.Progress.Total, null, job));
            }
        }

        // Files on disk (also ones downloaded before the list was kept, or by another program).
        var folders = new List<string>();
        if (!string.IsNullOrWhiteSpace(query.Folder)) folders.Add(Path.GetFullPath(Path.Combine(Settings.DownloadDirectory, query.Folder)));
        folders.Add(Path.GetFullPath(Settings.DownloadDirectory));
        foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var name in names)
            {
                string path = Path.Combine(folder, name);
                if (!File.Exists(path) || !seenPaths.Add(Path.GetFullPath(path))) continue;
                var info = new FileInfo(path);
                matches.Add(new DuplicateMatch(DuplicateKind.FileExists, DuplicateReason.SameName, info.FullName, info.Length, info.LastWriteTime, null));
            }

        return matches;

        static IEnumerable<string> NameOf(DownloadJob j) =>
            new[] { j.FileName, j.OriginalFileName, j.Request.FileName }.Where(n => !string.IsNullOrWhiteSpace(n))!;

        static string? UrlFileName(Uri u)
        {
            string name = Path.GetFileName(Uri.UnescapeDataString(u.AbsolutePath));
            return name.Contains('.') ? name : null; // "download.php?id=1" has no useful name
        }
    }

    /// <summary>
    /// "Replace": the existing file goes to the Recycle Bin (via <see cref="RecycleFile"/>), an unfinished copy
    /// or a finished entry leaves the list.
    /// </summary>
    public void RemoveForReplace(DuplicateMatch match)
    {
        // An unfinished copy keeps its partial file: the new download checks it (same link and date) before reusing it.
        if (match.Job is { } job) Queue.Remove(job);
        if (match.ExistingPath is { } path && File.Exists(path)) RecycleFile(path);
    }

    /// <summary>How a replaced file is removed. The Windows app sets this to "move to Recycle Bin".</summary>
    public Action<string> RecycleFile { get; set; } = File.Delete;

    // ----- Identify (user picks the series / movie) -----

    /// <summary>TMDB search for the identify window (empty without a TMDB key).</summary>
    public async Task<IReadOnlyList<TmdbMatch>> SearchTitlesAsync(MediaKind kind, string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(Settings.TmdbApiKey) || string.IsNullOrWhiteSpace(query)) return Array.Empty<TmdbMatch>();
        using var http = HttpClientFactory.CreateApiClient(Settings);
        return await new TmdbClient(http, Settings.TmdbApiKey.Trim(), Settings.TmdbLanguage)
            .SearchListAsync(kind, query.Trim(), ct).ConfigureAwait(false);
    }

    /// <summary>Remembers "links from this server folder are this series" (identify window, "remember").</summary>
    public void RememberServerFolder(Uri sample, MediaIdentity identity)
    {
        var rule = PathRule.From(sample, identity);
        Settings.PathRules.RemoveAll(r => r.Host.Equals(rule.Host, StringComparison.OrdinalIgnoreCase)
                                          && r.PathPrefix.Equals(rule.PathPrefix, StringComparison.OrdinalIgnoreCase));
        Settings.PathRules.Add(rule);
        SettingsStore.Save(Settings);
    }

    /// <summary>Finished downloads from the same server folder (other episodes of the same show, usually).</summary>
    public IReadOnlyList<DownloadJob> FindSiblings(DownloadJob job)
    {
        string folder = PathRule.ServerFolder(job.Request.Url);
        return Queue.Jobs.Where(j => !ReferenceEquals(j, job) && j.Status == DownloadStatus.Completed
                                     && j.FilePath is { } p && File.Exists(p)
                                     && j.Request.Url.Host.Equals(job.Request.Url.Host, StringComparison.OrdinalIgnoreCase)
                                     && PathRule.ServerFolder(j.Request.Url).Equals(folder, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// "Identify..." on a finished download: moves the file to the folder for the chosen title (renaming it to the
    /// standard name when that setting is on), updates the entry and asks the media server to scan.
    /// </summary>
    public async Task ReidentifyAsync(DownloadJob job, MediaIdentity identity, CancellationToken ct = default)
    {
        if (job.Status != DownloadStatus.Completed || job.FilePath is not { } current || !File.Exists(current))
            throw new InvalidOperationException("The file is not there any more.");

        string original = job.OriginalFileName ?? job.FileName ?? Path.GetFileName(current);
        // Keep the real extension of the file on disk.
        if (!Path.GetExtension(original).Equals(Path.GetExtension(current), StringComparison.OrdinalIgnoreCase))
            original = Path.GetFileNameWithoutExtension(original) + Path.GetExtension(current);

        var suggestion = await Advisor.SuggestWithIdentityAsync(
            new SuggestRequest(original, job.Request.Url, null, job.Progress.Total), identity, ct).ConfigureAwait(false);

        string name = identity.NoOrganize ? original
            : Settings.RenameToStandard && suggestion.StandardFileName is { } std ? std
            : Path.GetFileName(current);
        string dir = Path.GetFullPath(Path.Combine(Settings.DownloadDirectory, suggestion.Folder));
        Directory.CreateDirectory(dir);
        string target = Path.Combine(dir, FileNameHelper.Sanitize(name));
        if (!string.Equals(Path.GetFullPath(target), Path.GetFullPath(current), StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(target)) target = FileNameHelper.MakeUnique(target);
            File.Move(current, target);
        }

        job.FilePath = target;
        job.FileName = Path.GetFileName(target);
        job.Unidentified = false;
        job.MediaKey = identity.NoOrganize ? null : Duplicates.MediaKey(suggestion.Media);
        job.Raise();

        try { await Advisor.NotifyFileSavedAsync(target, ct).ConfigureAwait(false); }
        catch (Exception) when (!ct.IsCancellationRequested) { /* scan is best effort */ }
    }

    /// <summary>
    /// "Schedule" from the card menu: the jobs wait for the scheduler's time window (they start at once if the
    /// window is open now).
    /// </summary>
    public void ScheduleJobs(IEnumerable<DownloadJob> jobs)
    {
        Queue.Schedule(jobs.Where(j => j.Status != DownloadStatus.Completed));
        if (IsScheduleWindowOpen) Queue.ReleaseScheduled();
    }

    /// <summary>Probes the URL and asks the advisor where it should go (used by the popup).</summary>
    /// <remarks>
    /// If the server cannot be reached or refuses the check (e.g. 503), the suggestion is still made from the
    /// link itself and <see cref="LastSuggestWarning"/> explains what happened; the download can still be tried.
    /// </remarks>
    public async Task<(ProbeResult Probe, SaveSuggestion Suggestion)> SuggestAsync(
        Uri url, string? pageTitle = null, CancellationToken ct = default, IReadOnlyDictionary<string, string>? headers = null)
    {
        ProbeResult probe;
        string? probeWarning = null;
        try
        {
            probe = url.Scheme == Uri.UriSchemeFtp
                ? await new FtpDownloader { Timeout = TimeSpan.FromSeconds(15) }.ProbeAsync(url, ct).ConfigureAwait(false)
                : await HttpProbe.ProbeAsync(_http, url, headers, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or TimeoutException
                                       && url.Scheme == Uri.UriSchemeFtp && ex is not FtpException { Code: 550 })
        {
            probe = HttpProbe.FromUrlOnly(url);
            probeWarning = ex.Message;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is not System.Net.HttpStatusCode.NotFound)
        {
            probe = HttpProbe.FromUrlOnly(url);
            probeWarning = ex.Message;
        }
        var suggestion = await Advisor.SuggestAsync(
            new SuggestRequest(probe.FileName ?? "download", url, probe.ContentType, probe.Length, pageTitle), ct)
            .ConfigureAwait(false);
        LastSuggestWarning = string.Join(" · ", new[] { probeWarning, Advisor.LastWarning }.Where(w => !string.IsNullOrEmpty(w)));
        return (probe, suggestion);
    }

    /// <summary>Problems met by the last <see cref="SuggestAsync"/> (server check, AI, TMDB, media server).</summary>
    public string LastSuggestWarning { get; private set; } = "";

    /// <summary>Moves a job's file back to the download directory.</summary>
    public bool UndoMove(DownloadJob job)
    {
        if (job.Move is not { } move || !Mover.Undo(move)) return false;
        job.FilePath = move.From;
        job.Move = null;
        job.Raise();
        return true;
    }

    public Task<ClassificationResult> ClassifyAsync(ClassificationContext context, CancellationToken ct = default) =>
        Pipeline.ClassifyAsync(context, ct);

    private async Task RunJobAsync(DownloadJob job, IProgress<DownloadProgress> progress, CancellationToken ct)
    {
        var limiters = _queueLimiters.TryGetValue(Queue.EffectiveQueue(job), out var ql)
            ? new[] { _globalLimiter, ql }
            : new[] { _globalLimiter };
        DownloadResult result = job.Request.Url.Scheme == Uri.UriSchemeFtp
            ? await new FtpDownloader(limiters) { Timeout = job.Request.IdleTimeout }
                .DownloadAsync(job.Request, progress, ct).ConfigureAwait(false)
            : await new SegmentedDownloader(_http, limiters)
                .DownloadAsync(job.Request, progress, ct).ConfigureAwait(false);
        job.FilePath = result.FilePath;
        job.FileName = Path.GetFileName(result.FilePath);
        job.OriginalFileName ??= result.Probe.FileName ?? job.FileName;

        job.Status = DownloadStatus.Organizing;
        job.Raise();

        string? newName = null;
        ClassificationResult classification;
        if (job.ForcedFolder is { } forced)
        {
            // The user confirmed folder (and name) in the popup.
            classification = new ClassificationResult("Manual", forced, 1.0, "user");
        }
        else
        {
            var suggestion = await Advisor.SuggestAsync(new SuggestRequest(job.FileName, job.Request.Url,
                result.Probe.ContentType, result.Size, job.Request.PageTitle), ct).ConfigureAwait(false);
            classification = new ClassificationResult(suggestion.RuleName ?? suggestion.Media.Kind.ToString(),
                suggestion.Folder, suggestion.Media.Confidence, suggestion.Media.Source, null, suggestion.Describe());
            if (Settings.RenameToStandard && job.Request.FileName is null) newName = suggestion.StandardFileName;
            job.Unidentified = suggestion.Unidentified;
            if (!suggestion.Unidentified) job.MediaKey ??= Duplicates.MediaKey(suggestion.Media);
        }
        job.Classification = classification;

        if (Settings.AutoOrganize || job.ForcedFolder is not null)
        {
            var move = Mover.Move(result.FilePath, classification, Settings.DownloadDirectory, newName);
            if (move is not null)
            {
                job.Move = move;
                job.FilePath = move.To;
                job.FileName = Path.GetFileName(move.To);
            }
            try { await Advisor.NotifyFileSavedAsync(job.FilePath!, ct).ConfigureAwait(false); }
            catch (Exception) when (!ct.IsCancellationRequested) { /* a library scan is best effort */ }
        }

        if (Settings.AutoExtract && job.FilePath is { } file && ArchiveExtractor.CanExtract(file))
            await ExtractCoreAsync(job, Settings.DeleteArchiveAfterExtract, ct).ConfigureAwait(false);
    }

    /// <summary>"Extract here" from the card menu. Returns false (and sets <see cref="DownloadJob.ExtractError"/>) on failure.</summary>
    public async Task<bool> ExtractAsync(DownloadJob job, CancellationToken ct = default)
    {
        if (job.FilePath is not { } file || !File.Exists(file) || !ArchiveExtractor.CanExtract(file)) return false;
        await ExtractCoreAsync(job, false, ct).ConfigureAwait(false);
        job.Raise();
        return job.ExtractError is null;
    }

    private static async Task ExtractCoreAsync(DownloadJob job, bool deleteArchive, CancellationToken ct)
    {
        try
        {
            job.ExtractError = null;
            job.ExtractedTo = await ArchiveExtractor.ExtractAsync(job.FilePath!, deleteArchive, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException
                                       or System.ComponentModel.Win32Exception)
        {
            // The download itself is fine; only the extraction failed (damaged, password, no 7-Zip …).
            job.ExtractError = ex.Message;
        }
    }

    /// <summary>Main queue plus the user queues from the settings (names, limits, speed caps).</summary>
    public IReadOnlyList<QueueDefinition> AllQueues =>
        new[] { new QueueDefinition { Id = DownloadQueue.MainQueueId, Name = "", MaxConcurrent = Settings.MaxConcurrentDownloads } }
            .Concat(Settings.Queues).ToList();

    private void ApplyQueues()
    {
        var limiters = new Dictionary<string, RateLimiter>();
        foreach (var q in Settings.Queues)
        {
            // Keep the existing limiter object: running downloads hold a reference to it.
            var limiter = _queueLimiters.TryGetValue(q.Id, out var old) ? old : new RateLimiter();
            limiter.BytesPerSecond = Math.Max(0, q.SpeedLimitKBps) * 1024;
            limiters[q.Id] = limiter;
        }
        _queueLimiters = limiters;
        Queue.SetQueues(Settings.Queues.Select(q => (q.Id, q.MaxConcurrent)));
    }

    public void Dispose()
    {
        _historyTimer?.Dispose();
        SaveHistory();
        _schedulerTimer.Dispose();
        _http.Dispose();
        _apiHttp.Dispose();
    }
}
