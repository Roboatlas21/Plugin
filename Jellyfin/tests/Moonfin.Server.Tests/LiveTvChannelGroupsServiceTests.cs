using System.Text.Json;
using Jellyfin.Data.Entities;
using Jellyfin.Data.Events;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Moonfin.LiveTv;
using Moonfin.Server.Services;
using Xunit;
namespace Moonfin.Server.Tests;
public class LiveTvChannelGroupsServiceTests : IDisposable
{
    private readonly DirectoryInfo _cache = Directory.CreateTempSubdirectory();
    private readonly Guid _viewer = Guid.NewGuid();
    private readonly LiveTvChannel _m3u = Channel("m3u_news"), _native = Channel("xtream_42");
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<List<ChannelInfo>> _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DateTime _start = DateTime.UtcNow.AddHours(-1);
    private readonly TaskResult _import = new() { Status = TaskCompletionStatus.Completed };
    private int _calls;
    private bool _tunerReady;
    private Action? _beginImport;

    public void Dispose() { _pending.TrySetResult([]); _cache.Delete(true); }
    private static LiveTvChannel Channel(string id) => new() { Id = Guid.NewGuid(), ExternalId = id, ServiceName = "Emby" };
    private static List<ChannelInfo> Stations(string group) => [new() { Id = "xtream_42", TunerHostId = "native", ChannelGroup = group }];
    private static TunerHostInfo Playlist(string hostId, string domain) =>
        new() { Id = hostId, Type = "m3u", Url = $"https://{domain}/channels.m3u" };
    private static TunerHostInfo[] SeparatePlaylists() => [Playlist("first", "news.example"), Playlist("second", "other.example")];

    private static void AssertComplete(ChannelGroupResult result, params (LiveTvChannel Channel, string Group)[] expected)
    {
        Assert.False(result.Partial);
        AssertGroups(result, expected);
    }

    private static void AssertPartial(ChannelGroupResult result, LiveTvChannel unresolved, params (LiveTvChannel Channel, string Group)[] expected)
    {
        Assert.True(result.Partial);
        Assert.Equal(unresolved.Id.ToString("N"), Assert.Single(result.UnresolvedChannelIds!));
        AssertGroups(result, expected);
    }

    private static void AssertGroups(ChannelGroupResult result, (LiveTvChannel Channel, string Group)[] expected)
    {
        Assert.Equal(expected.Length, result.Groups.Count);
        foreach (var (channel, group) in expected)
            Assert.Equal(group, Assert.Single(result.Groups[channel.Id.ToString("N")]));
    }

    private static JsonElement AssertUnresolvedChannelDto(ChannelGroupResult result, LiveTvChannel expected)
    {
        var id = expected.Id.ToString("N");
        var row = JsonSerializer.SerializeToElement(Assert.Single(result.Channels));
        Assert.Equal(id, row.GetProperty("Id").GetString());
        Assert.Equal(id, Assert.Single(result.UnresolvedChannelIds!));
        return row;
    }

    private void WriteCache(string group, int minute) => WriteCache(group, _start.AddMinutes(minute));
    private void WriteCache(string group, DateTime writtenAt) => WriteHostCache("first", _m3u, group, writtenAt);
    private void WriteHostCache(string hostId, LiveTvChannel channel, string group, DateTime writtenAt, params string[] additionalGroups) {
        var path = Path.Combine(_cache.FullName, hostId + "_channels");
        var rows = new[] { group }.Concat(additionalGroups).Select(name => new { Id = channel.ExternalId, ChannelGroup = name });
        File.WriteAllText(path, JsonSerializer.Serialize(rows));
        File.SetLastWriteTimeUtc(path, writtenAt);
    }

    private LiveTvChannelGroupsService Service(Func<Guid, BaseItem[]> channels, bool hasImport = true, Action? onBuildDtos = null,
        Func<BaseItem, bool>? includeInDtos = null, TunerHostInfo[]? configuredTuners = null,
        Func<bool, CancellationToken, Task<List<ChannelInfo>>>? loadXtream = null,
        Func<TaskResult?>? readHistory = null, Action? onFindXtream = null, Func<TaskState>? taskState = null)
    {
        _import.StartTimeUtc = _start;
        _import.EndTimeUtc = _start.AddMinutes(5);
        WriteCache("News", 1);
        var task = RecordingHostProxy.Create<IScheduledTask>((_, _) => "RefreshGuide");
        var worker = RecordingHostProxy.Create<IScheduledTaskWorker>((m, _) => m.Name switch {
            "get_ScheduledTask" => task, "get_State" => taskState?.Invoke() ?? TaskState.Idle,
            "get_LastExecutionResult" => readHistory == null ? _import : readHistory(),
            _ => throw new NotSupportedException(m.Name)
        });
        var tuner = RecordingHostProxy.Create<ITunerHost>((m, args) => {
            if (m.Name == "get_Type") return "xtream-library";
            Assert.Equal("GetChannels", m.Name);
            Interlocked.Increment(ref _calls);
            var response = loadXtream != null
                ? loadXtream((bool)args![0]!, (CancellationToken)args[1]!)
                : _tunerReady ? Task.FromResult(Stations("New")) : _pending.Task;
            _started.TrySetResult();
            return response;
        });
        return new(
            RecordingHostProxy.Create<ILiveTvManager>((_, args) => new QueryResult<BaseItem> { Items = channels(((LiveTvChannelQuery)args![0]!).UserId) }),
            RecordingHostProxy.Create<ITunerHostManager>((_, _) =>
            {
                onFindXtream?.Invoke();
                return new[] { tuner };
            }),
            RecordingHostProxy.Create<IServerConfigurationManager>((m, _) => m.Name switch {
                "get_ApplicationPaths" => RecordingHostProxy.Create<IServerApplicationPaths>((_, _) => _cache.FullName),
                "GetConfiguration" => new LiveTvOptions { TunerHosts = configuredTuners ?? [new() { Id = "first", Type = "m3u" }, new() { Id = "native", Type = "xtream-library" }] },
                _ => throw new NotSupportedException(m.Name)
            }),
            RecordingHostProxy.Create<IUserManager>((_, _) => new User("viewer", "auth", "reset")),
            RecordingHostProxy.Create<ITaskManager>((method, args) =>
            {
                if (method.Name == "add_TaskExecuting")
                    _beginImport = () => ((EventHandler<GenericEventArgs<IScheduledTaskWorker>>)args![0]!)(null, new(worker));
                else if (method.Name == "get_ScheduledTasks")
                    return hasImport ? new[] { worker } : Array.Empty<IScheduledTaskWorker>();
                return null;
            }, dispatchEvents: true),
            new NoOpLogger<LiveTvChannelGroupsService>(), RecordingHostProxy.Create<IHostApplicationLifetime>((_, _) => CancellationToken.None),
            RecordingHostProxy.Create<IDtoService>((_, args) =>
            {
                onBuildDtos?.Invoke();
                return ((IReadOnlyList<BaseItem>)args![0]!)
                    .Where(item => includeInDtos?.Invoke(item) ?? true)
                    .Select(item => new BaseItemDto { Id = item.Id, Name = item.ExternalId }).ToArray();
            }));
    }

    [Theory]
    [InlineData(false, "grouped")]
    [InlineData(false, "ungrouped")]
    [InlineData(true, "grouped")]
    [InlineData(true, null)]
    public async Task GuideMetadataUsesOnlyTheReturnedChannels(bool missingGroup, string? visible)
    {
        var other = Channel(missingGroup ? "m3u_missing" : "other");
        var returned = visible switch { "grouped" => _m3u, "ungrouped" => other, _ => null };
        using var service = Service(_ => [_m3u, other], includeInDtos: item => item.Id == returned?.Id);

        var result = await service.GetAsync(_viewer, default);
        var response = JsonSerializer.SerializeToElement(result);

        if (missingGroup)
        {
            Assert.False(result.Partial);
            Assert.Empty(result.UnresolvedChannelIds!);
        }
        Assert.Equal(visible == "grouped", result.Supported);
        Assert.False(response.TryGetProperty("programmeCategories", out _));
        var rows = response.GetProperty("channels").EnumerateArray().Select(row => row.GetProperty("Id").GetString());
        Assert.Equal(returned is null ? [] : [returned.Id.ToString("N")], rows);
    }

    [Fact]
    public async Task LargeM3uLineupReturnsAllGroups()
    {
        const int channelCount = 100_000;
        const int groupCount = 300;
        var channels = Enumerable.Range(0, channelCount).Select(i => Channel($"m3u_{i}")).ToArray();
        var service = Service(_ => channels);
        var cachePath = Path.Combine(_cache.FullName, "first_channels");
        await using (var cache = File.Create(cachePath))
        {
            await JsonSerializer.SerializeAsync(cache, channels.Select((channel, index) => new
            {
                Id = channel.ExternalId,
                ChannelGroup = $"Group {index % groupCount}"
            }));
        }
        File.SetLastWriteTimeUtc(cachePath, _start.AddMinutes(1));

        var result = await service.GetAsync(_viewer, default);

        Assert.False(result.Partial);
        Assert.Equal(channelCount, result.Channels.Length);
        Assert.Equal(channelCount, result.Groups.Count);
        Assert.Equal(groupCount, result.Groups.Values.SelectMany(groups => groups).Distinct().Count());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(TaskCompletionStatus.Completed, null)]
    [InlineData(TaskCompletionStatus.Completed, true)]
    [InlineData(TaskCompletionStatus.Completed, false)]
    [InlineData(TaskCompletionStatus.Failed, true)]
    [InlineData(TaskCompletionStatus.Failed, false)]
    [InlineData(TaskCompletionStatus.Cancelled, true)]
    [InlineData(TaskCompletionStatus.Cancelled, false)]
    [InlineData(TaskCompletionStatus.Aborted, true)]
    [InlineData(TaskCompletionStatus.Aborted, false)]
    public async Task ConcurrentViewersSeeOnlyTheirOwnGuideImport(TaskCompletionStatus? next, bool? cacheUpdated)
    {
        var service = Service(_ => cacheUpdated.HasValue ? [_m3u, _native] : [_native]);
        var first = service.GetAsync(_viewer, default);
        await _started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, _calls);
        if (next.HasValue) {
            if (cacheUpdated.HasValue) _import.StartTimeUtc = _import.EndTimeUtc;
            _import.EndTimeUtc = _start.AddMinutes(10);
            _import.Status = next.Value;
            if (cacheUpdated == true) WriteCache("Sports", 6);
        }
        _tunerReady = true;
        var second = service.GetAsync(cacheUpdated.HasValue ? _viewer : Guid.NewGuid(), default);
        _pending.SetResult(Stations("Old"));
        var before = await first;
        var after = await second;
        var native = _native.Id.ToString("N");
        var m3u = _m3u.Id.ToString("N");
        Assert.Equal(next.HasValue ? 2 : 1, _calls);
        Assert.Equal(next.HasValue ? "New" : "Old", Assert.Single(after.Groups[native]));
        if (next.HasValue) {
            var ids = cacheUpdated.HasValue ? new[] { m3u, native } : [native];
            Assert.True(before.Partial);
            Assert.Empty(before.Groups);
            Assert.Equal(ids.Length, before.Channels.Length);
            Assert.Equal(ids.Order(), before.UnresolvedChannelIds!.Order());
        }
        if (cacheUpdated is bool updated) {
            var verified = updated && next == TaskCompletionStatus.Completed;
            Assert.Equal(!verified, after.Partial);
            if (!verified) {
                Assert.Equal(m3u, Assert.Single(after.UnresolvedChannelIds!));
                Assert.DoesNotContain(m3u, after.Groups.Keys);
                _import.Status = TaskCompletionStatus.Completed;
                WriteCache("Sports", 7);
                after = await service.GetAsync(_viewer, default);
            }
            Assert.False(after.Partial);
            Assert.Equal("Sports", Assert.Single(after.Groups[m3u]));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ChannelResponseTracksGuideRefreshDuringLookup(bool refresh, bool removeAll)
    {
        BaseItem[] visible = [_native];
        var queriedUsers = new List<Guid>();
        var service = Service(userId =>
        {
            queriedUsers.Add(userId);
            return visible;
        });

        var lookup = service.GetAsync(_viewer, default);
        await _started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (refresh)
        {
            visible = removeAll ? [] : [_m3u, Channel("other_channel")];
            _import.EndTimeUtc = _start.AddMinutes(10);
        }
        _pending.SetResult(Stations("Old group"));
        var result = await lookup;

        Assert.Equal(refresh ? 2 : 1, queriedUsers.Count);
        Assert.All(queriedUsers, userId => Assert.Equal(_viewer, userId));
        var channels = JsonSerializer.SerializeToElement(result.Channels).EnumerateArray();
        Assert.Equal(visible.Select(c => c.Id.ToString("N")), channels.Select(c => c.GetProperty("Id").GetString()));
        Assert.Equal(refresh, result.Partial);
        if (refresh)
        {
            Assert.Empty(result.Groups);
            Assert.Equal(removeAll ? Array.Empty<string>() : [_m3u.Id.ToString("N")], result.UnresolvedChannelIds);
        }
        else
        {
            Assert.Equal("Old group", Assert.Single(result.Groups[_native.Id.ToString("N")]));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task RefreshWhileBuildingDtosDiscardsSupersededLineups(int refreshes)
    {
        var intermediate = Channel("xtream_99");
        var final = Channel("xtream_100");
        BaseItem[] visible = [_m3u];
        var dtoPasses = 0;
        using var service = Service(_ => visible, onBuildDtos: () =>
        {
            if (++dtoPasses > refreshes) return;
            visible = dtoPasses == 1 ? [intermediate] : [final];
            _import.EndTimeUtc = _start.AddMinutes(5 * (dtoPasses + 1));
        });

        var result = await service.GetAsync(_viewer, default);

        Assert.True(result.Partial);
        Assert.Equal(Math.Min(refreshes + 1, 3), dtoPasses);
        if (refreshes == 3)
        {
            Assert.Empty(result.Channels);
            Assert.False(result.Supported);
            return;
        }
        var channel = AssertUnresolvedChannelDto(result, refreshes == 1 ? intermediate : final);
        Assert.Empty(channel.GetProperty("groups").EnumerateArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunningImportCanChangeTheLineupWithoutChangingTaskState(bool keepsChanging)
    {
        var replacement = Channel("m3u_replacement");
        BaseItem[] visible = [_m3u];
        var dtoPasses = 0;
        using var service = Service(_ => visible, taskState: () => TaskState.Running, onBuildDtos: () =>
        {
            if (++dtoPasses == 1) visible = [replacement];
            else if (keepsChanging) visible = [Channel("m3u_replaced_again")];
        });

        var result = await service.GetAsync(_viewer, default);

        Assert.True(result.Partial);
        Assert.False(result.Supported);
        Assert.Equal(2, dtoPasses);
        if (keepsChanging) Assert.Empty(result.Channels);
        else AssertUnresolvedChannelDto(result, replacement);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RewritingTheTunerCachePreservesVerifiedGroups(bool includeBothPlaylists)
    {
        var other = Channel("m3u_other");
        var anotherViewer = Guid.NewGuid();
        using var service = Service(viewer => viewer == _viewer ? [_m3u] : viewer == anotherViewer ? [other] : [_m3u, other],
            configuredTuners: SeparatePlaylists());
        WriteHostCache("second", other, "Movies", _start.AddMinutes(1));
        AssertGroups(await service.GetAsync(_viewer, default), [(_m3u, "News")]);
        AssertGroups(await service.GetAsync(anotherViewer, default), [(other, "Movies")]);

        // Channel mapping can rewrite the cache without importing that lineup.
        WriteCache("Sports", 6);
        if (includeBothPlaylists)
        {
            AssertComplete(await service.GetAsync(Guid.NewGuid(), default), (_m3u, "News"), (other, "Movies"));
            return;
        }

        AssertComplete(await service.GetAsync(_viewer, default), (_m3u, "News"));

        _import.StartTimeUtc = _start.AddMinutes(7);
        _import.EndTimeUtc = _start.AddMinutes(10);
        WriteCache("Local", 8);
        AssertComplete(await service.GetAsync(_viewer, default), (_m3u, "Local"));
    }

    [Fact]
    public async Task APartialLineupRetainsVerifiedGroupsAndRetriesUnresolvedStations()
    {
        var other = Channel("m3u_other");
        using var service = Service(_ => [_m3u, other], configuredTuners: SeparatePlaylists());
        AssertPartial(await service.GetAsync(_viewer, default), other, (_m3u, "News"));

        WriteCache("Sports", 6);
        AssertPartial(await service.GetAsync(_viewer, default), other, (_m3u, "News"));

        WriteHostCache("second", other, "Movies", _start.AddMinutes(1));
        AssertComplete(await service.GetAsync(_viewer, default), (_m3u, "News"), (other, "Movies"));

        _import.StartTimeUtc = _import.EndTimeUtc;
        _import.EndTimeUtc = _start.AddMinutes(10);
        AssertPartial(await service.GetAsync(_viewer, default), other, (_m3u, "Sports"));
    }

    [Fact]
    public async Task MissingCacheForTheSamePlaylistLeavesItsGroupsUnresolved()
    {
        var other = Channel("m3u_other");
        using var service = Service(_ => [_m3u, other], configuredTuners:
        [
            Playlist("first", "shared.example"), Playlist("second", "shared.example"), Playlist("third", "other.example"),
        ]);
        File.Delete(Path.Combine(_cache.FullName, "first_channels"));
        WriteHostCache("second", _m3u, "Wrong", _start.AddMinutes(1));
        WriteHostCache("third", other, "Sports", _start.AddMinutes(1));

        AssertPartial(await service.GetAsync(_viewer, default), _m3u, (other, "Sports"));
    }

    [Theory]
    [InlineData(" News ", false, false)]
    [InlineData("Sports", false, true)]
    [InlineData(" News ", true, false)]
    [InlineData("Kids", true, true)]
    public async Task RepeatedM3uSourcesOnlyPublishAgreedGroups(string secondGroup, bool multiple, bool partial)
    {
        using var service = Service(_ => [_m3u], configuredTuners: [
            Playlist("first", "example.test"), Playlist("second", "example.test"),
        ]);
        var extra = multiple ? new[] { "Weather" } : [];
        WriteHostCache("first", _m3u, "News", _start.AddMinutes(1), extra);
        WriteHostCache("second", _m3u, secondGroup, _start.AddMinutes(1), extra);

        var result = await service.GetAsync(_viewer, default);

        Assert.Equal(partial, result.Partial);
        if (partial) Assert.Empty(result.Groups);
        else Assert.Equal(new[] { "News" }.Concat(extra), result.Groups[_m3u.Id.ToString("N")]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConflictCanRecoverWhenItsOwnPlaylistIsComplete(bool missingSamePlaylist)
    {
        var other = Channel("m3u_other");
        const string playlist = "news.example";
        const string otherPlaylist = "other.example";
        using var service = Service(_ => [_m3u, other], configuredTuners:
        [
            Playlist("first", playlist), Playlist("second", playlist),
            Playlist("third", missingSamePlaylist ? playlist : otherPlaylist), Playlist("fourth", otherPlaylist),
        ]);
        WriteHostCache("second", _m3u, "Sports", _start.AddMinutes(1));
        WriteHostCache("third", missingSamePlaylist ? _m3u : other, "Movies", _start.AddMinutes(1));
        WriteHostCache("fourth", other, "Movies", _start.AddMinutes(1));

        var id = _m3u.Id.ToString("N");
        var conflicted = await service.GetAsync(_viewer, default);
        Assert.True(conflicted.Partial);
        Assert.DoesNotContain(id, conflicted.Groups.Keys);

        _import.StartTimeUtc = _import.EndTimeUtc;
        _import.EndTimeUtc = _start.AddMinutes(10);
        WriteHostCache("first", _m3u, "News", _start.AddMinutes(6));
        WriteHostCache("second", _m3u, "News", _start.AddMinutes(6));
        WriteHostCache("fourth", other, "Movies", _start.AddMinutes(6));

        var recovered = await service.GetAsync(_viewer, default);
        Assert.True(recovered.Partial);
        if (missingSamePlaylist) Assert.DoesNotContain(id, recovered.Groups.Keys);
        else Assert.Equal("News", Assert.Single(recovered.Groups[id]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrUnreadableGuideHistoryLeavesTheViewersChannelsAvailableAsPartial(bool noResult)
    {
        var historyAvailable = false;
        using var service = Service(viewer => viewer == _viewer ? [_m3u] : [], readHistory: () => historyAvailable
            ? _import : noResult ? null : throw new IOException("Could not read task history."));

        var partial = await service.GetAsync(_viewer, default);
        AssertPartial(partial, _m3u);
        Assert.Single(partial.Channels);
        if (noResult)
        {
            var empty = await service.GetAsync(Guid.NewGuid(), default);
            Assert.False(empty.Supported);
            Assert.False(empty.Partial);
            Assert.Empty(empty.Channels);
        }
        historyAvailable = true;
        AssertComplete(await service.GetAsync(_viewer, default), (_m3u, "News"));
    }

    [Fact]
    public async Task VerifiedGroupsSurviveNineDistinctViewersWithinTheStationBudget()
    {
        var viewers = new[] { _viewer }.Concat(Enumerable.Range(0, 8).Select(_ => Guid.NewGuid())).ToArray();
        var channels = new[] { _m3u }.Concat(Enumerable.Range(0, 8).Select(i => Channel($"m3u_local{i}"))).ToArray();
        using var service = Service(viewer => [channels[Array.IndexOf(viewers, viewer)]], configuredTuners: SeparatePlaylists());
        for (var i = 0; i < viewers.Length; i++)
        {
            if (i > 0) WriteHostCache("second", channels[i], "Local", _start.AddMinutes(1));
            var result = await service.GetAsync(viewers[i], default);
            Assert.False(result.Partial);
            Assert.Equal(channels[i].Id.ToString("N"), Assert.Single(result.Groups).Key);
        }

        WriteCache("Sports", 6);
        var firstViewer = await service.GetAsync(_viewer, default);
        AssertComplete(firstViewer, (_m3u, "News"));
        Assert.Single(firstViewer.Channels);
    }

    [Fact]
    public async Task IdleWorkerRequiresANewResultEvenWithoutACompletionEvent()
    {
        BaseItem[] visible = [_native];
        using var service = Service(_ => visible);
        var lookup = service.GetAsync(_viewer, default);
        await _started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _beginImport!();
        visible = [_m3u];
        WriteCache("Sports", 6);
        _pending.SetResult(Stations("Old"));

        AssertPartial(await lookup, _m3u);

        _import.StartTimeUtc = DateTime.UtcNow;
        _import.EndTimeUtc = _import.StartTimeUtc.AddSeconds(2);
        WriteCache("Sports", _import.StartTimeUtc.AddSeconds(1));
        AssertComplete(await service.GetAsync(_viewer, default), (_m3u, "Sports"));
    }

    [Fact]
    public async Task StalledTunerDoesNotStackRequestsAndCanBeRetriedAfterItFinishes()
    {
        var service = Service(id => id == _viewer ? [_m3u, _native] : [_m3u], hasImport: false);
        var limit = TimeSpan.FromSeconds(10);
        var first = service.GetAsync(_viewer, default);
        await _started.Task.WaitAsync(limit);
        var second = service.GetAsync(_viewer, default);
        var m3u = _m3u.Id.ToString("N");
        var native = _native.Id.ToString("N");
        Assert.Equal("News", Assert.Single((await service.GetAsync(Guid.NewGuid(), default).WaitAsync(limit)).Groups[m3u]));
        foreach (var result in await Task.WhenAll(first, second).WaitAsync(limit))
            AssertPartial(result, _native, (_m3u, "News"));
        Assert.Equal(1, _calls);
        _tunerReady = true;
        _pending.SetResult(Stations("Old"));
        var recovered = await service.GetAsync(_viewer, default).WaitAsync(limit);
        Assert.Equal(2, _calls);
        Assert.False(recovered.Partial);
        Assert.Equal("New", Assert.Single(recovered.Groups[native]));
    }

    [Fact]
    public async Task SlowColdReadCanWarmTheTunerAfterTheViewerDeadline()
    {
        var warmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        List<ChannelInfo>? cached = null;
        using var service = Service(_ => [_native], loadXtream: async (_, token) =>
        {
            if (cached != null) return cached;
            cached = await _pending.Task.WaitAsync(token);
            warmed.SetResult();
            return cached;
        });

        var first = await service.GetAsync(_viewer, default).WaitAsync(TimeSpan.FromSeconds(10));
        AssertPartial(first, _native);
        Assert.False(warmed.Task.IsCompleted);

        _pending.SetResult(Stations("News"));
        await warmed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        AssertComplete(await service.GetAsync(_viewer, default).WaitAsync(TimeSpan.FromSeconds(10)), (_native, "News"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProviderCacheWarmedByAnEarlierImportIsRefreshed(bool throwsAfterPublishingCache)
    {
        List<ChannelInfo>? cache = null;
        var inheritedCache = true;
        using var service = Service(_ => [_native], loadXtream: async (enableCache, token) =>
        {
            if (_calls == 1)
            {
                cache = await _pending.Task.WaitAsync(token);
                if (throwsAfterPublishingCache) throw new InvalidOperationException("Adapter failed after publishing the cache");
                return cache;
            }
            inheritedCache = enableCache;
            return enableCache && cache != null ? cache : Stations("Sports");
        });

        var first = await service.GetAsync(_viewer, default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(first.Partial);
        _import.EndTimeUtc = _start.AddMinutes(10);
        _pending.SetResult(Stations("News"));

        var afterImport = await service.GetAsync(_viewer, default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(inheritedCache);
        AssertComplete(afterImport, (_native, "Sports"));
    }

    [Fact]
    public async Task AnImportStartingBeforeTheProviderReadDoesNotWarmAnOldCache()
    {
        var findCount = 0;
        List<ChannelInfo>? cached = null;
        using var service = Service(_ => [_native], loadXtream: (enableCache, _) =>
        {
            if (findCount == 1) return Task.FromResult(cached = Stations("News"));
            return Task.FromResult(enableCache && cached != null ? cached : Stations("Sports"));
        }, onFindXtream: () =>
        {
            if (++findCount == 1) _beginImport!();
        });

        Assert.True((await service.GetAsync(_viewer, default)).Partial);
        Assert.Equal(0, _calls);
        _import.StartTimeUtc = DateTime.UtcNow;
        _import.EndTimeUtc = _import.StartTimeUtc.AddSeconds(1);
        var current = await service.GetAsync(_viewer, default);

        Assert.Equal(1, _calls);
        AssertComplete(current, (_native, "Sports"));
    }
}
