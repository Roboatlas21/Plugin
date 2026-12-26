namespace Moonfin.Xtream;

public interface IXtreamChannel
{
    Task<Dictionary<string, VodItem>> Index(XtreamSettings cfg, CancellationToken ct,
        Guid? savedFor = null, bool resume = false);
    Task<string> Resolve(XtreamSettings cfg, VodItem item, VodItem? series, CancellationToken ct);
}

/// <summary>The same catalogue contract backs Jellyfin controllers and Emby services.</summary>
public sealed class XtreamCatalogue(XtreamStore store, XtreamClient client, IXtreamChannel channel)
{
    internal object Settings()
    {
        var cfg = store.Current;
        return new { cfg.Enabled, cfg.Url, cfg.Username, cfg.Live, cfg.Guide, cfg.LiveGroups, cfg.Movies, cfg.Series,
            HasPassword = cfg.Password.Length != 0 };
    }

    internal async Task<object> Test(XtreamSettings settings, CancellationToken ct)
    {
        var cfg = (settings with { Enabled = true }).Normalize(store.Current);
        await client.Authenticate(cfg, ct);
        return new { Groups = cfg.Live ? await client.Groups(cfg, "live", ct) : Array.Empty<XtreamGroup>() };
    }

    internal static string Key(string prefix, VodItem item) => prefix + item.Kind + "." + item.Id;

    internal static VodItem Stored(string key, string id, string name, string? summary,
        int? year, int? number, int? season, long? duration)
    {
        var split = key.IndexOf('.');
        return new VodItem(key[..split], key[(split + 1)..], name, Summary: summary, Year: year,
            Number: number, Season: season, RunTimeTicks: duration, ItemId: id);
    }

    private static bool Allowed(XtreamSettings cfg, string kind) => cfg.Enabled && (kind switch
    {
        "movie" => cfg.Movies,
        "series" or "season" or "episode" => cfg.Series,
        _ => false
    });

    internal async Task<XtreamGroup[]?> Groups(string kind, CancellationToken ct)
    {
        var cfg = store.Current;
        if (!Allowed(cfg, kind) || kind is not ("movie" or "series")) return null;
        var groups = await client.Groups(cfg, kind, ct);
        return cfg == store.Current ? groups : null;
    }

    internal async Task<VodPage?> Items(string kind, string? groupId, string? seriesId, int? season,
        bool saved, int start, int limit, bool resume, Guid? user, CancellationToken ct)
    {
        var cfg = store.Current;
        if (!Allowed(cfg, kind) || (saved && (user == null || kind is not ("movie" or "series")))) return null;
        var ids = await channel.Index(cfg, ct, saved ? user : null, resume);
        var prefix = cfg.Prefix;
        VodItem[] titles;
        if (saved)
        {
            // A server may return the parent series as resumable alongside the playable episode.
            titles = ids.Values.Where(item => kind == "movie" ? item.Kind == "movie" :
                    item.Kind == "episode" || (!resume && item.Kind == "series"))
                .OrderBy(item => item.ItemId, StringComparer.Ordinal).ToArray();
        }
        else if (kind is "season" or "episode")
        {
            var episodes = await client.Episodes(cfg, seriesId ?? "", ct);
            titles = kind == "season"
                ? episodes.GroupBy(i => i.Season).Select(g => g.First()).Select(i => new VodItem("season", seriesId + "." + i.Season,
                    $"Season {i.Season}", i.Image, Season: i.Season, SeriesId: seriesId)).ToArray()
                : episodes.Where(i => season == null || i.Season == season).ToArray();
        }
        else titles = await client.Titles(cfg, kind, groupId ?? "", ct);
        var page = titles.Skip(Math.Max(0, start)).Take(Math.Clamp(limit == 0 ? 60 : limit, 1, 150))
            .Select(i => ids.TryGetValue(Key(prefix, i), out var entry)
                ? i with { ItemId = entry.ItemId } : i).ToArray();
        if (store.Current != cfg) return null;
        return new VodPage(page, titles.Length);
    }

    internal async Task<string?> Resolve(VodSelection selection, CancellationToken ct)
    {
        var cfg = store.Current;
        if (!Allowed(cfg, selection.Kind) || selection.Kind == "season" || !XtreamJson.Id(selection.Id)) return null;

        // Never accept a source URL, metadata or an arbitrary server item ID from the client.
        var kind = selection.Kind == "episode" ? "series" : selection.Kind;
        var parentId = selection.Kind == "episode" ? selection.SeriesId : selection.Id;
        VodItem? item;
        if (selection.Kind == "episode" && selection.GroupId == null && XtreamJson.Id(parentId))
        {
            // A favourited series can be opened without browsing its original category.
            var index = await channel.Index(cfg, ct);
            if (!index.TryGetValue(cfg.Prefix + "series." + parentId, out var saved)) return null;
            item = new VodItem("series", parentId!, saved.Name);
        }
        else
        {
            var titles = await client.Titles(cfg, kind, selection.GroupId ?? "", ct);
            item = titles.FirstOrDefault(i => i.Id == parentId);
        }
        if (item == null) return null;
        VodItem? series = null;
        if (selection.Kind == "episode")
        {
            series = item;
            item = (await client.Episodes(cfg, series.Id, ct)).FirstOrDefault(i => i.Id == selection.Id);
            if (item == null) return null;
        }
        else if (selection.Kind == "movie") item = await client.MovieDetails(cfg, item, ct);
        return await channel.Resolve(cfg, item, series, ct);
    }
}
