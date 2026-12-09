using System.Security.Cryptography;
using System.Text;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.YtdlMaterial.Catalog;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Playlists;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YtdlMaterial.Library;

/// <summary>
/// Who a playlist belongs to, and who else sees it.
/// </summary>
/// <param name="Owner">The Jellyfin user that owns it.</param>
/// <param name="SharedWith">Other Jellyfin users it is shared with, read only.</param>
/// <param name="Public">Whether every Jellyfin user sees it.</param>
public sealed record PlaylistAudience(Guid Owner, IReadOnlyList<Guid> SharedWith, bool Public);

/// <summary>
/// Creates, updates and removes the library's playlists.
/// </summary>
/// <remarks>
/// They are ordinary Jellyfin playlists, kept in ytdl-material's order. Each refers to the
/// library's items by id, so a video in several playlists is one item in all of them. Removing a
/// playlist removes only the playlist, never the videos in it.
/// </remarks>
public class PlaylistWriter
{
    private static readonly TimeSpan ImageTimeout = TimeSpan.FromSeconds(30);

    private readonly IPlaylistManager _playlistManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IYtdlClient _client;
    private readonly PluginPaths _paths;
    private readonly ILogger<PlaylistWriter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaylistWriter"/> class.
    /// </summary>
    /// <param name="playlistManager">Jellyfin's playlist manager.</param>
    /// <param name="libraryManager">Jellyfin's library manager.</param>
    /// <param name="client">The ytdl-material client, for covers.</param>
    /// <param name="paths">The plugin's paths.</param>
    /// <param name="logger">Logger.</param>
    public PlaylistWriter(IPlaylistManager playlistManager, ILibraryManager libraryManager, IYtdlClient client, PluginPaths paths, ILogger<PlaylistWriter> logger)
    {
        _playlistManager = playlistManager;
        _libraryManager = libraryManager;
        _client = client;
        _paths = paths;
        _logger = logger;
    }

    /// <summary>
    /// Writes a playlist.
    /// </summary>
    /// <param name="connection">The server, for the cover.</param>
    /// <param name="planned">The playlist as it should be.</param>
    /// <param name="audience">Who owns and sees it.</param>
    /// <param name="itemIds">The library's item ids, by file id.</param>
    /// <param name="isAudioOnly">Whether every file in it is audio only.</param>
    /// <param name="record">What was written for it last time, or <c>null</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The record to keep, and whether anything changed.</returns>
    public virtual async Task<(PlaylistRecord Record, bool Changed)> WriteAsync(
        YtdlConnection connection,
        PlannedPlaylist planned,
        PlaylistAudience audience,
        IReadOnlyDictionary<string, Guid> itemIds,
        bool isAudioOnly,
        PlaylistRecord? record,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(planned);
        ArgumentNullException.ThrowIfNull(audience);

        var ids = planned.Uids.Where(itemIds.ContainsKey).Select(uid => itemIds[uid]).ToArray();
        var shares = audience.SharedWith.Where(user => !user.Equals(audience.Owner)).Distinct().Order().ToArray();
        var fingerprint = Fingerprint(planned.Name, ids, audience.Owner, shares, audience.Public);

        var existing = record is null ? null : _libraryManager.GetItemById(record.PlaylistId) as Playlist;
        if (existing is not null && !existing.OwnerUserId.Equals(audience.Owner))
        {
            // Jellyfin cannot hand a playlist to another owner, so it is made again for the new one.
            Remove(record!);
            existing = null;
        }

        var changed = false;
        Guid playlistId;
        if (existing is null)
        {
            var result = await _playlistManager.CreatePlaylist(new PlaylistCreationRequest
            {
                Name = planned.Name,
                ItemIdList = ids,
                UserId = audience.Owner,
                MediaType = isAudioOnly ? MediaType.Audio : MediaType.Video,
                Users = shares.Select(user => new PlaylistUserPermissions(user, false)).ToArray(),
                Public = audience.Public
            }).ConfigureAwait(false);
            playlistId = Guid.Parse(result.Id);
            changed = true;
        }
        else
        {
            playlistId = existing.Id;
            var sameItems = existing.LinkedChildren.Select(child => child.ItemId ?? Guid.Empty).SequenceEqual(ids);
            if (!string.Equals(record!.Fingerprint, fingerprint, StringComparison.Ordinal) || !sameItems)
            {
                // Name and sharing first, in an update of their own. An update that replaces the
                // items also queues a metadata refresh, which reads the name back from the
                // playlist's saved metadata: queued before a new name was saved, it can put the old
                // one back. Renamed first, the saved name is already the new one, and a rename
                // alone queues no refresh at all.
                await _playlistManager.UpdatePlaylist(new PlaylistUpdateRequest
                {
                    Id = playlistId,
                    UserId = audience.Owner,
                    Name = planned.Name,
                    Users = shares.Select(user => new PlaylistUserPermissions(user, false)).ToArray(),
                    Public = audience.Public
                }).ConfigureAwait(false);

                if (!sameItems)
                {
                    await _playlistManager.UpdatePlaylist(new PlaylistUpdateRequest
                    {
                        Id = playlistId,
                        UserId = audience.Owner,
                        Ids = ids
                    }).ConfigureAwait(false);
                }

                changed = true;
            }
        }

        var cover = await EnsureCoverAsync(connection, playlistId, planned, record, cancellationToken).ConfigureAwait(false);
        return (new PlaylistRecord { PlaylistId = playlistId, OwnerUserId = audience.Owner, Fingerprint = fingerprint, CoverFileUid = cover }, changed);
    }

    /// <summary>
    /// Removes a playlist. The videos in it stay.
    /// </summary>
    /// <param name="record">The playlist's record.</param>
    public virtual void Remove(PlaylistRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (_libraryManager.GetItemById(record.PlaylistId) is Playlist playlist)
        {
            _libraryManager.DeleteItem(playlist, new DeleteOptions { DeleteFileLocation = true }, true);
        }
    }

    internal static string Fingerprint(string name, IReadOnlyList<Guid> ids, Guid owner, IReadOnlyList<Guid> shares, bool isPublic)
    {
        var builder = new StringBuilder("v1\n")
            .Append(name).Append('\n')
            .Append(owner.ToString("N")).Append('\n')
            .Append(isPublic).Append('\n')
            .AppendJoin(',', shares.Select(id => id.ToString("N"))).Append('\n')
            .AppendJoin(',', ids.Select(id => id.ToString("N")));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private async Task<string?> EnsureCoverAsync(YtdlConnection connection, Guid playlistId, PlannedPlaylist planned, PlaylistRecord? record, CancellationToken cancellationToken)
    {
        if (_libraryManager.GetItemById(playlistId) is not Playlist playlist)
        {
            return null;
        }

        // A channel or subscription has artwork of its own, its avatar or cover; a playlist uses
        // its first video's thumbnail, as ytdl-material shows it.
        var coverKey = planned.SubscriptionId is not null ? "subscription:" + planned.SubscriptionId : planned.CoverFileUid;
        var current = playlist.GetImageInfo(ImageType.Primary, 0);
        if (coverKey is null
            || (current is not null && File.Exists(current.Path) && string.Equals(record?.CoverFileUid, coverKey, StringComparison.Ordinal)))
        {
            return record?.CoverFileUid;
        }

        YtdlImage? image = null;
        try
        {
            if (planned.SubscriptionId is not null)
            {
                image = await _client.GetImageAsync(connection, "subscriptionArtwork/" + Uri.EscapeDataString(planned.SubscriptionId), planned.Owner, ImageTimeout, cancellationToken).ConfigureAwait(false);
            }

            if (image is null && planned.CoverFileUid is not null)
            {
                image = await _client.GetImageAsync(connection, "thumbnail/" + Uri.EscapeDataString(planned.CoverFileUid), planned.Owner, ImageTimeout, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is YtdlApiException or YtdlConnectionException)
        {
            _logger.LogDebug(ex, "Could not fetch the cover of playlist {Name}", planned.Name);
            return record?.CoverFileUid;
        }

        if (image is null)
        {
            return record?.CoverFileUid;
        }

        var extension = image.ContentType switch
        {
            "image/png" => ".png",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            _ => ".jpg"
        };
        var path = _paths.PlaylistCover(planned.Key, extension);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, image.Bytes, cancellationToken).ConfigureAwait(false);
        playlist.SetImage(new ItemImageInfo { Path = path, Type = ImageType.Primary, DateModified = File.GetLastWriteTimeUtc(path) }, 0);
        await _libraryManager.UpdateImagesAsync(playlist, forceUpdate: true).ConfigureAwait(false);
        return coverKey;
    }
}
