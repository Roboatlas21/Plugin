using System.Threading.Channels;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Moonfin.Server.Services;

public sealed class LiveTvChannelGroupsSnapshotWorker(LiveTvChannelGroupsService groups, LiveTvChannelGroupStore store, ITaskManager tasks,
    IHostApplicationLifetime lifetime, ILogger<LiveTvChannelGroupsSnapshotWorker> logger) : BackgroundService
{
    internal TimeSpan ReconcileInterval { get; init; } = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var refreshes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { SingleReader = true });
        var writes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { SingleReader = true });

        void OnTaskCompleted(object? sender, TaskCompletionEventArgs args)
        {
            if (args.Task?.ScheduledTask?.Key == LiveTvChannelGroupsService.RefreshGuideTaskKey &&
                args.Result?.Status == TaskCompletionStatus.Completed)
                refreshes.Writer.TryWrite(true);
        }

        // Reconcile missed events and retry incomplete reads or writes.
        await using var reconcile = new Timer(_ =>
        {
            refreshes.Writer.TryWrite(true);
            writes.Writer.TryWrite(true);
        });
        tasks.TaskCompleted += OnTaskCompleted;
        using var startup = lifetime.ApplicationStarted.Register(() =>
        {
            refreshes.Writer.TryWrite(true);
            reconcile.Change(ReconcileInterval, ReconcileInterval);
        });
        try
        {
            await Task.WhenAll(
                ProcessAsync(refreshes.Reader, async token =>
                {
                    await groups.RefreshSnapshotAsync(token);
                    writes.Writer.TryWrite(true);
                }, "Could not update the Jellyfin Live TV channel group snapshot", stoppingToken),
                ProcessAsync(writes.Reader, store.PersistAsync, "Could not save Jellyfin Live TV channel groups", stoppingToken));
        }
        finally
        {
            tasks.TaskCompleted -= OnTaskCompleted;
        }
    }

    private async Task ProcessAsync(ChannelReader<bool> signals, Func<CancellationToken, Task> action,
        string failureMessage, CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var signal in signals.ReadAllAsync(stoppingToken))
            {
                // A filesystem call can block synchronously, even during an async snapshot save.
                var work = Task.Run(() => action(stoppingToken), stoppingToken);
                try
                {
                    await work.WaitAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    _ = work.ContinueWith(failed => logger.LogDebug(failed.Exception, "{Message}", failureMessage),
                        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    break;
                }
                catch (Exception ex)
                {
                    if (!stoppingToken.IsCancellationRequested)
                        logger.LogWarning(ex, "{Message}", failureMessage);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
