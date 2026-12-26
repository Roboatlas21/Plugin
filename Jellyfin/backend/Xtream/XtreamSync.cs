using System.Text;
using System.Text.Json;
using System.Xml;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;
using Moonfin.Server.Helpers;

namespace Moonfin.Server.Xtream;

public sealed class XtreamStore
{
    private readonly string _file;
    private volatile XtreamSettings _current;
    internal XtreamSettings Current => _current;
    internal string DirectoryPath { get; }

    public XtreamStore(IServerConfigurationManager config, ILogger<XtreamStore> logger)
        : this(Path.Combine(config.ApplicationPaths.DataPath, "Moonfin", "xtream"), logger) { }

    internal XtreamStore(string directory, ILogger<XtreamStore>? logger = null)
    {
        DirectoryPath = directory;
        _file = Path.Combine(directory, "settings.json");
        _current = new();
        try
        {
            if (File.Exists(_file))
                _current = JsonSerializer.Deserialize<XtreamSettings>(File.ReadAllBytes(_file))?.Normalize(_current) ?? new();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or XtreamError)
        {
            logger?.LogWarning("Could not read Moonbase Xtream settings. Xtream is disabled until the settings are repaired.");
        }
    }

    internal void Protect()
    {
        Directory.CreateDirectory(DirectoryPath);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(DirectoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    internal void Save(XtreamSettings settings)
    {
        Protect();
        File.WriteAllBytes(_file + ".tmp", JsonSerializer.SerializeToUtf8Bytes(settings));
        File.Move(_file + ".tmp", _file, true);
        _current = settings;
    }
}

public sealed class XtreamSync(XtreamStore store, XtreamClient client, IServerConfigurationManager config,
    ITunerHostManager tuners, IListingsManager listings, ITaskManager tasks)
{
    private readonly SemaphoreSlim _sync = new(1, 1);

    internal async Task Run(XtreamSettings? input, CancellationToken ct)
    {
        await _sync.WaitAsync(ct);
        try
        {
            var cfg = input?.Normalize(store.Current) ?? store.Current;
            if (input is null && (!cfg.Enabled || !cfg.Live)) return;
            if (cfg.Enabled) await client.Authenticate(cfg, ct);
            store.Protect();
            var playlist = Path.Combine(store.DirectoryPath, "live.m3u");
            var guide = Path.Combine(store.DirectoryPath, "guide.xml");
            var live = cfg.Enabled && cfg.Live;
            var epg = live && cfg.Guide;
            if (live)
            {
                try
                {
                    await BuildPlaylist(cfg, playlist + ".part", ct);
                    if (epg)
                    {
                        await client.DownloadGuide(cfg, guide + ".part", ct);
                        await ValidateGuide(guide + ".part", ct);
                    }
                    ct.ThrowIfCancellationRequested();
                    if (epg) File.Move(guide + ".part", guide, true);
                    File.Move(playlist + ".part", playlist, true);
                }
                finally
                {
                    File.Delete(playlist + ".part");
                    File.Delete(guide + ".part");
                }
            }

            await Configure(playlist, guide, live, epg);
            if (input != null) store.Save(cfg);
            if (!live) File.Delete(playlist);
            if (!epg) File.Delete(guide);
        }
        finally { _sync.Release(); }
    }

    private async Task Configure(string playlist, string guide, bool live, bool epg)
    {
        // The private file paths also identify our entries if the user removes one in Jellyfin.
        var options = (LiveTvOptions)config.GetConfiguration("livetv");
        var host = options.TunerHosts.FirstOrDefault(i => i.Type == "m3u" && i.Url == playlist);
        var provider = options.ListingProviders.FirstOrDefault(i => i.Type == "xmltv" && i.Path == guide);
        if (!epg && provider != null) listings.DeleteListingsProvider(provider.Id);
        if (!live)
        {
            if (host != null)
            {
                // 10.11 removes tuners through the configuration manager. 12 moved it to the tuner manager.
                if (typeof(ITunerHostManager).GetMethod("DeleteTunerHost") is { } remove)
                    remove.Invoke(tuners, [host.Id]);
                else
                {
                    options = (LiveTvOptions)config.GetConfiguration("livetv");
                    options.TunerHosts = options.TunerHosts.Where(t => t.Id != host.Id).ToArray();
                    config.SaveConfiguration("livetv", options);
                    var refresh = tasks.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask.Key == "RefreshGuide");
                    if (refresh != null) tasks.QueueScheduledTask(refresh.ScheduledTask, new TaskOptions());
                }
            }
            return;
        }

        host ??= new TunerHostInfo { Type = "m3u", Url = playlist, FriendlyName = "Moonbase Xtream", AllowStreamSharing = true };
        var saved = await tuners.SaveTunerHost(host, !epg);
        if (epg)
        {
            provider ??= new ListingsProviderInfo { Type = "xmltv", Path = guide };
            provider.EnableAllTuners = false;
            provider.EnabledTuners = [saved.Id];
            await listings.SaveListingProvider(provider, false, false);
        }
    }

    private async Task BuildPlaylist(XtreamSettings cfg, string path, CancellationToken ct)
    {
        var groups = (await client.Groups(cfg, "live", ct)).ToDictionary(g => g.Id, g => g.Name);
        using var response = await client.Request(cfg, ct, "get_live_streams");
        if (response.RootElement.ValueKind != JsonValueKind.Array) throw new XtreamError("No channel list received.");
        await using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        WritePlaylist(writer, response.RootElement, groups, cfg, ct);
    }

    internal static void WritePlaylist(TextWriter writer, JsonElement channels,
        Dictionary<string, string> groups, XtreamSettings cfg, CancellationToken ct)
    {
        static string Clean(string value) => value.Replace('"', '\'').Replace('\r', ' ').Replace('\n', ' ').Trim();
        var selected = cfg.LiveGroups.ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>();
        writer.WriteLine("#EXTM3U");
        foreach (var row in channels.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            var group = row.Read("category_id");
            if (selected.Count > 0 && !selected.Contains(group)) continue;
            var id = row.Read("stream_id");
            if (!XtreamJson.Id(id) || row.Text("stream_type") is { } kind && kind != "live" || !seen.Add(id)) continue;
            var name = Clean(row.Text("name") ?? id);
            var epg = Clean(row.Text("epg_channel_id") ?? id);
            var icon = Clean(XtreamClient.Artwork(cfg, row.Text("stream_icon")) ?? "");
            var label = Clean(groups.GetValueOrDefault(group) ?? "");
            var number = row.Number("num") ?? seen.Count;
            writer.WriteLine($"#EXTINF:-1 tvg-id=\"{epg}\" tvg-chno=\"{number}\" tvg-logo=\"{icon}\" group-title=\"{label}\",{name}");
            writer.WriteLine(cfg.Stream("live", id, "ts"));
        }
        if (seen.Count == 0) throw new XtreamError("No live channels matched. The existing playlist was kept.");
    }

    internal static async Task ValidateGuide(string path, CancellationToken ct)
    {
        // XMLTV commonly includes a DOCTYPE. Never load external resources.
        var settings = new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
        using var reader = XmlReader.Create(path, settings);
        if (await reader.MoveToContentAsync() != XmlNodeType.Element || reader.LocalName != "tv")
            throw new XtreamError("Invalid XMLTV guide.");
        bool hasChannels = false;
        while (await reader.ReadAsync())
        {
            ct.ThrowIfCancellationRequested();
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "channel") hasChannels = true;
        }
        if (!hasChannels) throw new XtreamError("Empty XMLTV guide.");
    }
}

public sealed class XtreamRefreshTask(XtreamSync sync) : IScheduledTask
{
    public string Name => "Refresh Xtream live TV and guide";
    public string Key => "MoonfinXtreamRefresh";
    public string Description => "Update the Moonbase playlist and XMLTV file, then refresh Jellyfin Live TV.";
    public string Category => "Moonfin";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        try { await sync.Run(null, cancellationToken); }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new XtreamError("Xtream refresh failed. Check the connection in Moonbase Live TV settings.");
        }
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
        [TaskTriggers.Daily(TimeSpan.FromHours(3))];
}
