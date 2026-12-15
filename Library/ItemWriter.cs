using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.YtdlMaterial.Catalog;
using Jellyfin.Plugin.YtdlMaterial.Playback;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using MediaBrowser.Controller.Chapters;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using AudioItem = MediaBrowser.Controller.Entities.Audio.Audio;

namespace Jellyfin.Plugin.YtdlMaterial.Library;

/// <summary>
/// What writing one item did.
/// </summary>
public enum ItemChange
{
    /// <summary>Nothing needed changing.</summary>
    None,

    /// <summary>The item was created.</summary>
    Added,

    /// <summary>The item existed and was updated.</summary>
    Updated,

    /// <summary>The item had been deleted in Jellyfin and was created again, with its old id.</summary>
    Restored
}

/// <summary>
/// Creates, updates and removes the library's items.
/// </summary>
/// <remarks>
/// <para>
/// Every item is written from ytdl-material's record alone. An item's id derives from its file's
/// id, so the same file always becomes the same item: a playlist entry, a resume position and a
/// favorite all keep pointing at it across synchronizations, restarts, renames, and even after the
/// item is deleted in Jellyfin and put back by the next synchronization.
/// </para>
/// <para>
/// Items are not files. Their path is their stream link, which Jellyfin treats as a remote
/// location: a library scan neither probes nor removes them, and deleting one in Jellyfin deletes
/// nothing anywhere else.
/// </para>
/// </remarks>
public class ItemWriter
{
    /// <summary>
    /// The provider id holding the ytdl-material file id.
    /// </summary>
    public const string FileIdProvider = "YtdlMaterial";

    /// <summary>
    /// The provider id holding the page the file was downloaded from.
    /// </summary>
    public const string SourceUrlProvider = "YtdlMaterialUrl";

    private static readonly TimeSpan ImageTimeout = TimeSpan.FromSeconds(30);

    private readonly ILibraryManager _libraryManager;
    private readonly IChapterManager _chapterManager;
    private readonly IYtdlClient _client;
    private readonly PluginPaths _paths;
    private readonly StreamLinks _links;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ILogger<ItemWriter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ItemWriter"/> class.
    /// </summary>
    /// <param name="libraryManager">Jellyfin's library manager.</param>
    /// <param name="chapterManager">Jellyfin's chapter store.</param>
    /// <param name="client">The ytdl-material client, for thumbnails.</param>
    /// <param name="paths">The plugin's paths.</param>
    /// <param name="links">Builds stream links.</param>
    /// <param name="userManager">Jellyfin's user manager, whose users' watch state a retyped item keeps.</param>
    /// <param name="userDataManager">Jellyfin's store of watch state.</param>
    /// <param name="logger">Logger.</param>
    public ItemWriter(
        ILibraryManager libraryManager,
        IChapterManager chapterManager,
        IYtdlClient client,
        PluginPaths paths,
        StreamLinks links,
        IUserManager userManager,
        IUserDataManager userDataManager,
        ILogger<ItemWriter> logger)
    {
        _libraryManager = libraryManager;
        _chapterManager = chapterManager;
        _client = client;
        _paths = paths;
        _links = links;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _logger = logger;
    }

    /// <summary>
    /// Gets the base every item's stream link starts with. When it changes, every item's link
    /// does, so a synchronization must not skip the catalog.
    /// </summary>
    public virtual string LinkBase => _links.Base;

    /// <summary>
    /// Gets the id a file's item has.
    /// </summary>
    /// <param name="file">The file.</param>
    /// <returns>The item id.</returns>
    public virtual Guid IdFor(YtdlFile file)
    {
        ArgumentNullException.ThrowIfNull(file);

        // Video, not MusicVideo: a video keeps the id it had before videos became music videos,
        // and with it its watch state, its places in playlists and every link to it.
        return _libraryManager.GetNewItemId("ytdl-material:file:" + file.Uid, file.IsAudio ? typeof(AudioItem) : typeof(Video));
    }

    /// <summary>
    /// Writes a file's item.
    /// </summary>
    /// <param name="connection">The server, for thumbnails.</param>
    /// <param name="folder">The folder it belongs in: the library's, or the one for items kept to playlists.</param>
    /// <param name="file">The file.</param>
    /// <param name="record">What was written for it last time, or <c>null</c>.</param>
    /// <param name="inDatabase">Whether Jellyfin's database holds the item now.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>What changed, and the record to keep.</returns>
    public virtual async Task<(ItemChange Change, ItemRecord Record)> WriteAsync(
        YtdlConnection connection,
        Folder folder,
        YtdlFile file,
        ItemRecord? record,
        bool inDatabase,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(file);

        var id = IdFor(file);
        var path = _links.For(file.Uid, StreamVariant.Original);
        var fingerprint = Fingerprint(file, path);
        // Jellyfin keeps items in memory after removing them from its database, for instance when
        // a library it replaces takes them along, so only the database says whether one exists.
        var existing = inDatabase ? _libraryManager.GetItemById(id) : null;

        var retyped = false;
        IReadOnlyList<(User User, UserItemData Data)> watchState = [];
        if (existing is not null && !HasItsType(existing, file))
        {
            // A plain video an earlier version wrote. An item's type never changes, so it is made
            // again as a music video under the same id. Removing it removes every user's watch
            // state for it too, so that is read first and given to the music video.
            watchState = WatchState(existing);
            _libraryManager.DeleteItem(existing, new DeleteOptions { DeleteFileLocation = false }, ParentOf(existing, folder), true);
            existing = null;
            retyped = true;
        }

        var change = ItemChange.None;
        BaseItem item;
        if (existing is null)
        {
            item = file.IsAudio ? new AudioItem() : new MusicVideo();
            item.Id = id;
            Apply(item, file, path);
            folder.AddChild(item);
            foreach (var (user, data) in watchState)
            {
                _userDataManager.SaveUserData(user, item, data, UserDataSaveReason.Import, cancellationToken);
            }

            change = retyped ? ItemChange.Updated : record is null ? ItemChange.Added : ItemChange.Restored;
        }
        else
        {
            item = existing;
            if (!string.Equals(record?.Fingerprint, fingerprint, StringComparison.Ordinal)
                || !item.ParentId.Equals(folder.Id)
                || !string.Equals(item.Path, path, StringComparison.Ordinal))
            {
                Apply(item, file, path);
                Folder? left = null;
                if (!item.ParentId.Equals(folder.Id))
                {
                    left = FolderById(item.ParentId);
                    item.SetParent(folder);
                }

                await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, cancellationToken).ConfigureAwait(false);
                if (left is not null)
                {
                    // Moved, into the library or out of it. Folders keep their children in memory,
                    // and a library's Folders view lists those, so both read theirs again.
                    left.Children = null;
                    folder.Children = null;
                }

                change = ItemChange.Updated;
            }
        }

        var thumbnailVersion = await EnsureThumbnailAsync(connection, item, file, record, cancellationToken).ConfigureAwait(false);
        EnsureChapters(item, file, change != ItemChange.None);

        return (change, new ItemRecord
        {
            ItemId = id,
            Owner = file.Owner,
            IsAudio = file.IsAudio,
            Fingerprint = fingerprint,
            ThumbnailVersion = thumbnailVersion
        });
    }

    /// <summary>
    /// Removes an item, and its cached thumbnail.
    /// </summary>
    /// <param name="uid">The file's id.</param>
    /// <param name="record">The item's record.</param>
    /// <param name="folder">The library's folder, for an item whose own folder is gone.</param>
    /// <returns><c>true</c> when an item was removed.</returns>
    public virtual bool Remove(string uid, ItemRecord record, Folder folder)
    {
        ArgumentNullException.ThrowIfNull(record);
        DeleteThumbnails(uid);

        var item = _libraryManager.GetItemById(record.ItemId);
        if (item is null)
        {
            return false;
        }

        // DeleteFileLocation off: the item's path is a stream link, and the original lives in
        // ytdl-material, which nothing here ever asks to delete anything.
        _libraryManager.DeleteItem(item, new DeleteOptions { DeleteFileLocation = false }, ParentOf(item, folder), true);
        return true;
    }

    /// <summary>
    /// Finds an item's folder, which may be the one outside the library, so that folder is the
    /// one that forgets it.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="folder">The library's folder.</param>
    /// <returns>The item's folder; the library's when the item has none.</returns>
    private Folder ParentOf(BaseItem item, Folder folder)
        => item.ParentId.Equals(folder.Id) ? folder : FolderById(item.ParentId) ?? folder;

    private Folder? FolderById(Guid id) => id.Equals(Guid.Empty) ? null : _libraryManager.GetItemById(id) as Folder;

    /// <summary>
    /// Reads what each user has done with an item: played, favorite, resume position, rating and
    /// chosen streams. Users who have done nothing with it are left out.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <returns>Each such user and their state.</returns>
    private List<(User User, UserItemData Data)> WatchState(BaseItem item)
        => _userManager.GetUsers()
            .Select(user => (User: user, Data: _userDataManager.GetUserData(user, item) ?? new UserItemData { Key = string.Empty }))
            .Where(entry => HasWatchState(entry.Data))
            .ToList();

    private static bool HasWatchState(UserItemData data)
        => data.Played
            || data.IsFavorite
            || data.PlaybackPositionTicks > 0
            || data.PlayCount > 0
            || data.LastPlayedDate.HasValue
            || data.Rating.HasValue
            || data.Likes.HasValue
            || data.AudioStreamIndex.HasValue
            || data.SubtitleStreamIndex.HasValue;

    /// <summary>
    /// Gets whether an item is of the type a file's item has: audio for audio, a music video for
    /// a video.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="file">The file.</param>
    /// <returns><c>true</c> when it is.</returns>
    internal static bool HasItsType(BaseItem item, YtdlFile file)
        => file.IsAudio ? item is AudioItem : item is MusicVideo;

    /// <summary>
    /// Copies a file's metadata onto its item.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="file">The file.</param>
    /// <param name="path">The item's stream link.</param>
    internal static void Apply(BaseItem item, YtdlFile file, string path)
    {
        item.Name = file.Title;
        item.Path = path;
        item.Overview = file.Description;
        item.PremiereDate = file.UploadDate;
        item.ProductionYear = file.UploadDate?.Year;
        item.DateCreated = file.Registered ?? (item.DateCreated == DateTime.MinValue ? DateTime.UtcNow : item.DateCreated);
        item.DateModified = file.Registered ?? item.DateCreated;
        item.RunTimeTicks = file.Duration?.Ticks;
        item.Studios = file.Uploader is null ? [] : [file.Uploader];
        item.Container = file.Container;
        item.IsVirtualItem = false;

        // Jellyfin's lists collapse items that share this key, and a library scan is what would
        // normally set it, so an item made here without one would vanish into its neighbours.
        item.PresentationUniqueKey = item.CreatePresentationUniqueKey();

        // The owner tag is how filtering by user works, so it is always first and always there
        // in multi-user mode, whatever the source's own tags are.
        var tags = new List<string>();
        if (file.Owner is not null)
        {
            tags.Add(AccessPlanner.OwnerTag(file.Owner));
        }

        tags.AddRange(file.Tags.Where(tag => !AccessPlanner.IsOwnerTag(tag)));
        item.Tags = tags.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var genres = new List<string>();
        if (file.Category is not null)
        {
            genres.Add(file.Category);
        }

        genres.AddRange(file.Categories);
        item.Genres = genres.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        item.ProviderIds ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        item.ProviderIds[FileIdProvider] = file.Uid;
        if (file.SourceUrl is not null)
        {
            item.ProviderIds[SourceUrlProvider] = file.SourceUrl;
        }
        else
        {
            item.ProviderIds.Remove(SourceUrlProvider);
        }

        if (item is Video video)
        {
            video.VideoType = VideoType.VideoFile;
        }
        else if (item is AudioItem audio)
        {
            audio.Artists = file.Uploader is null ? [] : [file.Uploader];
            audio.AlbumArtists = audio.Artists;
        }
    }

    /// <summary>
    /// Hashes everything <see cref="Apply"/> writes, so an unchanged file is skipped.
    /// </summary>
    /// <param name="file">The file.</param>
    /// <param name="path">The item's stream link.</param>
    /// <returns>The hash.</returns>
    internal static string Fingerprint(YtdlFile file, string path)
    {
        var builder = new StringBuilder()
            .Append("v2\n")
            .Append(path).Append('\n')
            .Append(file.Title).Append('\n')
            .Append(file.Description).Append('\n')
            .Append(file.Uploader).Append('\n')
            .Append(file.SourceUrl).Append('\n')
            .Append(file.Owner).Append('\n')
            .Append(file.IsAudio).Append('\n')
            .Append(file.Duration?.Ticks.ToString(CultureInfo.InvariantCulture)).Append('\n')
            .Append(file.UploadDate?.ToString("O", CultureInfo.InvariantCulture)).Append('\n')
            .Append(file.Registered?.ToString("O", CultureInfo.InvariantCulture)).Append('\n')
            .Append(file.Container).Append('\n')
            .Append(file.Category).Append('\n')
            .AppendJoin('\u001f', file.Tags).Append('\n')
            .AppendJoin('\u001f', file.Categories).Append('\n')
            .AppendJoin('\u001f', file.Chapters.Select(chapter => chapter.StartSeconds.ToString("R", CultureInfo.InvariantCulture) + "=" + chapter.Title));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static string ExtensionFor(string contentType) => contentType switch
    {
        "image/png" => ".png",
        "image/webp" => ".webp",
        "image/gif" => ".gif",
        _ => ".jpg"
    };

    private void DeleteThumbnails(string uid)
    {
        foreach (var extension in new[] { ".jpg", ".png", ".webp", ".gif" })
        {
            try
            {
                File.Delete(_paths.Thumbnail(uid, extension));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not delete a cached thumbnail");
            }
        }
    }

    private async Task<string?> EnsureThumbnailAsync(
        YtdlConnection connection,
        BaseItem item,
        YtdlFile file,
        ItemRecord? record,
        CancellationToken cancellationToken)
    {
        var current = item.GetImageInfo(ImageType.Primary, 0);
        var have = current is not null && File.Exists(current.Path);
        var version = file.ThumbnailVersion ?? "present";
        if (have && string.Equals(record?.ThumbnailVersion, version, StringComparison.Ordinal))
        {
            return version;
        }

        YtdlImage? image;
        try
        {
            image = await _client.GetImageAsync(connection, "thumbnail/" + Uri.EscapeDataString(file.Uid), file.Owner, ImageTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is YtdlApiException or YtdlConnectionException)
        {
            // A missing thumbnail never fails the item: it is fetched again next time.
            _logger.LogDebug(ex, "Could not fetch the thumbnail of {Uid}", file.Uid);
            return record?.ThumbnailVersion;
        }

        if (image is null)
        {
            return have ? version : null;
        }

        var path = _paths.Thumbnail(file.Uid, ExtensionFor(image.ContentType));
        DeleteThumbnails(file.Uid);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, image.Bytes, cancellationToken).ConfigureAwait(false);

        // The image's own size is read by Jellyfin, so a wide thumbnail shows wide: nothing here
        // forces a poster's shape.
        item.SetImage(new ItemImageInfo { Path = path, Type = ImageType.Primary, DateModified = File.GetLastWriteTimeUtc(path) }, 0);
        await _libraryManager.UpdateImagesAsync(item, forceUpdate: true).ConfigureAwait(false);
        return version;
    }

    private void EnsureChapters(BaseItem item, YtdlFile file, bool itemChanged)
    {
        if (item is not Video || file.Chapters.Count == 0)
        {
            return;
        }

        // Jellyfin's first probe of a video replaces its chapters with the container's, which
        // may be none, so a video with none is given ytdl-material's again.
        if (!itemChanged && _chapterManager.GetChapters(item.Id).Count > 0)
        {
            return;
        }

        var chapters = file.Chapters
            .Select(chapter => new ChapterInfo { StartPositionTicks = TimeSpan.FromSeconds(chapter.StartSeconds).Ticks, Name = chapter.Title })
            .ToArray();
        _chapterManager.SaveChapters(item, chapters);
    }
}
