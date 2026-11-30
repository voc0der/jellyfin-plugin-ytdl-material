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
/// It is a Home Videos library: its views show each video's thumbnail at its own shape rather than
/// as a movie poster, its home row is wide, and search lists its items under Videos. Every
/// metadata and image fetcher is off, so nothing but ytdl-material describes its items, and
/// trickplay and chapter-image extraction are off, because each would read every video in full.
/// </para>
/// </remarks>
public class LibraryFolderManager
{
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
        TypeOptions NoFetchers(string type) => new()
        {
            Type = type,
            MetadataFetchers = [],
            MetadataFetcherOrder = [],
            ImageFetchers = [],
            ImageFetcherOrder = []
        };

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
            TypeOptions = [NoFetchers("Video"), NoFetchers("Audio")]
        };
    }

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
            await _libraryManager.AddVirtualFolder(desiredName, CollectionTypeOptions.homevideos, CreateOptions(_paths.LibraryFolder), refreshLibrary: false).ConfigureAwait(false);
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
