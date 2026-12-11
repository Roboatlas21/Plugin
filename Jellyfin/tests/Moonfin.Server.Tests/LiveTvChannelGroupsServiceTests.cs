using System.Security.Claims;
using System.Text.Json;
using Jellyfin.Data.Entities;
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
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moonfin.LiveTv;
using Moonfin.Server.Api;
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
    private TaskState _importState = TaskState.Idle;
    private int _calls;
    private bool _tunerReady;
    private ITaskManager? _tasks;
    private IScheduledTaskWorker? _refreshTask;
    private LiveTvChannelGroupStore? _store;
    private event EventHandler<TaskCompletionEventArgs>? _taskCompleted;

    public void Dispose() { _pending.TrySetResult([]); _cache.Delete(true); }
    private static LiveTvChannel Channel(string id) => new() { Id = Guid.NewGuid(), Name = id, ExternalId = id, ServiceName = "Emby" };
    private static List<ChannelInfo> Stations(string group) => [new() { Id = "xtream_42", TunerHostId = "native", ChannelGroup = group }];
    private static TunerHostInfo Playlist(string hostId, string domain) =>
        new() { Id = hostId, Type = "m3u", Url = $"https://{domain}/channels.m3u" };
    private static TunerHostInfo[] SeparatePlaylists() => [Playlist("first", "news.example"), Playlist("second", "other.example")];

    private static void AssertComplete(ChannelGroupResult? result, params (LiveTvChannel Channel, string Group)[] expected)
    {
        Assert.NotNull(result);
        Assert.False(result.Partial);
        AssertGroups(result, expected);
    }

    private static void AssertPartial(ChannelGroupResult? result, LiveTvChannel unresolved, params (LiveTvChannel Channel, string Group)[] expected)
    {
        Assert.NotNull(result);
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

    private void WriteCache(string group, int minute) => WriteCache(group, _start.AddMinutes(minute));
    private void WriteCache(string group, DateTime writtenAt) => WriteHostCache("first", _m3u, group, writtenAt);
    private void WriteHostCache(string hostId, LiveTvChannel channel, string group, DateTime writtenAt)
    {
        var path = Path.Combine(_cache.FullName, hostId + "_channels");
        var rows = new[] { new { Id = channel.ExternalId, ChannelGroup = group } };
        File.WriteAllText(path, JsonSerializer.Serialize(rows));
        File.SetLastWriteTimeUtc(path, writtenAt);
    }

    private LiveTvChannelGroupsService Service(Func<Guid, BaseItem[]> channels, bool hasImport = true, Action? onBuildDtos = null,
        Func<BaseItem, bool>? includeInDtos = null, TunerHostInfo[]? configuredTuners = null, Action? onReadM3u = null,
        ILogger<LiveTvChannelGroupsService>? logger = null)
    {
        _import.StartTimeUtc = _start;
        _import.EndTimeUtc = _start.AddMinutes(5);
        WriteCache("News", 1);
        LiveTvOptions ReadConfiguration()
        {
            onReadM3u?.Invoke();
            return new() { TunerHosts = configuredTuners ?? [new() { Id = "first", Type = "m3u" }, new() { Id = "native", Type = "xtream-library" }] };
        }
        var task = RecordingHostProxy.Create<IScheduledTask>((_, _) => "RefreshGuide");
        var worker = RecordingHostProxy.Create<IScheduledTaskWorker>((m, _) => m.Name switch {
            "get_ScheduledTask" => task, "get_State" => _importState,
            "get_LastExecutionResult" => _import,
            _ => throw new NotSupportedException(m.Name)
        });
        _refreshTask = worker;
        _tasks = RecordingHostProxy.Create<ITaskManager>((method, args) =>
        {
            if (method.Name == "get_ScheduledTasks") return hasImport ? new[] { worker } : Array.Empty<IScheduledTaskWorker>();
            if (method.Name == "add_TaskCompleted") _taskCompleted += (EventHandler<TaskCompletionEventArgs>)args![0]!;
            if (method.Name == "remove_TaskCompleted") _taskCompleted -= (EventHandler<TaskCompletionEventArgs>)args![0]!;
            return null;
        }, dispatchEvents: true);
        _store = new LiveTvChannelGroupStore(Path.Combine(_cache.FullName, "guide-channel-groups.json"),
            new NoOpLogger<LiveTvChannelGroupStore>());
        var tuner = RecordingHostProxy.Create<ITunerHost>((m, _) => {
            if (m.Name == "get_Type") return "xtream-library";
            Assert.Equal("GetChannels", m.Name);
            Interlocked.Increment(ref _calls);
            var response = _tunerReady ? Task.FromResult(Stations("New")) : _pending.Task;
            _started.TrySetResult();
            return response;
        });
        return new(
            RecordingHostProxy.Create<ILiveTvManager>((_, args) => new QueryResult<BaseItem> { Items = channels(((LiveTvChannelQuery)args![0]!).UserId) }),
            RecordingHostProxy.Create<ITunerHostManager>((_, _) => new[] { tuner }),
            RecordingHostProxy.Create<IServerConfigurationManager>((m, _) => m.Name switch {
                "get_ApplicationPaths" => RecordingHostProxy.Create<IServerApplicationPaths>((_, _) => _cache.FullName),
                "GetConfiguration" => ReadConfiguration(),
                _ => throw new NotSupportedException(m.Name)
            }),
            RecordingHostProxy.Create<IUserManager>((_, _) => new User("viewer", "auth", "reset")),
            _tasks,
            logger ?? new NoOpLogger<LiveTvChannelGroupsService>(),
            RecordingHostProxy.Create<IHostApplicationLifetime>((_, _) => CancellationToken.None),
            RecordingHostProxy.Create<IDtoService>((_, args) =>
            {
                onBuildDtos?.Invoke();
                return ((IReadOnlyList<BaseItem>)args![0]!)
                    .Where(item => includeInDtos?.Invoke(item) ?? true)
                    .Select(item => new BaseItemDto { Id = item.Id, Name = item.ExternalId }).ToArray();
            }), _store);
    }

    private LiveTvChannelGroupsController Controller(LiveTvChannelGroupsService service)
    {
        var viewer = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", _viewer.ToString())], "test"));
        return new LiveTvChannelGroupsController(service)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = viewer } },
        };
    }

    [Fact]
    public async Task GuideMetadataUsesOnlyTheReturnedChannels()
    {
        var hidden = Channel("m3u_missing");
        using var service = Service(_ => [_m3u, hidden], includeInDtos: item => item.Id == _m3u.Id);

        var result = await service.GetAsync(_viewer, default);
        Assert.NotNull(result);
        var response = JsonSerializer.SerializeToElement(result);

        Assert.False(result.Partial);
        Assert.True(result.Supported);
        Assert.False(response.TryGetProperty("programmeCategories", out _));
        var row = Assert.Single(response.GetProperty("channels").EnumerateArray());
        Assert.Equal(_m3u.Id.ToString("N"), row.GetProperty("Id").GetString());
        Assert.Equal("News", Assert.Single(result.Groups[_m3u.Id.ToString("N")]));
    }

    [Fact]
    public async Task LargeM3uLineupReturnsAllGroups()
    {
        const int channelCount = 100_000;
        const int groupCount = 300;
        var channels = Enumerable.Range(0, channelCount).Select(i => Channel($"m3u_{i}")).ToArray();
        using var service = Service(_ => channels);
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

        Assert.NotNull(result);
        Assert.False(result.Partial);
        Assert.Equal(channelCount, result.Channels.Length);
        Assert.Equal(channelCount, result.Groups.Count);
        Assert.Equal(groupCount, result.Groups.Values.SelectMany(groups => groups).Distinct().Count());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshDuringRequestReturns503AfterOneLineupLookup(bool refreshDuringLineupLookup)
    {
        var replacement = Channel("m3u_replacement");
        BaseItem[] visible = [_m3u];
        var lineupLookups = 0;
        var dtoBuilds = 0;
        void Refresh()
        {
            visible = [replacement];
            _import.EndTimeUtc = _start.AddMinutes(6);
        }
        using var service = Service(_ =>
        {
            lineupLookups++;
            var channels = visible;
            if (refreshDuringLineupLookup) Refresh();
            return channels;
        }, onBuildDtos: () =>
        {
            dtoBuilds++;
            if (!refreshDuringLineupLookup) Refresh();
        });

        var response = Assert.IsType<StatusCodeResult>(await Controller(service).Get(default));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, lineupLookups);
        Assert.Equal(refreshDuringLineupLookup ? 0 : 1, dtoBuilds);
    }

    [Fact]
    public async Task ActiveRefreshReturns503WithoutLookingUpLineup()
    {
        _importState = TaskState.Running;
        using var service = Service(_ => throw new InvalidOperationException("The lineup is still being refreshed"));

        var response = Assert.IsType<StatusCodeResult>(await Controller(service).Get(default));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task CompletedSnapshotServesTheGuideWithoutAnotherTunerRead()
    {
        _tunerReady = true;
        var viewerLookups = 0;
        using var service = Service(userId =>
        {
            if (userId == _viewer) viewerLookups++;
            return [_m3u, _native];
        });
        await service.SaveRefreshSnapshotAsync(default);

        var response = Assert.IsType<OkObjectResult>(await Controller(service).Get(default));
        AssertComplete(Assert.IsType<ChannelGroupResult>(response.Value), (_m3u, "News"), (_native, "New"));
        Assert.Equal(1, _calls);
        Assert.Equal(1, viewerLookups);
    }

    [Fact]
    public async Task IncompleteSnapshotCanRecoverGroupsFromATunerAfterTheRefresh()
    {
        _pending.SetResult([]);
        using var service = Service(_ => [_m3u, _native]);
        await service.SaveRefreshSnapshotAsync(default);

        _tunerReady = true;
        var response = Assert.IsType<OkObjectResult>(await Controller(service).Get(default));
        AssertComplete(Assert.IsType<ChannelGroupResult>(response.Value), (_m3u, "News"), (_native, "New"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SavedGroupsAreAvailableToNewViewersDuringRefreshAfterRestart(bool refreshAlreadyRunning)
    {
        var hidden = Channel("m3u_hidden");
        var replaced = Channel("m3u_replaced");
        _tunerReady = true;
        using (var firstServer = Service(userId => userId == Guid.Empty ? [_m3u, _native, hidden, replaced] : []))
        {
            await File.WriteAllTextAsync(Path.Combine(_cache.FullName, "first_channels"), JsonSerializer.Serialize(
                new[] { _m3u, hidden, replaced }.Select(channel => new { Id = channel.ExternalId, ChannelGroup = "News" })));
            File.SetLastWriteTimeUtc(Path.Combine(_cache.FullName, "first_channels"), _start.AddMinutes(1));
            await firstServer.SaveRefreshSnapshotAsync(default);
        }

        if (refreshAlreadyRunning) _importState = TaskState.Running;
        replaced.Name = "A different station";
        var lineupLookups = 0;
        using var restarted = Service(userId =>
        {
            Assert.Equal(_viewer, userId);
            lineupLookups++;
            _importState = TaskState.Running;
            return [_m3u, _native, hidden, replaced];
        }, includeInDtos: channel => channel.Id != hidden.Id,
            onReadM3u: () => throw new InvalidOperationException("The current refresh is still writing the tuner cache"));

        var response = Assert.IsType<OkObjectResult>(await Controller(restarted).Get(default));
        var result = Assert.IsType<ChannelGroupResult>(response.Value);

        Assert.Equal(1, lineupLookups);
        Assert.True(result.Partial);
        Assert.Empty(result.UnresolvedChannelIds!);
        Assert.Equal(3, result.Channels.Length);
        Assert.Equal(1, _calls);
        AssertGroups(result, [(_m3u, "News"), (_native, "New")]);
    }

    [Fact]
    public async Task WorkerSavesCompletedRefreshesAndKeepsGroupsAfterFailure()
    {
        using var service = Service(_ => [_m3u]);
        using var started = new CancellationTokenSource();
        var lifetime = RecordingHostProxy.Create<IHostApplicationLifetime>((method, _) => method.Name == "get_ApplicationStarted"
            ? started.Token : CancellationToken.None);
        using var worker = new LiveTvChannelGroupsSnapshotWorker(service, _tasks!, lifetime,
            new NoOpLogger<LiveTvChannelGroupsSnapshotWorker>());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        async Task WaitForSnapshotAsync()
        {
            while (_store!.Current?.CompletedAt != _import.EndTimeUtc.Ticks)
                await Task.Delay(20, deadline.Token);
        }

        await worker.StartAsync(default);
        try
        {
            started.Cancel();
            await WaitForSnapshotAsync();

            _import.StartTimeUtc = _start.AddMinutes(5);
            _import.EndTimeUtc = _start.AddMinutes(10);
            _import.Status = TaskCompletionStatus.Failed;
            WriteCache("Sports", 6);
            _taskCompleted?.Invoke(_refreshTask, new TaskCompletionEventArgs(_refreshTask!, _import));
            var failed = await service.GetAsync(_viewer, default);
            Assert.NotNull(failed);
            AssertGroups(failed, [(_m3u, "News")]);

            _import.Status = TaskCompletionStatus.Completed;
            _taskCompleted?.Invoke(_refreshTask, new TaskCompletionEventArgs(_refreshTask!, _import));
            await WaitForSnapshotAsync();

            _importState = TaskState.Running;
            var active = await service.GetAsync(_viewer, default);
            Assert.NotNull(active);
            AssertGroups(active, [(_m3u, "Sports")]);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [Fact]
    public async Task StableEmptyLineupReturnsOk()
    {
        using var service = Service(_ => []);

        var response = Assert.IsType<OkObjectResult>(await Controller(service).Get(default));
        var result = Assert.IsType<ChannelGroupResult>(response.Value);
        Assert.Empty(result.Channels);
        Assert.False(result.Partial);
    }

    [Fact]
    public async Task KnownConflictsStillWithholdPreviousGroupsAfterRefresh()
    {
        var missing = Channel("m3u_missing");
        var refresh = false;
        using var service = Service(_ => [_m3u, missing], configuredTuners: SeparatePlaylists(), onBuildDtos: () =>
        {
            if (!refresh) return;
            refresh = false;
            _import.EndTimeUtc = _start.AddMinutes(6);
        });
        WriteHostCache("second", _m3u, "Sports", _start.AddMinutes(1));
        AssertPartial(await service.GetAsync(_viewer, default), missing);

        refresh = true;
        var response = Assert.IsType<StatusCodeResult>(await Controller(service).Get(default));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, response.StatusCode);

        var result = await service.GetAsync(_viewer, default);

        Assert.NotNull(result);
        AssertPartial(result, missing);
        Assert.Equal(2, result.Channels.Length);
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
    public async Task MissingOrInvalidM3uCachesWarnOncePerTuner()
    {
        var messages = new List<(LogLevel Level, string Message)>();
        var logger = RecordingHostProxy.Create<ILogger<LiveTvChannelGroupsService>>((method, args) =>
        {
            if (method.Name == nameof(ILogger.Log))
                messages.Add(((LogLevel)args![0]!, args[2]!.ToString()!));
            return null;
        });
        using var service = Service(_ => [_m3u], configuredTuners: SeparatePlaylists(), logger: logger);
        WriteCache("News", 6);
        WriteHostCache("second", _m3u, "News", _start.AddMinutes(6));

        AssertPartial(await service.GetAsync(_viewer, default), _m3u);
        Assert.Empty(messages);

        var invalid = Path.Combine(_cache.FullName, "first_channels");
        await File.WriteAllTextAsync(invalid, "[");
        File.SetLastWriteTimeUtc(invalid, _start.AddMinutes(1));
        File.Delete(Path.Combine(_cache.FullName, "second_channels"));

        AssertPartial(await service.GetAsync(_viewer, default), _m3u);
        AssertPartial(await service.GetAsync(_viewer, default), _m3u);

        var warnings = messages.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message);
        Assert.Collection(warnings,
            warning => Assert.Contains("tuner first because the cache file could not be parsed", warning),
            warning => Assert.Contains("tuner second because the cache file is missing or inaccessible", warning));
        Assert.Equal(2, messages.Count(entry => entry.Level == LogLevel.Debug));
    }

    [Fact]
    public async Task M3uAndXtreamReadsStartBeforeEitherFinishes()
    {
        var limit = TimeSpan.FromSeconds(10);
        var m3uStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = Service(_ => [_m3u, _native], onReadM3u: () =>
        {
            m3uStarted.TrySetResult();
            _started.Task.WaitAsync(limit).GetAwaiter().GetResult();
        });

        try
        {
            var request = service.GetAsync(_viewer, default);
            await Task.WhenAll(m3uStarted.Task, _started.Task).WaitAsync(limit);
            _pending.SetResult(Stations("New"));

            AssertComplete(await request.WaitAsync(limit), (_m3u, "News"), (_native, "New"));
        }
        finally
        {
            _started.TrySetResult();
            _pending.TrySetResult([]);
        }
    }

    [Fact]
    public async Task StalledM3uReadTimesOutForViewersAndWarmsTheCache()
    {
        var limit = TimeSpan.FromSeconds(10);
        var m3uStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseM3u = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        _tunerReady = true;
        using var service = Service(_ => [_m3u, _native], onReadM3u: () =>
        {
            Interlocked.Increment(ref reads);
            m3uStarted.TrySetResult();
            releaseM3u.Task.WaitAsync(limit).GetAwaiter().GetResult();
        });
        try
        {
            var first = service.GetAsync(_viewer, default);
            await m3uStarted.Task.WaitAsync(limit);
            var second = service.GetAsync(_viewer, default);

            foreach (var result in await Task.WhenAll(first, second).WaitAsync(limit))
                AssertPartial(result, _m3u, (_native, "New"));
            Assert.Equal(1, reads);
        }
        finally
        {
            releaseM3u.TrySetResult();
        }

        AssertComplete(await service.GetAsync(_viewer, default).WaitAsync(limit), (_m3u, "News"), (_native, "New"));
        AssertComplete(await service.GetAsync(_viewer, default).WaitAsync(limit), (_m3u, "News"), (_native, "New"));
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task StalledTunerDoesNotStackRequestsAndCanBeRetriedAfterItFinishes()
    {
        using var service = Service(id => id == _viewer ? [_m3u, _native] : [_m3u], hasImport: false);
        var limit = TimeSpan.FromSeconds(10);
        var first = service.GetAsync(_viewer, default);
        await _started.Task.WaitAsync(limit);
        var second = service.GetAsync(_viewer, default);
        var m3u = _m3u.Id.ToString("N");
        var native = _native.Id.ToString("N");
        var otherViewer = await service.GetAsync(Guid.NewGuid(), default).WaitAsync(limit);
        Assert.NotNull(otherViewer);
        Assert.Equal("News", Assert.Single(otherViewer.Groups[m3u]));
        foreach (var result in await Task.WhenAll(first, second).WaitAsync(limit))
            AssertPartial(result, _native, (_m3u, "News"));
        Assert.Equal(1, _calls);
        _tunerReady = true;
        _pending.SetResult(Stations("Old"));
        var recovered = await service.GetAsync(_viewer, default).WaitAsync(limit);
        Assert.Equal(2, _calls);
        Assert.NotNull(recovered);
        Assert.False(recovered.Partial);
        Assert.Equal("New", Assert.Single(recovered.Groups[native]));
    }
}
