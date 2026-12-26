using SDM.Core.Engine;
using SDM.Core.Media;
using SDM.Core.Models;
using SDM.Core.Settings;

namespace SDM.Core.Tests;

public class IdentifyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sdm-id-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    [Theory]
    [InlineData("https://dl.x.com/Series/Dark/S01/720p/x.mkv", "/Series/Dark/")]
    [InlineData("https://dl.x.com/Series/Dark/Season%2002/x.mkv", "/Series/Dark/")]
    [InlineData("https://dl.x.com/files/abc/x.mkv", "/files/abc/")]
    [InlineData("https://dl.x.com/x.mkv", "/")]
    public void Server_folder_drops_season_and_quality(string url, string expected) =>
        Assert.Equal(expected, PathRule.ServerFolder(new Uri(url)));

    [Theory]
    [InlineData("01.mp4", "https://x.com/Dark/S02/01.mp4", 2, 1)]
    [InlineData("E05.mkv", "https://x.com/a/E05.mkv", 1, 5)]
    [InlineData("Dark.S01E03.mkv", null, 1, 3)]
    [InlineData("Some Show 07 720p.mkv", null, 1, 7)]
    public void Episode_numbers_for_user_named_show(string file, string? url, int season, int episode)
    {
        Assert.True(SDM.Core.Classification.EpisodeParser.TryGetEpisodeNumbers(file, url is null ? null : new Uri(url), out int s, out int e));
        Assert.Equal(season, s);
        Assert.Equal(episode, e);
    }

    [Fact]
    public async Task Suggest_with_identity_builds_season_folder_and_standard_name()
    {
        var settings = new AppSettings { DownloadDirectory = _dir };
        var advisor = new MediaAdvisor(() => settings, new HttpClient(), _ => null);
        var s = await advisor.SuggestWithIdentityAsync(
            new SuggestRequest("01.mp4", new Uri("https://x.com/zzz/S02/01.mp4"), null, 1),
            new MediaIdentity { Kind = MediaKind.Series, Title = "Dark", Year = 2017 });
        Assert.Equal(Path.Combine(settings.EffectiveSeriesDirectory, "Dark (2017)", "Season 02"), s.Folder);
        Assert.Equal("Dark - S02E01.mp4", s.StandardFileName);
        Assert.False(s.Unidentified);

        var plain = await advisor.SuggestWithIdentityAsync(new SuggestRequest("01.mp4"), MediaIdentity.Plain);
        Assert.Equal(settings.FolderForCategory("Video"), plain.Folder);
        Assert.Equal("01.mp4", plain.StandardFileName);
    }

    [Fact]
    public async Task Learned_server_folder_is_used_next_time()
    {
        var settings = new AppSettings { DownloadDirectory = _dir };
        settings.PathRules.Add(PathRule.From(new Uri("https://dl.x.com/Series/xyz/S01/E01.mkv"),
            new MediaIdentity { Kind = MediaKind.Series, Title = "Shahrzad", Year = 2015 }));
        var advisor = new MediaAdvisor(() => settings, new HttpClient(), _ => null);
        var s = await advisor.SuggestAsync(new SuggestRequest("E07.mkv", new Uri("https://dl.x.com/Series/xyz/S02/E07.mkv"), null, 1));
        Assert.Equal(Path.Combine(settings.EffectiveSeriesDirectory, "Shahrzad (2015)", "Season 02"), s.Folder);
        Assert.NotNull(s.RuleName);
    }

    [Fact]
    public void Tmdb_search_list_parses_results()
    {
        var fake = new FakeHttp((_, _) => FakeHttp.Json("""{"results":[{"id":1,"name":"Dark","first_air_date":"2017-12-01","poster_path":"/p.jpg"},{"id":2,"name":"Dark Matter","first_air_date":"2015-06-12"}]}"""));
        var list = new TmdbClient(fake.Client(), "k").SearchListAsync(MediaKind.Series, "dark", default).Result;
        Assert.Equal(2, list.Count);
        Assert.Equal(2017, list[0].Year);
        Assert.EndsWith("/p.jpg", list[0].PosterUrl);
    }

    [Fact]
    public async Task Reidentify_moves_the_file_and_siblings_are_found()
    {
        using var server = new TestHttpServer(TestHttpServer.RandomBytes(2000)) { FileName = "01.mp4" };
        var settings = new AppSettings { DownloadDirectory = _dir, RenameToStandard = true };
        using var service = new SmartDownloadService(settings);
        var job = service.Add(server.Url);
        await service.Queue.WhenIdleAsync();
        string before = job.FilePath!;

        await service.ReidentifyAsync(job, new MediaIdentity { Kind = MediaKind.Series, Title = "Dark", Year = 2017 });

        Assert.False(File.Exists(before));
        Assert.True(File.Exists(job.FilePath));
        Assert.Contains(Path.Combine("Dark (2017)", "Season 01"), job.FilePath);
        Assert.Equal("Dark - S01E01.mp4", job.FileName);
        Assert.False(job.Unidentified);
        Assert.Empty(service.FindSiblings(job));
    }
}
