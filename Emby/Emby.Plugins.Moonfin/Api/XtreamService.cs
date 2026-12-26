using MediaBrowser.Common;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;
using Moonfin.Xtream;

namespace Emby.Plugins.Moonfin.Api;

[Route("/Moonfin/Admin/Xtream", "GET")]
[Authenticated(Roles = "Admin")]
public sealed class GetXtreamSettings : IReturn<object> { }

public abstract class XtreamBody : IReturn<object>, IRequiresRequestStream
{
    public Stream RequestStream { get; set; } = null!;
}

[Route("/Moonfin/Admin/Xtream/Test", "POST")]
[Authenticated(Roles = "Admin")]
public sealed class TestXtreamSettings : XtreamBody { }

[Route("/Moonfin/Admin/Xtream", "POST")]
[Authenticated(Roles = "Admin")]
public sealed class SaveXtreamSettings : XtreamBody { }

[Route("/Moonfin/Vod/Groups", "GET")]
[Authenticated]
public sealed class GetVodGroups : IReturn<object>
{
    public string Account { get; set; } = "";
    public string Kind { get; set; } = "";
}

[Route("/Moonfin/Vod/Items", "GET")]
[Authenticated]
public sealed class GetVodItems : IReturn<object>
{
    public string Account { get; set; } = "";
    public string Kind { get; set; } = "";
    public string? GroupId { get; set; }
    public string? SeriesId { get; set; }
    public int? Season { get; set; }
    public bool Saved { get; set; }
    public bool Resume { get; set; }
    public int Start { get; set; }
    public int Limit { get; set; }
}

[Route("/Moonfin/Vod/Resolve", "POST")]
[Authenticated]
public sealed class ResolveVodItem : XtreamBody { }

public sealed class XtreamService(IApplicationHost host) : IService, IRequiresRequest, IHasResultFactory
{
    private readonly IAuthorizationContext _auth = host.Resolve<IAuthorizationContext>();
    public IRequest Request { get; set; } = null!;
    public IHttpResultFactory ResultFactory { get; set; } = host.Resolve<IHttpResultFactory>();

    private object Json(int status, object body)
    {
        Request.Response.StatusCode = status;
        return MoonfinJson.Result(Request, ResultFactory, body);
    }

    public Task<object> Get(GetXtreamSettings request) =>
        Run(true, (service, _, _) => Task.FromResult<object?>(service.Catalogue.Settings()));

    public Task<object> Post(TestXtreamSettings request) => Run(true, async (service, _, ct) =>
        await service.Catalogue.Test(await Settings(request.RequestStream), ct).ConfigureAwait(false));

    public Task<object> Post(SaveXtreamSettings request) => Run(true, async (service, _, ct) =>
    {
        await service.Sync.Run(await Settings(request.RequestStream), ct).ConfigureAwait(false);
        return new { Saved = true };
    });

    private static async Task<XtreamSettings> Settings(Stream stream) =>
        await MoonfinJson.ReadBodyAsync<XtreamSettings>(stream).ConfigureAwait(false)
            ?? throw new XtreamError("Missing Xtream settings.");

    public Task<object> Get(GetVodGroups request) => Run(false, async (service, _, ct) =>
        await service.Catalogue.Groups(request.Account, request.Kind, ct).ConfigureAwait(false));

    public Task<object> Get(GetVodItems request) => Run(false, async (service, user, ct) =>
        await service.Catalogue.Items(request.Account, request.Kind, request.GroupId, request.SeriesId, request.Season,
            request.Saved, request.Start, request.Limit, request.Resume, user, ct).ConfigureAwait(false));

    public Task<object> Post(ResolveVodItem request) => Run(false, async (service, _, ct) =>
    {
        var item = await MoonfinJson.ReadBodyAsync<VodSelection>(request.RequestStream).ConfigureAwait(false)
            ?? throw new XtreamError("Missing VOD selection.");
        var id = await service.Catalogue.Resolve(item, ct).ConfigureAwait(false);
        return id == null ? null : new { ItemId = id };
    });

    private async Task<object> Run(bool admin, Func<Services.XtreamIntegration, Guid, CancellationToken, Task<object?>> action)
    {
        var user = AuthHelpers.GetCurrentUser(Request, _auth);
        if (user == null) return Json(401, new { Message = "Sign in to use Xtream." });
        if (admin ? !user.Policy.IsAdministrator : !user.Policy.EnableLiveTvAccess)
            return Json(403, new { Message = "Access denied." });
        if (PluginServices.Xtream is not { } service) return Json(503, new { Message = "Moonbase is starting." });
        var ct = Request.CancellationToken;
        try
        {
            var result = await action(service, user.Id, ct).ConfigureAwait(false);
            return result == null ? Json(404, new { Message = "Unavailable." }) : Json(200, result);
        }
        catch (XtreamError e) { return Json(400, new { Message = e.Message }); }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Provider URLs in upstream errors can include credentials.
            return Json(502, new { Message = "Could not complete the Xtream request. Check the provider and Live TV settings." });
        }
    }
}
