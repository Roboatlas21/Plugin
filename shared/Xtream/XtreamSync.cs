using System.Text;
using System.Text.Json;
using System.Xml;
namespace Moonfin.Xtream;

public sealed class XtreamStore
{
    private readonly string _file;
    private volatile XtreamSettings _current;
    internal XtreamSettings Current => _current;
    internal string DirectoryPath { get; }

    public XtreamStore(string directory, Action<string>? warn = null)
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
            warn?.Invoke("Could not read Moonbase Xtream settings. Xtream is disabled until the settings are repaired.");
        }
    }

    internal void Protect()
    {
        Directory.CreateDirectory(DirectoryPath);
#if NETSTANDARD2_1
        // Emby's host runs on .NET 8, but its plugin SDK targets .NET Standard.
        if (Path.DirectorySeparatorChar == '/')
        {
            var mode = typeof(File).Assembly.GetType("System.IO.UnixFileMode", throwOnError: true)!;
            var chmod = typeof(File).GetMethod("SetUnixFileMode", [typeof(string), mode]);
            if (chmod == null) throw new XtreamError("Unable to protect the Xtream data directory.");
            chmod.Invoke(null, [DirectoryPath, Enum.ToObject(mode, 448)]); // 0700
        }
#else
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(DirectoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#endif
    }

    internal static void Publish(string source, string target)
    {
        if (File.Exists(target)) File.Replace(source, target, null);
        else File.Move(source, target);
    }

    internal void Save(XtreamSettings settings)
    {
        Protect();
        File.WriteAllBytes(_file + ".tmp", JsonSerializer.SerializeToUtf8Bytes(settings));
        XtreamStore.Publish(_file + ".tmp", _file);
        _current = settings;
    }
}

public interface IXtreamLiveTv
{
    Task Configure(string playlist, string guide, bool live, bool epg, CancellationToken ct);
}

public sealed class XtreamSync(XtreamStore store, XtreamClient client, IXtreamLiveTv liveTv)
{
    private readonly SemaphoreSlim _sync = new(1, 1);

    internal async Task Refresh(IProgress<double> progress, CancellationToken ct)
    {
        try { await Run(null, ct).ConfigureAwait(false); }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            throw new XtreamError("Xtream refresh failed. Check the connection in Moonbase Live TV settings.");
        }
        progress.Report(100);
    }

    internal async Task Run(XtreamSettings? input, CancellationToken ct)
    {
        await _sync.WaitAsync(ct);
        try
        {
            var previous = store.Current;
            var cfg = input?.Normalize(previous) ?? previous;
            if (input is null && (!cfg.Enabled || !cfg.Live)) return;
            if (cfg.Enabled) await client.Authenticate(cfg, ct);
            store.Protect();
            var playlist = Path.Combine(store.DirectoryPath, "live.m3u");
            var guide = Path.Combine(store.DirectoryPath, "guide.xml");
            var live = cfg.Enabled && cfg.Live;
            var epg = live && cfg.Guide;
            var changed = new Stack<(string Path, string? Backup)>();
            void Publish(string path)
            {
                var backup = File.Exists(path) ? path + ".previous" : null;
                if (backup == null) File.Move(path + ".part", path);
                else File.Replace(path + ".part", path, backup);
                changed.Push((path, backup));
            }

            var configuring = false;
            try
            {
                if (live)
                {
                    await BuildPlaylist(cfg, playlist + ".part", ct);
                    if (epg)
                    {
                        await client.DownloadGuide(cfg, guide + ".part", ct);
                        await ValidateGuide(guide + ".part", ct);
                    }
                    ct.ThrowIfCancellationRequested();
                    if (epg) Publish(guide);
                    Publish(playlist);
                }

                configuring = true;
                await liveTv.Configure(playlist, guide, live, epg, ct);
                ct.ThrowIfCancellationRequested();
                if (input != null) store.Save(cfg);
            }
            catch
            {
                // Host configuration can fail after accepting the tuner but before saving XMLTV.
                // Restore its inputs first, even if the HTTP request has already been cancelled.
                foreach (var (path, backup) in changed)
                {
                    if (backup == null) File.Delete(path);
                    else XtreamStore.Publish(backup, path);
                }
                if (configuring)
                {
                    var wasLive = previous.Enabled && previous.Live && File.Exists(playlist);
                    await liveTv.Configure(playlist, guide, wasLive,
                        wasLive && previous.Guide && File.Exists(guide), CancellationToken.None);
                }
                throw;
            }
            finally
            {
                File.Delete(playlist + ".part");
                File.Delete(guide + ".part");
            }
            foreach (var (_, backup) in changed)
                if (backup != null) File.Delete(backup);
            if (!live) File.Delete(playlist);
            if (!epg) File.Delete(guide);
        }
        finally { _sync.Release(); }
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
        bool hasChannels = false, hasProgrammes = false;
        while (await reader.ReadAsync())
        {
            ct.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1) continue;
            if (reader.LocalName == "channel") hasChannels = true;
            if (reader.LocalName == "programme") hasProgrammes = true;
        }
        if (!hasChannels || !hasProgrammes) throw new XtreamError("Empty XMLTV guide.");
    }
}
