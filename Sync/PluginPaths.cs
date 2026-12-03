using MediaBrowser.Common.Configuration;

namespace Jellyfin.Plugin.YtdlMaterial.Sync;

/// <summary>
/// Where this plugin keeps what it generates. Everything lives under one folder in Jellyfin's
/// data directory, so removing that folder removes all of it.
/// </summary>
public sealed class PluginPaths
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PluginPaths"/> class.
    /// </summary>
    /// <param name="applicationPaths">Jellyfin's paths.</param>
    public PluginPaths(IApplicationPaths applicationPaths)
        : this(Path.Join(applicationPaths.DataPath, "ytdl-material"))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginPaths"/> class at a given root, for tests.
    /// </summary>
    /// <param name="root">The root folder.</param>
    internal PluginPaths(string root)
    {
        Root = root;
    }

    /// <summary>
    /// Gets the root folder.
    /// </summary>
    public string Root { get; }

    /// <summary>
    /// Gets the folder the library points at.
    /// </summary>
    /// <remarks>
    /// It stays empty: the library's items are created by the plugin and point at the stream
    /// endpoint, not at files. Images are kept elsewhere, so a scan never imports one as a photo.
    /// Item ids derive from ytdl-material file ids, and this folder's path never changes, so
    /// renaming the library in Jellyfin moves nothing and keeps every item and its watch state.
    /// </remarks>
    public string LibraryFolder => Path.Join(Root, "library");

    /// <summary>
    /// Gets the hidden file that keeps the library's folder from being empty.
    /// </summary>
    public string LibraryMarkerFile => Path.Join(LibraryFolder, ".ytdl-material");

    /// <summary>
    /// Gets the folder thumbnails and playlist covers are cached in.
    /// </summary>
    public string ImagesFolder => Path.Join(Root, "images");

    /// <summary>
    /// Gets the synchronization state file.
    /// </summary>
    public string StateFile => Path.Join(Root, "state.json");

    /// <summary>
    /// Gets the file holding what each Jellyfin user chose for the library.
    /// </summary>
    public string UserChoicesFile => Path.Join(Root, "users.json");

    /// <summary>
    /// Gets the file holding the key stream links are signed with.
    /// </summary>
    public string StreamKeyFile => Path.Join(Root, "stream.key");

    /// <summary>
    /// Gets the path a file's thumbnail is cached at. Named by file id, never by title.
    /// </summary>
    /// <param name="uid">The file's id.</param>
    /// <param name="extension">The image's extension, with the dot.</param>
    /// <returns>The path.</returns>
    public string Thumbnail(string uid, string extension) => Path.Join(ImagesFolder, "files", SafeName(uid) + extension);

    /// <summary>
    /// Gets the path a playlist's cover is cached at.
    /// </summary>
    /// <param name="key">The playlist's key.</param>
    /// <param name="extension">The image's extension, with the dot.</param>
    /// <returns>The path.</returns>
    public string PlaylistCover(string key, string extension) => Path.Join(ImagesFolder, "playlists", SafeName(key) + extension);

    /// <summary>
    /// Makes an id safe to use as a file name: ids come from ytdl-material, so one must never be
    /// able to name a path outside the images folder.
    /// </summary>
    /// <param name="id">The id.</param>
    /// <returns>A file name built from the id.</returns>
    internal static string SafeName(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        var chars = id.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray();
        var name = new string(chars);

        // Two ids that differ only in replaced characters must not share a file.
        if (!name.Equals(id, StringComparison.Ordinal) || name.Length > 96)
        {
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id)))[..16].ToLowerInvariant();
            name = (name.Length > 64 ? name[..64] : name) + "-" + hash;
        }

        return name;
    }
}
