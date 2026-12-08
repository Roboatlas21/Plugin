using MediaBrowser.Model.Dto;
using Moonfin.LiveTv;
using Xunit;

namespace Moonfin.Tests;

public class ChannelGroupTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnresolvedIdsFollowTheViewersFinalChannelList(bool hasVisibleChannels)
    {
        var visible = new BaseItemDto { Id = Guid.NewGuid() };
        var resolved = new BaseItemDto { Id = Guid.NewGuid() };
        var hiddenId = Guid.NewGuid().ToString("N");
        var visibleId = visible.Id.ToString("N");
        var result = new ChannelGroupResult { PartialRequest = true, UnresolvedChannelIds = [hiddenId, visibleId] };

        result.SetChannels(hasVisibleChannels ? [visible, resolved] : []);

        Assert.Equal(hasVisibleChannels ? [visibleId] : Array.Empty<string>(), result.UnresolvedChannelIds);
        Assert.True(result.Partial);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyVisibleChannelConflictsKeepTheViewerLineupPartial(bool conflictIsVisible)
    {
        var channel = new BaseItemDto { Id = Guid.NewGuid() };
        var snapshot = new ChannelGroupSnapshot(["station"]);
        snapshot.Add(0, "A", "station", ["News"]);
        snapshot.Add(0, "B", "station", ["Sports"]);
        var result = new ChannelGroupResult();
        snapshot.AddVisibleChannelsTo(result, [(channel.Id.ToString("N"), "station")]);

        result.SetChannels(conflictIsVisible ? [channel] : []);

        Assert.Equal(conflictIsVisible, result.Partial);
        Assert.Empty(result.Groups);
        Assert.Empty(result.UnresolvedChannelIds!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AChannelWithoutAnExternalIdIsUnresolved(string? externalId)
    {
        var snapshot = new ChannelGroupSnapshot(Array.Empty<string>());
        var result = new ChannelGroupResult();

        snapshot.AddVisibleChannelsTo(result, [("viewer-channel", externalId!)]);

        Assert.True(result.Partial);
        Assert.Empty(result.Groups);
        Assert.Equal(["viewer-channel"], result.UnresolvedChannelIds);
    }

    [Fact]
    public void ConflictingTunersOnlyRecoverWhenTheExactStationReturns()
    {
        var known = new Dictionary<string, Guid?>(StringComparer.OrdinalIgnoreCase);
        var channels = new[] { ("c1", "same"), ("c2", "other"), ("c3", "untagged"), ("c4", "offline") };
        var ids = channels.Select(c => c.Item2).ToArray();
        ChannelGroupResult Read(ChannelGroupSnapshot snapshot) {
            snapshot.UpdateConflicts(known);
            var result = new ChannelGroupResult();
            snapshot.AddVisibleChannelsTo(result, channels);
            return result;
        }
        var mixed = new ChannelGroupSnapshot(ids);
        foreach (var host in new[] { "A", "B", "A" }) mixed.Add(1, host, "same", ["Sports"]);
        mixed.Add(2, "B", "other", ["Kids"]);
        mixed.Add(2, "B", "untagged", null);
        var first = Read(mixed);
        Assert.True(first.Partial);
        Assert.Equal("c2", Assert.Single(first.Groups).Key);
        Assert.Equal(["c4"], first.UnresolvedChannelIds);
        foreach (var returned in new string?[] { null, "SAME", "same" }) {
            var retry = new ChannelGroupSnapshot(ids);
            retry.Add(1, "B", returned, ["News"]);
            var result = Read(retry);
            Assert.DoesNotContain("c1", result.UnresolvedChannelIds!);
            if (returned == "same") Assert.Equal("News", Assert.Single(result.Groups["c1"]));
            else Assert.DoesNotContain("c1", result.Groups.Keys);
        }
        Assert.Empty(known);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void OnlyAnExactCompleteReadCanResolveAnUntrackedConflictAfterHistoryFills(bool missingTuner, bool stationReturned)
    {
        var known = new Dictionary<string, Guid?>(StringComparer.OrdinalIgnoreCase);
        var changed = new ChannelGroupSnapshot(["first", "second"]);
        var playlist = Guid.NewGuid();
        foreach (var id in new[] { "first", "second" })
        {
            changed.Add(0, "A", id, ["Sports"], playlist: playlist);
            changed.Add(0, "B", id, ["News"], playlist: playlist);
        }
        var exceededBudget = changed.UpdateConflicts(known, limit: 1);
        Assert.True(exceededBudget);
        Assert.Single(known);

        var tracked = Assert.Single(known.Keys);
        var channel = ("visible", Assert.Single(new[] { "first", "second" }.Except(known.Keys)));
        const string verifiedStation = "verified";
        var verified = new Dictionary<string, ChannelGroupSnapshot.Source>
        {
            [verifiedStation] = new(0, "B", verifiedStation, ["Sports"], null)
        };
        var snapshot = new ChannelGroupSnapshot([channel.Item2, verifiedStation, tracked]) { MissingTuner = missingTuner };
        snapshot.ReuseVerifiedGroups(verified, known);
        if (stationReturned) snapshot.Add(0, "B", channel.Item2, ["News"]);
        snapshot.Add(0, "A", tracked, ["Music"], playlist: playlist);
        snapshot.UpdateConflicts(known, exceededBudget, limit: 1);
        var result = new ChannelGroupResult();
        snapshot.AddVisibleChannelsTo(result, [channel, ("retained", verifiedStation), ("recovered", tracked)]);
        Assert.Equal(["Sports"], result.Groups["retained"]);
        Assert.Equal(["Music"], result.Groups["recovered"]);
        if (missingTuner || !stationReturned)
        {
            Assert.True(result.Partial);
            Assert.DoesNotContain("visible", result.Groups.Keys);
            Assert.Empty(result.UnresolvedChannelIds!);
        }
        else
        {
            Assert.False(result.Partial);
            Assert.Equal(["News"], result.Groups["visible"]);
        }
    }

    [Fact]
    public void AConflictSeenInAnotherPlaylistRequiresACompleteRead()
    {
        const string station = "shared";
        var original = Guid.NewGuid();
        var other = Guid.NewGuid();
        var known = new Dictionary<string, Guid?>(StringComparer.OrdinalIgnoreCase);
        var conflict = new ChannelGroupSnapshot([station]);
        conflict.Add(0, "first", station, ["Sports"], playlist: original);
        conflict.Add(0, "second", station, ["News"], playlist: original);
        conflict.UpdateConflicts(known);
        Assert.Equal(original, known[station]);

        var elsewhere = new ChannelGroupSnapshot([station]) { MissingTuner = true };
        elsewhere.Add(0, "elsewhere", station, ["Kids"], playlist: other);
        elsewhere.UpdateConflicts(known);

        foreach (var missingTuner in new[] { true, false })
        {
            var retry = new ChannelGroupSnapshot([station]) { MissingTuner = missingTuner };
            retry.Add(0, "first", station, ["News"], playlist: original);
            retry.UpdateConflicts(known);
            var result = new ChannelGroupResult();
            retry.AddVisibleChannelsTo(result, [("visible", station)]);

            Assert.Equal(missingTuner, result.Partial);
            if (missingTuner)
            {
                Assert.Empty(result.Groups);
                Assert.Empty(result.UnresolvedChannelIds!);
            }
            else Assert.Equal(["News"], result.Groups["visible"]);
        }
        Assert.Empty(known);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void TruncatedGroupsCannotResolveAStationConflict(int historyLimit)
    {
        const string station = "same";
        var known = new Dictionary<string, Guid?>(StringComparer.OrdinalIgnoreCase);
        var conflict = new ChannelGroupSnapshot([station]);
        conflict.Add(0, "A", station, ["Sports"]);
        conflict.Add(0, "B", station, ["News"]);
        var overflow = conflict.UpdateConflicts(known, limit: historyLimit);
        Assert.Equal(historyLimit == 0, overflow);

        var truncated = new ChannelGroupSnapshot([station]);
        truncated.Add(0, "A", station, Enumerable.Range(0, 257).Select(i => $"Group {i}"));
        truncated.UpdateConflicts(known, overflow, limit: historyLimit);
        var partial = new ChannelGroupResult();
        truncated.AddVisibleChannelsTo(partial, [("visible", station)]);
        Assert.True(partial.Partial);
        Assert.Empty(partial.Groups);
        Assert.Equal(historyLimit, known.Count);

        var complete = new ChannelGroupSnapshot([station]);
        complete.Add(0, "A", station, ["News"]);
        complete.UpdateConflicts(known, overflow, limit: historyLimit);
        var recovered = new ChannelGroupResult();
        complete.AddVisibleChannelsTo(recovered, [("visible", station)]);
        Assert.False(recovered.Partial);
        Assert.Equal(["News"], recovered.Groups["visible"]);
        Assert.Empty(known);
    }

    [Fact]
    public async Task WaitingViewersCanShareALargePartialReadWithoutPreventingARetry()
    {
        var reader = new ChannelGroupReader();
        var verified = Enumerable.Range(0, 60_000).Select(i => $"m3u_{i}").ToArray();
        var visible = verified.Append("m3u_offline").ToArray();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        async Task Read(ChannelGroupSnapshot snapshot, CancellationToken token)
        {
            reads++;
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            foreach (var id in verified) snapshot.Add(0, "local", id, null);
            snapshot.MissingTuner = true;
        }

        Task<ChannelGroupSnapshot> Request() => reader.GetAsync(visible, (1, 1), () => true, Read, default, reuseVerifiedImport: true);
        var first = Request();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var waiting = Request();
        release.SetResult();

        var results = await Task.WhenAll(first, waiting);
        Assert.Same(results[0], results[1]);
        Assert.Equal(1, reads);
        Assert.False((await Request()).HasVerifiedGroups);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task AWaitingViewerDoesNotReuseGroupsAfterAnotherReadFindsAConflict()
    {
        const string station = "m3u_shared";
        var reader = new ChannelGroupReader();
        var verified = Enumerable.Range(0, 60_000).Select(i => $"m3u_{i}").ToArray();
        var visible = verified.Append(station).ToArray();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task ReadInitial(ChannelGroupSnapshot snapshot, CancellationToken token)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            foreach (var id in verified) snapshot.Add(0, "first", id, null);
            snapshot.Add(0, "first", station, ["Old"], incomplete: true);
        }
        Task ReadConflict(ChannelGroupSnapshot snapshot, CancellationToken token)
        {
            snapshot.Add(0, "first", station, ["News"]);
            snapshot.Add(0, "second", station, ["Sports"]);
            return Task.CompletedTask;
        }

        var first = reader.GetAsync(visible, (1, 1), () => true, ReadInitial, default, reuseVerifiedImport: true);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var conflicting = reader.GetAsync([station, "m3u_other"], (1, 1), () => true, ReadConflict, default, reuseVerifiedImport: true);
        var waiting = reader.GetAsync(visible, (1, 1), () => true, ReadConflict, default, reuseVerifiedImport: true);
        release.SetResult();

        await Task.WhenAll(first, conflicting, waiting);
        var result = new ChannelGroupResult();
        (await waiting).AddVisibleChannelsTo(result, [("visible", station)]);
        Assert.True(result.Partial);
        Assert.Empty(result.Groups);
        Assert.Empty(result.UnresolvedChannelIds!);
    }
}
