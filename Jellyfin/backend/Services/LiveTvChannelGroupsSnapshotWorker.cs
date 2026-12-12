using System.Threading.Channels;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Moonfin.Server.Services;

public sealed class LiveTvChannelGroupsSnapshotWorker(LiveTvChannelGroupsService groups, ITaskManager tasks,
    IHostApplicationLifetime lifetime, ILogger<LiveTvChannelGroupsSnapshotWorker> logger) : BackgroundService
{
    internal TimeSpan ReconcileInterval { get; init; } = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var refreshes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { SingleReader = true });

        void OnTaskCompleted(object? sender, TaskCompletionEventArgs args)
        {
            if (args.Task?.ScheduledTask?.Key == LiveTvChannelGroupsService.RefreshGuideTaskKey &&
                args.Result?.Status == TaskCompletionStatus.Completed)
                refreshes.Writer.TryWrite(true);
        }

        // Reconcile missed events and retry incomplete reads or writes.
        await using var reconcile = new Timer(_ => refreshes.Writer.TryWrite(true));
        tasks.TaskCompleted += OnTaskCompleted;
        using var startup = lifetime.ApplicationStarted.Register(() =>
        {
            refreshes.Writer.TryWrite(true);
            reconcile.Change(ReconcileInterval, ReconcileInterval);
        });
        try
        {
            await foreach (var signal in refreshes.Reader.ReadAllAsync(stoppingToken))
            {
                // A filesystem call can block synchronously, even during an async snapshot save.
                var refresh = Task.Run(() => groups.SaveRefreshSnapshotAsync(stoppingToken), stoppingToken);
                try
                {
                    await refresh.WaitAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    _ = refresh.ContinueWith(failed => logger.LogDebug(failed.Exception, "Could not finish saving Live TV channel groups"),
                        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    break;
                }
                catch (Exception ex)
                {
                    if (!stoppingToken.IsCancellationRequested)
                        logger.LogWarning(ex, "Could not update the Jellyfin Live TV channel group snapshot");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            tasks.TaskCompleted -= OnTaskCompleted;
        }
    }
}
