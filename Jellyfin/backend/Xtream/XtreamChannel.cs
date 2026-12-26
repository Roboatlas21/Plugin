using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.DependencyInjection;
using Moonfin.Server.Helpers;
using Moonfin.Xtream;

namespace Moonfin.Server.Services;

/// <summary>Jellyfin stores the items people use. Catalogue reads never enumerate this channel through Jellyfin.</summary>
public sealed partial class XtreamChannel(IServiceProvider services, XtreamStore store) : IChannel, IRequiresMediaInfoCallback, IXtreamChannel
{
    // Resolving IChannelManager while Jellyfin discovers its channels would create a DI cycle.
    private ILibraryManager Library => services.GetRequiredService<ILibraryManager>();
    private IChannelManager Channels => services.GetRequiredService<IChannelManager>();
    private readonly AsyncLocal<Insertion?> _insertion = new();
    private sealed record Insertion(Guid Parent, ChannelItemInfo Child, string Version);
    private Guid _root;
    public string DataVersion => _insertion.Value?.Version ?? "1";
    public string? HomePageUrl => null;
    public bool IsEnabledFor(string userId) => false;
    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        MediaTypes = [ChannelMediaType.Video],
        ContentTypes = [ChannelMediaContentType.Movie, ChannelMediaContentType.Episode]
    };

    private async Task<Guid> Root(CancellationToken ct)
    {
        if (_root != Guid.Empty) return _root;
        var result = await Channels.GetChannelsInternalAsync(new ChannelQuery());
        ct.ThrowIfCancellationRequested();
        var channel = result.Items.SingleOrDefault(i => i.Name == Name)
            ?? throw new XtreamError("The Moonbase channel is unavailable. Refresh Internet Channels in Jellyfin.");
        return _root = channel.Id;
    }

    private IReadOnlyList<BaseItem> Children(Guid parent) => Library.GetItemsResult(new InternalItemsQuery
    {
        ParentId = parent, GroupByPresentationUniqueKey = false, Recursive = false, EnableTotalRecordCount = false
    }).Items;

    private IReadOnlyList<BaseItem> Entries(Guid channel, string? key = null) => Library.GetItemsResult(new InternalItemsQuery
    {
        ChannelIds = [channel], ExternalId = key, GroupByPresentationUniqueKey = false, EnableTotalRecordCount = false
    }).Items;

    private async Task<Dictionary<string, VodItem>> ReadIndex(XtreamSettings cfg, CancellationToken ct,
        Guid? savedFor = null, bool resume = false)
    {
        var root = await Root(ct);
        IReadOnlyList<BaseItem> entries;
        if (savedFor is { } userId)
        {
            var user = UserReflection.ResolveUser(services, userId);
            var query = new InternalItemsQuery
            {
                ChannelIds = [root], GroupByPresentationUniqueKey = false, EnableTotalRecordCount = false,
                IsResumable = resume ? true : null, IsFavorite = resume ? null : true
            };
            if (user == null || !UserReflection.ApplyUser(query, user)) throw new XtreamError("Unknown user.");
            entries = Library.GetItemsResult(query).Items;
        }
        else entries = Entries(root);
        return IndexRows(entries, cfg.Prefix);
    }

    private async Task<BaseItem> Ensure(Guid parent, ChannelItemInfo item, CancellationToken ct)
    {
        BaseItem? Find() => Entries(_root, item.Id).SingleOrDefault(i => i.ExternalId == item.Id && i.ParentId == parent);
        if (Find() is { } existing) return existing;
        // A fresh version bypasses Jellyfin's three-hour folder cache for this request only.
        _insertion.Value = new(parent, item, Guid.NewGuid().ToString("N"));
        try
        {
            await Channels.GetChannelItemsInternal(new InternalItemsQuery
            {
                ChannelIds = [_root], ParentId = parent, GroupByPresentationUniqueKey = false, EnableTotalRecordCount = false
            }, new Progress<double>(), ct);
        }
        finally { _insertion.Value = null; }
        return Find() ?? throw new XtreamError("Jellyfin could not create this item.");
    }

    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken ct)
    {
        var root = await Root(ct);
        var parent = string.IsNullOrEmpty(query.FolderId) ? root :
            Entries(root, query.FolderId).Single(i => i.ExternalId == query.FolderId).Id;

        // Jellyfin deletes omitted siblings. Read the complete folder across accounts, including
        // inactive providers. Fail closed on an unexpected row instead of returning a partial list.
        var items = new List<ChannelItemInfo>();
        foreach (var row in Children(parent))
        {
            ct.ThrowIfCancellationRequested();
            if (row.ParentId != parent) continue;
            if (row.ChannelId != root || string.IsNullOrEmpty(row.ExternalId))
                throw new InvalidOperationException("Unexpected Xtream folder entry");
            items.Add(Restore(row));
        }

        // Jellyfin can also ask for another folder in the same execution context.
        if (_insertion.Value is { } add && add.Parent == parent && items.All(i => i.Id != add.Child.Id))
            items.Add(add.Child);
        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    private XtreamSettings Current => store.Current;
    private static string Id(BaseItem row) => row.Id.ToString("N");
    private static string Extension(BaseItem row) => XtreamJson.Format(Path.GetExtension(row.Path)?.TrimStart('.') ?? "");
    private static void Configure(ChannelItemInfo info)
    {
        if (info.MediaSources?.FirstOrDefault() is { } source) source.SupportsProbing = false;
    }

    private async Task<BaseItem?> FindMedia(string id, CancellationToken ct) =>
        Entries(await Root(ct), id).SingleOrDefault(i => i.ExternalId == id);

    private async Task<string> Insert(ChannelItemInfo[] path, CancellationToken ct)
    {
        var parent = await Root(ct);
        foreach (var item in path) parent = (await Ensure(parent, item, ct)).Id;
        return parent.ToString("N");
    }

    private async Task Prepare(BaseItem item, MediaSourceInfo source, CancellationToken ct)
    {
        source.IsInfiniteStream = false;
        try
        {
            var probe = await services.GetRequiredService<IMediaEncoder>().GetMediaInfo(new MediaInfoRequest
            {
                MediaSource = source, MediaType = DlnaProfileType.Video
            }, ct);
            source.MediaStreams = probe.MediaStreams;
            source.Bitrate = probe.Bitrate;
            source.RunTimeTicks ??= probe.RunTimeTicks;
            if (item.RunTimeTicks == null && source.RunTimeTicks > 0)
            {
                // Jellyfin uses the item's duration to decide if progress can be resumed.
                item.RunTimeTicks = source.RunTimeTicks;
                await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct);
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Some providers prohibit probing but accept an ordinary stream request.
        }
    }
}
