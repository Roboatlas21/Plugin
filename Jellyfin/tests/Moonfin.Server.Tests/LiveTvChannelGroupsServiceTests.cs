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
    [InlineData(true)]
    [InlineData(false)]
    public async Task GuideMetadataUsesTheReturnedChannelsAndOmitsProgrammeCategories(bool returnGroupedChannel)
    {
        var other = Channel("other");
        var returned = returnGroupedChannel ? _m3u : other;
        var service = Service(_ => [_m3u, other], includeInDtos: item => item.Id == returned.Id);

        var result = await service.GetAsync(_viewer, default);

        var response = JsonSerializer.SerializeToElement(result);
        var row = Assert.Single(response.GetProperty("channels").EnumerateArray());
        Assert.Equal(returned.Id.ToString("N"), row.GetProperty("Id").GetString());
        Assert.Equal(returnGroupedChannel, result.Supported);
        Assert.False(response.TryGetProperty("programmeCategories", out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingGroupsForFilteredChannelsDoNotMakeTheViewerLineupPartial(bool returnResolvedChannel)
    {
        var missing = Channel("m3u_missing");
        using var service = Service(_ => [_m3u, missing],
            includeInDtos: item => returnResolvedChannel && item.Id == _m3u.Id);

        var result = await service.GetAsync(_viewer, default);

        Assert.False(result.Partial);
        Assert.Empty(result.UnresolvedChannelIds!);
        Assert.Equal(returnResolvedChannel, result.Supported);
        Assert.Equal(returnResolvedChannel ? 1 : 0, result.Channels.Length);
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

    [Fact]
    public async Task RefreshWhileBuildingChannelDtosDiscardsOldLineupAndGroups()
    {
        var replacement = Channel("xtream_99");
        BaseItem[] visible = [_m3u];
        var service = Service(_ => visible, onBuildDtos: () =>
        {
            visible = [replacement];
            _import.EndTimeUtc = _start.AddMinutes(10);
        });

        var result = await service.GetAsync(_viewer, default);

        var channel = JsonSerializer.SerializeToElement(Assert.Single(result.Channels));
        Assert.Equal(replacement.Id.ToString("N"), channel.GetProperty("Id").GetString());
        Assert.Empty(channel.GetProperty("groups").EnumerateArray());
        Assert.Equal(replacement.Id.ToString("N"), Assert.Single(result.UnresolvedChannelIds!));
        Assert.True(result.Partial);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASecondRefreshWhileBuildingFallbackDtosDiscardsTheIntermediateLineup(bool keepsChanging)
    {
        var intermediate = Channel("xtream_99");
        var final = Channel("xtream_100");
        BaseItem[] visible = [_m3u];
        var dtoPasses = 0;
        using var service = Service(_ => visible, onBuildDtos: () =>
        {
            dtoPasses++;
            if (dtoPasses > 2 && !keepsChanging) return;
            visible = dtoPasses == 1 ? [intermediate] : [final];
            _import.EndTimeUtc = _start.AddMinutes(5 * (dtoPasses + 1));
        });

        var result = await service.GetAsync(_viewer, default);

        Assert.True(result.Partial);
        Assert.Equal(3, dtoPasses);
        if (keepsChanging)
        {
            Assert.Empty(result.Channels);
            Assert.False(result.Supported);
            return;
        }
        var channel = JsonSerializer.SerializeToElement(Assert.Single(result.Channels));
        Assert.Equal(final.Id.ToString("N"), channel.GetProperty("Id").GetString());
        Assert.Equal(final.Id.ToString("N"), Assert.Single(result.UnresolvedChannelIds!));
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
        else
        {
            var channel = JsonSerializer.SerializeToElement(Assert.Single(result.Channels));
            Assert.Equal(replacement.Id.ToString("N"), channel.GetProperty("Id").GetString());
            Assert.Equal(replacement.Id.ToString("N"), Assert.Single(result.UnresolvedChannelIds!));
        }
    }

    [Fact]
    public async Task RewritingTheTunerCacheDoesNotReplaceGroupsFromTheCompletedImport()
    {
        var other = Channel("m3u_other");
        using var service = Service(viewer => viewer == _viewer ? [_m3u] : [other], configuredTuners:
        [
            new() { Id = "first", Type = "m3u", Url = "https://news.example/channels.m3u" },
            new() { Id = "second", Type = "m3u", Url = "https://other.example/channels.m3u" },
        ]);
        WriteHostCache("second", other, "Movies", _start.AddMinutes(1));
        var id = _m3u.Id.ToString("N");
        Assert.Equal("News", Assert.Single((await service.GetAsync(_viewer, default)).Groups[id]));
        var anotherViewer = Guid.NewGuid();
        Assert.Equal("Movies", Assert.Single((await service.GetAsync(anotherViewer, default)).Groups[other.Id.ToString("N")]));

        // Channel mapping can rewrite the cache without importing that lineup.
        WriteCache("Sports", 6);
        var afterMapping = await service.GetAsync(_viewer, default);
        Assert.False(afterMapping.Partial);
        Assert.Equal("News", Assert.Single(afterMapping.Groups[id]));

        _import.StartTimeUtc = _start.AddMinutes(7);
        _import.EndTimeUtc = _start.AddMinutes(10);
        WriteCache("Local", 8);
        var afterImport = await service.GetAsync(_viewer, default);
        Assert.False(afterImport.Partial);
        Assert.Equal("Local", Assert.Single(afterImport.Groups[id]));
    }

    [Fact]
    public async Task APartialLineupRetainsVerifiedGroupsAndRetriesUnresolvedStations()
    {
        var other = Channel("m3u_other");
        using var service = Service(_ => [_m3u, other], configuredTuners:
        [
            new() { Id = "first", Type = "m3u", Url = "https://news.example/channels.m3u" },
            new() { Id = "second", Type = "m3u", Url = "https://other.example/channels.m3u" },
        ]);
        var newsId = _m3u.Id.ToString("N");
        var otherId = other.Id.ToString("N");

        var first = await service.GetAsync(_viewer, default);
        Assert.True(first.Partial);
        Assert.Equal("News", Assert.Single(first.Groups[newsId]));
        Assert.Equal(otherId, Assert.Single(first.UnresolvedChannelIds!));

        WriteCache("Sports", 6);
        var stillPartial = await service.GetAsync(_viewer, default);
        Assert.True(stillPartial.Partial);
        Assert.Equal("News", Assert.Single(stillPartial.Groups[newsId]));
        Assert.Equal(otherId, Assert.Single(stillPartial.UnresolvedChannelIds!));

        WriteHostCache("second", other, "Movies", _start.AddMinutes(1));
        var recovered = await service.GetAsync(_viewer, default);
        Assert.False(recovered.Partial);
        Assert.Equal("News", Assert.Single(recovered.Groups[newsId]));
        Assert.Equal("Movies", Assert.Single(recovered.Groups[otherId]));

        _import.StartTimeUtc = _import.EndTimeUtc;
        _import.EndTimeUtc = _start.AddMinutes(10);
        var afterImport = await service.GetAsync(_viewer, default);
        Assert.True(afterImport.Partial);
        Assert.Equal("Sports", Assert.Single(afterImport.Groups[newsId]));
        Assert.Equal(otherId, Assert.Single(afterImport.UnresolvedChannelIds!));
    }

    [Fact]
    public async Task MissingCacheForTheSamePlaylistLeavesItsGroupsUnresolved()
    {
        var other = Channel("m3u_other");
        using var service = Service(_ => [_m3u, other], configuredTuners:
        [
            new() { Id = "first", Type = "m3u", Url = "https://shared.example/channels.m3u" },
            new() { Id = "second", Type = "m3u", Url = "https://shared.example/channels.m3u" },
            new() { Id = "third", Type = "m3u", Url = "https://other.example/channels.m3u" },
        ]);
        File.Delete(Path.Combine(_cache.FullName, "first_channels"));
        WriteHostCache("second", _m3u, "Wrong", _start.AddMinutes(1));
        WriteHostCache("third", other, "Sports", _start.AddMinutes(1));

        var result = await service.GetAsync(_viewer, default);
        Assert.True(result.Partial);
        Assert.Equal(_m3u.Id.ToString("N"), Assert.Single(result.UnresolvedChannelIds!));
        Assert.DoesNotContain(_m3u.Id.ToString("N"), result.Groups.Keys);
        Assert.Equal("Sports", Assert.Single(result.Groups[other.Id.ToString("N")]));
    }

    [Theory]
    [InlineData(" News ", false, false)]
    [InlineData("Sports", false, true)]
    [InlineData(" News ", true, false)]
    [InlineData("Kids", true, true)]
    public async Task RepeatedM3uSourcesOnlyPublishAgreedGroups(string secondGroup, bool multiple, bool partial)
    {
        using var service = Service(_ => [_m3u], configuredTuners: [
            new() { Id = "first", Type = "m3u", Url = "https://example.test/channels.m3u" },
            new() { Id = "second", Type = "m3u", Url = "https://example.test/channels.m3u" },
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
        const string playlist = "https://news.example/channels.m3u";
        const string otherPlaylist = "https://other.example/channels.m3u";
        using var service = Service(_ => [_m3u, other], configuredTuners:
        [
            new() { Id = "first", Type = "m3u", Url = playlist },
            new() { Id = "second", Type = "m3u", Url = playlist },
            new() { Id = "third", Type = "m3u", Url = missingSamePlaylist ? playlist : otherPlaylist },
            new() { Id = "fourth", Type = "m3u", Url = otherPlaylist },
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

        Assert.True(partial.Partial);
        Assert.Single(partial.Channels);
        Assert.Empty(partial.Groups);
        Assert.Equal(_m3u.Id.ToString("N"), Assert.Single(partial.UnresolvedChannelIds!));
        if (noResult)
        {
            var empty = await service.GetAsync(Guid.NewGuid(), default);
            Assert.False(empty.Supported);
            Assert.False(empty.Partial);
            Assert.Empty(empty.Channels);
        }
        historyAvailable = true;
        var restored = await service.GetAsync(_viewer, default);
        Assert.False(restored.Partial);
        Assert.Equal("News", Assert.Single(restored.Groups[_m3u.Id.ToString("N")]));
    }

    [Fact]
    public async Task ViewerCanReuseGroupsFromSeparateReadsOfTheSameImport()
    {
        var other = Channel("m3u_other");
        var secondViewer = Guid.NewGuid();
        using var service = Service(viewer => viewer == _viewer ? [_m3u] : viewer == secondViewer ? [other] : [_m3u, other],
            configuredTuners: [
                new() { Id = "first", Type = "m3u", Url = "https://news.example/channels.m3u" },
                new() { Id = "second", Type = "m3u", Url = "https://other.example/channels.m3u" },
            ]);
        WriteHostCache("second", other, "Movies", _start.AddMinutes(1));
        Assert.Single((await service.GetAsync(_viewer, default)).Groups);
        Assert.Single((await service.GetAsync(secondViewer, default)).Groups);
        WriteCache("Sports", 6);

        var result = await service.GetAsync(Guid.NewGuid(), default);

        Assert.False(result.Partial);
        Assert.Equal("News", Assert.Single(result.Groups[_m3u.Id.ToString("N")]));
        Assert.Equal("Movies", Assert.Single(result.Groups[other.Id.ToString("N")]));
    }

    [Fact]
    public async Task VerifiedGroupsSurviveNineDistinctViewersWithinTheStationBudget()
    {
        var viewers = new[] { _viewer }.Concat(Enumerable.Range(0, 8).Select(_ => Guid.NewGuid())).ToArray();
        var channels = new[] { _m3u }.Concat(Enumerable.Range(0, 8).Select(i => Channel($"m3u_local{i}"))).ToArray();
        using var service = Service(viewer => [channels[Array.IndexOf(viewers, viewer)]], configuredTuners:
        [
            new() { Id = "first", Type = "m3u", Url = "https://news.example/channels.m3u" },
            new() { Id = "second", Type = "m3u", Url = "https://other.example/channels.m3u" },
        ]);
        for (var i = 0; i < viewers.Length; i++)
        {
            if (i > 0) WriteHostCache("second", channels[i], "Local", _start.AddMinutes(1));
            var result = await service.GetAsync(viewers[i], default);
            Assert.False(result.Partial);
            Assert.Equal(channels[i].Id.ToString("N"), Assert.Single(result.Groups).Key);
        }

        WriteCache("Sports", 6);
        var firstViewer = await service.GetAsync(_viewer, default);
        Assert.False(firstViewer.Partial);
        Assert.Equal("News", Assert.Single(firstViewer.Groups[_m3u.Id.ToString("N")]));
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

        var during = await lookup;
        Assert.True(during.Partial);
        Assert.Empty(during.Groups);
        Assert.Equal(_m3u.Id.ToString("N"), Assert.Single(during.UnresolvedChannelIds!));

        _import.StartTimeUtc = DateTime.UtcNow;
        _import.EndTimeUtc = _import.StartTimeUtc.AddSeconds(2);
        WriteCache("Sports", _import.StartTimeUtc.AddSeconds(1));
        var after = await service.GetAsync(_viewer, default);
        Assert.False(after.Partial);
        Assert.Equal("Sports", Assert.Single(after.Groups[_m3u.Id.ToString("N")]));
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
        foreach (var result in await Task.WhenAll(first, second).WaitAsync(limit)) {
            Assert.True(result.Partial);
            Assert.Equal("News", Assert.Single(result.Groups[m3u]));
            Assert.Equal(native, Assert.Single(result.UnresolvedChannelIds!));
        }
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
        Assert.True(first.Partial);
        Assert.Equal(_native.Id.ToString("N"), Assert.Single(first.UnresolvedChannelIds!));
        Assert.False(warmed.Task.IsCompleted);

        _pending.SetResult(Stations("News"));
        await warmed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var recovered = await service.GetAsync(_viewer, default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(recovered.Partial);
        Assert.Equal("News", Assert.Single(recovered.Groups[_native.Id.ToString("N")]));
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
        Assert.False(afterImport.Partial);
        Assert.Equal("Sports", Assert.Single(afterImport.Groups[_native.Id.ToString("N")]));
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
        Assert.False(current.Partial);
        Assert.Equal("Sports", Assert.Single(current.Groups[_native.Id.ToString("N")]));
    }
}
