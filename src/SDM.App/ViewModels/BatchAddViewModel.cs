using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using SDM.App.Localization;
using SDM.Core;
using SDM.Core.Engine;
using SDM.Core.Media;
using SDM.Core.Models;
using SDM.Core.Util;

namespace SDM.App.ViewModels;

/// <summary>One link in the batch window, filled in as its probe and suggestion arrive.</summary>
public sealed class BatchItemViewModel : ObservableObject
{
    private bool _include = true;
    private string _title;
    private string _destination = "";
    private string _size = "";
    private string _kindKey = "Other";
    private string _badge = "…";
    private string _tag = "";
    private bool _isBusy = true;

    public BatchItemViewModel(Uri url)
    {
        Url = url;
        _title = FileNameHelper.FromUrl(url) ?? url.Host;
        _tag = Loc.Get("Analyzing");
        GroupTitle = Loc.Get("Analyzing");
    }

    public Uri Url { get; }
    public SaveSuggestion? Suggestion { get; private set; }
    public long? Bytes { get; private set; }

    public bool Include { get => _include; set => Set(ref _include, value); }
    public string Title { get => _title; private set => Set(ref _title, value); }
    public string Destination { get => _destination; private set => Set(ref _destination, value); }
    public string Size { get => _size; private set => Set(ref _size, value); }
    public string KindKey { get => _kindKey; private set => Set(ref _kindKey, value); }
    public string Badge { get => _badge; private set => Set(ref _badge, value); }
    public string Tag { get => _tag; private set => Set(ref _tag, value); }
    public bool IsBusy { get => _isBusy; private set => Set(ref _isBusy, value); }

    /// <summary>What we already have of this link (same link / name / episode); empty if nothing.</summary>
    public IReadOnlyList<DuplicateMatch> Duplicates { get; private set; } = Array.Empty<DuplicateMatch>();
    public bool IsDuplicate => Duplicates.Count > 0;

    /// <summary>Marks the row as a duplicate and unticks it (the user can tick it again).</summary>
    internal void MarkDuplicates(IReadOnlyList<DuplicateMatch> matches)
    {
        Duplicates = matches;
        OnPropertyChanged(nameof(IsDuplicate));
        if (matches.Count == 0) return;
        Include = false;
        Tag = Loc.Get("DupTag");
    }

    /// <summary>Group in the window: same series / movie, or (not identified) same folder on the server.</summary>
    public string GroupKey { get; private set; } = "~pending";
    public string GroupTitle { get; private set; } = "";
    public bool IsUnidentified => Suggestion?.Unidentified == true;

    /// <summary>The file name to classify with (server name once known).</summary>
    public string FileName => Suggestion?.OriginalFileName ?? FileNameHelper.FromUrl(Url) ?? Url.Host;

    /// <summary>The series / movie this row is filed as, to copy to other rows ("move to group").</summary>
    public MediaIdentity? Identity => Suggestion is not { } s ? null
        : s.Unidentified ? null
        : s.Media.Kind is MediaKind.Series or MediaKind.Movie && !string.IsNullOrWhiteSpace(s.Media.Title)
            ? new MediaIdentity { Kind = s.Media.Kind, Title = s.Media.Title, Year = s.Media.Year, TmdbId = s.Media.TmdbId, LibraryName = s.Library?.Name }
            : null;

    internal void Fill(ProbeResult probe, SaveSuggestion s, string downloadDir) => Fill(probe.Length, s, downloadDir);

    internal void Fill(long? bytes, SaveSuggestion s, string downloadDir)
    {
        Suggestion = s;
        Bytes = bytes;
        (GroupKey, GroupTitle) = GroupOf(s, Url);
        OnPropertyChanged(nameof(IsUnidentified));
        Title = s.Describe();
        Destination = Path.GetFullPath(Path.Combine(downloadDir, s.Folder));
        Size = bytes is long l ? FileNameHelper.FormatSize(l) : "?";
        KindKey = s.Media.Kind switch
        {
            MediaKind.Series => "Series", MediaKind.Movie => "Movie", MediaKind.Music => "Music",
            MediaKind.Software or MediaKind.Archive => "Software", MediaKind.Document => "Doc", _ => "Other"
        };
        Badge = s.Media.Kind switch
        {
            MediaKind.Series => "TV", MediaKind.Movie => "M", MediaKind.Music => "♪",
            _ => Path.GetExtension(s.OriginalFileName).TrimStart('.').ToUpperInvariant() is { Length: > 0 and <= 4 } e ? e : "FILE"
        };
        Tag = s.Unidentified ? "! " + Loc.Get("Unidentified") : Loc.Get("Kind_" + s.Media.Kind);
        IsBusy = false;
    }

    private static (string Key, string Title) GroupOf(SaveSuggestion s, Uri url)
    {
        var m = s.Media;
        if (s.Unidentified)
            return ($"?|{url.Host}{PathRule.ServerFolder(url)}".ToLowerInvariant(),
                string.Format(Loc.Get("GroupUnidentified"), url.Host + PathRule.ServerFolder(url)));
        if (m.Kind is MediaKind.Series or MediaKind.Movie && !string.IsNullOrWhiteSpace(m.Title))
            return ($"{(m.Kind == MediaKind.Series ? "s" : "m")}|{SDM.Core.Engine.Duplicates.MediaKey(m with { Episode = 1, Season = 1 }) ?? m.Title}|{m.Year}".ToLowerInvariant(),
                m.Year is int y ? $"{m.Title} ({y})" : m.Title!);
        return ($"~{m.Kind}", Loc.Get("Kind_" + m.Kind));
    }

    internal void Fail(string message)
    {
        GroupKey = "~failed";
        GroupTitle = Loc.Get("Status_Failed");
        Tag = Loc.Get("Status_Failed");
        Destination = message;
        Include = false;
        IsBusy = false;
    }
}

/// <summary>A group of rows in the batch window (one series, one movie, one unknown server folder, …).</summary>
public sealed class BatchGroupViewModel : ObservableObject
{
    private string _title;

    public BatchGroupViewModel(string key, string title, BatchAddViewModel owner)
    {
        Key = key;
        _title = title;
        IdentifyCommand = new RelayCommand(() => owner.IdentifyGroup(this));
    }

    public string Key { get; }
    public string Title { get => _title; set => Set(ref _title, value); }
    public ObservableCollection<BatchItemViewModel> Items { get; } = new();
    public RelayCommand IdentifyCommand { get; }

    public bool IsUnidentified => Key.StartsWith('?');
    public bool IsSeries => Key.StartsWith("s|");
    public bool IsMovie => Key.StartsWith("m|");
    public bool CanIdentify => !Key.StartsWith("~failed") && Items.Any(i => SDM.Core.Media.SubtitleSearch.IsVideo(i.FileName));
    public string ButtonText => Loc.Get(IsUnidentified ? "GroupIdentify" : "GroupChange");

    /// <summary>"8 files · D:\…\Dark (2017)\Season 01" (first destination).</summary>
    public string Detail => string.Format(Loc.Get("GroupDetail"), Items.Count,
        Items.Select(i => i.Destination).FirstOrDefault(d => !string.IsNullOrEmpty(d)) ?? "");

    public void Refresh()
    {
        foreach (var n in new[] { nameof(Detail), nameof(CanIdentify), nameof(ButtonText), nameof(IsUnidentified), nameof(IsSeries), nameof(IsMovie) })
            OnPropertyChanged(n);
    }
}

/// <summary>The "add many links" window: each pasted link is probed and classified in parallel.</summary>
public sealed class BatchAddViewModel : ObservableObject
{
    private readonly SmartDownloadService _service;
    private int _connections;
    private int _concurrent;
    private bool _renameToStandard;
    private string _summary = "";

    private readonly IReadOnlyDictionary<string, string>? _headers;
    private readonly string? _pageTitle;

    public BatchAddViewModel(SmartDownloadService service, LinkExtractor.Result links,
        IReadOnlyDictionary<string, string>? headers = null, string? pageTitle = null)
    {
        _service = service;
        _headers = headers;
        _pageTitle = pageTitle;
        _connections = ConnectionGate.Choices.Contains(service.Settings.MaxSegments) ? service.Settings.MaxSegments : 16;
        _concurrent = service.Settings.MaxConcurrentDownloads;
        _renameToStandard = service.Settings.RenameToStandard;
        Duplicates = links.Duplicates;
        foreach (var url in links.Links) Items.Add(new BatchItemViewModel(url));
        foreach (var item in Items) item.PropertyChanged += (_, _) => UpdateSummary();
        foreach (var item in Items) Regroup(item);

        SelectAllCommand = new RelayCommand(() =>
        {
            bool all = Items.All(i => i.Include);
            foreach (var i in Items) i.Include = !all;
        });
        PasteAgainCommand = new RelayCommand(PasteAgain);
        UpdateSummary();
        _ = AnalyzeAllAsync(Items.ToList());
    }

    public ObservableCollection<BatchItemViewModel> Items { get; } = new();
    public int Duplicates { get; private set; }

    /// <summary>Rows grouped by series / movie / unknown server folder (what the window shows).</summary>
    public ObservableCollection<BatchGroupViewModel> Groups { get; } = new();

    /// <summary>Opens the identify window (set by the main window); returns the answer and "remember".</summary>
    public Func<IdentifyViewModel, (MediaIdentity? Identity, bool Remember)>? ShowIdentify { get; set; }

    /// <summary>Moves a row to the group its current suggestion belongs to (creating / removing groups).</summary>
    private void Regroup(BatchItemViewModel item)
    {
        var old = Groups.FirstOrDefault(g => g.Items.Contains(item));
        if (old?.Key == item.GroupKey) { old.Refresh(); return; }
        old?.Items.Remove(item);
        if (old is { Items.Count: 0 }) Groups.Remove(old);
        else old?.Refresh();

        var group = Groups.FirstOrDefault(g => g.Key == item.GroupKey);
        if (group is null)
        {
            group = new BatchGroupViewModel(item.GroupKey, item.GroupTitle, this);
            // Unidentified groups first (they need attention), then series / movies, then the rest.
            int rank(string k) => k.StartsWith('?') ? 0 : k.StartsWith("~") ? 2 : 1;
            int index = Groups.TakeWhile(g => rank(g.Key) <= rank(group.Key)).Count();
            Groups.Insert(index, group);
        }
        group.Items.Add(item);
        group.Refresh();
        OnPropertyChanged(nameof(TargetGroups));
    }

    /// <summary>Other groups a row can be moved to (series and movies).</summary>
    public IReadOnlyList<BatchGroupViewModel> TargetGroups => Groups.Where(g => g.IsSeries || g.IsMovie).ToList();

    /// <summary>"Change / Identify…" on a group: one answer for all its files.</summary>
    public void IdentifyGroup(BatchGroupViewModel group) => _ = IdentifyAsync(group.Items.ToList(), group.IsUnidentified ? "" : group.Title);

    /// <summary>Right-click "Set series…" on one row.</summary>
    public void IdentifyItem(BatchItemViewModel item) => _ = IdentifyAsync(new[] { item }, item.Identity?.Title ?? "");

    /// <summary>Right-click "Move to group": gives the row the group's series / movie.</summary>
    public void MoveToGroup(BatchItemViewModel item, BatchGroupViewModel target)
    {
        if (target.Items.FirstOrDefault()?.Identity is { } id) _ = ApplyAsync(new[] { item }, id, remember: false);
    }

    private async Task IdentifyAsync(IReadOnlyList<BatchItemViewModel> items, string query)
    {
        if (ShowIdentify is null || items.Count == 0) return;
        if (string.IsNullOrWhiteSpace(query))
            query = SDM.Core.Classification.EpisodeParser.FromUrlPath(items[0].Url)?.Show
                    ?? Path.GetFileNameWithoutExtension(items[0].FileName).Replace('.', ' ');
        var kind = items[0].Suggestion?.Media.Kind == MediaKind.Movie ? MediaKind.Movie : MediaKind.Series;
        var vm = new IdentifyViewModel(_service, query, kind, items.Count, items[0].Url);
        var (identity, remember) = ShowIdentify(vm);
        if (identity is not null) await ApplyAsync(items, identity, remember);
    }

    private async Task ApplyAsync(IReadOnlyList<BatchItemViewModel> items, MediaIdentity identity, bool remember)
    {
        foreach (var item in items)
        {
            try
            {
                var s = await _service.Advisor.SuggestWithIdentityAsync(
                    new SuggestRequest(item.FileName, item.Url, null, item.Bytes), identity, CancellationToken.None);
                item.Fill(item.Bytes, s, _service.Settings.DownloadDirectory);
                Regroup(item);
            }
            catch (HttpRequestException) { /* keep the old suggestion */ }
        }
        if (remember)
            foreach (var url in items.Select(i => i.Url).GroupBy(u => u.Host + PathRule.ServerFolder(u)).Select(g => g.First()))
                _service.RememberServerFolder(url, identity);
        foreach (var g in Groups) g.Title = g.Items.FirstOrDefault()?.GroupTitle ?? g.Title;
        UpdateSummary();
    }

    public RelayCommand SelectAllCommand { get; }
    public RelayCommand PasteAgainCommand { get; }

    public IReadOnlyList<int> ConnectionChoices => ConnectionGate.Choices;
    public IReadOnlyList<int> ConcurrentChoices { get; } = new[] { 1, 3, 5 };

    public int Connections { get => _connections; set => Set(ref _connections, value); }

    private IReadOnlyList<QueueOption>? _queues;
    public IReadOnlyList<QueueOption> QueueOptions => _queues ??= QueueOption.From(_service);
    public bool HasQueues => QueueOptions.Count > 1;
    public string QueueId { get; set; } = SDM.Core.Engine.DownloadQueue.MainQueueId;
    public int Concurrent { get => _concurrent; set => Set(ref _concurrent, value); }
    public bool RenameToStandard { get => _renameToStandard; set => Set(ref _renameToStandard, value); }

    /// <summary>"Schedule…" was pressed.</summary>
    public bool Scheduled { get; set; }

    /// <summary>"Add to queue" was pressed: add paused.</summary>
    public bool AddPaused { get; set; }

    public string Header => string.Format(Loc.Get("BatchHeader"), Items.Count, Duplicates);

    public string Summary { get => _summary; private set => Set(ref _summary, value); }

    public string StartText => string.Format(Loc.Get("StartN"), Items.Count(i => i.Include));

    public string SelectAllText => string.Format(Loc.Get("SelectAllN"), Items.Count(i => i.Include));

    private void UpdateSummary()
    {
        long total = Items.Where(i => i.Include).Sum(i => i.Bytes ?? 0);
        Summary = $"{Loc.Get("TotalSize")}: {FileNameHelper.FormatSize(total)}";
        OnPropertyChanged(nameof(StartText));
        OnPropertyChanged(nameof(SelectAllText));
    }

    private async Task AnalyzeAllAsync(IReadOnlyList<BatchItemViewModel> items)
    {
        using var gate = new SemaphoreSlim(4);
        await Task.WhenAll(items.Select(async item =>
        {
            await gate.WaitAsync();
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                // The page title belongs to the whole page: with several links it would push them all into one
                // show's folder, so it is only used when there is a single link.
                string? title = Items.Count == 1 ? _pageTitle : null;
                var (probe, s) = await _service.SuggestAsync(item.Url, title, cts.Token, _headers);
                Application.Current?.Dispatcher.Invoke(() => { item.Fill(probe, s, _service.Settings.DownloadDirectory); Regroup(item); });
                var duplicates = _service.FindDuplicates(new DuplicateQuery
                {
                    Url = item.Url,
                    OriginalFileName = s.OriginalFileName,
                    TargetFileName = RenameToStandard ? s.StandardFileName : null,
                    Folder = s.Folder,
                    MediaKey = SDM.Core.Engine.Duplicates.MediaKey(s.Media),
                });
                Application.Current?.Dispatcher.Invoke(() => item.MarkDuplicates(duplicates));
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
            {
                Application.Current?.Dispatcher.Invoke(() => { item.Fail(ex.Message); Regroup(item); });
            }
            finally
            {
                gate.Release();
            }
        }));
    }

    private void PasteAgain()
    {
        string text;
        try { text = Clipboard.ContainsText() ? Clipboard.GetText() : ""; } catch { return; }
        var links = LinkExtractor.Extract(text);
        var known = Items.Select(i => i.Url.AbsoluteUri).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = new List<BatchItemViewModel>();
        foreach (var url in links.Links)
        {
            if (!known.Add(url.AbsoluteUri)) { Duplicates++; continue; }
            var item = new BatchItemViewModel(url);
            item.PropertyChanged += (_, _) => UpdateSummary();
            Items.Add(item);
            Regroup(item);
            added.Add(item);
        }
        OnPropertyChanged(nameof(Header));
        UpdateSummary();
        _ = AnalyzeAllAsync(added);
    }

    /// <summary>Ticked rows that are duplicates (the user ticked them again): asked once before adding.</summary>
    public IReadOnlyList<BatchItemViewModel> IncludedDuplicates => Items.Where(i => i.Include && i.IsDuplicate).ToList();

    /// <summary>Adds the ticked links to the queue with the chosen options.</summary>
    /// <param name="skip">Rows to leave out (duplicates the user chose to skip).</param>
    public void Commit(IReadOnlyCollection<BatchItemViewModel>? skip = null)
    {
        if (skip is { Count: > 0 }) foreach (var i in skip) i.Include = false;
        _service.Queue.MaxConcurrent = Concurrent;
        bool batch1 = Items.Count(i => i.Include) == 1;
        var batch = Items.Where(i => i.Include).Select(i =>
        {
            var s = i.Suggestion;
            string? name = s is not null && RenameToStandard ? s.StandardFileName : null;
            string? folder = s is null ? null : Path.GetFullPath(Path.Combine(_service.Settings.DownloadDirectory, s.Folder));
            return (i.Url, new AddOptions
            {
                Folder = folder, FileName = name, Connections = Connections, Scheduled = Scheduled, StartPaused = AddPaused, QueueId = QueueId,
                Headers = _headers, PageTitle = batch1 ? _pageTitle : null,
                OriginalFileName = s?.OriginalFileName,
                MediaKey = s is null || s.Unidentified ? null : SDM.Core.Engine.Duplicates.MediaKey(s.Media),
                Unidentified = s?.Unidentified == true
            });
        }).ToList();
        _service.AddMany(batch);
    }
}
