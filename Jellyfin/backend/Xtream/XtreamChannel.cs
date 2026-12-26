using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.DependencyInjection;
using Moonfin.Server.Helpers;

using Moonfin.Xtream;

namespace Moonfin.Server.Services;

/// <summary>Jellyfin stores the items people use. Catalogue reads never enumerate this channel through Jellyfin.</summary>
public sealed class XtreamChannel(IServiceProvider services, XtreamStore store) : IChannel, IRequiresMediaInfoCallback, IXtreamChannel
{
    // Resolving IChannelManager while Jellyfin discovers its channels would create a DI cycle.
    private ILibraryManager Library => services.GetRequiredService<ILibraryManager>();
    private IChannelManager Channels => services.GetRequiredService<IChannelManager>();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AsyncLocal<Insertion?> _insertion = new();
    private sealed record Insertion(Guid Parent, ChannelItemInfo Child, string Version);
    private Guid _root;
    public string Name => "Moonbase Xtream VOD";
    public string Description => "On-demand movies and series for Moonfin";
    public string DataVersion => _insertion.Value?.Version ?? "1";
    public string? HomePageUrl => null;
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;
    public bool IsEnabledFor(string userId) => false;
    public IEnumerable<ImageType> GetSupportedChannelImages() => [];
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken) =>
        Task.FromResult(new DynamicImageResponse());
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

    private IReadOnlyList<BaseItem> Entries(Guid channel) => Library.GetItemsResult(new InternalItemsQuery
    {
        ChannelIds = [channel], GroupByPresentationUniqueKey = false, EnableTotalRecordCount = false
    }).Items;

    public async Task<Dictionary<string, VodItem>> Index(XtreamSettings cfg, CancellationToken ct,
        Guid? savedFor = null, bool resume = false)
    {
        var root = await Root(ct);
        var prefix = cfg.Prefix;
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
        return entries.Where(i => i.ExternalId?.StartsWith(prefix, StringComparison.Ordinal) == true)
            .ToDictionary(i => i.ExternalId, i => XtreamCatalogue.Stored(i.ExternalId[prefix.Length..],
                i.Id.ToString("N"), i.Name, i.Overview, i.ProductionYear, i.IndexNumber, i.ParentIndexNumber, i.RunTimeTicks),
                StringComparer.Ordinal);
    }

    public async Task<string> Resolve(XtreamSettings config, VodItem title, VodItem? series, CancellationToken ct)
    {
        // Include Jellyfin's reconciliation (not just the provider callback) in the critical section.
        await _gate.WaitAsync(ct);
        try
        {
            if (config != store.Current) throw new XtreamError("Account changed. Reopen the group.");
            var parent = await Root(ct);
            if (series != null)
            {
                parent = (await Ensure(parent, Make(config, series), ct)).Id;
                var season = new VodItem("season", series.Id + "." + title.Season,
                    $"Season {title.Season}", Number: title.Season);
                parent = (await Ensure(parent, Make(config, season, series.Name), ct)).Id;
            }
            var saved = await Ensure(parent, Make(config, title, series?.Name), ct);
            return saved.Id.ToString("N");
        }
        finally { _gate.Release(); }
    }

    private async Task<BaseItem> Ensure(Guid parent, ChannelItemInfo item, CancellationToken ct)
    {
        BaseItem? Find() => Children(parent).SingleOrDefault(i => i.ExternalId == item.Id && i.ParentId == parent);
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
            Entries(root).Single(i => i.ExternalId == query.FolderId).Id;

        // Jellyfin deletes omitted siblings. Read the complete folder across accounts, including
        // inactive providers. Fail closed on an unexpected row instead of returning a partial list.
        var items = new List<ChannelItemInfo>();
        foreach (var row in Children(parent))
        {
            ct.ThrowIfCancellationRequested();
            if (row.ParentId != parent) continue;
            if (row.ChannelId != root || string.IsNullOrEmpty(row.ExternalId))
                throw new InvalidOperationException("Unexpected Xtream folder entry");
            var restored = new ChannelItemInfo
            {
                Id = row.ExternalId, Name = row.Name, RunTimeTicks = row.RunTimeTicks, Overview = row.Overview,
                IndexNumber = row.IndexNumber, ParentIndexNumber = row.ParentIndexNumber, ProductionYear = row.ProductionYear,
                SeriesName = (row as MediaBrowser.Controller.Entities.TV.Episode)?.SeriesName
            };
            var kind = row.ExternalId.Split('.')[3];
            Describe(restored, kind, Path.GetExtension(row.Path)?.TrimStart('.') ?? "");
            items.Add(restored);
        }

        // Jellyfin can also ask for another folder in the same execution context.
        if (_insertion.Value is { } add && add.Parent == parent && items.All(i => i.Id != add.Child.Id))
            items.Add(add.Child);
        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    private static ChannelItemInfo Make(XtreamSettings cfg, VodItem item, string? seriesName = null)
    {
        var info = new ChannelItemInfo
        {
            Id = XtreamCatalogue.Key(cfg.Prefix, item), Name = item.Name, RunTimeTicks = item.RunTimeTicks, Overview = item.Summary,
            ImageUrl = item.Image,
            IndexNumber = item.Number, ParentIndexNumber = item.Season, SeriesName = seriesName, ProductionYear = item.Year
        };
        Describe(info, item.Kind, item.Extension);
        return info;
    }

    private static void Describe(ChannelItemInfo info, string kind, string extension)
    {
        if (kind is "series" or "season")
        {
            info.Type = ChannelItemType.Folder;
            info.FolderType = kind == "series" ? ChannelFolderType.Series : ChannelFolderType.Season;
            return;
        }

        info.Type = ChannelItemType.Media;
        info.MediaType = ChannelMediaType.Video;
        info.ContentType = kind == "episode" ? ChannelMediaContentType.Episode : ChannelMediaContentType.Movie;
        // Save a path without credentials. The playable source is supplied only at playback time.
        var format = XtreamJson.Format(extension);
        info.MediaSources = [new MediaSourceInfo
        {
            Type = MediaSourceType.Placeholder, Path = "xtream://vod/" + info.Id + "." + format,
            Container = format, SupportsProbing = false, RunTimeTicks = info.RunTimeTicks, IsRemote = true,
            SupportsDirectPlay = false, SupportsDirectStream = false, SupportsTranscoding = false
        }];
    }

    public async Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken ct)
    {
        var cfg = store.Current;
        if (!cfg.Enabled || !id.StartsWith(cfg.Prefix, StringComparison.Ordinal)) return [];
        var parts = id[cfg.Prefix.Length..].Split('.');
        if (parts.Length != 2 || !XtreamJson.Id(parts[1])) return [];
        var path = parts[0] switch { "movie" when cfg.Movies => "movie", "episode" when cfg.Series => "series", _ => null };
        if (path == null) return [];
        var item = Entries(await Root(ct)).SingleOrDefault(i => i.ExternalId == id);
        if (item == null) return [];
        var ext = XtreamJson.Format(Path.GetExtension(item.Path)?.TrimStart('.') ?? "");
        var source = new MediaSourceInfo
        {
            Id = item.Id.ToString("N"), Path = cfg.Stream(path, parts[1], ext), Protocol = MediaProtocol.Http,
            Container = ext, IsRemote = true, IsInfiniteStream = false, RunTimeTicks = item.RunTimeTicks,
            SupportsDirectPlay = false, SupportsDirectStream = true, SupportsTranscoding = true
        };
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
        return [source];
    }
}
