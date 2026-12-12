using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Moonfin.Server.Services;

public sealed class LiveTvChannelGroupStore
{
    internal sealed record Channel(string ExternalId, string Name, string[] Groups);

    internal sealed record Snapshot(long CompletedAt, Dictionary<Guid, Channel> Channels,
        bool RetryM3u = false, bool RetryXtream = false)
    {
        internal Channel? Find(Guid id, string externalId, string name) =>
            Channels.TryGetValue(id, out var channel) && channel != null && channel.ExternalId == externalId &&
            channel.Name == name && channel.Groups != null ? channel : null;

        internal bool Matches(Snapshot previous) => CompletedAt == previous.CompletedAt &&
            RetryM3u == previous.RetryM3u && RetryXtream == previous.RetryXtream &&
            Channels.Count == previous.Channels.Count &&
            Channels.All(entry => previous.Find(entry.Key, entry.Value.ExternalId, entry.Value.Name) is { } saved &&
                entry.Value.Groups.AsSpan().SequenceEqual(saved.Groups));
    }

    private readonly string _path;
    private readonly ILogger<LiveTvChannelGroupStore> _logger;
    private readonly Lazy<Snapshot?> _fromDisk;
    private Snapshot? _current;
    private Snapshot? _pendingWrite;

    public LiveTvChannelGroupStore(string path, ILogger<LiveTvChannelGroupStore> logger)
    {
        _path = path;
        _logger = logger;
        _fromDisk = new(() => AtomicFile.ReadWithRecovery(_path, json =>
        {
            var snapshot = JsonSerializer.Deserialize<Snapshot>(json);
            return snapshot is { CompletedAt: > 0, Channels: not null } ? snapshot : null;
        }));
    }

    internal Snapshot? Current => Volatile.Read(ref _current) ?? _fromDisk.Value;

    // The refresh worker is the only writer. Requests can read the published snapshot during disk I/O.
    internal void Publish(Snapshot snapshot)
    {
        _pendingWrite = snapshot;
        Volatile.Write(ref _current, snapshot);
    }

    internal async Task PersistAsync(CancellationToken token)
    {
        if (_pendingWrite is not { } snapshot) return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await AtomicFile.WriteAllTextAsync(_path, JsonSerializer.Serialize(snapshot), token);
            _pendingWrite = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not save Jellyfin Live TV channel groups");
        }
    }
}
