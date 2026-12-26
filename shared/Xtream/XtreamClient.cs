using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace Moonfin.Xtream;

public sealed class XtreamClient : IDisposable
{
    // Provider query strings contain credentials. Keep them out of HttpClientFactory request logs.
    private readonly HttpClient _http;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 60000 });
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1)).ToArray();

#if NETSTANDARD2_1
    public XtreamClient() : this(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        UseCookies = false
    }) { }
#else
    public XtreamClient() : this(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        UseCookies = false
    }) { }

#endif
    internal XtreamClient(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(2), MaxResponseContentBufferSize = 96 * 1024 * 1024 };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Moonbase/1.0");
    }

    internal async Task<JsonDocument> Request(XtreamSettings account, CancellationToken ct,
        string? action = null, string? key = null, string? id = null)
    {
        try
        {
            using var response = await _http.GetAsync(account.Api(action, key, id), ct);
            if (!response.IsSuccessStatusCode) throw new XtreamError("The provider rejected the request. Check the connection and credentials.");
            await using var data = await response.Content.ReadAsStreamAsync();
            return await JsonDocument.ParseAsync(data, cancellationToken: ct);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new XtreamError("The provider is unavailable or returned an invalid response.");
        }
    }

    internal async Task Authenticate(XtreamSettings account, CancellationToken ct)
    {
        using var json = await Request(account, ct);
        var user = json.RootElement.Field("user_info");
        if (user.Read("auth") != "1" && user.Field("auth").ValueKind != JsonValueKind.True)
            throw new XtreamError("The provider could not authenticate this account.");
        if (user.Text("status") is { } status && !status.Equals("active", StringComparison.OrdinalIgnoreCase))
            throw new XtreamError("The provider account is not active.");
    }

    internal async Task DownloadGuide(XtreamSettings account, string file, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        using var response = await _http.GetAsync(account.Api(xml: true), HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (!response.IsSuccessStatusCode) throw new XtreamError("Could not download XMLTV.");
        await using var output = File.Create(file);
        using var stream = await response.Content.ReadAsStreamAsync();
        await stream.CopyToAsync(output, 81920, deadline.Token);
    }

    private async Task<T[]> Cached<T>(XtreamSettings cfg, string action, string? key, string? id,
        Func<JsonElement, T[]> parse, CancellationToken ct)
    {
        var cacheKey = (cfg, action, id);
        if (_cache.TryGetValue(cacheKey, out T[]? hit)) return hit!;
        var gate = _locks[(uint)cacheKey.GetHashCode() % _locks.Length];
        await gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(cacheKey, out hit)) return hit!;
            using var json = await Request(cfg, ct, action, key, id);
            var items = parse(json.RootElement);
            _cache.Set(cacheKey, items, new MemoryCacheEntryOptions()
                .SetAbsoluteExpiration(TimeSpan.FromMinutes(15)).SetSize(Math.Max(1, items.Length)));
            return items;
        }
        finally { gate.Release(); }
    }

    private static JsonElement.ArrayEnumerator ArrayOf(JsonElement data) =>
        data.ValueKind == JsonValueKind.Array ? data.EnumerateArray() :
            throw new XtreamError("The provider did not return a list.");

    internal Task<XtreamGroup[]> Groups(XtreamSettings cfg, string kind, CancellationToken ct) =>
        Cached(cfg, kind switch
        {
            "movie" => "get_vod_categories", "series" => "get_series_categories", "live" => "get_live_categories",
            _ => throw new XtreamError("Unknown category type.")
        }, null, null, data => ArrayOf(data)
            .Select(i => new XtreamGroup(i.Read("category_id"), i.Read("category_name")))
            .Where(g => g.Name.Length > 0 && g.Id.Length > 0).GroupBy(i => i.Id).Select(g => g.First()).ToArray(), ct);

    internal static string? Artwork(XtreamSettings cfg, string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length > 0 || uri.Query.Contains("password=", StringComparison.OrdinalIgnoreCase) ||
            uri.Query.Contains("username=", StringComparison.OrdinalIgnoreCase)) return null;
        var decoded = Uri.UnescapeDataString(uri.PathAndQuery);
        if (decoded.Contains("/" + cfg.Username + "/", StringComparison.Ordinal) ||
            decoded.Contains("/" + cfg.Password + "/", StringComparison.Ordinal) ||
            (cfg.Password.Length >= 5 && decoded.Contains(cfg.Password, StringComparison.Ordinal))) return null;
        return uri.AbsoluteUri;
    }

    internal Task<VodItem[]> Titles(XtreamSettings cfg, string kind, string group, CancellationToken ct)
    {
        var movie = kind == "movie";
        if (!movie && kind != "series" || string.IsNullOrWhiteSpace(group) || group.Length > 100)
            throw new XtreamError("Choose a VOD group.");
        return Cached(cfg, movie ? "get_vod_streams" : "get_series", "category_id", group, root =>
            ArrayOf(root).Where(i => i.Text("category_id") is not { } category || category == group ||
                i.Field("category_ids") is { ValueKind: JsonValueKind.Array } categories &&
                    categories.EnumerateArray().Any(c => c.ToString() == group))
                .Select(i => new VodItem(kind, i.Read(movie ? "stream_id" : "series_id"), i.Read("name"),
                    Artwork(cfg, i.Text(movie ? "stream_icon" : "cover")), i.Text("plot"), i.Number("year"),
                    RunTimeTicks: i.Duration(), Extension: XtreamJson.Format(i.Read("container_extension"))))
                .Where(t => XtreamJson.Id(t.Id) && t.Name.Length > 0).GroupBy(i => i.Id).Select(g => g.First()).ToArray(), ct);
    }

    internal Task<VodItem[]> Episodes(XtreamSettings cfg, string series, CancellationToken ct)
    {
        if (!XtreamJson.Id(series)) throw new XtreamError("Invalid series.");
        return Cached(cfg, "get_series_info", "series_id", series, root =>
        {
            var episodes = root.Field("episodes");
            var items = new List<VodItem>();
            void Add(JsonElement group, int? season)
            {
                foreach (var ep in ArrayOf(group))
                {
                    var id = ep.Read("id");
                    if (!XtreamJson.Id(id)) continue;
                    var info = ep.Field("info");
                    var number = ep.Number("episode_num");
                    items.Add(new VodItem("episode", id, ep.Text("title") ?? $"Episode {number}",
                        Artwork(cfg, info.Text("movie_image")), info.Text("plot"), Number: number,
                        Season: ep.Number("season") ?? season ?? 1, SeriesId: series, RunTimeTicks: info.Duration(),
                        Extension: XtreamJson.Format(ep.Read("container_extension"))));
                }
            }
            if (episodes.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in episodes.EnumerateObject())
                    if (entry.Value.ValueKind == JsonValueKind.Array)
                        Add(entry.Value, int.TryParse(entry.Name, out var season) ? season : null);
            }
            else
            {
                foreach (var group in ArrayOf(episodes))
                {
                    if (group.ValueKind == JsonValueKind.Array) Add(group, null);
                    else if (group.ValueKind == JsonValueKind.Object)
                    {
                        Add(episodes, null);
                        break;
                    }
                }
            }
            return items.GroupBy(i => i.Id).Select(g => g.First()).OrderBy(i => i.Season).ThenBy(i => i.Number).ToArray();
        }, ct);
    }

    internal async Task<VodItem> MovieDetails(XtreamSettings cfg, VodItem title, CancellationToken ct)
    {
        if (title.RunTimeTicks.HasValue) return title;
        try
        {
            using var json = await Request(cfg, ct, "get_vod_info", "vod_id", title.Id);
            var info = json.RootElement.Field("info");
            return title with { RunTimeTicks = info.Duration(), Summary = info.Text("plot") ?? title.Summary };
        }
        catch (XtreamError) { return title; } // Some providers only implement the list endpoint.
    }

    public void Dispose()
    {
        _cache.Dispose();
        _http.Dispose();
        foreach (var gate in _locks) gate.Dispose();
    }
}
