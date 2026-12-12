using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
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
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moonfin.LiveTv;
using Moonfin.Server.Api;
using Moonfin.Server.Services;
using Xunit;

namespace Moonfin.Server.Tests;

public class LiveTvChannelGroupsServiceTests : IAsyncLifetime
{
    private readonly DirectoryInfo _cache = Directory.CreateTempSubdirectory();
    private readonly Guid _viewer = Guid.NewGuid();
    private readonly LiveTvChannel _m3u = Channel("m3u_news"), _native = Channel("xtream_42");
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<List<ChannelInfo>> _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DateTime _start = DateTime.UtcNow.AddHours(-1);
    private TaskResult _import = new() { Status = TaskCompletionStatus.Completed };
    private readonly List<Task> _writes = [];
    private bool _disposing;
    private TaskState _importState = TaskState.Idle;
    private int _calls;
    private bool _tunerReady;
    private bool _lastXtreamReadUsedCache;
    private List<ChannelInfo>? _readyXtreamChannels;
    private ITaskManager? _tasks;
    private IScheduledTaskWorker? _refreshTask;
    private LiveTvChannelGroupStore? _store;
    private event EventHandler<TaskCompletionEventArgs>? _taskCompleted;
    private event EventHandler<GenericEventArgs<IScheduledTaskWorker>>? _taskExecuting;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        _pending.TrySetResult([]);
        Task writes;
        lock (_writes)
        {
            _disposing = true;
            writes = Task.WhenAll(_writes);
        }
        await writes.WaitAsync(TimeSpan.FromSeconds(15));
        _cache.Delete(true);
    }

    private async Task TrackWriteAsync(string path, string json, bool preserveBackup, CancellationToken token,
        Func<string, string, bool, CancellationToken, Task> write)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_writes)
        {
            if (_disposing) return;
            _writes.Add(finished.Task);
        }

        try
        {
            await write(path, json, preserveBackup, token);
        }
        finally
        {
            finished.TrySetResult();
        }
    }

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

    private static void AssertPartial(ChannelGroupResult? result, params (LiveTvChannel Channel, string Group)[] expected)
    {
        Assert.NotNull(result);
        Assert.True(result.Partial);
        Assert.Empty(result.UnresolvedChannelIds!);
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

    private LiveTvChannelGroupsService Service(Func<Guid, BaseItem[]> channels,
        Func<BaseItem, bool>? includeInDtos = null, TunerHostInfo[]? configuredTuners = null, Action? onReadM3u = null,
        ILogger<LiveTvChannelGroupsService>? logger = null, Func<string, string, bool, CancellationToken, Task>? writeSnapshot = null,
        TimeSpan? tunerReadTimeout = null)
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
            "get_LastExecutionResult" => Volatile.Read(ref _import),
            _ => throw new NotSupportedException(m.Name)
        });
        _refreshTask = worker;
        _tasks = RecordingHostProxy.Create<ITaskManager>((method, args) =>
        {
            if (method.Name == "get_ScheduledTasks") return new[] { worker };
            if (method.Name == "add_TaskCompleted") _taskCompleted += (EventHandler<TaskCompletionEventArgs>)args![0]!;
            if (method.Name == "remove_TaskCompleted") _taskCompleted -= (EventHandler<TaskCompletionEventArgs>)args![0]!;
            if (method.Name == "add_TaskExecuting") _taskExecuting += (EventHandler<GenericEventArgs<IScheduledTaskWorker>>)args![0]!;
            if (method.Name == "remove_TaskExecuting") _taskExecuting -= (EventHandler<GenericEventArgs<IScheduledTaskWorker>>)args![0]!;
            return null;
        }, dispatchEvents: true);
        _store = new LiveTvChannelGroupStore(Path.Combine(_cache.FullName, "guide-channel-groups.json"),
            new NoOpLogger<LiveTvChannelGroupStore>(),
            (path, json, preserveBackup, token) =>
                TrackWriteAsync(path, json, preserveBackup, token, writeSnapshot ?? LiveTvChannelGroupStore.WriteSnapshotAsync));
        var tuner = RecordingHostProxy.Create<ITunerHost>((m, args) => {
            if (m.Name == "get_Type") return "xtream-library";
            Assert.Equal("GetChannels", m.Name);
            _lastXtreamReadUsedCache = (bool)args![0]!;
            Interlocked.Increment(ref _calls);
            var response = _tunerReady ? Task.FromResult(_readyXtreamChannels ?? Stations("New")) : _pending.Task;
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
            RecordingHostProxy.Create<IDtoService>((_, args) =>
            {
                return ((IReadOnlyList<BaseItem>)args![0]!)
                    .Where(item => includeInDtos?.Invoke(item) ?? true)
                    .Select(item => new BaseItemDto { Id = item.Id, Name = item.ExternalId }).ToArray();
            }), _store) { TunerReadTimeout = tunerReadTimeout ?? TimeSpan.FromSeconds(30) };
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
        await service.RefreshSnapshotAsync(default);

        var result = service.GetLineup(_viewer, default);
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
        await service.RefreshSnapshotAsync(default);

        var result = service.GetLineup(_viewer, default);

        Assert.NotNull(result);
        Assert.False(result.Partial);
        Assert.Equal(channelCount, result.Channels.Length);
        Assert.Equal(channelCount, result.Groups.Count);
        Assert.Equal(groupCount, result.Groups.Values.SelectMany(groups => groups).Distinct().Count());
    }

    [Fact]
    public async Task EmptyLineupDuringARefreshReturns503AfterOneLineupLookup()
    {
        var lineupLookups = 0;
        using var service = Service(id =>
        {
            if (id == Guid.Empty) return [_m3u];
            lineupLookups++;
            _importState = TaskState.Running;
            return [];
        });
        await service.RefreshSnapshotAsync(default);

        var response = Assert.IsType<StatusCodeResult>(Controller(service).Get(default));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, lineupLookups);
    }

    [Theory]
    [InlineData(TaskState.Idle)]
    [InlineData(TaskState.Running)]
    public void MissingSnapshotReturns503WithoutLookingUpLineup(TaskState state)
    {
        _importState = state;
        using var service = Service(_ => throw new InvalidOperationException("There is no saved snapshot"));

        var response = Assert.IsType<StatusCodeResult>(Controller(service).Get(default));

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
        await service.RefreshSnapshotAsync(default);

        var response = Assert.IsType<OkObjectResult>(Controller(service).Get(default));
        AssertComplete(Assert.IsType<ChannelGroupResult>(response.Value), (_m3u, "News"), (_native, "New"));
        Assert.Equal(1, _calls);
        Assert.Equal(1, viewerLookups);
    }

    [Fact]
    public async Task IncompleteSnapshotServesSavedGroupsWithoutReadingTheTuners()
    {
        _pending.SetResult([]);
        var m3uReads = 0;
        using var service = Service(_ => [_m3u, _native], onReadM3u: () => m3uReads++);
        await service.RefreshSnapshotAsync(default);

        _tunerReady = true;
        var response = Assert.IsType<OkObjectResult>(Controller(service).Get(default));
        var result = Assert.IsType<ChannelGroupResult>(response.Value);
        AssertPartial(result, (_m3u, "News"));
        Assert.Equal(2, result.Channels.Length);
        Assert.Equal(1, m3uReads);
        Assert.Equal(1, _calls);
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
            await firstServer.RefreshSnapshotAsync(default);
            await _store!.PersistAsync(default);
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

        var response = Assert.IsType<OkObjectResult>(Controller(restarted).Get(default));
        var result = Assert.IsType<ChannelGroupResult>(response.Value);

        Assert.Equal(1, lineupLookups);
        Assert.True(result.Partial);
        Assert.Empty(result.UnresolvedChannelIds!);
        Assert.Equal(3, result.Channels.Length);
        Assert.Equal(1, _calls);
        AssertGroups(result, [(_m3u, "News"), (_native, "New")]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupRebuildsAStoredSnapshotForADifferentImport(bool clockMovedBackward)
    {
        var previousStart = clockMovedBackward ? _start.AddHours(2) : _start;
        using (var firstServer = Service(_ => [_m3u]))
        {
            _import.StartTimeUtc = previousStart;
            _import.EndTimeUtc = previousStart.AddMinutes(5);
            WriteCache("News", previousStart.AddMinutes(1));
            await firstServer.RefreshSnapshotAsync(default);
            await _store!.PersistAsync(default);
            AssertComplete(firstServer.GetLineup(_viewer, default), (_m3u, "News"));
        }

        using var restarted = Service(_ => [_m3u]);
        _import.StartTimeUtc = _start.AddMinutes(10);
        _import.EndTimeUtc = _start.AddMinutes(15);
        WriteCache("Sports", 11);

        _importState = TaskState.Running;
        AssertPartial(restarted.GetLineup(_viewer, default));
        _importState = TaskState.Idle;
        AssertPartial(restarted.GetLineup(_viewer, default));

        await restarted.RefreshSnapshotAsync(default);

        AssertComplete(restarted.GetLineup(_viewer, default), (_m3u, "Sports"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupRequiresAMatchingImportStartBeforeRestoringGroups(bool legacySnapshot)
    {
        using (var firstServer = Service(_ => [_m3u]))
        {
            await firstServer.RefreshSnapshotAsync(default);
            await _store!.PersistAsync(default);
            AssertComplete(firstServer.GetLineup(_viewer, default), (_m3u, "News"));
        }

        if (legacySnapshot)
        {
            var path = Path.Combine(_cache.FullName, "guide-channel-groups.json");
            var saved = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            saved.Remove("StartedAt");
            await File.WriteAllTextAsync(path, saved.ToJsonString());
        }

        using var restarted = Service(_ => [_m3u]);
        if (!legacySnapshot) _import.StartTimeUtc = _start.AddMinutes(2);
        WriteCache("Sports", 3);

        AssertPartial(restarted.GetLineup(_viewer, default));
        await restarted.RefreshSnapshotAsync(default);

        AssertComplete(restarted.GetLineup(_viewer, default), (_m3u, "Sports"));
    }

    [Fact]
    public async Task StartupDoesNotServeDiskGroupsAfterAnUnknownFailedImport()
    {
        using (var firstServer = Service(_ => [_m3u]))
        {
            await firstServer.RefreshSnapshotAsync(default);
            await _store!.PersistAsync(default);
            AssertComplete(firstServer.GetLineup(_viewer, default), (_m3u, "News"));
        }

        using var restarted = Service(_ => [_m3u]);
        _import.StartTimeUtc = _start.AddMinutes(10);
        _import.EndTimeUtc = _start.AddMinutes(15);
        _import.Status = TaskCompletionStatus.Failed;

        var response = Assert.IsType<OkObjectResult>(Controller(restarted).Get(default));
        AssertPartial(Assert.IsType<ChannelGroupResult>(response.Value));
    }

    [Fact]
    public async Task StartupKeepsOnlyDiskGroupsFromSourcesThatCompleted()
    {
        _tunerReady = true;
        using (var firstServer = Service(_ => [_m3u, _native]))
        {
            await firstServer.RefreshSnapshotAsync(default);
            _import.StartTimeUtc = _import.EndTimeUtc;
            _import.EndTimeUtc = _start.AddMinutes(10);
            await firstServer.RefreshSnapshotAsync(default);
            await _store!.PersistAsync(default);
            AssertComplete(firstServer.GetLineup(_viewer, default), (_m3u, "News"), (_native, "New"));
        }

        using var restarted = Service(_ => [_m3u, _native]);
        _import.StartTimeUtc = _import.EndTimeUtc;
        _import.EndTimeUtc = _start.AddMinutes(10);
        AssertPartial(restarted.GetLineup(_viewer, default), (_native, "New"));

        await restarted.RefreshSnapshotAsync(default);

        AssertPartial(restarted.GetLineup(_viewer, default), (_native, "New"));
    }

    [Fact]
    public async Task StartupPublishesReverifiedGroupsWithoutRewritingAnUnchangedSnapshot()
    {
        var unavailable = Channel("m3u_unavailable");
        using (var firstServer = Service(_ => [_m3u, unavailable], configuredTuners: SeparatePlaylists()))
        {
            await firstServer.RefreshSnapshotAsync(default);
            AssertPartial(firstServer.GetLineup(_viewer, default), (_m3u, "News"));
            await _store!.PersistAsync(default);
        }

        var path = Path.Combine(_cache.FullName, "guide-channel-groups.json");
        File.SetLastWriteTimeUtc(path, _start);
        var writtenAt = File.GetLastWriteTimeUtc(path);
        using var restarted = Service(_ => [_m3u, unavailable], configuredTuners: SeparatePlaylists());
        AssertPartial(restarted.GetLineup(_viewer, default));

        await restarted.RefreshSnapshotAsync(default);
        await _store!.PersistAsync(default);

        AssertPartial(restarted.GetLineup(_viewer, default), (_m3u, "News"));
        Assert.Equal(writtenAt, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public async Task WorkerSavesCompletedRefreshesAndKeepsGroupsAfterFailure()
    {
        using var service = Service(_ => [_m3u]);
        using var started = new CancellationTokenSource();
        var lifetime = RecordingHostProxy.Create<IHostApplicationLifetime>((method, _) => method.Name == "get_ApplicationStarted"
            ? started.Token : CancellationToken.None);
        using var worker = new LiveTvChannelGroupsSnapshotWorker(service, _store!, _tasks!, lifetime,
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
            var failed = service.GetLineup(_viewer, default);
            Assert.NotNull(failed);
            AssertGroups(failed, [(_m3u, "News")]);

            _import.Status = TaskCompletionStatus.Completed;
            _taskCompleted?.Invoke(_refreshTask, new TaskCompletionEventArgs(_refreshTask!, _import));
            await WaitForSnapshotAsync();

            _importState = TaskState.Running;
            var active = service.GetLineup(_viewer, default);
            Assert.NotNull(active);
            AssertGroups(active, [(_m3u, "Sports")]);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [Fact]
    public async Task WorkerPublishesNewGroupsWhileAnOlderSnapshotWriteIsBlocked()
    {
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var latestSaved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = 0;
        async Task WriteAsync(string path, string json, bool preserveBackup, CancellationToken token)
        {
            var write = Interlocked.Increment(ref writes);
            if (write == 1)
            {
                writeStarted.TrySetResult();
                await releaseWrite.Task;
            }
            await LiveTvChannelGroupStore.WriteSnapshotAsync(path, json, preserveBackup, token);
            if (write == 2) latestSaved.TrySetResult();
        }

        using var service = Service(_ => [_m3u], writeSnapshot: WriteAsync);
        using var started = new CancellationTokenSource();
        var lifetime = RecordingHostProxy.Create<IHostApplicationLifetime>((method, _) => method.Name == "get_ApplicationStarted"
            ? started.Token : CancellationToken.None);
        using var worker = new LiveTvChannelGroupsSnapshotWorker(service, _store!, _tasks!, lifetime,
            new NoOpLogger<LiveTvChannelGroupsSnapshotWorker>());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await worker.StartAsync(default);
        try
        {
            started.Cancel();
            await writeStarted.Task.WaitAsync(deadline.Token);
            foreach (var (minute, group) in new[] { (10, "Sports"), (15, "Movies") })
            {
                WriteCache(group, minute - 4);
                var completed = new TaskResult
                {
                    StartTimeUtc = _import.EndTimeUtc,
                    EndTimeUtc = _start.AddMinutes(minute),
                    Status = TaskCompletionStatus.Completed
                };
                Volatile.Write(ref _import, completed);
                _taskCompleted?.Invoke(_refreshTask, new TaskCompletionEventArgs(_refreshTask!, completed));
                while (_store!.Current?.CompletedAt != completed.EndTimeUtc.Ticks)
                    await Task.Delay(20, deadline.Token);
                AssertComplete(service.GetLineup(_viewer, default), (_m3u, group));
            }
            Assert.Equal(1, Volatile.Read(ref writes));

            releaseWrite.TrySetResult();
            await latestSaved.Task.WaitAsync(deadline.Token);
            var path = Path.Combine(_cache.FullName, "guide-channel-groups.json");
            var restored = new LiveTvChannelGroupStore(path, new NoOpLogger<LiveTvChannelGroupStore>()).Current;
            Assert.NotNull(restored);
            Assert.Equal(_import.EndTimeUtc.Ticks, restored.CompletedAt);
            Assert.Equal(["Movies"], restored.Channels[_m3u.Id].Groups);
        }
        finally
        {
            releaseWrite.TrySetResult();
            await worker.StopAsync(default);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerReconcilesARefreshWithoutACompletionEvent(bool failFirstLookup)
    {
        var attempts = 0;
        var failLookup = false;
        using var service = Service(userId =>
        {
            Assert.Equal(Guid.Empty, userId);
            Interlocked.Increment(ref attempts);
            if (Volatile.Read(ref failLookup))
            {
                Volatile.Write(ref failLookup, false);
                throw new IOException("The lineup is temporarily unavailable");
            }
            return [_m3u];
        });
        using var started = new CancellationTokenSource();
        var lifetime = RecordingHostProxy.Create<IHostApplicationLifetime>((method, _) => method.Name == "get_ApplicationStarted"
            ? started.Token : CancellationToken.None);
        using var worker = new LiveTvChannelGroupsSnapshotWorker(service, _store!, _tasks!, lifetime,
            new NoOpLogger<LiveTvChannelGroupsSnapshotWorker>()) { ReconcileInterval = TimeSpan.FromMilliseconds(20) };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        async Task WaitForSnapshotAsync(long completedAt)
        {
            while (_store!.Current?.CompletedAt != completedAt)
                await Task.Delay(20, deadline.Token);
        }

        await worker.StartAsync(default);
        try
        {
            started.Cancel();
            await WaitForSnapshotAsync(_import.EndTimeUtc.Ticks);

            WriteCache("Sports", 6);
            Volatile.Write(ref failLookup, failFirstLookup);
            Volatile.Write(ref _import, new TaskResult
            {
                StartTimeUtc = _import.EndTimeUtc,
                EndTimeUtc = _start.AddMinutes(10),
                Status = TaskCompletionStatus.Completed
            });

            await WaitForSnapshotAsync(_import.EndTimeUtc.Ticks);
            Assert.Equal(failFirstLookup ? 3 : 2, Volatile.Read(ref attempts));
            Assert.Equal(["Sports"], _store!.Current!.Channels[_m3u.Id].Groups);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconciliationRetriesOnlyTheIncompleteTunerRead(bool failedM3u)
    {
        var m3uReads = 0;
        using var service = Service(_ => [_m3u, _native], onReadM3u: () => Interlocked.Increment(ref m3uReads));
        if (failedM3u)
        {
            _tunerReady = true;
            WriteCache("News", 6);
        }
        else
        {
            _pending.SetException(new IOException("The Xtream tuner is temporarily unavailable"));
        }

        await service.RefreshSnapshotAsync(default);
        AssertPartial(service.GetLineup(_viewer, default), failedM3u ? (_native, "New") : (_m3u, "News"));

        _tunerReady = true;
        if (failedM3u) WriteCache("News", 1);
        await service.RefreshSnapshotAsync(default);
        AssertComplete(service.GetLineup(_viewer, default), (_m3u, "News"), (_native, "New"));

        await service.RefreshSnapshotAsync(default);
        Assert.Equal(failedM3u ? 2 : 1, m3uReads);
        Assert.Equal(failedM3u ? 1 : 2, _calls);
    }

    [Fact]
    public async Task ReconciliationRetriesFailedPersistenceWithoutReadingTuners()
    {
        var m3uReads = 0;
        using var service = Service(_ => [_m3u], onReadM3u: () => Interlocked.Increment(ref m3uReads));
        var path = Path.Combine(_cache.FullName, "guide-channel-groups.json");
        var blockedWrite = Directory.CreateDirectory(path + ".tmp");

        await service.RefreshSnapshotAsync(default);
        await _store!.PersistAsync(default);
        AssertComplete(service.GetLineup(_viewer, default), (_m3u, "News"));
        Assert.False(File.Exists(path));
        blockedWrite.Delete();

        await service.RefreshSnapshotAsync(default);
        await _store.PersistAsync(default);
        var afterRestart = new LiveTvChannelGroupStore(path, new NoOpLogger<LiveTvChannelGroupStore>());
        var restored = afterRestart.Current;
        Assert.NotNull(restored);
        Assert.Equal(["News"], restored.Channels[_m3u.Id].Groups);
        Assert.Equal(1, m3uReads);
    }

    [Theory]
    [InlineData("channel")]
    [InlineData("externalId")]
    [InlineData("label")]
    public async Task SnapshotRecoveryUsesTheBackupWhenThePrimaryContainsAnUnusableChannel(string corruption)
    {
        using var service = Service(_ => [_m3u]);
        await service.RefreshSnapshotAsync(default);
        await _store!.PersistAsync(default);
        var path = Path.Combine(_cache.FullName, "guide-channel-groups.json");
        File.Copy(path, AtomicFile.BackupPath(path));
        object? unusable = corruption switch
        {
            "label" => new { _m3u.ExternalId, _m3u.Name, Groups = new string?[] { null } },
            "externalId" => new { _m3u.Name, Groups = new[] { "News" } },
            _ => null
        };
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            CompletedAt = _import.EndTimeUtc.Ticks,
            Channels = new Dictionary<Guid, object?> { [_m3u.Id] = unusable }
        }));

        var restored = new LiveTvChannelGroupStore(path, new NoOpLogger<LiveTvChannelGroupStore>()).Current;

        Assert.NotNull(restored);
        Assert.Equal(_import.EndTimeUtc.Ticks, restored.CompletedAt);
        Assert.Empty(restored.Channels);
        Assert.True(restored.RetryM3u);
    }

    [Fact]
    public async Task RecoveredSnapshotCannotRestoreGroupsThatANewerImportRejected()
    {
        var configured = new[] { Playlist("first", "news.example"), Playlist("second", "news.example") };
        using (var firstServer = Service(_ => [_m3u], configuredTuners: configured))
        {
            WriteHostCache("second", _m3u, "News", _start.AddMinutes(1));
            await firstServer.RefreshSnapshotAsync(default);
            await _store!.PersistAsync(default);
            AssertComplete(firstServer.GetLineup(_viewer, default), (_m3u, "News"));

            _import.StartTimeUtc = _start.AddMinutes(5);
            _import.EndTimeUtc = _start.AddMinutes(10);
            WriteCache("News", 6);
            WriteHostCache("second", _m3u, "Sports", _start.AddMinutes(6));
            await firstServer.RefreshSnapshotAsync(default);
            await _store.PersistAsync(default);
            AssertPartial(firstServer.GetLineup(_viewer, default));
        }

        var path = Path.Combine(_cache.FullName, "guide-channel-groups.json");
        await File.WriteAllTextAsync(path, "{");
        using var restarted = Service(_ => [_m3u], configuredTuners: configured);
        _import.StartTimeUtc = _start.AddMinutes(5);
        _import.EndTimeUtc = _start.AddMinutes(10);

        AssertPartial(restarted.GetLineup(_viewer, default));
        Assert.Equal("{", await File.ReadAllTextAsync(path));

        WriteCache("Sports", 6);
        await restarted.RefreshSnapshotAsync(default);
        await _store!.PersistAsync(default);
        AssertComplete(restarted.GetLineup(_viewer, default), (_m3u, "Sports"));
    }

    [Fact]
    public async Task RebuildingAnInvalidPrimaryPreservesTheReadableBackup()
    {
        using (var firstServer = Service(_ => [_m3u]))
        {
            await firstServer.RefreshSnapshotAsync(default);
            await _store!.PersistAsync(default);
        }
        var path = Path.Combine(_cache.FullName, "guide-channel-groups.json");
        var backupPath = AtomicFile.BackupPath(path);
        File.Copy(path, backupPath);
        var previous = await File.ReadAllTextAsync(backupPath);
        await File.WriteAllTextAsync(path, "{");

        using var restarted = Service(_ => [_m3u]);
        WriteCache("Sports", 1);
        await restarted.RefreshSnapshotAsync(default);
        await _store!.PersistAsync(default);

        Assert.Equal(previous, await File.ReadAllTextAsync(backupPath));
        AssertComplete(restarted.GetLineup(_viewer, default), (_m3u, "Sports"));
    }

    [Fact]
    public async Task ReconciliationDoesNotWriteAnUnchangedSnapshot()
    {
        var m3uReads = 0;
        using var service = Service(_ => [_m3u], onReadM3u: () => Interlocked.Increment(ref m3uReads));
        WriteCache("News", 6);
        await service.RefreshSnapshotAsync(default);
        await _store!.PersistAsync(default);
        var path = Path.Combine(_cache.FullName, "guide-channel-groups.json");
        File.SetLastWriteTimeUtc(path, _start);
        var writtenAt = File.GetLastWriteTimeUtc(path);

        await service.RefreshSnapshotAsync(default);
        await _store.PersistAsync(default);

        Assert.Equal(2, m3uReads);
        Assert.Equal(writtenAt, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public async Task ReconciliationRetriesAnEmptyXtreamResponseWithoutUsingItsCache()
    {
        using var service = Service(_ => [_native]);
        _pending.SetResult([]);

        await service.RefreshSnapshotAsync(default);
        Assert.True(_lastXtreamReadUsedCache);
        AssertPartial(service.GetLineup(_viewer, default));

        _tunerReady = true;
        await service.RefreshSnapshotAsync(default);

        Assert.Equal(2, _calls);
        Assert.False(_lastXtreamReadUsedCache);
        AssertComplete(service.GetLineup(_viewer, default), (_native, "New"));
    }

    [Fact]
    public async Task ReconciliationRetriesAnXtreamResponseMissingAnImportedStation()
    {
        var unavailable = Channel("xtream_43");
        using var service = Service(_ => [_native, unavailable]);
        _pending.SetResult(Stations("News"));

        await service.RefreshSnapshotAsync(default);
        AssertPartial(service.GetLineup(_viewer, default), (_native, "News"));

        _readyXtreamChannels = [.. Stations("News"), new()
        {
            Id = unavailable.ExternalId, TunerHostId = "native", ChannelGroup = "Sports"
        }];
        _tunerReady = true;
        await service.RefreshSnapshotAsync(default);

        Assert.Equal(2, _calls);
        Assert.False(_lastXtreamReadUsedCache);
        AssertComplete(service.GetLineup(_viewer, default), (_native, "News"), (unavailable, "Sports"));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task ReconciliationProbesLostXtreamCategoriesOnce(bool hadCategories, bool categoriesRecover)
    {
        _tunerReady = true;
        using var service = Service(_ => [_native]);
        var ungrouped = new ChannelInfo { Id = _native.ExternalId, TunerHostId = "native" };
        _readyXtreamChannels = hadCategories ? Stations("News") : [ungrouped];
        await service.RefreshSnapshotAsync(default);

        _import.StartTimeUtc = _import.EndTimeUtc;
        _import.EndTimeUtc = _start.AddMinutes(10);
        _readyXtreamChannels = [ungrouped];
        await service.RefreshSnapshotAsync(default);
        AssertComplete(service.GetLineup(_viewer, default));

        if (categoriesRecover) _readyXtreamChannels = Stations("Sports");
        await service.RefreshSnapshotAsync(default);
        await service.RefreshSnapshotAsync(default);

        Assert.Equal(hadCategories ? 3 : 2, _calls);
        if (hadCategories) Assert.False(_lastXtreamReadUsedCache);
        var expected = categoriesRecover ? new[] { (_native, "Sports") } : [];
        AssertComplete(service.GetLineup(_viewer, default), expected);
    }

    [Fact]
    public async Task ReconciliationRetriesAReadableM3uCacheMissingAnImportedStation()
    {
        using var service = Service(_ => [_m3u]);
        await service.RefreshSnapshotAsync(default);
        AssertComplete(service.GetLineup(_viewer, default), (_m3u, "News"));

        _import.StartTimeUtc = _import.EndTimeUtc;
        _import.EndTimeUtc = _start.AddMinutes(10);
        var path = Path.Combine(_cache.FullName, "first_channels");
        await File.WriteAllTextAsync(path, "[]");
        File.SetLastWriteTimeUtc(path, _start.AddMinutes(6));
        await service.RefreshSnapshotAsync(default);
        AssertPartial(service.GetLineup(_viewer, default));

        WriteCache("Sports", 6);
        await service.RefreshSnapshotAsync(default);

        AssertComplete(service.GetLineup(_viewer, default), (_m3u, "Sports"));
    }

    [Fact]
    public async Task ATimedOutSourceCannotCarryForwardItsOldGroups()
    {
        _tunerReady = true;
        using var service = Service(_ => [_m3u, _native], tunerReadTimeout: TimeSpan.FromSeconds(1));
        await service.RefreshSnapshotAsync(default);
        AssertComplete(service.GetLineup(_viewer, default), (_m3u, "News"), (_native, "New"));

        _import.StartTimeUtc = _import.EndTimeUtc;
        _import.EndTimeUtc = _start.AddMinutes(10);
        WriteCache("Sports", 6);
        _tunerReady = false;
        await service.RefreshSnapshotAsync(default);

        AssertPartial(service.GetLineup(_viewer, default), (_m3u, "Sports"));
    }

    [Fact]
    public async Task WorkerStopsWhileARefreshIsBlocked()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leftGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limit = TimeSpan.FromSeconds(5);
        using var service = Service(_ =>
        {
            entered.TrySetResult();
            try
            {
                Assert.True(release.Task.Wait(TimeSpan.FromSeconds(15)));
                return [_m3u];
            }
            finally
            {
                leftGate.TrySetResult();
            }
        });
        using var started = new CancellationTokenSource();
        var lifetime = RecordingHostProxy.Create<IHostApplicationLifetime>((method, _) => method.Name == "get_ApplicationStarted"
            ? started.Token : CancellationToken.None);
        using var worker = new LiveTvChannelGroupsSnapshotWorker(service, _store!, _tasks!, lifetime,
            new NoOpLogger<LiveTvChannelGroupsSnapshotWorker>());
        var existingListeners = _taskCompleted;

        await worker.StartAsync(default);
        try
        {
            started.Cancel();
            await entered.Task.WaitAsync(limit);
            await worker.StopAsync(default).WaitAsync(limit);
            Assert.Equal(existingListeners, _taskCompleted);
        }
        finally
        {
            release.TrySetResult();
            if (entered.Task.IsCompletedSuccessfully) await leftGate.Task.WaitAsync(limit);
        }
    }

    [Theory]
    [InlineData(TaskCompletionStatus.Failed)]
    [InlineData(TaskCompletionStatus.Cancelled)]
    public async Task EmptyLineupAfterAnUnsuccessfulRefreshReturns503(TaskCompletionStatus status)
    {
        var hasChannels = true;
        using var service = Service(_ => hasChannels ? [_m3u] : []);
        await service.RefreshSnapshotAsync(default);
        AssertComplete(service.GetLineup(_viewer, default), (_m3u, "News"));

        _import.StartTimeUtc = _import.EndTimeUtc;
        _import.EndTimeUtc = _start.AddMinutes(10);
        _import.Status = status;
        hasChannels = false;

        var response = Assert.IsType<StatusCodeResult>(Controller(service).Get(default));
        Assert.Equal(503, response.StatusCode);
    }

    [Fact]
    public async Task StableEmptyLineupReturnsOk()
    {
        using var service = Service(_ => []);
        await service.RefreshSnapshotAsync(default);

        var response = Assert.IsType<OkObjectResult>(Controller(service).Get(default));
        var result = Assert.IsType<ChannelGroupResult>(response.Value);
        Assert.Empty(result.Channels);
        Assert.False(result.Partial);
    }

    [Fact]
    public async Task EmptyViewerLineupReturns503UntilItsImportHasAPublishedSnapshot()
    {
        var empty = false;
        using var service = Service(_ => empty ? [] : [_m3u]);
        await service.RefreshSnapshotAsync(default);
        AssertComplete(service.GetLineup(_viewer, default), (_m3u, "News"));

        empty = true;
        _import.StartTimeUtc = _import.EndTimeUtc;
        _import.EndTimeUtc = _start.AddMinutes(10);

        Assert.Equal(503, Assert.IsType<StatusCodeResult>(Controller(service).Get(default)).StatusCode);
        await service.RefreshSnapshotAsync(default);

        var response = Assert.IsType<OkObjectResult>(Controller(service).Get(default));
        var result = Assert.IsType<ChannelGroupResult>(response.Value);
        Assert.Empty(result.Channels);
        Assert.False(result.Partial);
    }

    [Fact]
    public async Task ImportsWithIdenticalCompletionTimesRequireSeparateSnapshots()
    {
        var empty = false;
        using var service = Service(_ => empty ? [] : [_m3u]);
        await service.RefreshSnapshotAsync(default);
        AssertComplete(service.GetLineup(_viewer, default), (_m3u, "News"));

        _taskExecuting?.Invoke(_refreshTask, new GenericEventArgs<IScheduledTaskWorker>(_refreshTask!));
        _import = new TaskResult
        {
            StartTimeUtc = _import.StartTimeUtc,
            EndTimeUtc = _import.EndTimeUtc,
            Status = TaskCompletionStatus.Completed
        };
        AssertPartial(service.GetLineup(_viewer, default), (_m3u, "News"));

        empty = true;
        Assert.Equal(503, Assert.IsType<StatusCodeResult>(Controller(service).Get(default)).StatusCode);
        await service.RefreshSnapshotAsync(default);
        var response = Assert.IsType<OkObjectResult>(Controller(service).Get(default));
        var result = Assert.IsType<ChannelGroupResult>(response.Value);
        Assert.Empty(result.Channels);
        Assert.False(result.Partial);
    }

    [Fact]
    public async Task ReversedM3uImportTimesLeaveGroupsPartialUntilTheNextImport()
    {
        var reads = 0;
        using var service = Service(_ => [_m3u], onReadM3u: () => Interlocked.Increment(ref reads));
        await service.RefreshSnapshotAsync(default);
        AssertComplete(service.GetLineup(_viewer, default), (_m3u, "News"));

        _import.StartTimeUtc = _start.AddMinutes(11);
        _import.EndTimeUtc = _start.AddMinutes(10);
        await service.RefreshSnapshotAsync(default);
        await service.RefreshSnapshotAsync(default);

        Assert.Equal(1, reads);
        AssertPartial(service.GetLineup(_viewer, default));
    }

    [Fact]
    public async Task KnownConflictsStillWithholdPreviousGroupsAfterRefresh()
    {
        using var service = Service(_ => [_m3u], configuredTuners: SeparatePlaylists());
        await service.RefreshSnapshotAsync(default);
        AssertComplete(service.GetLineup(_viewer, default), (_m3u, "News"));

        _import.StartTimeUtc = _import.EndTimeUtc;
        _import.EndTimeUtc = _start.AddMinutes(10);
        WriteCache("News", 6);
        WriteHostCache("second", _m3u, "Sports", _start.AddMinutes(6));
        await service.RefreshSnapshotAsync(default);

        AssertPartial(service.GetLineup(_viewer, default));
    }

    [Fact]
    public async Task ObservedRefreshCanPublishAfterTheClockMovesBackward()
    {
        using var service = Service(_ => [_m3u]);
        _import.StartTimeUtc = DateTime.UtcNow.AddHours(2);
        _import.EndTimeUtc = _import.StartTimeUtc.AddMinutes(5);
        WriteCache("News", _import.StartTimeUtc.AddMinutes(1));
        await service.RefreshSnapshotAsync(default);
        AssertComplete(service.GetLineup(_viewer, default), (_m3u, "News"));
        var previousCompletion = _import.EndTimeUtc;

        _taskExecuting?.Invoke(_refreshTask, new GenericEventArgs<IScheduledTaskWorker>(_refreshTask!));
        AssertPartial(service.GetLineup(_viewer, default), (_m3u, "News"));
        var correctedStart = DateTime.UtcNow.AddMinutes(-15);
        _import = new TaskResult
        {
            StartTimeUtc = correctedStart,
            EndTimeUtc = correctedStart.AddMinutes(5),
            Status = TaskCompletionStatus.Completed
        };
        Assert.True(_import.EndTimeUtc < previousCompletion);
        WriteCache("Sports", correctedStart.AddMinutes(1));

        await service.RefreshSnapshotAsync(default);

        AssertComplete(service.GetLineup(_viewer, default), (_m3u, "Sports"));
    }

    [Theory]
    [InlineData("first")]
    [InlineData("third")]
    public async Task UnreadableM3uCacheCannotHideAConflictInTheSamePlaylist(string missingHost)
    {
        const string playlist = "news.example";
        using var service = Service(_ => [_m3u],
            configuredTuners: [Playlist("first", playlist), Playlist("second", playlist), Playlist("third", playlist)]);
        WriteHostCache("second", _m3u, "News", _start.AddMinutes(1));
        WriteHostCache("third", _m3u, "News", _start.AddMinutes(1));
        await service.RefreshSnapshotAsync(default);
        AssertComplete(service.GetLineup(_viewer, default), (_m3u, "News"));

        _import.StartTimeUtc = _import.EndTimeUtc;
        _import.EndTimeUtc = _start.AddMinutes(10);
        WriteHostCache("first", _m3u, "Sports", _start.AddMinutes(6));
        WriteHostCache("second", _m3u, "Movies", _start.AddMinutes(6));
        WriteHostCache("third", _m3u, "Music", _start.AddMinutes(6));
        File.Delete(Path.Combine(_cache.FullName, missingHost + "_channels"));

        await service.RefreshSnapshotAsync(default);

        AssertPartial(service.GetLineup(_viewer, default));
    }

    [Theory]
    [InlineData("Sports")]
    [InlineData("News")]
    public async Task IncompletePlaylistCanRetainOnlyGroupsItsReadableCacheAgreesWith(string observed)
    {
        const string playlist = "news.example";
        using var service = Service(_ => [_m3u], configuredTuners: [Playlist("first", playlist), Playlist("second", playlist)]);
        WriteCache("Sports", 1);
        WriteHostCache("second", _m3u, "Sports", _start.AddMinutes(1));
        await service.RefreshSnapshotAsync(default);
        AssertComplete(service.GetLineup(_viewer, default), (_m3u, "Sports"));

        _import.StartTimeUtc = _import.EndTimeUtc;
        _import.EndTimeUtc = _start.AddMinutes(10);
        WriteCache(observed, 6);
        File.Delete(Path.Combine(_cache.FullName, "second_channels"));

        await service.RefreshSnapshotAsync(default);

        var lineup = service.GetLineup(_viewer, default);
        if (observed == "Sports")
            AssertComplete(lineup, (_m3u, "Sports"));
        else
            AssertPartial(lineup);
    }

    [Fact]
    public async Task RequestUsesThePublishedGroupsAfterAConflictIsResolved()
    {
        var holdViewer = false;
        var viewerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var limit = TimeSpan.FromSeconds(5);
        using var service = Service(userId =>
        {
            if (userId == _viewer && holdViewer)
            {
                viewerEntered.TrySetResult();
                Assert.True(resume.Wait(limit));
            }
            return [_m3u];
        }, configuredTuners: SeparatePlaylists());
        await service.RefreshSnapshotAsync(default);
        AssertComplete(service.GetLineup(_viewer, default), (_m3u, "News"));

        holdViewer = true;
        var request = Task.Run(() => service.GetLineup(_viewer, default));
        try
        {
            await viewerEntered.Task.WaitAsync(limit);
            _import.StartTimeUtc = _import.EndTimeUtc;
            _import.EndTimeUtc = _start.AddMinutes(10);
            WriteCache("News", 6);
            WriteHostCache("second", _m3u, "Sports", _start.AddMinutes(6));
            await service.RefreshSnapshotAsync(default);

            _import.StartTimeUtc = _import.EndTimeUtc;
            _import.EndTimeUtc = _start.AddMinutes(15);
            WriteCache("Sports", 11);
            WriteHostCache("second", Channel("m3u_other"), "Movies", _start.AddMinutes(11));
            await service.RefreshSnapshotAsync(default);
        }
        finally
        {
            resume.Set();
        }

        AssertPartial(await request.WaitAsync(limit), (_m3u, "Sports"));
    }

    [Fact]
    public async Task ANewSnapshotRetainsPreviousGroupsWhenATunerIsUnavailable()
    {
        var other = Channel("m3u_other");
        using var service = Service(_ => [_m3u, other], configuredTuners: SeparatePlaylists());
        await service.RefreshSnapshotAsync(default);
        AssertPartial(service.GetLineup(_viewer, default), (_m3u, "News"));

        _import.StartTimeUtc = _import.EndTimeUtc;
        _import.EndTimeUtc = _start.AddMinutes(10);
        WriteHostCache("second", other, "Movies", _start.AddMinutes(6));
        await service.RefreshSnapshotAsync(default);

        AssertComplete(service.GetLineup(_viewer, default), (_m3u, "News"), (other, "Movies"));
    }

    [Fact]
    public async Task ARejectedGroupSetCannotCarryForwardObsoleteGroups()
    {
        using var service = Service(_ => [_m3u]);
        await service.RefreshSnapshotAsync(default);
        AssertComplete(service.GetLineup(_viewer, default), (_m3u, "News"));

        _import.StartTimeUtc = _import.EndTimeUtc;
        _import.EndTimeUtc = _start.AddMinutes(10);
        var path = Path.Combine(_cache.FullName, "first_channels");
        var repeatedRows = Enumerable.Range(0, 257)
            .Select(index => new { Id = _m3u.ExternalId, ChannelGroup = $"Group {index}" });
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(repeatedRows));
        File.SetLastWriteTimeUtc(path, _start.AddMinutes(6));

        await service.RefreshSnapshotAsync(default);

        AssertPartial(service.GetLineup(_viewer, default));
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

        await service.RefreshSnapshotAsync(default);
        Assert.Empty(messages);

        var invalid = Path.Combine(_cache.FullName, "first_channels");
        await File.WriteAllTextAsync(invalid, "[");
        File.SetLastWriteTimeUtc(invalid, _start.AddMinutes(1));
        File.Delete(Path.Combine(_cache.FullName, "second_channels"));

        _import.EndTimeUtc = _start.AddMinutes(7);
        await service.RefreshSnapshotAsync(default);
        _import.EndTimeUtc = _start.AddMinutes(8);
        await service.RefreshSnapshotAsync(default);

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
            var refresh = service.RefreshSnapshotAsync(default);
            await Task.WhenAll(m3uStarted.Task, _started.Task).WaitAsync(limit);
            _pending.SetResult(Stations("New"));

            await refresh.WaitAsync(limit);
            AssertComplete(service.GetLineup(_viewer, default), (_m3u, "News"), (_native, "New"));
        }
        finally
        {
            _started.TrySetResult();
            _pending.TrySetResult([]);
        }
    }

    [Fact]
    public async Task GuideKeepsSavedGroupsWhileTheWorkerIsReadingTuners()
    {
        var limit = TimeSpan.FromSeconds(10);
        var m3uStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseM3u = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockM3u = false;
        using var service = Service(_ => [_m3u], onReadM3u: () =>
        {
            if (!blockM3u) return;
            m3uStarted.TrySetResult();
            releaseM3u.Task.WaitAsync(limit).GetAwaiter().GetResult();
        });
        await service.RefreshSnapshotAsync(default);
        _import.StartTimeUtc = _import.EndTimeUtc;
        _import.EndTimeUtc = _start.AddMinutes(10);
        WriteCache("Sports", 6);
        blockM3u = true;

        var refresh = service.RefreshSnapshotAsync(default);
        try
        {
            await m3uStarted.Task.WaitAsync(limit);
            Assert.False(refresh.IsCompleted);
            AssertPartial(service.GetLineup(_viewer, default), (_m3u, "News"));
        }
        finally
        {
            releaseM3u.TrySetResult();
            await refresh.WaitAsync(limit);
        }

        AssertComplete(service.GetLineup(_viewer, default), (_m3u, "Sports"));
    }
}
