using MediaBrowser.Common;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Tasks;
using Moonfin.Xtream;

namespace Emby.Plugins.Moonfin.Services;

internal sealed class XtreamIntegration : IXtreamLiveTv, IDisposable
{
    private readonly XtreamStore _store;
    private readonly XtreamClient _client = new();
    private readonly IApplicationHost _host;
    private readonly ILiveTvManager _tv;
    private XtreamChannel Channel => _host.Resolve<IChannelManager>().GetChannel<XtreamChannel>();

    public XtreamIntegration(XtreamStore store, IApplicationHost host, ILiveTvManager tv)
    {
        _store = store;
        _host = host;
        _tv = tv;
        Sync = new XtreamSync(store, _client, this);
    }

    internal XtreamSync Sync { get; }
    internal XtreamCatalogue Catalogue => new(_store, _client, Channel);
    public void Dispose() => _client.Dispose();

    public async Task Configure(string playlist, string guide, bool live, bool epg, CancellationToken ct)
    {
        var options = (LiveTvOptions)_host.Resolve<IServerConfigurationManager>().GetConfiguration("livetv");
        var host = options.TunerHosts.FirstOrDefault(i => i.Type == "m3u" && i.Url == playlist);
        var provider = options.ListingProviders.FirstOrDefault(i => i.Type == "xmltv" && i.Path == guide);
        if (!epg && provider != null) _tv.DeleteListingsProvider(provider.Id);
        if (!live)
        {
            if (host != null) await _tv.DeleteTunerHost(host.Id).ConfigureAwait(false);
            return;
        }

        host ??= new TunerHostInfo { Type = "m3u", Url = playlist, FriendlyName = "Moonbase Xtream" };
        var saved = await _tv.SaveTunerHost(host, ct).ConfigureAwait(false);
        if (epg)
        {
            provider ??= new ListingsProviderInfo { Type = "xmltv", Path = guide, Name = "Moonbase Xtream" };
            provider.EnableAllTuners = false;
            provider.EnabledTuners = [saved.Id];
            await _tv.SaveListingProvider(provider, false, false, ct).ConfigureAwait(false);
        }
    }
}

public sealed class XtreamRefreshTask : IScheduledTask
{
    public string Name => "Refresh Xtream live TV and guide";
    public string Key => "MoonfinXtreamRefresh";
    public string Description => "Update the Moonbase playlist and XMLTV file, then refresh Emby Live TV.";
    public string Category => "Moonfin";

    public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
    {
        if (PluginServices.Xtream is not { } integration) return;
        try { await integration.Sync.Run(null, cancellationToken).ConfigureAwait(false); }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new XtreamError("Xtream refresh failed. Check the connection in Moonbase Live TV settings.");
        }
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
        [new TaskTriggerInfo { Type = TaskTriggerInfo.TriggerDaily, TimeOfDayTicks = TimeSpan.FromHours(3).Ticks }];
}
