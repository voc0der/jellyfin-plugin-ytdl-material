using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;

namespace Jellyfin.Plugin.YtdlMaterial.Catalog;

/// <summary>
/// Where a playlist in the library comes from.
/// </summary>
public enum PlaylistSource
{
    /// <summary>A ytdl-material playlist.</summary>
    Playlist,

    /// <summary>A channel subscription.</summary>
    Channel,

    /// <summary>A playlist subscription.</summary>
    Subscription
}

/// <summary>
/// What to import, from the settings.
/// </summary>
/// <param name="Channels">Import channel subscriptions.</param>
/// <param name="Playlists">Import ytdl-material playlists.</param>
/// <param name="Standalone">Import files downloaded outside any subscription.</param>
/// <param name="Subscriptions">Import playlist subscriptions.</param>
/// <param name="Audio">Import audio-only files.</param>
/// <param name="Shorts">Import YouTube Shorts.</param>
/// <param name="AudioOnlyInPlaylists">Keep imported audio-only files out of the library, in playlists only.</param>
public sealed record ImportOptions(bool Channels, bool Playlists, bool Standalone, bool Subscriptions, bool Audio, bool Shorts, bool AudioOnlyInPlaylists)
{
    /// <summary>
    /// Reads the options from the settings.
    /// </summary>
    /// <param name="configuration">The settings.</param>
    /// <returns>The options.</returns>
    public static ImportOptions From(PluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return new ImportOptions(
            configuration.ImportChannels,
            configuration.ImportPlaylists,
            configuration.ImportStandaloneVideos,
            configuration.ImportSubscriptions,
            configuration.ImportAudio,
            configuration.ImportShorts,
            // Without audio there is nothing to keep out, so the setting changes nothing then.
            configuration.ImportAudio && configuration.AudioOnlyInPlaylists);
    }

    /// <summary>
    /// Gets whether a file's item is kept out of the library, reached only through playlists.
    /// </summary>
    /// <param name="file">The file.</param>
    /// <returns><c>true</c> for an audio-only file while audio is kept to playlists.</returns>
    public bool InPlaylistsOnly(YtdlFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return AudioOnlyInPlaylists && file.IsAudio;
    }
}

/// <summary>
/// A playlist the library should hold.
/// </summary>
/// <param name="Key">Identifies its source across synchronizations.</param>
/// <param name="Source">What kind of source it is.</param>
/// <param name="Owner">The ytdl-material account it belongs to, or <c>null</c> in single-user mode.</param>
/// <param name="Name">Its name.</param>
/// <param name="Uids">Its files, in order. Only files the library holds.</param>
/// <param name="CoverFileUid">The file whose thumbnail is its cover, if any.</param>
/// <param name="SubscriptionId">The subscription it mirrors, for channels and playlist subscriptions.</param>
public sealed record PlannedPlaylist(
    string Key,
    PlaylistSource Source,
    string? Owner,
    string Name,
    IReadOnlyList<string> Uids,
    string? CoverFileUid,
    string? SubscriptionId);

/// <summary>
/// What the library should hold, worked out from a catalog and the settings.
/// </summary>
/// <param name="Files">The files to have items for.</param>
/// <param name="Playlists">The playlists to have.</param>
public sealed record CatalogPlan(IReadOnlyList<YtdlFile> Files, IReadOnlyList<PlannedPlaylist> Playlists);

/// <summary>
/// Decides what the library holds.
/// </summary>
/// <remarks>
/// A file is imported when any enabled source includes it: it was downloaded on its own, for an
/// imported channel or playlist subscription, or it sits in an imported playlist. A file in two
/// sources is still one file, so it becomes one item that every playlist containing it refers to.
/// Audio-only files and Shorts are left out everywhere unless their own settings are on. While
/// audio is kept to playlists, an audio-only file no playlist holds is left out too: nothing else
/// would lead to it.
/// </remarks>
public static class CatalogPlanner
{
    /// <summary>
    /// Works out the plan.
    /// </summary>
    /// <param name="catalog">The catalog.</param>
    /// <param name="options">What to import.</param>
    /// <returns>The plan.</returns>
    public static CatalogPlan Plan(YtdlCatalog catalog, ImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(options);

        var subscriptions = catalog.Subscriptions
            .GroupBy(sub => (sub.Owner, sub.Id))
            .ToDictionary(group => group.Key, group => group.First());

        bool Eligible(YtdlFile file) => (options.Audio || !file.IsAudio) && (options.Shorts || !file.IsShort);

        var byUid = catalog.Files.Where(Eligible).ToDictionary(file => file.Uid, StringComparer.Ordinal);

        var playlistUids = options.Playlists
            ? catalog.Playlists.SelectMany(playlist => playlist.Uids.Where(uid => byUid.TryGetValue(uid, out var file) && file.Owner == playlist.Owner)).ToHashSet(StringComparer.Ordinal)
            : [];

        bool Included(YtdlFile file)
        {
            if (playlistUids.Contains(file.Uid))
            {
                return true;
            }

            // A file whose subscription is gone, because it was removed and its files kept, is
            // a file on its own now.
            if (file.SubscriptionId is null || !subscriptions.TryGetValue((file.Owner, file.SubscriptionId), out var sub))
            {
                return options.Standalone;
            }

            return sub.IsPlaylist ? options.Subscriptions : options.Channels;
        }

        var files = byUid.Values.Where(Included).OrderBy(file => file.Uid, StringComparer.Ordinal).ToArray();
        var imported = files.ToDictionary(file => file.Uid, StringComparer.Ordinal);

        var playlists = new List<PlannedPlaylist>();
        if (options.Playlists)
        {
            foreach (var playlist in catalog.Playlists)
            {
                // Same owner only: a playlist can only ever name its own account's files.
                var uids = playlist.Uids.Where(uid => imported.TryGetValue(uid, out var file) && file.Owner == playlist.Owner).ToArray();
                playlists.Add(new PlannedPlaylist(
                    Key("playlist", playlist.Owner, playlist.Id),
                    PlaylistSource.Playlist,
                    playlist.Owner,
                    playlist.Name,
                    uids,
                    // The cover is one of the playlist's own entries, so it is never another
                    // account's thumbnail.
                    playlist.CoverFileUid is { } cover && uids.Contains(cover, StringComparer.Ordinal) ? cover : uids.FirstOrDefault(),
                    null));
            }
        }

        foreach (var sub in subscriptions.Values)
        {
            if (sub.IsPlaylist ? !options.Subscriptions : !options.Channels)
            {
                continue;
            }

            var members = files.Where(file => file.Owner == sub.Owner && file.SubscriptionId == sub.Id);

            // A channel reads newest first, as it does on the channel's page. A playlist
            // subscription keeps the order it was downloaded in, which is the playlist's own.
            var ordered = sub.IsPlaylist
                ? members.OrderBy(file => file.Registered ?? DateTime.MaxValue).ThenBy(file => file.UploadDate ?? DateTime.MaxValue)
                : members.OrderByDescending(file => file.UploadDate ?? DateTime.MinValue).ThenByDescending(file => file.Registered ?? DateTime.MinValue);
            var uids = ordered.ThenBy(file => file.Uid, StringComparer.Ordinal).Select(file => file.Uid).ToArray();

            playlists.Add(new PlannedPlaylist(
                Key(sub.IsPlaylist ? "subscription" : "channel", sub.Owner, sub.Id),
                sub.IsPlaylist ? PlaylistSource.Subscription : PlaylistSource.Channel,
                sub.Owner,
                sub.Name,
                uids,
                uids.FirstOrDefault(),
                sub.Id));
        }

        if (options.AudioOnlyInPlaylists)
        {
            var listed = playlists.SelectMany(playlist => playlist.Uids).ToHashSet(StringComparer.Ordinal);
            files = files.Where(file => !options.InPlaylistsOnly(file) || listed.Contains(file.Uid)).ToArray();
        }

        return new CatalogPlan(files, playlists.OrderBy(playlist => playlist.Key, StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// Builds the key a playlist is known by across synchronizations.
    /// </summary>
    /// <param name="kind">The kind of source.</param>
    /// <param name="owner">The owning account, or <c>null</c>.</param>
    /// <param name="id">The source's id.</param>
    /// <returns>The key.</returns>
    internal static string Key(string kind, string? owner, string id) => kind + ":" + (owner ?? string.Empty) + ":" + id;
}
