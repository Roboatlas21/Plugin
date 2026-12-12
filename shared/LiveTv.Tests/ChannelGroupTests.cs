using Moonfin.LiveTv;
using Xunit;

namespace Moonfin.Tests;

public class ChannelGroupTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AChannelWithoutAnExternalIdHasNoVerifiedGroups(string? externalId)
    {
        var snapshot = new ChannelGroupSnapshot(Array.Empty<string>());

        Assert.Null(snapshot.GetVerifiedGroups(externalId));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void TruncatedGroupsCannotResolveAStationConflict(int historyLimit)
    {
        const string station = "same";
        var known = new Dictionary<string, Guid?>(StringComparer.OrdinalIgnoreCase);
        var conflict = new ChannelGroupSnapshot([station]);
        conflict.Add("A", station, ["Sports"]);
        conflict.Add("B", station, ["News"]);
        var overflow = conflict.UpdateConflicts(known, limit: historyLimit);
        Assert.Equal(historyLimit == 0, overflow);

        var truncated = new ChannelGroupSnapshot([station]);
        truncated.Add("A", station, Enumerable.Range(0, 257).Select(i => $"Group {i}"));
        truncated.UpdateConflicts(known, overflow, limit: historyLimit);
        Assert.Null(truncated.GetVerifiedGroups(station));
        Assert.Equal(historyLimit, known.Count);

        var complete = new ChannelGroupSnapshot([station]);
        complete.Add("A", station, ["News"]);
        complete.UpdateConflicts(known, overflow, limit: historyLimit);
        Assert.Equal(["News"], Assert.IsType<string[]>(complete.GetVerifiedGroups(station)));
        Assert.Empty(known);
    }

    [Fact]
    public async Task AReadFromAnOutdatedRefreshDiscardsGroupsAndConflicts()
    {
        var reader = new ChannelGroupReader();
        var limit = TimeSpan.FromSeconds(5);
        const string station = "m3u_news";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = true;
        var read = reader.ReadAsync([station], () => current, async (snapshot, token) =>
        {
            snapshot.Add("first", station, ["News"]);
            snapshot.Add("second", station, ["Sports"]);
            entered.SetResult();
            await release.Task.WaitAsync(token);
        }, default);

        try
        {
            await entered.Task.WaitAsync(limit);
            current = false;
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Null(await read.WaitAsync(limit));
        Assert.True(reader.PublishedConflicts.CanReusePreviousGroups(station));
    }

    [Fact]
    public async Task ConflictsFromACompletedSourceRemainProvisionalUntilPublication()
    {
        var reader = new ChannelGroupReader();
        const string station = "m3u_news";
        var snapshot = await reader.ReadAsync([station], () => true, (result, _) =>
        {
            result.Add("first", station, ["News"]);
            result.Add("second", station, ["Sports"]);
            return Task.CompletedTask;
        }, default);
        Assert.NotNull(snapshot);

        var staged = reader.StageConflicts(snapshot);

        Assert.False(staged.CanReusePreviousGroups(station));
        Assert.True(reader.PublishedConflicts.CanReusePreviousGroups(station));
        reader.PublishedConflicts = staged;
        Assert.False(reader.StageConflicts(null).CanReusePreviousGroups(station));
    }

    [Fact]
    public async Task ACancelledTunerReadKeepsTheNextRefreshFromStartingUntilItFinishes()
    {
        var reader = new ChannelGroupReader();
        const string station = "m3u_news";
        var limit = TimeSpan.FromSeconds(5);
        using var cancelled = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = reader.ReadAsync([station], () => true, async (snapshot, _) =>
        {
            entered.SetResult();
            await release.Task;
            snapshot.Add("first", station, ["News"]);
        }, cancelled.Token);

        Task<ChannelGroupSnapshot?> second;
        try
        {
            await entered.Task.WaitAsync(limit);
            cancelled.Cancel();
            second = reader.ReadAsync([station], () => true, (snapshot, _) =>
            {
                snapshot.Add("first", station, ["Sports"]);
                return Task.CompletedTask;
            }, default);
            Assert.False(second.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(limit));
        var completed = await second.WaitAsync(limit);
        Assert.NotNull(completed);
        Assert.Equal(["Sports"], Assert.IsType<string[]>(completed.GetVerifiedGroups(station)));
    }
}
