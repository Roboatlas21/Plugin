using System.Net;
using System.Text.Json;
using Xunit;

namespace Moonfin.Xtream.Tests;

public sealed class XtreamTests
{
    private static XtreamSettings Account => new()
    {
        Url = "https://provider.invalid", Username = "one", Password = "a/b+c&d", Enabled = true
    };

    private sealed class Provider(Func<Uri, string> reply) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(reply(request.RequestUri!)) });
        }
    }

    [Fact]
    public void DashboardEmbedsTheFormAndExactlyOneController()
    {
        var assembly = typeof(XtreamSync).Assembly;
        var resources = assembly.GetManifestResourceNames();
        string Read(string suffix)
        {
            var name = Assert.Single(resources, r => r.EndsWith(suffix, StringComparison.Ordinal));
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            return reader.ReadToEnd();
        }

        var html = Read(".Pages.configPage.html");
        var script = html.Contains("__plugin/moonfinjs") ? Read(".Pages.moonfin.js") : html;
        Assert.Contains("id=\"xtPassword\"", html);
        Assert.Contains("id=\"xtSave\"", html);
        Assert.Equal(2, script.Split("function bindXtream(").Length);
        Assert.Contains("Moonfin/Admin/Xtream", script);
        Assert.DoesNotContain("<!-- Xtream fields -->", html);
        Assert.DoesNotContain("/* Xtream controller */", script);
    }

    private sealed class RefreshObserver : IProgress<double>, IXtreamLiveTv
    {
        internal readonly List<double> Values = [];
        public void Report(double value) => Values.Add(value);
        public Task Configure(string playlist, string guide, bool live, bool epg, CancellationToken ct) =>
            throw new InvalidOperationException("A disabled or failed refresh must leave live sources alone.");
    }

    [Fact]
    public async Task ScheduledRefreshReportsSuccessRedactsFailuresAndHonoursCancellation()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new XtreamStore(dir.FullName);
            var observer = new RefreshObserver();
            using var client = new XtreamClient(new Provider(uri => throw new InvalidOperationException(uri.ToString())));
            var sync = new XtreamSync(store, client, observer);
            await sync.Refresh(observer, default);
            Assert.Equal(100, Assert.Single(observer.Values));

            store.Save(Account);
            var error = await Assert.ThrowsAsync<XtreamError>(() => sync.Refresh(observer, default));
            Assert.DoesNotContain("password", error.Message);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                sync.Refresh(observer, new CancellationToken(canceled: true)));
            Assert.Single(observer.Values);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void PasswordReuseAndHistoryAreScopedToTheProviderAccount()
    {
        var current = Account;
        var edit = current with { Url = current.Url + "/", Password = "" };
        Assert.Equal(current.Password, edit.Normalize(current).Password);
        Assert.Throws<XtreamError>(() => (edit with { Username = "two" }).Normalize(current));
        Assert.Throws<XtreamError>(() => (edit with { Url = "https://other.invalid" }).Normalize(current));
        Assert.Throws<XtreamError>(() => (current with { Url = "file:///local" }).Normalize(current));
        Assert.DoesNotContain(current.Password, current.ToString());
        Assert.Contains("password=a%2Fb%2Bc%26d", current.Api().Query);
        Assert.Equal(current.Prefix, (current with { Password = "changed" }).Prefix);
        Assert.NotEqual(current.Prefix, (current with { Username = "two" }).Prefix);
        Assert.Null(XtreamClient.Artwork(current, current.Stream("movie", "123", "jpg")));
        Assert.Null(XtreamClient.Artwork(current, "https://images.invalid/a?password=hidden"));
    }

    [Fact]
    public void PlaylistIsLiveOnlyDeduplicatedAndFilteredBeforeJellyfinIndexesIt()
    {
        using var rows = JsonDocument.Parse("""
            [
              {"stream_id":4,"category_id":1},
              {"stream_id":9,"category_id":2,"stream_type":"movie"},
              {"stream_id":"12","name":"News\n#EXTINF:0","category_id":"2","epg_channel_id":"news-us","num":"24"},
              {"stream_id":"12","category_id":"2"},
              {"stream_id":"../path","category_id":2}
            ]
            """);
        using var text = new StringWriter();
        var cfg = Account with { LiveGroups = ["2"] };
        XtreamSync.WritePlaylist(text, rows.RootElement, new() { ["2"] = "Local" }, cfg, default);
        var lines = text.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Equal("#EXTM3U", lines[0]);
        Assert.Contains("tvg-id=\"news-us\" tvg-chno=\"24\"", lines[1]);
        Assert.Contains("group-title=\"Local\"", lines[1]);
        Assert.Equal("https://provider.invalid/live/one/a%2Fb%2Bc%26d/12.ts", lines[2]);
        Assert.Throws<XtreamError>(() => XtreamSync.WritePlaylist(TextWriter.Null, rows.RootElement, new(),
            cfg with { LiveGroups = ["99"] }, default));
    }

    [Fact]
    public void LargeLineupCanBeRestrictedToOneOfSixHundredGroups()
    {
        var groups = Enumerable.Range(0, 600).ToDictionary(i => i.ToString(), i => $"Group {i}");
        using var rows = JsonSerializer.SerializeToDocument(
            Enumerable.Range(1, 60_000).Select(i => new { stream_id = i, category_id = i % 600 }));
        using var text = new StringWriter();
        XtreamSync.WritePlaylist(text, rows.RootElement, groups, Account with { LiveGroups = ["17"] }, default);
        var entries = text.ToString().Split(Environment.NewLine).Where(line => line.StartsWith("#EXTINF")).ToList();
        Assert.Equal(100, entries.Count);
        Assert.All(entries, line => Assert.Contains("group-title=\"Group 17\"", line));
    }

    [Fact]
    public async Task TitlesAreFetchedByGroupAndReusedAcrossPages()
    {
        var provider = new Provider(uri =>
        {
            Assert.Contains("action=get_vod_streams&category_id=7", uri.Query);
            return """
                [{"stream_id":11,"category_id":"7","name":"Film","container_extension":"MKV"},
                 {"stream_id":"12","category_id":8,"name":"Other"}]
                """;
        });
        using var client = new XtreamClient(provider);
        var account = Account;
        var requests = Enumerable.Range(0, 8).Select(_ => client.Titles(account, "movie", "7", default));
        foreach (var page in await Task.WhenAll(requests))
        {
            var title = Assert.Single(page);
            Assert.Equal("11", title.Id);
            Assert.Equal("mkv", title.Extension);
            Assert.Null(title.ItemId);
        }
        Assert.Equal(1, provider.Calls);
        await client.Titles(account with { Username = "someone" }, "movie", "7", default);
        Assert.Equal(2, provider.Calls);
    }

    [Theory]
    [InlineData("""{"1":[{"id":"5","episode_num":2,"info":{"duration_secs":"90"}}]}""")]
    [InlineData("""[{"id":"5","episode_num":2,"season":1,"info":{"duration_secs":90}}]""")]
    [InlineData("""[[{"id":"5","episode_num":2,"info":{"duration_secs":90}}]]""")]
    public async Task EpisodeListsHandleProviderShapes(string episodes)
    {
        using var client = new XtreamClient(new Provider(_ => "{\"episodes\":" + episodes + "}"));
        var ep = Assert.Single(await client.Episodes(Account, "3", default));
        Assert.Equal("3", ep.SeriesId);
        Assert.Equal(1, ep.Season);
        Assert.Equal(2, ep.Number);
        Assert.Equal(TimeSpan.FromSeconds(90).Ticks, ep.RunTimeTicks);
    }

    [Fact]
    public async Task MixedEpisodeListsKeepNestedSeasonsAndDiscardDuplicateOrInvalidIds()
    {
        using var client = new XtreamClient(new Provider(_ => """
            {"episodes":[{"id":"3","season":2},[{"id":"1","container_extension":"MKV"},{"id":"3"}],null,{"id":"x"}]}
            """));
        var episodes = await client.Episodes(Account, "3", default);
        Assert.Equal(new[] { "1", "3" }, episodes.Select(i => i.Id));
        Assert.Equal("mkv", episodes[0].Extension);
        Assert.Equal(2, episodes[1].Season);
    }

    private sealed class SavedChannel(Guid viewer) : IXtreamChannel
    {
        public Task<Dictionary<string, VodItem>> Index(XtreamSettings cfg, CancellationToken ct,
            Guid? savedFor = null, bool resume = false)
        {
            Assert.Equal(viewer, savedFor);
            var items = new[]
            {
                new VodItem("series", "1", "Series", ItemId: "55"),
                new VodItem("episode", "1", "Episode", ItemId: "77"),
                new VodItem("movie", "1", "Movie", ItemId: "44")
            };
            return Task.FromResult(items.ToDictionary(i => XtreamCatalogue.Key(cfg.Prefix, i)));
        }

        public Task<string> Resolve(XtreamSettings cfg, VodItem item, VodItem? series, CancellationToken ct) =>
            throw new InvalidOperationException("Browsing must never create items.");
    }

    [Fact]
    public async Task SavedSeriesIncludeFavouriteParentsButResumeOnlyPlayableEpisodes()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var store = new XtreamStore(directory.FullName);
            store.Save(Account);
            var viewer = Guid.NewGuid();
            var provider = new Provider(_ => throw new InvalidOperationException("Saved items are local."));
            using var client = new XtreamClient(provider);
            var catalogue = new XtreamCatalogue(store, client, new SavedChannel(viewer));
            Task<VodPage?> Saved(string kind, bool resume, Guid? user) =>
                catalogue.Items(Account.Prefix, kind, null, null, null, true, 0, 60, resume, user, default);

            Assert.Null(await Saved("series", false, null));
            var favourites = await Saved("series", false, viewer);
            Assert.Equal(new[] { "55", "77" }, favourites!.Items.Select(i => i.ItemId));
            Assert.Equal("77", Assert.Single((await Saved("series", true, viewer))!.Items).ItemId);
            Assert.Equal("44", Assert.Single((await Saved("movie", true, viewer))!.Items).ItemId);
            Assert.Equal(0, provider.Calls);
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("""{"duration":90}""")]
    [InlineData("""{"duration_secs":0,"duration":90.0}""")]
    [InlineData("""{"duration":"90"}""")]
    [InlineData("""{"duration":"00:01:30"}""")]
    [InlineData("""{"duration_secs":"90","duration":"00:00:10"}""")]
    public void DurationsUseSecondsOrClockTime(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(TimeSpan.FromSeconds(90).Ticks, doc.RootElement.Duration());
    }

    [Fact]
    public async Task StaleProviderRequestsCannotReadOrResolveReusedIds()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var store = new XtreamStore(directory.FullName);
            store.Save(Account with { Username = "another" });
            var provider = new Provider(_ => throw new InvalidOperationException("Unexpected request."));
            using var client = new XtreamClient(provider);
            var catalogue = new XtreamCatalogue(store, client, new SavedChannel(Guid.NewGuid()));
            Assert.Null(await catalogue.Groups(Account.Prefix, "movie", default));
            Assert.Null(await catalogue.Items(Account.Prefix, "movie", "7", null, null, false, 0, 60, false, null, default));
            Assert.Null(await catalogue.Resolve(new VodSelection("movie", "111", Account.Prefix, "7"), default));
            Assert.Equal(0, provider.Calls);
        }
        finally { directory.Delete(true); }
    }

    private sealed class Tuner : IXtreamLiveTv
    {
        internal bool Fail;
        internal readonly List<(bool Live, bool Epg)> Calls = [];
        public Task Configure(string playlist, string guide, bool live, bool epg, CancellationToken ct)
        {
            Calls.Add((live, epg));
            if (Fail)
            {
                Fail = false;
                throw new InvalidOperationException("Failed after changing the tuner.");
            }
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task FailedSyncRestoresBothFilesAccountAndTunerEvenOnFirstSetup()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var store = new XtreamStore(directory.FullName);
            var tuner = new Tuner { Fail = true };
            using var client = new XtreamClient(new Provider(uri =>
                uri.AbsolutePath.EndsWith("xmltv.php", StringComparison.Ordinal)
                    ? $"<tv><channel id='1'/><programme channel='1'><title>{uri.Host}</title></programme></tv>"
                    : uri.Query.Contains("get_live_categories") ? "[]"
                    : uri.Query.Contains("get_live_streams") ? """[{"stream_id":"2","name":"News"}]"""
                    : """{"user_info":{"auth":1}}"""));
            var sync = new XtreamSync(store, client, tuner);
            await Assert.ThrowsAsync<InvalidOperationException>(() => sync.Run(Account, default));
            Assert.Equal((false, false), tuner.Calls.Last());
            Assert.Empty(directory.GetFiles());

            await sync.Run(Account, default);
            var files = directory.GetFiles().ToDictionary(f => f.FullName, f => File.ReadAllText(f.FullName));
            Assert.Equal(3, files.Count);
            tuner.Fail = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                sync.Run(Account with { Url = "https://other.invalid" }, default));
            Assert.Equal(Account.Url, store.Current.Url);
            Assert.Equal((true, true), tuner.Calls.Last());
            Assert.Equal(3, directory.GetFiles().Length);
            foreach (var pair in files) Assert.Equal(pair.Value, File.ReadAllText(pair.Key));

            tuner.Fail = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => sync.Run(Account with { Enabled = false }, default));
            Assert.Equal((true, true), tuner.Calls.Last());
            Assert.True(store.Current.Enabled);
            foreach (var pair in files) Assert.Equal(pair.Value, File.ReadAllText(pair.Key));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task CorruptSettingsAndInvalidGuidesAreNotUsed()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var store = new XtreamStore(directory.FullName);
            store.Save(Account);
            Assert.Equal(Account.Username, new XtreamStore(directory.FullName).Current.Username);
            var file = Path.Combine(directory.FullName, "settings.json");
            await File.WriteAllTextAsync(file, "{");
            Assert.False(new XtreamStore(directory.FullName).Current.Enabled);
            Assert.Equal("{", await File.ReadAllTextAsync(file));
            var guide = Path.Combine(directory.FullName, "guide.xml");
            await File.WriteAllTextAsync(guide, "<tv/>");
            await Assert.ThrowsAsync<XtreamError>(() => XtreamSync.ValidateGuide(guide, default));
            await File.WriteAllTextAsync(guide, "<!DOCTYPE tv SYSTEM 'missing.dtd'><tv><channel id='1'/></tv>");
            await Assert.ThrowsAsync<XtreamError>(() => XtreamSync.ValidateGuide(guide, default));
            await File.WriteAllTextAsync(guide, "<!DOCTYPE tv SYSTEM 'missing.dtd'><tv><channel id='1'/><programme channel='1'/></tv>");
            await XtreamSync.ValidateGuide(guide, default);
        }
        finally { directory.Delete(true); }
    }
}
