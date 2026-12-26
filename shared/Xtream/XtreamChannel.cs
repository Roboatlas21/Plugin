using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Moonfin.Xtream;

#if NETSTANDARD2_1
namespace Emby.Plugins.Moonfin.Services;
#else
namespace Moonfin.Server.Services;
#endif

public sealed partial class XtreamChannel
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private const string ChannelName = "Moonbase Xtream VOD";
    public string Name => ChannelName;
    public string Description => "On-demand movies and series for Moonfin";
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;
    public IEnumerable<ImageType> GetSupportedChannelImages() => [];
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken ct) =>
        Task.FromResult(new DynamicImageResponse());

    // Neither host can query a batch of external IDs. Reuse the account's ID map across pages,
    // never the viewer's favourites or resume state. Inserts and reads share the same gate.
    private (string Prefix, DateTime Until, Dictionary<string, VodItem> Items)? _index;

    public async Task<Dictionary<string, VodItem>> Index(XtreamSettings cfg, CancellationToken ct,
        Guid? savedFor = null, bool resume = false)
    {
        if (savedFor != null) return await ReadIndex(cfg, ct, savedFor, resume);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var prefix = cfg.Prefix;
            if (_index is { } hit && hit.Prefix == prefix && hit.Until > DateTime.UtcNow) return hit.Items;
            var items = await ReadIndex(cfg, ct);
            _index = (prefix, DateTime.UtcNow.AddMinutes(1), items);
            return items;
        }
        finally { _gate.Release(); }
    }

    private static Dictionary<string, VodItem> IndexRows(IEnumerable<BaseItem> rows, string prefix) =>
        rows.Where(i => i.ExternalId?.StartsWith(prefix, StringComparison.Ordinal) == true)
            .ToDictionary(i => i.ExternalId, Stored, StringComparer.Ordinal);

    private static VodItem Stored(BaseItem row)
    {
        // moonfin.xt.<account>.<kind>.<id> where a season ID contains a dot.
        var parts = row.ExternalId.Split('.', 5);
        return new VodItem(parts[3], parts[4], row.Name, Summary: row.Overview, Year: row.ProductionYear,
            Number: row.IndexNumber, Season: row.ParentIndexNumber, RunTimeTicks: row.RunTimeTicks, ItemId: Id(row));
    }

    private ChannelItemInfo Restore(BaseItem row) =>
        Make(row.ExternalId, Stored(row) with { Extension = Extension(row) },
            (row as MediaBrowser.Controller.Entities.TV.Episode)?.SeriesName);

    // Hold the gate until the host finishes reconciling the whole folder.
    public async Task<string> Resolve(XtreamSettings cfg, VodItem item, VodItem? series, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Current != cfg) throw new XtreamError("Account changed. Reopen the group.");
            var prefix = cfg.Prefix;
            var media = Make(XtreamCatalogue.Key(prefix, item), item, series?.Name);
            if (series == null) return await Insert([media], ct);
            var season = new VodItem("season", series.Id + "." + item.Season,
                $"Season {item.Season}", Number: item.Season);
            return await Insert([Make(XtreamCatalogue.Key(prefix, series), series),
                Make(XtreamCatalogue.Key(prefix, season), season, series.Name), media], ct);
        }
        finally
        {
            _index = null;
            _gate.Release();
        }
    }

    private static ChannelItemInfo Make(string key, VodItem item, string? series = null)
    {
        var info = new ChannelItemInfo
        {
            Id = key, Name = item.Name, SeriesName = series, ImageUrl = item.Image,
            RunTimeTicks = item.RunTimeTicks, Overview = item.Summary, ProductionYear = item.Year,
            IndexNumber = item.Number, ParentIndexNumber = item.Season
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
            // Persist only a placeholder. The host requests a source when playback starts.
            info.MediaSources = [new MediaSourceInfo
            {
                Type = MediaSourceType.Placeholder, Path = "xtream://vod/" + key + "." + item.Extension,
                Container = item.Extension, RunTimeTicks = item.RunTimeTicks, IsRemote = true,
                SupportsDirectPlay = false, SupportsDirectStream = false, SupportsTranscoding = false
            }];
        }
        Configure(info);
        return info;
    }

    public async Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken ct)
    {
        var cfg = Current;
        if (cfg is not { Enabled: true } || !id.StartsWith(cfg.Prefix, StringComparison.Ordinal)) return [];
        var parts = id[cfg.Prefix.Length..].Split('.');
        if (parts.Length != 2 || !XtreamJson.Id(parts[1])) return [];
        var path = parts[0] switch { "movie" when cfg.Movies => "movie", "episode" when cfg.Series => "series", _ => null };
        if (path == null || await FindMedia(id, ct) is not { } row) return [];
        var ext = Extension(row);
        var source = new MediaSourceInfo
        {
            Id = Id(row), Path = cfg.Stream(path, parts[1], ext), Protocol = MediaProtocol.Http,
            Container = ext, IsRemote = true, RunTimeTicks = row.RunTimeTicks,
            SupportsDirectPlay = false, SupportsDirectStream = true, SupportsTranscoding = true
        };
        await Prepare(row, source, ct);
        return [source];
    }
}
