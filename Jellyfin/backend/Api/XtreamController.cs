using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Moonfin.Xtream;

namespace Moonfin.Server.Api;

[ApiController]
[Route("Moonfin")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class XtreamController(XtreamCatalogue catalogue, XtreamSync sync) : ControllerBase
{
    [HttpGet("Admin/Xtream")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult Settings() => Ok(catalogue.Settings());

    [HttpPost("Admin/Xtream/Test")]
    [Authorize(Policy = "RequiresElevation")]
    public Task<IActionResult> Test([FromBody] XtreamSettings settings, CancellationToken ct) =>
        Run(async () => Ok(await catalogue.Test(settings, ct)), ct);

    [HttpPost("Admin/Xtream")]
    [Authorize(Policy = "RequiresElevation")]
    public Task<IActionResult> Save([FromBody] XtreamSettings settings, CancellationToken ct) => Run(async () =>
    {
        await sync.Run(settings, ct);
        return Ok(new { Saved = true });
    }, ct);

    [HttpGet("Vod/Groups")]
    [Authorize(Policy = Policies.LiveTvAccess)]
    public Task<IActionResult> Groups([FromQuery] string account, [FromQuery] string kind, CancellationToken ct) =>
        Run(async () => await catalogue.Groups(account, kind, ct) is { } groups ? Ok(groups) : NotFound(), ct);

    [HttpGet("Vod/Items")]
    [Authorize(Policy = Policies.LiveTvAccess)]
    public Task<IActionResult> Items([FromQuery] string account, [FromQuery] string kind, [FromQuery] string? groupId,
        [FromQuery] string? seriesId, [FromQuery] int? season, [FromQuery] bool saved,
        [FromQuery] int start, [FromQuery] int limit, [FromQuery] bool resume,
        CancellationToken ct) => Run(async () =>
    {
        var user = this.GetUserIdFromClaims();
        if (saved && user == null) return Forbid();
        var page = await catalogue.Items(account, kind, groupId, seriesId, season, saved, start, limit, resume, user, ct);
        return page == null ? NotFound() : Ok(page);
    }, ct);

    [HttpPost("Vod/Resolve")]
    [Authorize(Policy = Policies.LiveTvAccess)]
    public Task<IActionResult> Resolve([FromBody] VodSelection selection, CancellationToken ct) =>
        Run(async () => await catalogue.Resolve(selection, ct) is { } id ? Ok(new { ItemId = id }) : NotFound(), ct);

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
