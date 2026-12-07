using System.Text;
using System.Text.Json;
using Jellyfin.Data.Events;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moonfin.LiveTv;

namespace Moonfin.Server.Services;

public sealed class LiveTvChannelGroupsService(
    ILiveTvManager liveTv, ITunerHostManager tuners, IServerConfigurationManager config,
    IUserManager users, ITaskManager tasks, ILogger<LiveTvChannelGroupsService> logger,
    IHostApplicationLifetime lifetime, IDtoService dtos) : IDisposable
{
    private readonly ChannelGroupReader _m3uReader = new();
    private readonly ChannelGroupReader _xtreamReader = new();
    private readonly GuideImportTracker _guideImport = new(tasks);
    private static readonly TimeSpan XtreamGuideWait = TimeSpan.FromSeconds(3);

    internal async Task<ChannelGroupResult> GetAsync(Guid userId, CancellationToken token)
    {
        var import = _guideImport.Current();
        bool ImportCurrent() => import.HasValue && _guideImport.Current() == import;
        var query = new LiveTvChannelQuery { UserId = userId, AddCurrentProgram = false };
        var options = new DtoOptions(false) { EnableImages = true, EnableUserData = true, AddCurrentProgram = false };
        var visible = liveTv.GetInternalChannels(query, options, token).Items;
        // Jellyfin moved the User type between 10.10 and 10.11.
        var viewer = new Lazy<object>(() => typeof(IUserManager).GetMethod(nameof(IUserManager.GetUserById), [typeof(Guid)])!
            .Invoke(users, [userId]) ?? throw new InvalidOperationException("Guide user is unavailable"));
        var channels = ChannelsWithGroupSupport(visible).ToArray();
        var result = new ChannelGroupResult();
        var m3u = channels.Where(c => !IsNativeXtreamChannel(c.ExternalId)).ToArray();
        if (m3u.Length != 0)
        {
            var snapshot = await _m3uReader.GetAsync(m3u.Select(c => c.ExternalId), import, ImportCurrent, ReadM3uAsync, token);
            snapshot.AddVisibleChannelsTo(result, m3u);
        }
        var xtream = channels.Where(c => IsNativeXtreamChannel(c.ExternalId)).ToArray();
        if (xtream.Length != 0)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(XtreamGuideWait);
            try
            {
                var snapshot = await _xtreamReader.GetAsync(xtream.Select(c => c.ExternalId), import, ImportCurrent, ReadXtreamAsync, deadline.Token)
                    .WaitAsync(deadline.Token);
                snapshot.AddVisibleChannelsTo(result, xtream);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
            {
                result.Partial = true;
                (result.UnresolvedChannelIds ??= []).AddRange(xtream.Select(c => c.ClientId));
            }
        }
        if (ImportCurrent())
        {
            result.SetChannels(GetVisibleChannelDtos(visible, options, viewer));
            if (ImportCurrent()) return result;
        }

        // A refresh can replace channels while their groups or DTOs are being read.
        visible = liveTv.GetInternalChannels(query, options, token).Items;
        var refreshed = new ChannelGroupResult
        {
            Partial = true,
            UnresolvedChannelIds = ChannelsWithGroupSupport(visible).Select(c => c.ClientId).ToList(),
        };
        refreshed.SetChannels(GetVisibleChannelDtos(visible, options, viewer));
        return refreshed;
    }

    // Jellyfin lists its built-in tuners under the service name "Emby".
    private static IEnumerable<(string ClientId, string ExternalId)> ChannelsWithGroupSupport(IEnumerable<BaseItem> visible) =>
        visible.OfType<LiveTvChannel>()
            .Where(c => c.ServiceName == "Emby" && c.ExternalId is { } id
                && (id.StartsWith("m3u_", StringComparison.Ordinal) || IsNativeXtreamChannel(id)))
            .Select(c => (c.Id.ToString("N"), c.ExternalId));

    private IReadOnlyList<BaseItemDto> GetVisibleChannelDtos(IReadOnlyList<BaseItem> channels, DtoOptions options, Lazy<object> viewer)
    {
        if (channels.Count == 0) return [];

        // Jellyfin 12 adds skipVisibilityCheck; leave visibility checks enabled.
        var method = typeof(IDtoService).GetMethod(nameof(IDtoService.GetBaseItemDtos))!;
        object?[] args = method.GetParameters().Length == 4
            ? [channels, options, viewer.Value, null]
            : [channels, options, viewer.Value, null, false];
        return (IReadOnlyList<BaseItemDto>)method.Invoke(dtos, args)!;
    }

    private async Task ReadM3uAsync(ChannelGroupSnapshot result, CancellationToken token)
    {
        var configured = ((LiveTvOptions)config.GetConfiguration("livetv")).TunerHosts;
        var import = tasks.ScheduledTasks.FirstOrDefault(task => task.ScheduledTask.Key == "RefreshGuide")?.LastExecutionResult;
        if (import != null && import.Status != TaskCompletionStatus.Completed)
        {
            result.MissingTuner = true;
            return;
        }
        // Read the imported M3U lineup instead of downloading the playlist again.
        // Jellyfin's tuner may refetch it even with caching enabled.
        foreach (var host in configured.Where(host => IsM3u(host.Type)))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (string.IsNullOrEmpty(host.Id) || Path.GetFileName(host.Id) != host.Id)
                {
                    result.MissingTuner = true;
                    continue;
                }
                var path = Path.Combine(config.ApplicationPaths.CachePath, host.Id + "_channels");
                // Accept only caches written during the completed import.
                if (import != null)
                {
                    var written = File.GetLastWriteTimeUtc(path);
                    if (written < import.StartTimeUtc || written > import.EndTimeUtc)
                    {
                        result.MissingTuner = true;
                        continue;
                    }
                }
                var bytes = await File.ReadAllBytesAsync(path, token);
                var channels = ReadImportedChannels(bytes);
                foreach (var channel in channels)
                    result.Add(0, host.Id, channel?.Id, channel?.ChannelGroup is { } group ? [group] : null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                result.MissingTuner = true;
                logger.LogDebug("Could not read the imported M3U lineup for tuner {HostId}", host.Id);
            }
        }
    }

    private static ImportedM3uChannel[] ReadImportedChannels(ReadOnlySpan<byte> bytes)
    {
        // Jellyfin may leave extra bytes from an older, longer lineup on disk.
        // Read one complete array and reject a truncated one.
        var preamble = Encoding.UTF8.Preamble;
        if (bytes.StartsWith(preamble)) bytes = bytes[preamble.Length..];
        var reader = new Utf8JsonReader(bytes);
        return JsonSerializer.Deserialize<ImportedM3uChannel[]>(ref reader)
            ?? throw new JsonException("Expected an imported channel list");
    }

    private async Task ReadXtreamAsync(ChannelGroupSnapshot result, CancellationToken token)
    {
        try
        {
            var xtream = tuners.TunerHosts.FirstOrDefault(t => string.Equals(t.Type, "xtream-library", StringComparison.OrdinalIgnoreCase));
            if (xtream == null)
            {
                result.MissingTuner = true;
                return;
            }
            // The caller can stop waiting, but the adapter retains the reader lock until it finishes.
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.ApplicationStopping);
            request.Token.ThrowIfCancellationRequested();
            var channels = await xtream.GetChannels(true, request.Token);
            token.ThrowIfCancellationRequested();
            foreach (var channel in channels)
                result.Add(1, channel.TunerHostId, channel.Id, [channel.ChannelGroup]);
        }
        catch (Exception) when (!lifetime.ApplicationStopping.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            result.MissingTuner = true;
            logger.LogWarning("Could not read channel groups from Xtream Library");
        }
    }

    private static bool IsM3u(string type) => string.Equals(type, "m3u", StringComparison.OrdinalIgnoreCase);
    private static bool IsNativeXtreamChannel(string id) => id.StartsWith("xtream_", StringComparison.Ordinal);

    public void Dispose() => _guideImport.Dispose();

    private sealed class GuideImportTracker : IDisposable
    {
        private readonly ITaskManager _tasks;
        private readonly object _lock = new();
        private long _generation;
        private int _running;

        public GuideImportTracker(ITaskManager tasks)
        {
            _tasks = tasks;
            tasks.TaskExecuting += OnTaskExecuting;
            tasks.TaskCompleted += OnTaskCompleted;
        }

        public (long Generation, long CompletedAt)? Current()
        {
            lock (_lock)
            {
                var import = _tasks.ScheduledTasks.FirstOrDefault(task => task.ScheduledTask.Key == "RefreshGuide");
                if (_running > 0 || (import != null && import.State != TaskState.Idle)) return null;
                return (_generation, import?.LastExecutionResult?.EndTimeUtc.Ticks ?? 0);
            }
        }

        private void OnTaskExecuting(object? sender, GenericEventArgs<IScheduledTaskWorker> args)
        {
            if (args.Argument.ScheduledTask.Key != "RefreshGuide") return;
            lock (_lock)
            {
                _generation++;
                _running++;
            }
        }

        private void OnTaskCompleted(object? sender, TaskCompletionEventArgs args)
        {
            if (args.Task.ScheduledTask.Key != "RefreshGuide") return;
            lock (_lock)
            {
                _generation++;
                if (_running > 0) _running--;
            }
        }

        public void Dispose()
        {
            _tasks.TaskExecuting -= OnTaskExecuting;
            _tasks.TaskCompleted -= OnTaskCompleted;
        }
    }

    private sealed record ImportedM3uChannel(string? Id, string? ChannelGroup);
}
