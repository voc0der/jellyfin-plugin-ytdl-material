using Jellyfin.Data.Enums;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YtdlMaterial.Library;

/// <summary>
/// The library the plugin fills, as it stands after <see cref="LibraryFolderManager.EnsureAsync"/>.
/// </summary>
/// <param name="Folder">The library's folder, which holds the plugin's items.</param>
/// <param name="Name">The library's name now.</param>
/// <param name="Changed">Whether the library was created or renamed just now, which gives it a new id.</param>
/// <param name="Problem">Something that did not stop synchronization but needs the administrator, if anything.</param>
public sealed record LibraryHandle(Folder Folder, string Name, bool Changed, string? Problem);

/// <summary>
/// Keeps the library the plugin fills.
/// </summary>
/// <remarks>
/// <para>
/// The library is recognized by its folder, the plugin's own, never by its name, so it is found
/// again after a rename in the dashboard. Items are children of that folder, so a rename, which
/// gives the library a new id, leaves every item, its id and its watch state where they were.
/// </para>
/// <para>
/// It is a Music Videos library, and its videos are music videos: jellyfin-web gives that type
/// Videos and Playlists views and no photo views, draws its home row with wide cards, and search
/// lists its items under Videos. Every metadata and image fetcher is off, so nothing but
/// ytdl-material describes its items, and trickplay and chapter-image extraction are off, because
/// each would read every video in full.
/// </para>
/// <para>
/// Earlier versions made a Home Videos library. Such a library is switched over in place, keeping
/// its id, its name and who may see it.
/// </para>
/// </remarks>
public class LibraryFolderManager
{
    /// <summary>
    /// The path of the folder that holds audio kept out of the library.
    /// </summary>
    /// <remarks>
    /// Not a folder on disk: Jellyfin takes a path like this for a remote one, so a library scan
    /// never removes the folder, which no library lists, and never looks inside it.
    /// </remarks>
    internal const string PlaylistOnlyFolderPath = "ytdl-material://playlists-only";

    private const string MusicVideoType = nameof(MusicVideo);

    private readonly ILibraryManager _libraryManager;
    private readonly PluginPaths _paths;
    private readonly LibraryRenamer _renamer;
    private readonly ILogger<LibraryFolderManager> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryFolderManager"/> class.
    /// </summary>
    /// <param name="libraryManager">Jellyfin's library manager.</param>
    /// <param name="paths">The plugin's paths.</param>
    /// <param name="renamer">Renames the library.</param>
    /// <param name="logger">Logger.</param>
    public LibraryFolderManager(ILibraryManager libraryManager, PluginPaths paths, LibraryRenamer renamer, ILogger<LibraryFolderManager> logger)
    {
        _libraryManager = libraryManager;
        _paths = paths;
        _renamer = renamer;
        _logger = logger;
    }

    /// <summary>
    /// Builds the options a new library is created with.
    /// </summary>
    /// <param name="folder">The library's folder.</param>
    /// <returns>The options.</returns>
    internal static LibraryOptions CreateOptions(string folder)
    {
        return new LibraryOptions
        {
            Enabled = true,
            PathInfos = [new MediaPathInfo(folder)],
            EnablePhotos = false,
            EnableRealtimeMonitor = false,
            EnableChapterImageExtraction = false,
            ExtractChapterImagesDuringLibraryScan = false,
            EnableTrickplayImageExtraction = false,
            ExtractTrickplayImagesDuringLibraryScan = false,
            EnableLUFSScan = false,
            SaveLocalMetadata = false,
            EnableEmbeddedTitles = false,
            EnableEmbeddedExtrasTitles = false,
            EnableEmbeddedEpisodeInfos = false,
            AutomaticRefreshIntervalDays = 0,
            MetadataSavers = [],
            SubtitleDownloadLanguages = [],
            SaveSubtitlesWithMedia = false,
            TypeOptions = [NoFetchers(MusicVideoType), NoFetchers("Video"), NoFetchers("Audio")]
        };
    }

    /// <summary>
    /// Builds the options that turn every metadata and image fetcher off for one item type.
    /// </summary>
    /// <param name="type">The item type's name.</param>
    /// <returns>The options.</returns>
    internal static TypeOptions NoFetchers(string type) => new()
    {
        Type = type,
        MetadataFetchers = [],
        MetadataFetcherOrder = [],
        ImageFetchers = [],
        ImageFetcherOrder = []
    };

    /// <summary>
    /// Makes sure the library exists, under the configured name, and finds its folder.
    /// </summary>
    /// <param name="desiredName">The configured name.</param>
    /// <param name="appliedName">The name the plugin last applied, or <c>null</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The library.</returns>
    public virtual async Task<LibraryHandle> EnsureAsync(string desiredName, string? appliedName, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_paths.LibraryFolder);

        // Jellyfin skips a library whose folder is empty, taking it for a drive that is not
        // mounted. A hidden file keeps it from being empty, and Jellyfin imports no hidden file.
        if (!File.Exists(_paths.LibraryMarkerFile))
        {
            await File.WriteAllTextAsync(
                _paths.LibraryMarkerFile,
                "This folder belongs to the ytdl-material plugin. Its library's items stream from ytdl-material and have no files here.\n",
                cancellationToken).ConfigureAwait(false);
        }

        var created = false;
        string? problem = null;
        var library = FindLibrary();
        if (library is null)
        {
            _logger.LogInformation("Creating the {Name} library", desiredName);
            await _libraryManager.AddVirtualFolder(desiredName, CollectionTypeOptions.musicvideos, CreateOptions(_paths.LibraryFolder), refreshLibrary: false).ConfigureAwait(false);
            library = FindLibrary() ?? throw new InvalidOperationException("Jellyfin did not create the library.");
            created = true;
        }
        else if (!string.Equals(library.Name, desiredName, StringComparison.Ordinal)
            && !string.Equals(appliedName, desiredName, StringComparison.Ordinal))
        {
            // Only a change of the setting renames. A rename made in the dashboard leaves the
            // setting as it was, so it is left alone here too.
            _logger.LogInformation("Renaming the {Old} library to {New}", library.Name, desiredName);
            problem = await _renamer.RenameAsync(library.Name, desiredName).ConfigureAwait(false);
            if (problem is null)
            {
                // A renamed library is a new library to Jellyfin, with a new id, and replacing the
                // old one removes everything that was filed under it. Done here, before anything
                // is written, the items written next land under the new one and stay there.
                // removeRoot, as Jellyfin's own rename does: without it the old library stays
                // listed next to the new one. The first pass removes the old library from the
                // database but not from the list of libraries Jellyfin keeps in memory, which is
                // what users' home screens are built from; the second pass reads that list again.
                await _libraryManager.ValidateTopLibraryFolders(cancellationToken, removeRoot: true).ConfigureAwait(false);
                await _libraryManager.ValidateTopLibraryFolders(cancellationToken, removeRoot: true).ConfigureAwait(false);
                created = true;
            }

            library = FindLibrary() ?? library;
        }

        problem ??= await EnsureMusicVideosAsync(library, cancellationToken).ConfigureAwait(false);

        var folder = FindFolder();
        if (folder is null)
        {
            await _libraryManager.ValidateTopLibraryFolders(cancellationToken).ConfigureAwait(false);
            folder = FindFolder()
                ?? throw new InvalidOperationException("Jellyfin has not set the library's folder up yet. The next synchronization will try again.");
        }

        return new LibraryHandle(folder, library.Name, created, problem);
    }

    /// <summary>
    /// Makes a library an earlier version made as a Home Videos library a Music Videos library,
    /// with every fetcher off for music videos.
    /// </summary>
    /// <param name="library">The library.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Why it could not be done yet, or <c>null</c>.</returns>
    private async Task<string?> EnsureMusicVideosAsync(VirtualFolderInfo library, CancellationToken cancellationToken)
    {
        var isMusicVideos = library.CollectionType == CollectionTypeOptions.musicvideos;
        var hasOptions = library.LibraryOptions?.GetTypeOptions(MusicVideoType) is not null;
        if (isMusicVideos && hasOptions)
        {
            return null;
        }

        if (!Guid.TryParse(library.ItemId, out var id) || _libraryManager.GetItemById(id) is not CollectionFolder collection)
        {
            return $"The {library.Name} library could not be made a Music Videos library yet. The next synchronization will try again.";
        }

        // Fetchers first: a music video Jellyfin refreshes must find nothing to ask.
        if (!hasOptions)
        {
            var options = collection.GetLibraryOptions();
            options.TypeOptions = [.. options.TypeOptions, NoFetchers(MusicVideoType)];
            collection.UpdateLibraryOptions(options);
        }

        if (!isMusicVideos)
        {
            _logger.LogInformation("Making the {Name} library a Music Videos library, which has Videos and Playlists views", library.Name);

            // Jellyfin keeps a library's type twice: on its item, where users' views read it and
            // which nothing ever reads from disk again, and as the marker file in its folder, which
            // the dashboard's list reads. The item comes first, so a failure in between leaves the
            // marker as it was, and the next synchronization does both again.
            collection.CollectionType = CollectionType.musicvideos;
            await collection.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
            foreach (var marker in Directory.EnumerateFiles(collection.Path, "*.collection"))
            {
                File.Delete(marker);
            }

            await File.WriteAllBytesAsync(Path.Join(collection.Path, "musicvideos.collection"), [], cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>
    /// Finds the library's folder item: a child of Jellyfin's root folder with the folder's path.
    /// </summary>
    /// <returns>The folder, or <c>null</c> when Jellyfin has not made it yet.</returns>
    private Folder? FindFolder()
    {
        var target = Normalize(_paths.LibraryFolder);
        return _libraryManager.RootFolder.Children
            .OfType<Folder>()
            .FirstOrDefault(child => child.Path is not null && string.Equals(Normalize(child.Path), target, StringComparison.Ordinal))
            ?? _libraryManager.FindByPath(_paths.LibraryFolder, isFolder: true) as Folder;
    }

    /// <summary>
    /// Finds the folder that holds items kept out of the library, reached only through playlists.
    /// </summary>
    /// <returns>The folder, or <c>null</c> when it has not been needed yet.</returns>
    public virtual Folder? FindPlaylistOnlyFolder()
        => _libraryManager.GetItemById(_libraryManager.GetNewItemId(PlaylistOnlyFolderPath, typeof(Folder))) as Folder;

    /// <summary>
    /// Makes sure the folder that holds items kept out of the library exists, and finds it.
    /// </summary>
    /// <remarks>
    /// It sits beside the libraries' own folders, under Jellyfin's root, and belongs to no
    /// library. Jellyfin limits what a user lists, searches and sees on the home screen to the
    /// libraries they may open, so nothing in it shows anywhere but in the playlists that hold it,
    /// which play it like any other item. Blocked tags apply to it as they do everywhere.
    /// </remarks>
    /// <returns>The folder.</returns>
    public virtual Folder EnsurePlaylistOnlyFolder()
    {
        if (FindPlaylistOnlyFolder() is { } existing)
        {
            return existing;
        }

        var folder = new Folder
        {
            Id = _libraryManager.GetNewItemId(PlaylistOnlyFolderPath, typeof(Folder)),
            Name = "ytdl-material playlists only",
            Path = PlaylistOnlyFolderPath
        };
        _libraryManager.RootFolder.AddChild(folder);
        return folder;
    }

    /// <summary>
    /// Finds the library by its folder.
    /// </summary>
    /// <returns>The library, or <c>null</c> when there is none.</returns>
    public virtual VirtualFolderInfo? FindLibrary()
    {
        var target = Normalize(_paths.LibraryFolder);
        return (_libraryManager.GetVirtualFolders() ?? [])
            .FirstOrDefault(library => (library.Locations ?? []).Any(location => string.Equals(Normalize(location), target, StringComparison.Ordinal)));
    }

    private static string Normalize(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
