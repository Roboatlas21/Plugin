using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Moonfin.Server.Services;

public sealed class LiveTvChannelGroupStore
{
    internal sealed record Channel(string ExternalId, string Name, string[] Groups);

    internal sealed record Snapshot(long CompletedAt, Dictionary<Guid, Channel> Channels)
    {
        internal Channel? Find(Guid id, string externalId, string name) =>
            Channels.TryGetValue(id, out var channel) && channel != null && channel.ExternalId == externalId &&
            channel.Name == name && channel.Groups != null ? channel : null;
    }

    private readonly string _path;
    private readonly ILogger<LiveTvChannelGroupStore> _logger;
    private readonly Lazy<Snapshot?> _fromDisk;
    private Snapshot? _current;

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

    // The refresh worker is the only writer. Requests can keep reading the old immutable snapshot.
    internal async Task SaveAsync(Snapshot snapshot, CancellationToken token)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await AtomicFile.WriteAllTextAsync(_path, JsonSerializer.Serialize(snapshot), token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not save Jellyfin Live TV channel groups");
        }

        Volatile.Write(ref _current, snapshot);
    }
}
