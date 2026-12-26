using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Windows.Threading;
using Microsoft.Win32;
using SDM.App.Localization;
using SDM.Core;
using SDM.Core.Media;

namespace SDM.App.ViewModels;

public enum IdentifyMode { Tmdb, Manual, Plain, Folder }

/// <summary>
/// "Which series / movie is this?": search TMDB, type a name, keep it unorganized (Video) or pick a folder.
/// Used for a group in the batch window, a single link in the Add window and a finished download.
/// </summary>
public sealed class IdentifyViewModel : ObservableObject
{
    private readonly SmartDownloadService _service;
    private readonly DispatcherTimer _debounce;
    private CancellationTokenSource? _searchCts;
    private MediaKind _kind;
    private string _query;
    private TmdbMatch? _selected;
    private string _manualTitle = "";
    private string _manualYear = "";
    private IdentifyMode _mode;
    private string _folder = "";
    private string _status = "";
    private string? _library;

    /// <param name="fileCount">How many files the answer applies to (shown in the heading).</param>
    /// <param name="sampleUrl">A link of these files: enables "remember this server folder".</param>
    public IdentifyViewModel(SmartDownloadService service, string query, MediaKind kind, int fileCount, Uri? sampleUrl)
    {
        _service = service;
        _query = query;
        _kind = kind == MediaKind.Movie ? MediaKind.Movie : MediaKind.Series;
        FileCount = fileCount;
        SampleUrl = sampleUrl;
        _manualTitle = query;
        _mode = HasTmdb ? IdentifyMode.Tmdb : IdentifyMode.Manual;
        _folder = service.Settings.DownloadDirectory;

        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _debounce.Tick += (_, _) => { _debounce.Stop(); _ = SearchAsync(); };

        OkCommand = new RelayCommand(() => { Result = BuildIdentity(); Closed?.Invoke(true); }, () => BuildIdentity() is not null);
        CancelCommand = new RelayCommand(() => Closed?.Invoke(false));
        BrowseCommand = new RelayCommand(Browse);
        _ = LoadLibrariesAsync();
        if (HasTmdb && !string.IsNullOrWhiteSpace(query)) _ = SearchAsync();
    }

    public event Action<bool>? Closed;
    public RelayCommand OkCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand BrowseCommand { get; }

    /// <summary>The user's answer (null = cancelled).</summary>
    public MediaIdentity? Result { get; private set; }

    public int FileCount { get; }
    public Uri? SampleUrl { get; }
    public string Heading => FileCount > 1 ? string.Format(Loc.Get("IdentifyHeadingN"), FileCount) : Loc.Get("IdentifyHeading");

    public bool HasTmdb => !string.IsNullOrWhiteSpace(_service.Settings.TmdbApiKey);
    public string TmdbHint => HasTmdb ? "" : Loc.Get("IdentifyNoTmdb");

    public bool IsSeries
    {
        get => _kind == MediaKind.Series;
        set { if (value && _kind != MediaKind.Series) { _kind = MediaKind.Series; KindChanged(); } }
    }

    public bool IsMovie
    {
        get => _kind == MediaKind.Movie;
        set { if (value && _kind != MediaKind.Movie) { _kind = MediaKind.Movie; KindChanged(); } }
    }

    private void KindChanged()
    {
        OnPropertyChanged(nameof(IsSeries));
        OnPropertyChanged(nameof(IsMovie));
        _ = LoadLibrariesAsync();
        _ = SearchAsync();
    }

    public string Query
    {
        get => _query;
        set { if (Set(ref _query, value)) { _debounce.Stop(); _debounce.Start(); } }
    }

    public ObservableCollection<TmdbMatch> Results { get; } = new();

    public TmdbMatch? SelectedResult
    {
        get => _selected;
        set { if (Set(ref _selected, value) && value is not null) Mode = IdentifyMode.Tmdb; }
    }

    public string ManualTitle
    {
        get => _manualTitle;
        set { if (Set(ref _manualTitle, value)) Mode = IdentifyMode.Manual; }
    }

    public string ManualYear
    {
        get => _manualYear;
        set { if (Set(ref _manualYear, value)) Mode = IdentifyMode.Manual; }
    }

    public IdentifyMode Mode
    {
        get => _mode;
        set
        {
            if (!Set(ref _mode, value)) return;
            OnPropertyChanged(nameof(IsTmdbMode));
            OnPropertyChanged(nameof(IsManualMode));
            OnPropertyChanged(nameof(IsPlainMode));
            OnPropertyChanged(nameof(IsFolderMode));
        }
    }

    public bool IsTmdbMode { get => Mode == IdentifyMode.Tmdb; set { if (value) Mode = IdentifyMode.Tmdb; } }
    public bool IsManualMode { get => Mode == IdentifyMode.Manual; set { if (value) Mode = IdentifyMode.Manual; } }
    public bool IsPlainMode { get => Mode == IdentifyMode.Plain; set { if (value) Mode = IdentifyMode.Plain; } }
    public bool IsFolderMode { get => Mode == IdentifyMode.Folder; set { if (value) Mode = IdentifyMode.Folder; } }

    public string Folder { get => _folder; set { if (Set(ref _folder, value)) Mode = IdentifyMode.Folder; } }

    /// <summary>Server libraries of this kind; the first entry means "choose automatically".</summary>
    public ObservableCollection<string> Libraries { get; } = new();

    public string? SelectedLibrary { get => _library; set => Set(ref _library, value); }

    public bool CanRemember => SampleUrl is not null;
    public bool Remember { get; set; }
    public string RememberText => SampleUrl is null ? "" : string.Format(Loc.Get("IdentifyRemember"), SampleUrl.Host + PathRule.ServerFolder(SampleUrl));

    public string Status { get => _status; private set => Set(ref _status, value); }

    private async Task SearchAsync()
    {
        if (!HasTmdb || string.IsNullOrWhiteSpace(Query)) { Results.Clear(); return; }
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Status = Loc.Get("Searching");
        try
        {
            var list = await _service.SearchTitlesAsync(_kind, Query, cts.Token);
            if (cts.IsCancellationRequested) return;
            Results.Clear();
            foreach (var m in list) Results.Add(m);
            Status = list.Count == 0 ? Loc.Get("IdentifyNoResults") : "";
            if (Mode == IdentifyMode.Tmdb && list.Count > 0 && SelectedResult is null) SelectedResult = list[0];
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
        {
            Status = ex.Message;
        }
    }

    private async Task LoadLibrariesAsync()
    {
        string auto = Loc.Get("IdentifyAutoLibrary");
        try
        {
            var libs = await _service.Advisor.GetLibrariesAsync(_service.Settings, CancellationToken.None);
            Libraries.Clear();
            Libraries.Add(auto);
            foreach (var l in libs.Where(l => l.Kind == _kind)) Libraries.Add(l.Name);
        }
        catch (HttpRequestException)
        {
            Libraries.Clear();
            Libraries.Add(auto);
        }
        SelectedLibrary = auto;
    }

    private string? LibraryChoice => SelectedLibrary is { } l && l != Loc.Get("IdentifyAutoLibrary") ? l : null;

    private MediaIdentity? BuildIdentity() => Mode switch
    {
        IdentifyMode.Tmdb when SelectedResult is { } m => new MediaIdentity
        {
            Kind = _kind, Title = m.Title, Year = m.Year, TmdbId = m.Id, LibraryName = LibraryChoice
        },
        IdentifyMode.Manual when !string.IsNullOrWhiteSpace(ManualTitle) => new MediaIdentity
        {
            Kind = _kind, Title = ManualTitle.Trim(), Year = int.TryParse(ManualYear, out int y) && y is > 1900 and < 2100 ? y : null,
            LibraryName = LibraryChoice
        },
        IdentifyMode.Plain => MediaIdentity.Plain,
        IdentifyMode.Folder when !string.IsNullOrWhiteSpace(Folder) => new MediaIdentity { Kind = MediaKind.Unknown, Folder = Folder.Trim() },
        _ => null
    };

    private void Browse()
    {
        var dialog = new OpenFolderDialog { InitialDirectory = Directory.Exists(Folder) ? Folder : null };
        if (dialog.ShowDialog() == true) Folder = dialog.FolderName;
    }
}
