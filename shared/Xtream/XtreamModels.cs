using System.Text.Json;
using System.Text.Json.Serialization;

namespace Moonfin.Xtream;

// The admin API never serializes this type back to a client.
public sealed record XtreamSettings
{
    public bool Enabled { get; init; }
    public string Url { get; init; } = "";
    public string Username { get; init; } = "";
    public string Password { get; init; } = "";
    public bool Live { get; init; } = true;
    public bool Guide { get; init; } = true;
    public bool Movies { get; init; } = true;
    public bool Series { get; init; } = true;
    public string[] LiveGroups { get; init; } = [];

    public override string ToString() => $"XtreamSettings (enabled = {Enabled})";

    // An account change must not associate a different title with a user's history.
    [JsonIgnore]
    public string Prefix
    {
        get
        {
            using var hash = System.Security.Cryptography.SHA256.Create();
            var bytes = hash.ComputeHash(System.Text.Encoding.UTF8.GetBytes(Url + "\n" + Username));
            return "moonfin.xt." + BitConverter.ToString(bytes, 0, 12).Replace("-", "") + ".";
        }
    }

    internal Uri Api(string? action = null, string? key = null, string? value = null, bool xml = false)
    {
        var path = xml ? "/xmltv.php" : "/player_api.php";
        var url = Url + path + "?username=" + Uri.EscapeDataString(Username) + "&password=" + Uri.EscapeDataString(Password);
        if (action != null) url += "&action=" + action;
        if (key != null && value != null) url += "&" + key + "=" + Uri.EscapeDataString(value);
        return new Uri(url);
    }

    internal string Stream(string type, string id, string extension) =>
        $"{Url}/{type}/{Uri.EscapeDataString(Username)}/{Uri.EscapeDataString(Password)}/{id}.{extension}";

    internal XtreamSettings Normalize(XtreamSettings current)
    {
        if (!Enabled && string.IsNullOrWhiteSpace(Url)) return new();
        if (!Uri.TryCreate(Url?.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || string.IsNullOrWhiteSpace(Username))
            throw new XtreamError("Enter the server base URL and username.");
        var url = uri.AbsoluteUri.TrimEnd('/');
        var user = Username.Trim();
        var pass = Password;
        if (string.IsNullOrEmpty(pass) && url == current.Url && user == current.Username) pass = current.Password;
        if (string.IsNullOrWhiteSpace(pass)) throw new XtreamError("Enter the password for this account.");
        return this with { Url = url, Username = user, Password = pass, LiveGroups = (LiveGroups ?? []).Distinct().ToArray() };
    }
}

public sealed record XtreamGroup(string Id, string Name);
public sealed record VodItem(string Kind, string Id, string Name, string? Image = null,
    string? Summary = null, int? Year = null, int? Number = null, int? Season = null,
    string? SeriesId = null, long? RunTimeTicks = null, string? ItemId = null,
    [property: JsonIgnore] string Extension = "mp4");
public sealed record VodPage(IReadOnlyList<VodItem> Items, int TotalRecordCount);
public sealed record VodSelection(string Kind, string Id, string Account, string? GroupId = null, string? SeriesId = null);
internal sealed class XtreamError(string message) : Exception(message);

internal static class XtreamJson
{
    internal static JsonElement Field(this JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;

    internal static string Read(this JsonElement item, string key) => item.Field(key) is var field &&
        field.ValueKind is JsonValueKind.String or JsonValueKind.Number ? field.ToString().Trim() : "";

    internal static string? Text(this JsonElement item, string key) => item.Read(key) is { Length: > 0 } s ? s : null;
    internal static int? Number(this JsonElement item, string key) => int.TryParse(item.Read(key), out var n) ? n : null;
    internal static bool Id(string? id) => id is { Length: > 0 and <= 20 } && id.All(c => c is >= '0' and <= '9');
    internal static string Format(string ext) => ext.Length is > 0 and <= 8 && ext.All(c =>
        c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9')
        ? ext.ToLowerInvariant() : "mp4";

    internal static long? Duration(this JsonElement info)
    {
        var seconds = info.Number("duration_secs");
        if (seconds > 0) return TimeSpan.FromSeconds(seconds.Value).Ticks;
        var duration = info.Read("duration");
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        // TimeSpan interprets bare numbers as days. Xtream uses seconds.
        if (double.TryParse(duration, System.Globalization.NumberStyles.Float, culture, out var value))
            return value is > 0 and <= int.MaxValue ? TimeSpan.FromSeconds(value).Ticks : null;
        return TimeSpan.TryParse(duration, culture, out var d) && d > TimeSpan.Zero ? d.Ticks : null;
    }
}
