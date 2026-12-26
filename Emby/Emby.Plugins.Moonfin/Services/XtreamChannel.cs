using System.Globalization;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Moonfin.Xtream;

namespace Emby.Plugins.Moonfin.Services;

/// <summary>Only items used for playback or a user action are materialized in Emby.</summary>
public sealed class XtreamChannel(ILibraryManager library, IUserManager users, IChannelManager manager)
    : IChannel, IRequiresMediaInfoCallback, IHasChannelFeatures, IXtreamChannel
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AsyncLocal<Insertion?> _pending = new();
    private sealed record Insertion(string Parent, ChannelItemInfo Item, Insertion? Next = null);
    private Channel? _root;
    private Channel Root => _root ??= FindRoot(library) ?? throw new XtreamError("Refresh Internet Channels in Emby.");

    internal static Channel? FindRoot(ILibraryManager library) => library.GetItemList(new InternalItemsQuery
    {
        IncludeItemTypes = [nameof(Channel)], Recursive = true, EnableTotalRecordCount = false
    }).OfType<Channel>().SingleOrDefault(item => item.Name == ChannelName);

    private const string ChannelName = "Moonbase Xtream VOD";
    public string Name => ChannelName;
    public string Description => "On-demand movies and series for Moonfin";
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    public ChannelFeatures Features => new()
    {
        ShowRootFoldersAtTopLevel = false,
        LibraryOptions = new LibraryOptions
        {
            // The provider supplies the titles. Automatic matching can rename a completely unrelated film.
            TypeOptions = new[] { "Movie", "Series", "Season", "Episode" }.Select(type => new TypeOptions
            {
                Type = type, MetadataFetchers = [], ImageFetchers = []
            }).ToArray()
        }
    };

    public IEnumerable<ImageType> GetSupportedChannelImages() => [];
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken ct) =>
        Task.FromResult(new DynamicImageResponse());

    private static string Id(BaseItem item) => item.InternalId.ToString(CultureInfo.InvariantCulture);

    private InternalItemsQuery InChannel() => new()
    {
        AncestorIds = [Root.InternalId], Recursive = true, EnableTotalRecordCount = false
    };

    private BaseItem? Find(string key)
    {
        var query = InChannel();
        query.ExternalId = key;
        return library.GetItemList(query).SingleOrDefault(i => i.ExternalId == key);
    }

    public Task<Dictionary<string, VodItem>> Index(XtreamSettings cfg, CancellationToken ct,
        Guid? savedFor = null, bool resume = false)
    {
        var query = InChannel();
        if (savedFor is { } userId)
        {
            query.User = users.GetUserById(userId) ?? throw new XtreamError("Unknown user.");
            if (resume) query.IsResumable = true;
            else query.IsFavorite = true;
        }
        var prefix = cfg.Prefix;
        return Task.FromResult(library.GetItemList(query, ct)
            .Where(i => i.ExternalId?.StartsWith(prefix, StringComparison.Ordinal) == true)
            .ToDictionary(i => i.ExternalId, i => XtreamCatalogue.Stored(i.ExternalId[prefix.Length..], Id(i),
                i.Name, i.Overview, i.ProductionYear, i.IndexNumber, i.ParentIndexNumber, i.RunTimeTicks),
                StringComparer.Ordinal));
    }

    public async Task<string> Resolve(XtreamSettings cfg, VodItem item, VodItem? series, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Plugin.Instance?.XtreamStore.Current != cfg) throw new XtreamError("Account changed. Reopen the group.");
            var prefix = cfg.Prefix;
            var key = XtreamCatalogue.Key(prefix, item);
            if (Find(key) is { } existing) return Id(existing);
            var media = Make(key, item, series?.Name);
            if (series != null)
            {
                var seriesKey = XtreamCatalogue.Key(prefix, series);
                var seasonKey = prefix + "season." + series.Id + "." + item.Season;
                var season = new VodItem("season", series.Id + "." + item.Season,
                    $"Season {item.Season}", Number: item.Season);
                var addition = new Insertion(seasonKey, media);
                _pending.Value = new("", Make(seriesKey, series), new(seriesKey, Make(seasonKey, season, series.Name), addition));
            }
            else _pending.Value = new("", media);

            await manager.RefreshChannelContent(this, series == null ? 1 : 3, null, ct).ConfigureAwait(false);
            return Find(key) is { } saved ? Id(saved) : throw new XtreamError("Emby could not create this item.");
        }
        finally
        {
            _pending.Value = null;
            _gate.Release();
        }
    }

    public Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken ct)
    {
        // Emby reconciles every returned folder. Retain siblings from all accounts on every refresh.
        var folder = query.FolderId ?? "";
        if (folder.Length == 0) PluginServices.HiddenLibraries?.HideXtream(Root.Id.ToString("N"));
        var parent = folder.Length == 0 ? Root : Find(folder) ?? throw new XtreamError("Unknown VOD folder.");
        var rows = library.GetItemList(new InternalItemsQuery
        {
            ParentIds = [parent.InternalId], Recursive = false, EnableTotalRecordCount = false
        }, ct);
        var items = new List<ChannelItemInfo>();
        for (var add = _pending.Value; add != null; add = add.Next)
            if (add.Parent == folder) items.Add(add.Item);

        foreach (var row in rows)
        {
            if (row.ParentId != parent.InternalId) continue;
            var key = row.ExternalId;
            if (string.IsNullOrEmpty(key) || !key.StartsWith("moonfin.xt.", StringComparison.Ordinal))
                throw new XtreamError("Unexpected VOD folder entry.");
            if (items.Count > 0 && items[0].Id == key) continue;
            var parts = key.Split('.');
            var item = new VodItem(parts[3], parts[4], row.Name, Summary: row.Overview,
                Year: row.ProductionYear, Season: row.ParentIndexNumber, Number: row.IndexNumber,
                RunTimeTicks: row.RunTimeTicks, Extension: Extension(row));
            items.Add(Make(key, item, (row as MediaBrowser.Controller.Entities.TV.Episode)?.SeriesName));
        }
        return Task.FromResult(new ChannelItemResult { Items = items, TotalRecordCount = items.Count });
    }

    // Emby stores the placeholder on the channel item. BaseItem.Path is empty for callback sources.
    private string Extension(BaseItem row) => row is Folder ? "" :
        XtreamJson.Format(manager.GetStaticMediaSources(row, Root).FirstOrDefault()?.Container ?? "");

    private static ChannelItemInfo Make(string key, VodItem item, string? series = null)
    {
        var info = new ChannelItemInfo
        {
            Id = key, Name = item.Name, SeriesName = series, DateModified = DateTimeOffset.UnixEpoch,
            LockedFields = [MetadataFields.Name, MetadataFields.Overview, MetadataFields.Runtime],
            RunTimeTicks = item.RunTimeTicks, ImageUrl = item.Image, Overview = item.Summary,
            ProductionYear = item.Year, IndexNumber = item.Number, ParentIndexNumber = item.Season
        };
        if (item.Kind is "series" or "season")
        {
            info.Type = ChannelItemType.Folder;
            info.FolderType = item.Kind == "series" ? ChannelFolderType.Series : ChannelFolderType.Season;
        }
        else
        {
            info.Type = ChannelItemType.Media;
            info.MediaType = ChannelMediaType.Video;
            info.ContentType = item.Kind == "movie" ? ChannelMediaContentType.Movie : ChannelMediaContentType.Episode;
            info.MediaSources = [new MediaSourceInfo
            {
                Type = MediaSourceType.Placeholder, Path = "xtream://vod/" + key + "." + item.Extension,
                Container = item.Extension, RunTimeTicks = item.RunTimeTicks, IsRemote = true,
                SupportsDirectPlay = false, SupportsDirectStream = false, SupportsTranscoding = false
            }];
        }
        return info;
    }

    public Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken ct)
    {
        var cfg = Plugin.Instance?.XtreamStore.Current;
        if (cfg is not { Enabled: true } || !id.StartsWith(cfg.Prefix, StringComparison.Ordinal)) return Empty();
        var parts = id[cfg.Prefix.Length..].Split('.');
        if (parts.Length != 2 || !XtreamJson.Id(parts[1])) return Empty();
        var path = parts[0] switch { "movie" when cfg.Movies => "movie", "episode" when cfg.Series => "series", _ => null };
        if (path == null || Find(id) is not { } row) return Empty();
        var ext = Extension(row);
        return Task.FromResult<IEnumerable<MediaSourceInfo>>([new MediaSourceInfo
        {
            Id = Id(row), Path = cfg.Stream(path, parts[1], ext), Protocol = MediaProtocol.Http,
            Container = ext, IsRemote = true, RunTimeTicks = row.RunTimeTicks,
            SupportsDirectPlay = false, SupportsDirectStream = true, SupportsTranscoding = true
        }]);

        static Task<IEnumerable<MediaSourceInfo>> Empty() => Task.FromResult<IEnumerable<MediaSourceInfo>>([]);
    }
}
