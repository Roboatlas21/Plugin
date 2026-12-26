using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Tasks;
using Moonfin.Server.Helpers;
using Moonfin.Xtream;

namespace Moonfin.Server.Services;

public sealed class JellyfinXtreamLiveTv(IServerConfigurationManager config,
    ITunerHostManager tuners, IListingsManager listings, ITaskManager tasks) : IXtreamLiveTv
{
    public async Task Configure(string playlist, string guide, bool live, bool epg, CancellationToken ct)
    {
        // The private file paths also identify our entries if the user removes one in Jellyfin.
        var options = (LiveTvOptions)config.GetConfiguration("livetv");
        var host = options.TunerHosts.FirstOrDefault(i => i.Type == "m3u" && i.Url == playlist);
        var provider = options.ListingProviders.FirstOrDefault(i => i.Type == "xmltv" && i.Path == guide);
        if (!epg && provider != null) listings.DeleteListingsProvider(provider.Id);
        if (!live)
        {
            if (host != null)
            {
                // 10.11 removes tuners through the configuration manager. 12 moved it to the tuner manager.
                if (typeof(ITunerHostManager).GetMethod("DeleteTunerHost") is { } remove)
                    remove.Invoke(tuners, [host.Id]);
                else
                {
                    options = (LiveTvOptions)config.GetConfiguration("livetv");
                    options.TunerHosts = options.TunerHosts.Where(t => t.Id != host.Id).ToArray();
                    config.SaveConfiguration("livetv", options);
                    var refresh = tasks.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask.Key == "RefreshGuide");
                    if (refresh != null) tasks.QueueScheduledTask(refresh.ScheduledTask, new TaskOptions());
                }
            }
            return;
        }

        host ??= new TunerHostInfo { Type = "m3u", Url = playlist, FriendlyName = "Moonbase Xtream", AllowStreamSharing = true };
        var saved = await tuners.SaveTunerHost(host, !epg);
        if (epg)
        {
            provider ??= new ListingsProviderInfo { Type = "xmltv", Path = guide };
            provider.EnableAllTuners = false;
            provider.EnabledTuners = [saved.Id];
            await listings.SaveListingProvider(provider, false, false);
        }
    }
}

public sealed class XtreamRefreshTask(XtreamSync sync) : IScheduledTask
{
    public string Name => "Refresh Xtream live TV and guide";
    public string Key => "MoonfinXtreamRefresh";
    public string Description => "Update the Moonbase playlist and XMLTV file, then refresh Jellyfin Live TV.";
    public string Category => "Moonfin";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        try { await sync.Run(null, cancellationToken); }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new XtreamError("Xtream refresh failed. Check the connection in Moonbase Live TV settings.");
        }
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
        [TaskTriggers.Daily(TimeSpan.FromHours(3))];
}
