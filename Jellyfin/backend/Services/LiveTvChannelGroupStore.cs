using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Moonfin.Server.Services;

public sealed class LiveTvChannelGroupStore
{
    internal sealed record Channel(string ExternalId, string Name, string[] Groups);

    internal sealed record Snapshot(long CompletedAt, Dictionary<Guid, Channel> Channels,
        bool RetryM3u = false, bool RetryXtream = false)
    {
        public long StartedAt { get; init; }
        internal bool FromDisk { get; init; }
        internal long Generation { get; init; }

        internal bool CanUsePreviousGroups(bool xtream) => !FromDisk || !(xtream ? RetryXtream : RetryM3u);

        internal Channel? Find(Guid id, string externalId, string name) =>
            Channels.TryGetValue(id, out var channel) && channel != null && channel.ExternalId == externalId &&
            channel.Name == name && channel.Groups != null ? channel : null;

        internal bool MatchesImport(long startedAt, long completedAt, long generation) =>
            StartedAt == startedAt && CompletedAt == completedAt && (FromDisk ? StartedAt > 0 : Generation == generation);

        internal bool Matches(Snapshot previous) => StartedAt == previous.StartedAt && CompletedAt == previous.CompletedAt &&
            RetryM3u == previous.RetryM3u && RetryXtream == previous.RetryXtream &&
            Channels.Count == previous.Channels.Count &&
            Channels.All(entry => previous.Find(entry.Key, entry.Value.ExternalId, entry.Value.Name) is { } saved &&
                entry.Value.Groups.AsSpan().SequenceEqual(saved.Groups));
    }

    private readonly string _path;
    private readonly ILogger<LiveTvChannelGroupStore> _logger;
    private readonly Func<string, string, bool, CancellationToken, Task> _writeSnapshot;
    private readonly Lazy<Snapshot?> _fromDisk;
    private Snapshot? _current;
    private Snapshot? _pendingWrite;
    private bool _preserveBackup;

    public LiveTvChannelGroupStore(string path, ILogger<LiveTvChannelGroupStore> logger)
        : this(path, logger, WriteSnapshotAsync)
    {
    }

    internal LiveTvChannelGroupStore(string path, ILogger<LiveTvChannelGroupStore> logger,
        Func<string, string, bool, CancellationToken, Task> writeSnapshot)
    {
        _path = path;
        _logger = logger;
        _writeSnapshot = writeSnapshot;
        _fromDisk = new(ReadFromDisk);
    }

    internal Snapshot? Current => Volatile.Read(ref _current) ?? _fromDisk.Value;

    private Snapshot? ReadFromDisk()
    {
        static Snapshot? Parse(string json)
        {
            var snapshot = JsonSerializer.Deserialize<Snapshot>(json);
            return snapshot is { CompletedAt: > 0, Channels: not null } &&
                snapshot.Channels.Values.All(channel => channel?.Groups is { } labels &&
                    !string.IsNullOrWhiteSpace(channel.ExternalId) && labels.All(label => label is not null)) ? snapshot : null;
        }

        if (AtomicFile.TryReadAndParse(_path, Parse, out var current)) return current with { FromDisk = true };
        if (!AtomicFile.TryReadAndParse(AtomicFile.BackupPath(_path), Parse, out var backup)) return null;

        // A newer snapshot may have rejected the backup's groups. Keep the guide available while
        // the worker verifies them, without promoting the stale labels to the primary file.
        _preserveBackup = true;
        return new(backup.CompletedAt, [], RetryM3u: true, RetryXtream: true) { FromDisk = true, StartedAt = backup.StartedAt };
    }

    // The refresh loop publishes in memory and the persistence loop saves the latest pending snapshot.
    internal void Publish(Snapshot snapshot, bool persist)
    {
        Volatile.Write(ref _current, snapshot);
        if (persist) Volatile.Write(ref _pendingWrite, snapshot);
    }

    internal async Task PersistAsync(CancellationToken token)
    {
        if (Volatile.Read(ref _pendingWrite) is not { } snapshot) return;

        try
        {
            token.ThrowIfCancellationRequested();
            await _writeSnapshot(_path, JsonSerializer.Serialize(snapshot), _preserveBackup, token);
            _preserveBackup = false;
            Interlocked.CompareExchange(ref _pendingWrite, null, snapshot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not save Jellyfin Live TV channel groups");
        }
    }

    internal static Task WriteSnapshotAsync(string path, string json, bool preserveBackup, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return AtomicFile.WriteAllTextAsync(path, json, preserveBackup, token);
    }
}
