using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Moonfin.Server.Xtream;

namespace Moonfin.Server.Api;

[ApiController]
[Route("Moonfin")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class XtreamController(XtreamStore store, XtreamClient client, XtreamSync sync, XtreamChannel channel) : ControllerBase
{
    [HttpGet("Admin/Xtream")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult Settings()
    {
        var cfg = store.Current;
        return Ok(new { cfg.Enabled, cfg.Url, cfg.Username, cfg.Live, cfg.Guide, cfg.LiveGroups, cfg.Movies, cfg.Series,
            HasPassword = cfg.Password.Length != 0 });
    }

    [HttpPost("Admin/Xtream/Test")]
    [Authorize(Policy = "RequiresElevation")]
    public Task<IActionResult> Test([FromBody] XtreamSettings settings, CancellationToken ct) => Run(async () =>
    {
        var cfg = (settings with { Enabled = true }).Normalize(store.Current);
        await client.Authenticate(cfg, ct);
        return Ok(new { Groups = cfg.Live ? await client.Groups(cfg, "live", ct) : Array.Empty<XtreamGroup>() });
    }, ct);

    [HttpPost("Admin/Xtream")]
    [Authorize(Policy = "RequiresElevation")]
    public Task<IActionResult> Save([FromBody] XtreamSettings settings, CancellationToken ct) => Run(async () =>
    {
        await sync.Run(settings, ct);
        return Ok(new { Saved = true });
    }, ct);

    private static bool Allowed(XtreamSettings cfg, string kind) => cfg.Enabled && (kind switch
    {
        "movie" => cfg.Movies,
        "series" or "season" or "episode" => cfg.Series,
        _ => false
    });

    [HttpGet("Vod/Groups")]
    [Authorize(Policy = Policies.LiveTvAccess)]
    public Task<IActionResult> Groups([FromQuery] string kind, CancellationToken ct) => Run(async () =>
    {
        var cfg = store.Current;
        if (!Allowed(cfg, kind) || kind is not ("movie" or "series")) return NotFound();
        return Ok(await client.Groups(cfg, kind, ct));
    }, ct);

    [HttpGet("Vod/Items")]
    [Authorize(Policy = Policies.LiveTvAccess)]
    public Task<IActionResult> Items([FromQuery] string kind, [FromQuery] string? groupId,
        [FromQuery] string? seriesId, [FromQuery] int? season, [FromQuery] bool saved,
        [FromQuery] int start, [FromQuery] int limit, [FromQuery] bool resume,
        CancellationToken ct) => Run(async () =>
    {
        var cfg = store.Current;
        if (!Allowed(cfg, kind)) return NotFound();
        var user = this.GetUserIdFromClaims();
        if (saved && user == null) return Forbid();
        var ids = await channel.Index(cfg, ct, saved ? user : null, resume);
        VodItem[] titles;
        if (saved)
        {
            var prefix = cfg.Prefix;
            titles = ids.Select(pair => (Item: pair.Value, Key: pair.Key[prefix.Length..].Split('.')))
                // Jellyfin 12 may return the parent series as resumable alongside an episode.
                .Where(x => kind == "movie" ? x.Key[0] == "movie" :
                    x.Key[0] == "episode" || (!resume && x.Key[0] == "series"))
                .OrderBy(x => x.Item.Id)
                .Select(x => new VodItem(x.Key[0], x.Key[1], x.Item.Name,
                    Summary: x.Item.Overview, Year: x.Item.ProductionYear, Number: x.Item.IndexNumber,
                    Season: x.Item.ParentIndexNumber, RunTimeTicks: x.Item.RunTimeTicks)).ToArray();
        }
        else if (kind is "season" or "episode")
        {
            var episodes = await client.Episodes(cfg, seriesId ?? "", ct);
            titles = kind == "season"
                ? episodes.DistinctBy(i => i.Season).Select(i => new VodItem("season", seriesId + "." + i.Season,
                    $"Season {i.Season}", i.Image, Season: i.Season, SeriesId: seriesId)).ToArray()
                : episodes.Where(i => season == null || i.Season == season).ToArray();
        }
        else titles = await client.Titles(cfg, kind, groupId ?? "", ct);
        var page = titles.Skip(Math.Max(0, start)).Take(Math.Clamp(limit == 0 ? 60 : limit, 1, 150))
            .Select(i => ids.TryGetValue(XtreamChannel.Key(cfg, i), out var entry)
                ? i with { ItemId = entry.Id.ToString("N") } : i).ToArray();
        if (store.Current != cfg) return Conflict();
        return Ok(new VodPage(page, titles.Length));
    }, ct);

    [HttpPost("Vod/Resolve")]
    [Authorize(Policy = Policies.LiveTvAccess)]
    public Task<IActionResult> Resolve([FromBody] VodSelection selection, CancellationToken ct) => Run(async () =>
    {
        var cfg = store.Current;
        if (!Allowed(cfg, selection.Kind) || selection.Kind == "season" || !XtreamJson.Id(selection.Id)) return NotFound();

        // Never accept a source URL, metadata or an arbitrary Jellyfin ID from the client.
        var kind = selection.Kind == "episode" ? "series" : selection.Kind;
        var parentId = selection.Kind == "episode" ? selection.SeriesId : selection.Id;
        VodItem? item;
        if (selection.Kind == "episode" && selection.GroupId == null && XtreamJson.Id(parentId))
        {
            // A favourited series can be opened without browsing its original category.
            var index = await channel.Index(cfg, ct);
            if (!index.TryGetValue(cfg.Prefix + "series." + parentId, out var saved)) return NotFound();
            item = new VodItem("series", parentId!, saved.Name);
        }
        else
        {
            var titles = await client.Titles(cfg, kind, selection.GroupId ?? "", ct);
            item = titles.FirstOrDefault(i => i.Id == parentId);
        }
        if (item == null) return NotFound();
        VodItem? series = null;
        if (selection.Kind == "episode")
        {
            series = item;
            item = (await client.Episodes(cfg, series.Id, ct)).FirstOrDefault(i => i.Id == selection.Id);
            if (item == null) return NotFound();
        }
        else if (selection.Kind == "movie") item = await client.MovieDetails(cfg, item, ct);
        var id = await channel.Resolve(cfg, item, series, ct);
        return Ok(new { ItemId = id });
    }, ct);

    private async Task<IActionResult> Run(Func<Task<IActionResult>> action, CancellationToken ct)
    {
        try { return await action(); }
        catch (XtreamError error) { return BadRequest(new { Message = error.Message }); }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Network and XML exceptions may include the credential-bearing URL.
            return StatusCode(502, new { Message = "Could not complete the Xtream request. Check the provider and Live TV settings." });
        }
    }
}
