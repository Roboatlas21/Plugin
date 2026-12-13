using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Data.Events;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;
using Moonfin.LiveTv;

namespace Moonfin.Server.Services;

public sealed class LiveTvChannelGroupsService(
    ILiveTvManager liveTv, ITunerHostManager tuners, IServerConfigurationManager config,
    IUserManager users, ITaskManager tasks, ILogger<LiveTvChannelGroupsService> logger,
    IDtoService dtos) : IDisposable
{
    internal const string RefreshGuideTaskKey = "RefreshGuide";
    private const string M3uChannelIdPrefix = "m3u_";
    private static readonly TimeSpan DefaultTunerReadTimeout = TimeSpan.FromSeconds(30);
    // The refresh worker reads each tuner type independently and tracks its channel ID conflicts.
    private readonly ChannelGroupReader _m3uReader = new();
    private readonly ChannelGroupReader _xtreamReader = new();
    private readonly GuideImportTracker _guideImport = new(tasks);
    private readonly HashSet<string> _warnedM3uCacheFailures = new(StringComparer.Ordinal);
    private volatile Snapshot? _published;
    private bool _refreshXtreamCache;
    private bool _attemptedM3uRecovery;
    private string? _savedM3uFingerprint;
    internal TimeSpan XtreamReadTimeout { get; init; } = DefaultTunerReadTimeout;

    internal ChannelGroupResult? GetLineup(Guid userId, CancellationToken token)
    {
        var snapshot = _published;
        if (snapshot is null) return null;

        var initialImport = snapshot.Import;
        var settled = initialImport.Successful && _guideImport.IsSettled(initialImport);
        var query = new LiveTvChannelQuery { UserId = userId, AddCurrentProgram = false };
        var options = new DtoOptions(false) { EnableImages = true, EnableUserData = true, AddCurrentProgram = false };
        var visible = liveTv.GetInternalChannels(query, options, token).Items;
        token.ThrowIfCancellationRequested();
        var lineup = GetVisibleChannelDtos(visible, options, userId);

        // The worker decides which memberships are safe to publish. Use the latest published
        // snapshot for the whole join, even if a new one arrived during the lineup lookup.
        snapshot = _published ?? snapshot;
        var partial = !settled || snapshot.Import != initialImport || !_guideImport.IsSettled(initialImport);
        if (lineup.Count == 0 && partial) return null;
        var result = new ChannelGroupResult { Partial = partial };
        var visibleIds = lineup.Select(channel => channel.Id).ToHashSet();
        foreach (var channel in GroupCapableChannels(visible))
        {
            if (!visibleIds.Contains(channel.Id)) continue;

            // A display-name edit within the same completed import does not replace the station.
            var membership = snapshot.Find(channel.Id, channel.ExternalId, channel.Name, allowRename: !partial);
            if (membership is null)
                result.Partial = true;
            else if (membership.Groups.Length != 0)
                result.Groups[channel.Id.ToString("N")] = membership.Groups;
        }

        result.SetChannels(lineup);
        return result;
    }

    internal async Task RefreshSnapshotAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var initial = _guideImport.State();
        var previous = _published;
        if (!initial.Ready || initial.CompletedAt <= 0) return;

        var recovering = !initial.Successful;
        M3uFingerprints? expectedFingerprints = null;
        if (recovering)
        {
            if (previous is not null || _attemptedM3uRecovery) return;
            _attemptedM3uRecovery = true;
            expectedFingerprints = await ReadM3uFingerprintsAsync(token);
            if (expectedFingerprints is null) return;
        }

        // An observed refresh can complete earlier on the wall clock after a clock correction.
        if (previous is { Import.Successful: true } && previous.Import.Generation == initial.Generation &&
            previous.Import.CompletedAt > initial.CompletedAt) return;
        var sameImport = previous?.Import == initial ? previous : null;
        var readM3u = sameImport?.RetryM3u ?? true;
        var readXtream = !recovering && (sameImport?.RetryXtream ?? true);
        if (!readM3u && !readXtream) return;

        bool ImportCurrent() => _guideImport.State() == initial;
        // Read the server lineup once to cover viewers who haven't opened the guide yet.
        // The snapshot contains only group memberships. Requests still query Jellyfin as the viewer.
        var allChannels = liveTv.GetInternalChannels(new LiveTvChannelQuery { AddCurrentProgram = false }, new DtoOptions(false), token).Items;
        if (!ImportCurrent()) return;

        var channelsByXtream = GroupCapableChannels(allChannels).ToLookup(channel => IsNativeXtreamChannel(channel.ExternalId));
        var m3uChannels = readM3u ? channelsByXtream[false] : [];
        var xtreamChannels = readXtream ? channelsByXtream[true] : [];
        if (!recovering && !initial.HasValidTimeWindow && m3uChannels.Any())
        {
            logger.LogWarning("M3U channel groups require another Jellyfin guide refresh because the last refresh ended before it started");
            m3uChannels = [];
        }
        var m3uPlaylists = m3uChannels.ToLookup(channel => GetM3uPlaylistPrefix(channel.ExternalId));
        var (m3u, xtream, m3uFiles) = await ReadSnapshotsAsync(m3uPlaylists, xtreamChannels,
            recovering ? null : initial, sameImport?.M3uFiles, ImportCurrent, token);
        if (!ImportCurrent()) return;

        var m3uConflicts = _m3uReader.StageConflicts(m3u);
        var fingerprints = FingerprintM3uPlaylists(m3uPlaylists, m3u, m3uFiles, expectedFingerprints?.Combined is not null);
        HashSet<Guid>? recoveredPlaylistPrefixes = null;
        if (expectedFingerprints?.Playlists is { } expectedPlaylists)
        {
            recoveredPlaylistPrefixes = fingerprints?.Playlists?
                .Where(pair => expectedPlaylists.GetValueOrDefault(pair.Key) == pair.Value)
                .Select(pair => pair.Key).ToHashSet();
            if (recoveredPlaylistPrefixes is not { Count: > 0 }) return;
        }
        else if (expectedFingerprints?.Combined is { } combined && fingerprints?.Combined != combined)
        {
            return;
        }
        var xtreamConflicts = _xtreamReader.StageConflicts(xtream);
        var memberships = new Dictionary<Guid, ChannelGroups>();
        void CollectGroups(ChannelGroupReader.ConflictHistory conflicts, ChannelGroupSnapshot? snapshot,
            IEnumerable<LiveTvChannel> channels, bool read)
        {
            foreach (var channel in channels)
            {
                var name = channel.Name;
                Guid? playlist = null;
                var groups = snapshot?.GetVerifiedGroups(channel.ExternalId, out playlist);
                if (groups is not null)
                {
                    memberships[channel.Id] = new(channel.ExternalId, name, groups, playlist);
                    continue;
                }
                if (previous?.Find(channel.Id, channel.ExternalId, name,
                    allowRename: sameImport is not null) is not { } saved) continue;

                // A timed-out retry provides no new evidence against groups verified for this import.
                var verified = sameImport is not null && saved.Verified;
                var reusable = snapshot is null ? verified :
                    conflicts.CanReusePreviousGroups(channel.ExternalId) &&
                    snapshot.CanReusePreviousGroups(channel.ExternalId, saved.Groups, saved.Playlist);
                if (!read || reusable)
                    memberships[channel.Id] = saved.Name == name && saved.Verified == verified
                        ? saved : saved with { Name = name, Verified = verified };
            }
        }

        var recoveredM3uChannels = recoveredPlaylistPrefixes is null ? channelsByXtream[false]
            : recoveredPlaylistPrefixes.SelectMany(prefix => m3uPlaylists[prefix]);
        CollectGroups(m3uConflicts, m3u, recoveredM3uChannels, readM3u);
        CollectGroups(xtreamConflicts, xtream, channelsByXtream[true], readXtream);

        // An adapter category failure looks like an ungrouped station. Probe once for the first Xtream
        // lineup or when all known Xtream labels disappear, then allow an ungrouped lineup to settle.
        var recheckXtreamCategories = xtream is { MissingTuner: false } &&
            xtreamChannels.All(channel => memberships.TryGetValue(channel.Id, out var item) && item.Groups.Length == 0) &&
            (previous is null ||
                !previous.Channels.Values.Any(channel => IsNativeXtreamChannel(channel.ExternalId)) ||
                xtreamChannels.Any(channel => previous.Find(channel.Id, channel.ExternalId, channel.Name,
                    allowRename: true) is { Groups.Length: > 0 }));
        var snapshot = new Snapshot(initial, memberships,
            RetryM3u: m3uChannels.Any() && (m3u is null || m3u.MissingTuner),
            RetryXtream: recheckXtreamCategories || (xtreamChannels.Any() && (xtream is null || xtream.MissingTuner)),
            M3uFiles: m3u is { MissingTuner: true } ? m3uFiles : null);
        token.ThrowIfCancellationRequested();
        _guideImport.PublishIfCurrent(initial, () =>
        {
            token.ThrowIfCancellationRequested();
            _m3uReader.PublishedConflicts = m3uConflicts;
            _xtreamReader.PublishedConflicts = xtreamConflicts;
            if (recheckXtreamCategories) _refreshXtreamCache = true;
            _published = snapshot;
        });

        if (!recovering && readM3u && ReferenceEquals(_published, snapshot))
            await SaveM3uFingerprintsAsync(fingerprints, token);
    }

    private async Task<(ChannelGroupSnapshot? M3u, ChannelGroupSnapshot? Xtream, IReadOnlyDictionary<string, M3uFile>? M3uFiles)>
        ReadSnapshotsAsync(ILookup<Guid?, LiveTvChannel> m3uPlaylists, IEnumerable<LiveTvChannel> xtreamChannels,
            GuideImportState? import, IReadOnlyDictionary<string, M3uFile>? previousM3uFiles,
            Func<bool> importCurrent, CancellationToken token)
    {
        async Task<ChannelGroupSnapshot?> ReadGroupsAsync(ChannelGroupReader reader, IEnumerable<LiveTvChannel> channels,
            TimeSpan timeout, Func<ChannelGroupSnapshot, CancellationToken, Task> read)
        {
            if (!channels.Any()) return null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeout);
            var sourceRead = reader.ReadAsync(channels.Select(c => c.ExternalId), importCurrent, read, deadline.Token);
            try
            {
                return await sourceRead.WaitAsync(deadline.Token);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
            {
                return null;
            }
            finally
            {
                if (deadline.IsCancellationRequested)
                {
                    // A tuner that ignores cancellation can fault after the refresh worker stops waiting.
                    _ = sourceRead.ContinueWith(failed => logger.LogDebug(failed.Exception, "Could not complete the Live TV channel group read"),
                        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
        }

        // Cache opens and JSON deserialization can block synchronously. Run them alongside Xtream.
        var m3uFiles = new Dictionary<string, M3uFile>(StringComparer.Ordinal);
        var m3uRead = ReadGroupsAsync(_m3uReader, m3uPlaylists.SelectMany(playlist => playlist), DefaultTunerReadTimeout,
            (snapshot, sourceToken) => Task.Run(
                () => ReadM3uAsync(snapshot, m3uPlaylists, import, previousM3uFiles, m3uFiles, sourceToken), sourceToken));
        var xtreamRead = ReadGroupsAsync(_xtreamReader, xtreamChannels, XtreamReadTimeout,
            (snapshot, sourceToken) => ReadXtreamAsync(snapshot, importCurrent, sourceToken));
        await Task.WhenAll(m3uRead, xtreamRead);
        var m3u = await m3uRead;
        // A timed-out read can still be changing its file list.
        return (m3u, await xtreamRead, m3u is not null ? m3uFiles : null);
    }

    // Jellyfin lists its built-in tuners under the service name "Emby".
    private static IEnumerable<LiveTvChannel> GroupCapableChannels(IEnumerable<BaseItem> channels) => channels.OfType<LiveTvChannel>()
        .Where(channel => channel.ServiceName == "Emby" && channel.ExternalId is { } id &&
            (id.StartsWith(M3uChannelIdPrefix, StringComparison.Ordinal) || IsNativeXtreamChannel(id)));

    private IReadOnlyList<BaseItemDto> GetVisibleChannelDtos(IReadOnlyList<BaseItem> channels, DtoOptions options, Guid userId)
    {
        if (channels.Count == 0) return [];

        // Jellyfin moved the User type between 10.10 and 10.11.
        var viewer = typeof(IUserManager).GetMethod(nameof(IUserManager.GetUserById), [typeof(Guid)])!
            .Invoke(users, [userId]) ?? throw new InvalidOperationException("Guide user is unavailable");

        // Jellyfin 12 adds skipVisibilityCheck; leave visibility checks enabled.
        var method = typeof(IDtoService).GetMethod(nameof(IDtoService.GetBaseItemDtos))!;
        object?[] args = method.GetParameters().Length == 4
            ? [channels, options, viewer, null]
            : [channels, options, viewer, null, false];
        return (IReadOnlyList<BaseItemDto>)method.Invoke(dtos, args)!;
    }

    private async Task ReadM3uAsync(ChannelGroupSnapshot result, ILookup<Guid?, LiveTvChannel> importedPlaylists,
        GuideImportState? import, IReadOnlyDictionary<string, M3uFile>? previousFiles,
        Dictionary<string, M3uFile> readFiles, CancellationToken token)
    {
        LiveTvOptions options;
        try
        {
            options = (LiveTvOptions)config.GetConfiguration("livetv");
        }
        catch (IOException ex)
        {
            logger.LogWarning(ex, "Could not read the Jellyfin Live TV configuration for M3U channel groups");
            result.MissingTuner = true;
            return;
        }
        var configured = options.TunerHosts;
        var hasUnknownPlaylist = importedPlaylists.Contains(null);
        // Read the imported M3U lineup instead of downloading the playlist again.
        // Jellyfin's tuner may refetch it even with caching enabled.
        // Jellyfin derives M3U channel IDs from the playlist URL and stream URL, not the tuner ID.
        // When two tuners share a playlist, an unreadable cache can hide a conflicting source.
        foreach (var sources in configured.Where(host => IsM3u(host.Type)).GroupBy(host => host.Url, StringComparer.Ordinal))
        {
            // Keep conflict history and fingerprints independent of playlist URL length.
            var playlist = sources.Key is { } url
                ? new M3uPlaylist(url.GetMD5(), new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(url)).AsSpan(0, 16)))
                : null;
            if (!hasUnknownPlaylist && playlist is not null && !importedPlaylists.Contains(playlist.ChannelIdPrefix)) continue;

            var caches = new List<(string HostId, ImportedM3uChannel[] Channels)>();
            var completePlaylist = true;
            foreach (var host in sources)
            {
                token.ThrowIfCancellationRequested();
                var channels = await ReadM3uCacheAsync(host, playlist, import, previousFiles, readFiles, token);
                if (channels == null)
                {
                    result.MissingTuner = true;
                    completePlaylist = false;
                    continue;
                }
                caches.Add((host.Id, channels.Where(channel => result.IncludesVisibleId(channel?.Id)).ToArray()));
            }

            if (caches.Count == 0) continue;
            if (completePlaylist && playlist is not null) result.MarkPlaylistComplete(playlist.Id);

            foreach (var (hostId, channels) in caches)
            {
                if (caches.Count == 1)
                {
                    foreach (var channel in channels)
                        result.Add(hostId, channel.Id, channel.ChannelGroup is { } group ? [group] : null,
                            playlist: playlist?.Id, completePlaylist: completePlaylist);
                    continue;
                }

                foreach (var station in channels.GroupBy(channel => channel.Id, StringComparer.Ordinal))
                    result.Add(hostId, station.Key, station.Select(channel => channel.ChannelGroup).OfType<string>(),
                        playlist: playlist?.Id, completePlaylist: completePlaylist);
            }
        }
        result.CheckForMissingM3uStations();
    }

    private static Guid? GetM3uPlaylistPrefix(string id)
    {
        const int HashLength = 32;
        // Jellyfin uses the playlist and stream URL hashes.
        return id.Length == M3uChannelIdPrefix.Length + (2 * HashLength) &&
            Guid.TryParseExact(id.AsSpan(M3uChannelIdPrefix.Length, HashLength), "N", out var playlist) &&
            Guid.TryParseExact(id.AsSpan(M3uChannelIdPrefix.Length + HashLength), "N", out _) ? playlist : null;
    }

    private async Task<ImportedM3uChannel[]?> ReadM3uCacheAsync(TunerHostInfo host, M3uPlaylist? playlist,
        GuideImportState? import, IReadOnlyDictionary<string, M3uFile>? previousFiles,
        Dictionary<string, M3uFile> readFiles, CancellationToken token)
    {
        if (string.IsNullOrEmpty(host.Id) || Path.GetFileName(host.Id) != host.Id) return null;
        // Prefer Jellyfin's native channel groups once available and keep this cache as a fallback.
        // https://github.com/jellyfin/jellyfin/pull/18770
        var path = Path.Combine(config.ApplicationPaths.CachePath, host.Id + "_channels");
        try
        {
            var cache = new FileInfo(path);
            if (!cache.Exists)
            {
                LogM3uCacheFailure(host.Id, "the cache file is missing or inaccessible");
                return null;
            }

            // Other Jellyfin operations can rewrite the cache without importing the lineup.
            var written = cache.LastWriteTimeUtc;
            if (import != null && (written.Ticks < import.StartedAt || written.Ticks > import.CompletedAt)) return null;
            var length = cache.Length;
            if (previousFiles?.GetValueOrDefault(path) is { } previous &&
                previous.Playlist == playlist && previous.WrittenAt == written && previous.Length == length)
            {
                readFiles[path] = previous;
                return previous.Channels;
            }

            var bytes = await File.ReadAllBytesAsync(path, token);
            cache.Refresh();
            if (!cache.Exists || cache.LastWriteTimeUtc != written || cache.Length != length) return null;
            var channels = ReadImportedChannels(bytes);
            readFiles[path] = new(written, length, channels, SHA256.HashData(bytes), playlist);
            return channels;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LogM3uCacheFailure(host.Id, ex is JsonException ? "the cache file could not be parsed" : "the cache file could not be read", ex);
            return null;
        }
    }

    private static M3uFingerprints? FingerprintM3uPlaylists(ILookup<Guid?, LiveTvChannel> importedPlaylists,
        ChannelGroupSnapshot? snapshot, IReadOnlyDictionary<string, M3uFile>? files, bool useCombined)
    {
        if (snapshot is null || files is not { Count: > 0 }) return null;
        // Unknown channel IDs cannot prove playlist ownership. Preserve the whole-lineup check for those IDs.
        if (useCombined || importedPlaylists.Contains(null))
            return snapshot.HasVerifiedLineup ? new(FingerprintM3u(importedPlaylists.SelectMany(playlist => playlist), files), null) : null;

        var fingerprints = new SortedDictionary<Guid, string>();
        foreach (var caches in files.GroupBy(file => file.Value.Playlist))
        {
            if (caches.Key is not { } playlist) continue;
            var channels = importedPlaylists[playlist.ChannelIdPrefix];
            if (channels.Any() && snapshot.HasVerifiedPlaylist(playlist.Id, channels.Select(channel => channel.ExternalId)))
                fingerprints.Add(playlist.ChannelIdPrefix, FingerprintM3u(channels, caches));
        }
        return fingerprints.Count > 0 ? new(null, fingerprints) : null;
    }

    private static string FingerprintM3u(IEnumerable<LiveTvChannel> channels, IEnumerable<KeyValuePair<string, M3uFile>> files)
    {
        // Bind the exact cache bytes to the imported stations, independently of result ordering.
        var data = new
        {
            Channels = channels.OrderBy(channel => channel.Id).Select(channel => new { channel.Id, channel.ExternalId }),
            Files = files.OrderBy(file => file.Key, StringComparer.Ordinal)
                .Select(file => new { Name = Path.GetFileName(file.Key), file.Value.Fingerprint })
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));
    }

    private string M3uFingerprintPath =>
        Path.Combine(config.ApplicationPaths.PluginConfigurationsPath, "Moonfin", "m3u-groups.sha256");

    private async Task<M3uFingerprints?> ReadM3uFingerprintsAsync(CancellationToken token)
    {
        try
        {
            var path = M3uFingerprintPath;
            if (!File.Exists(path)) return null;
            var contents = await File.ReadAllTextAsync(path, token);
            if (contents.Length == 64 && contents.All(Uri.IsHexDigit)) return new(contents, null);
            if (string.IsNullOrWhiteSpace(contents)) return null;
            var playlists = JsonSerializer.Deserialize<Dictionary<Guid, string>>(contents);
            return playlists is { Count: > 0 } ? new(null, playlists) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(ex, "Could not read the saved M3U cache fingerprints");
            return null;
        }
    }

    private async Task SaveM3uFingerprintsAsync(M3uFingerprints? fingerprints, CancellationToken token)
    {
        var fingerprint = fingerprints?.Combined ??
            (fingerprints?.Playlists is { } playlists ? JsonSerializer.Serialize(playlists) : string.Empty);
        if (_savedM3uFingerprint == fingerprint) return;
        token.ThrowIfCancellationRequested();
        try
        {
            var path = M3uFingerprintPath;
            if (fingerprint.Length == 0)
            {
                File.Delete(path);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, fingerprint, token);
            }
            _savedM3uFingerprint = fingerprint;
        }
        catch (DirectoryNotFoundException) when (fingerprint.Length == 0)
        {
            _savedM3uFingerprint = fingerprint;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not save the M3U cache fingerprint");
        }
    }

    private void LogM3uCacheFailure(string hostId, string reason, Exception? error = null)
    {
        // The M3U reader serializes cache reads, including a read that ran past its deadline.
        var level = _warnedM3uCacheFailures.Add(hostId) ? LogLevel.Warning : LogLevel.Debug;
        logger.Log(level, error, "Could not load the imported M3U lineup for tuner {HostId} because {Reason}", hostId, reason);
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

    private async Task ReadXtreamAsync(ChannelGroupSnapshot result, Func<bool> importCurrent, CancellationToken token)
    {
        try
        {
            var xtream = tuners.TunerHosts.FirstOrDefault(t => string.Equals(t.Type, "xtream-library", StringComparison.OrdinalIgnoreCase));
            if (xtream == null)
            {
                result.MissingTuner = true;
                return;
            }
            // Keep one provider call in flight, even if it takes time to honor cancellation.
            token.ThrowIfCancellationRequested();
            if (!importCurrent()) return;
            List<ChannelInfo> channels;
            try
            {
                channels = await xtream.GetChannels(!_refreshXtreamCache, token);
                _refreshXtreamCache = false;
            }
            finally
            {
                // The adapter can publish its cache even when the call fails or its result is discarded.
                _refreshXtreamCache |= !importCurrent() || token.IsCancellationRequested;
            }
            token.ThrowIfCancellationRequested();
            foreach (var channel in channels)
                result.Add(channel.TunerHostId, channel.Id, [channel.ChannelGroup]);
            // One provider can fail while the adapter still returns stations from others.
            if (result.HasUnobservedStations)
            {
                result.MissingTuner = true;
                _refreshXtreamCache = true;
            }
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            result.MissingTuner = true;
            logger.LogWarning("Could not read channel groups from Xtream Library");
        }
    }

    private static bool IsM3u(string type) => string.Equals(type, "m3u", StringComparison.OrdinalIgnoreCase);
    private static bool IsNativeXtreamChannel(string id) => id.StartsWith("xtream_", StringComparison.Ordinal);

    public void Dispose() => _guideImport.Dispose();

    private sealed record ChannelGroups(string ExternalId, string Name, string[] Groups, Guid? Playlist,
        bool Verified = true);

    private sealed record Snapshot(GuideImportState Import, IReadOnlyDictionary<Guid, ChannelGroups> Channels,
        bool RetryM3u, bool RetryXtream, IReadOnlyDictionary<string, M3uFile>? M3uFiles)
    {
        internal ChannelGroups? Find(Guid id, string externalId, string name, bool allowRename = false) =>
            Channels.TryGetValue(id, out var channel) && channel.ExternalId == externalId && (allowRename || channel.Name == name)
                ? channel : null;
    }

    private sealed record GuideImportState(long Generation, long CompletedAt, bool Ready, bool Successful, long StartedAt = 0)
    {
        public bool HasValidTimeWindow => StartedAt > 0 && StartedAt <= CompletedAt;
    }

    private sealed class GuideImportTracker : IDisposable
    {
        private readonly ITaskManager _tasks;
        private readonly object _lock = new();
        private long _generation;
        private TaskResult? _previousResult;
        private bool _previousResultKnown;
        private TaskResult? _completionEventResult;
        private volatile GuideImportState? _observed;

        public GuideImportTracker(ITaskManager tasks)
        {
            _tasks = tasks;
            tasks.TaskExecuting += OnTaskExecuting;
            tasks.TaskCompleted += OnTaskCompleted;
        }

        private IScheduledTaskWorker? FindGuideTask() =>
            _tasks.ScheduledTasks.FirstOrDefault(task => task.ScheduledTask.Key == RefreshGuideTaskKey);

        // Jellyfin can hold its history lock during a disk write. The viewer uses the worker's
        // last observation and the task's live state without taking either history lock.
        public bool IsSettled(GuideImportState published) =>
            _observed == published && Volatile.Read(ref _generation) == published.Generation &&
            FindGuideTask()?.State == TaskState.Idle;

        public GuideImportState State()
        {
            lock (_lock)
            {
                var import = FindGuideTask();
                if (import == null) return _observed = new(_generation, 0, true, false);
                var idle = import.State == TaskState.Idle;
                if (!TryReadResult(import, out var result)) return _observed = new(_generation, 0, false, false);

                // Jellyfin replaces the previous result object before writing history and raising
                // TaskCompleted. Use that identity through the idle gap, even if the write fails.
                var finished = _generation == 0 || (result != null && (_previousResultKnown
                    ? !ReferenceEquals(result, _previousResult)
                    : ReferenceEquals(result, _completionEventResult)));
                return _observed = new(_generation, result?.EndTimeUtc.Ticks ?? 0, idle && finished,
                    result?.Status == TaskCompletionStatus.Completed, result?.StartTimeUtc.Ticks ?? 0);
            }
        }

        public void PublishIfCurrent(GuideImportState expected, Action publish)
        {
            lock (_lock)
            {
                if (State() == expected) publish();
            }
        }

        private void OnTaskExecuting(object? sender, GenericEventArgs<IScheduledTaskWorker> args)
        {
            if (args.Argument.ScheduledTask.Key != RefreshGuideTaskKey) return;
            lock (_lock)
            {
                Interlocked.Increment(ref _generation);
                _previousResultKnown = TryReadResult(args.Argument, out _previousResult);
                _completionEventResult = null;
            }
        }

        private void OnTaskCompleted(object? sender, TaskCompletionEventArgs args)
        {
            if (args.Task?.ScheduledTask?.Key != RefreshGuideTaskKey) return;
            lock (_lock) _completionEventResult = args.Result;
        }

        private static bool TryReadResult(IScheduledTaskWorker task, out TaskResult? result)
        {
            try
            {
                result = task.LastExecutionResult;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result = null;
                return false;
            }
        }

        public void Dispose()
        {
            _tasks.TaskExecuting -= OnTaskExecuting;
            _tasks.TaskCompleted -= OnTaskCompleted;
        }
    }

    private sealed record M3uPlaylist(Guid ChannelIdPrefix, Guid Id);

    private sealed record M3uFingerprints(string? Combined, IReadOnlyDictionary<Guid, string>? Playlists);

    private sealed record M3uFile(DateTime WrittenAt, long Length, ImportedM3uChannel[] Channels,
        byte[] Fingerprint, M3uPlaylist? Playlist);

    private sealed record ImportedM3uChannel(string? Id, string? ChannelGroup);
}
