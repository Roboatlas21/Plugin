using System.Globalization;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Moonfin.Xtream;

namespace Emby.Plugins.Moonfin.Services;

/// <summary>Only items used for playback or a user action are materialized in Emby.</summary>
public sealed partial class XtreamChannel(ILibraryManager library, IUserManager users, IChannelManager manager)
    : IChannel, IRequiresMediaInfoCallback, IHasChannelFeatures, IXtreamChannel
{
    private readonly AsyncLocal<ChannelItemInfo[]?> _pending = new();
    private Channel? _root;
    private Channel Root => _root ??= FindRoot(library) ?? throw new XtreamError("Refresh Internet Channels in Emby.");

    internal static Channel? FindRoot(ILibraryManager library) => library.GetItemList(new InternalItemsQuery
    {
        IncludeItemTypes = [nameof(Channel)], Recursive = true, EnableTotalRecordCount = false
    }).OfType<Channel>().SingleOrDefault(item => item.Name == ChannelName);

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

    private Task<Dictionary<string, VodItem>> ReadIndex(XtreamSettings cfg, CancellationToken ct,
        Guid? savedFor = null, bool resume = false)
    {
        var query = InChannel();
        if (savedFor is { } userId)
        {
            query.User = users.GetUserById(userId) ?? throw new XtreamError("Unknown user.");
            if (resume) query.IsResumable = true;
            else query.IsFavorite = true;
        }
        return Task.FromResult(IndexRows(library.GetItemList(query, ct), cfg.Prefix));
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
        if (_pending.Value is { } path)
            for (var i = 0; i < path.Length; ++i)
                if ((i == 0 ? "" : path[i - 1].Id) == folder) items.Add(path[i]);

        foreach (var row in rows)
        {
            if (row.ParentId != parent.InternalId) continue;
            var key = row.ExternalId;
            if (string.IsNullOrEmpty(key) || !key.StartsWith("moonfin.xt.", StringComparison.Ordinal))
                throw new XtreamError("Unexpected VOD folder entry.");
            if (items.Count > 0 && items[0].Id == key) continue;
            items.Add(Restore(row));
        }
        return Task.FromResult(new ChannelItemResult { Items = items, TotalRecordCount = items.Count });
    }

    // Emby stores the placeholder on the channel item. BaseItem.Path is empty for callback sources.
    private string Extension(BaseItem row) => row is Folder ? "" :
        XtreamJson.Format(manager.GetStaticMediaSources(row, Root).FirstOrDefault()?.Container ?? "");

    private static XtreamSettings? Current => Plugin.Instance?.XtreamStore.Current;
    private Task<BaseItem?> FindMedia(string id, CancellationToken ct) => Task.FromResult(Find(id));
    private static Task Prepare(BaseItem item, MediaSourceInfo source, CancellationToken ct) => Task.CompletedTask;
    private static void Configure(ChannelItemInfo info)
    {
        info.DateModified = DateTimeOffset.UnixEpoch;
        info.LockedFields = [MetadataFields.Name, MetadataFields.Overview, MetadataFields.Runtime];
    }

    private async Task<string> Insert(ChannelItemInfo[] path, CancellationToken ct)
    {
        var key = path[^1].Id;
        if (Find(key) is { } existing) return Id(existing);
        try
        {
            _pending.Value = path;
            await manager.RefreshChannelContent(this, path.Length, null, ct).ConfigureAwait(false);
            return Find(key) is { } saved ? Id(saved) : throw new XtreamError("Emby could not create this item.");
        }
        finally { _pending.Value = null; }
    }
}
