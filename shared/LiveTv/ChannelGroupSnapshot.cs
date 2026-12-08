using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Dto;

namespace Moonfin.LiveTv
{
    internal sealed class ChannelGroupResult
    {
        [JsonPropertyName("supported")] public bool Supported { get; private set; }
        [JsonPropertyName("partial")] public bool Partial { get; set; }
        [JsonIgnore]
        public Dictionary<string, string[]> Groups { get; } = new Dictionary<string, string[]>(StringComparer.Ordinal);
        [JsonPropertyName("channels")] public object[] Channels { get; private set; } = Array.Empty<object>();

        public void SetChannels(IEnumerable<BaseItemDto> channels)
        {
            var visibleChannels = channels.Select(channel =>
            {
                var id = channel.Id.ToString("N");
                return new
                {
                    Id = id, channel.Name, channel.ChannelNumber, channel.ServerId,
                    Type = Convert.ToString(channel.Type), MediaType = Convert.ToString(channel.MediaType),
                    channel.ImageTags, channel.UserData,
                    groups = Groups.TryGetValue(id, out var labels) ? labels : Array.Empty<string>()
                };
            }).ToArray();
            Channels = visibleChannels;
            Supported = visibleChannels.Any(channel => channel.groups.Length != 0);

            // Jellyfin applies the viewer's visibility rules when producing the channel DTOs.
            if (UnresolvedChannelIds is { Count: > 0 } unresolved)
            {
                var visibleIds = visibleChannels.Select(channel => channel.Id).ToHashSet(StringComparer.Ordinal);
                unresolved.RemoveAll(id => !visibleIds.Contains(id));
            }
        }

        // Include only IDs we couldn't match in a partial result.
        // The other channels were checked, even if they have no group.
        [JsonPropertyName("unresolvedChannelIds"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? UnresolvedChannelIds { get; set; }
    }

    internal sealed class ChannelGroupSnapshot
    {
        internal const int MaxSharedChannels = 100_000;
        private const int MaxGroupsPerChannel = 256;
        private readonly HashSet<string> _visibleIds;
        private readonly Dictionary<string, (int Adapter, string? HostId, string ExternalId, HashSet<string> Groups, Guid? Playlist)> _channels =
            new Dictionary<string, (int, string?, string, HashSet<string>, Guid?)>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Guid?> _ambiguous = new Dictionary<string, Guid?>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _incompleteGroups = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _reused = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public bool MissingTuner { get; set; }

        // A conflict confined to one M3U playlist can recover when that playlist has a complete read.
        public bool UpdateConflicts(Dictionary<string, Guid?> known, bool overflow = false, int limit = MaxSharedChannels)
        {
            if (known.Count != 0)
            {
                foreach (var id in _visibleIds)
                {
                    if (!known.TryGetValue(id, out var playlist)) continue;
                    if (!_reused.Contains(id) && _channels.TryGetValue(id, out var source) && source.ExternalId == id &&
                        (!MissingTuner || (playlist != null && playlist == source.Playlist && !_incompleteGroups.Contains(id))))
                        known.Remove(id);
                    else
                        _ambiguous.TryAdd(id, playlist);
                }
            }
            foreach (var (id, playlist) in _ambiguous)
            {
                if (known.TryGetValue(id, out var previousPlaylist))
                {
                    if (playlist != previousPlaylist) known[id] = null;
                }
                else if (known.Count < limit) known.Add(id, playlist);
                else overflow = true;
            }
            // Once history was dropped, a partial source read cannot rule out an old conflict.
            if (overflow && MissingTuner)
            {
                foreach (var id in _channels.Keys)
                    if (!_reused.Contains(id)) _ambiguous.TryAdd(id, null);
            }
            return overflow;
        }

        public ChannelGroupSnapshot(IEnumerable<string> visibleIds) =>
            _visibleIds = new HashSet<string>(visibleIds, StringComparer.OrdinalIgnoreCase);

        public bool Covers(IEnumerable<string> visibleIds) => _visibleIds.IsSupersetOf(visibleIds);

        public int ChannelCount => _visibleIds.Count;

        public bool CanShare => ChannelCount <= MaxSharedChannels;

        public bool IncludesVisibleId(string? id) =>
            !string.IsNullOrEmpty(id) && _visibleIds.Contains(id) && !_reused.Contains(id);

        public bool HasVerifiedGroups => _visibleIds.All(IsVerified);

        private bool IsVerified(string id) => !_ambiguous.ContainsKey(id) && !_incompleteGroups.Contains(id) &&
            _channels.TryGetValue(id, out var source) && source.ExternalId == id;

        public ChannelGroupSnapshot? NewlyVerifiedGroups()
        {
            if (_reused.Count == 0 && HasVerifiedGroups) return this;

            // Keep only new verified stations so a partial read can retry the remaining IDs.
            var verified = new ChannelGroupSnapshot(_visibleIds.Where(id => !_reused.Contains(id) && IsVerified(id)));
            if (verified.ChannelCount == 0) return null;
            foreach (var id in verified._visibleIds)
                verified._channels.Add(id, _channels[id]);
            return verified;
        }

        public void ReuseVerifiedGroups(IEnumerable<ChannelGroupSnapshot> snapshots, Dictionary<string, Guid?> conflicts)
        {
            foreach (var id in _visibleIds)
            {
                if (conflicts.ContainsKey(id)) continue;
                foreach (var snapshot in snapshots)
                {
                    if (!snapshot._channels.TryGetValue(id, out var source) || source.ExternalId != id) continue;
                    _channels.Add(id, source);
                    _reused.Add(id);
                    break;
                }
            }
        }

        public void Add(int adapter, string? hostId, string? externalId, IEnumerable<string>? labels, bool incomplete = false,
            Guid? playlist = null)
        {
            if (externalId == null || !IncludesVisibleId(externalId)) return;
            if (_ambiguous.TryGetValue(externalId, out var conflictingPlaylist))
            {
                if (conflictingPlaylist != playlist) _ambiguous[externalId] = null;
                return;
            }
            if (!_channels.TryGetValue(externalId, out var source))
            {
                source = (adapter, hostId, externalId, new HashSet<string>(StringComparer.Ordinal), playlist);
                _channels.Add(externalId, source);
            }
            else if (source.Adapter != adapter || source.HostId != hostId || source.ExternalId != externalId)
            {
                // Two complete M3U caches for the same playlist may agree on the exact station.
                var samePlaylist = playlist != null && source.Adapter == adapter && source.ExternalId == externalId && source.Playlist == playlist;
                if (!incomplete && !_incompleteGroups.Contains(externalId) && samePlaylist &&
                    source.Groups.SetEquals((labels ?? Array.Empty<string>()).Where(label => !string.IsNullOrWhiteSpace(label)).Select(label => label.Trim())))
                    return;
                _channels.Remove(externalId);
                _ambiguous.Add(externalId, samePlaylist ? playlist : null);
                return;
            }

            if (incomplete) _incompleteGroups.Add(externalId);
            if (labels == null) return;
            foreach (var label in labels)
            {
                if (string.IsNullOrWhiteSpace(label)) continue;
                var name = label.Trim();
                if (source.Groups.Count == MaxGroupsPerChannel && !source.Groups.Contains(name))
                {
                    _incompleteGroups.Add(externalId);
                    continue;
                }
                source.Groups.Add(name);
            }
        }

        public void AddVisibleChannelsTo(ChannelGroupResult result, IEnumerable<(string ClientId, string ExternalId)> channels)
        {
            foreach (var channel in channels)
            {
                if (string.IsNullOrEmpty(channel.ExternalId) || _ambiguous.ContainsKey(channel.ExternalId) ||
                    !_channels.TryGetValue(channel.ExternalId, out var source) || source.ExternalId != channel.ExternalId)
                {
                    // The tuner may return no channels after losing its cache.
                    result.Partial = true;
                    result.UnresolvedChannelIds ??= new List<string>();
                    // A duplicate channel ID has no safe group. Only a missing tuner result
                    // can reuse the viewer's previous group.
                    if (!_ambiguous.ContainsKey(channel.ExternalId))
                        result.UnresolvedChannelIds.Add(channel.ClientId);
                    continue;
                }
                if (_incompleteGroups.Contains(channel.ExternalId))
                {
                    result.Partial = true;
                    (result.UnresolvedChannelIds ??= new List<string>()).Add(channel.ClientId);
                }
                if (source.Groups.Count > 0)
                    result.Groups[channel.ClientId] = source.Groups.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            }
        }
    }

    // Overlapping requests can share a tuner read if it covers their channels.
    internal sealed class ChannelGroupReader
    {
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1);
        private readonly Dictionary<string, Guid?> _conflicts = new Dictionary<string, Guid?>(StringComparer.OrdinalIgnoreCase);
        private bool _conflictHistoryOverflow;
        private readonly Queue<ChannelGroupSnapshot> _verifiedReads = new();
        private ChannelGroupSnapshot? _lastRead;
        private (long Generation, long CompletedAt)? _lastImport;
        private (long Generation, long CompletedAt)? _verifiedImport;
        private int _verifiedChannelCount;

        public async Task<ChannelGroupSnapshot> GetAsync(
            IEnumerable<string> visibleIds, (long Generation, long CompletedAt)? import, Func<bool> importCurrent,
            Func<ChannelGroupSnapshot, CancellationToken, Task> read, CancellationToken token, bool reuseVerifiedImport = false)
        {
            var previous = Volatile.Read(ref _lastRead);
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                if (!importCurrent()) return new ChannelGroupSnapshot(visibleIds);
                if (reuseVerifiedImport)
                {
                    if (_verifiedImport != import)
                    {
                        _verifiedReads.Clear();
                        _verifiedChannelCount = 0;
                        _verifiedImport = import;
                    }
                    var verified = _verifiedReads.FirstOrDefault(snapshot => snapshot.Covers(visibleIds));
                    if (verified != null) return verified;
                }
                if (_lastRead != null && _lastRead != previous && _lastImport == import && _lastRead.Covers(visibleIds))
                    return _lastRead;
                var current = new ChannelGroupSnapshot(visibleIds);
                if (reuseVerifiedImport && _verifiedReads.Count > 0)
                {
                    current.ReuseVerifiedGroups(_verifiedReads, _conflicts);
                    if (current.HasVerifiedGroups) return current;
                }
                await read(current, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!importCurrent()) return new ChannelGroupSnapshot(visibleIds);
                _conflictHistoryOverflow = current.UpdateConflicts(_conflicts, _conflictHistoryOverflow);
                // Retain several known lineups without increasing the shared channel budget.
                var verifiedGroups = reuseVerifiedImport && import is { CompletedAt: > 0 } && current.CanShare
                    ? current.NewlyVerifiedGroups() : null;
                if (verifiedGroups != null)
                {
                    while (_verifiedReads.Count >= 8 || _verifiedChannelCount + verifiedGroups.ChannelCount > ChannelGroupSnapshot.MaxSharedChannels)
                        _verifiedChannelCount -= _verifiedReads.Dequeue().ChannelCount;
                    _verifiedReads.Enqueue(verifiedGroups);
                    _verifiedChannelCount += verifiedGroups.ChannelCount;
                }
                _lastImport = import;
                var share = ReferenceEquals(current, verifiedGroups) || _verifiedChannelCount + current.ChannelCount <= ChannelGroupSnapshot.MaxSharedChannels;
                Volatile.Write(ref _lastRead, share ? current : null);
                return current;
            }
            finally { _gate.Release(); }
        }
    }
}
