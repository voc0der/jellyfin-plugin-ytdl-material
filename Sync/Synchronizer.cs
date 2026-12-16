using System.Security.Cryptography;
using System.Text;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.YtdlMaterial.Catalog;
using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Library;
using Jellyfin.Plugin.YtdlMaterial.Security;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YtdlMaterial.Sync;

/// <summary>
/// Brings the library in line with ytdl-material.
/// </summary>
/// <remarks>
/// <para>
/// One synchronization does everything: items, thumbnails, chapters, playlists, who sees what,
/// and the removal of anything ytdl-material no longer has. It is incremental: items whose
/// metadata did not change are not written, and when ytdl-material's library hash and the
/// plugin's settings are what they were last time, and every item is still in place, the catalog
/// is not read at all.
/// </para>
/// <para>
/// Nothing is removed on the strength of a failure. A catalog that could not be read in full,
/// for any reason, stops the synchronization before anything changes, and a catalog with no
/// files at all, while the library has items, changes neither the library, its playlists nor
/// who sees them: that is far more often a wrong address or an empty test server than a
/// deliberately emptied library.
/// </para>
/// </remarks>
public class Synchronizer
{
    private readonly YtdlSecretSource _secrets;
    private readonly YtdlCatalogReader _reader;
    private readonly LibraryFolderManager _folders;
    private readonly ItemWriter _items;
    private readonly PlaylistWriter _playlists;
    private readonly AccessWriter _access;
    private readonly SyncStateStore _store;
    private readonly UserChoiceStore _choices;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly ILogger<Synchronizer> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _running;

    /// <summary>
    /// Initializes a new instance of the <see cref="Synchronizer"/> class.
    /// </summary>
    /// <param name="secrets">Supplies the admin API key.</param>
    /// <param name="reader">Reads the catalog.</param>
    /// <param name="folders">Keeps the library.</param>
    /// <param name="items">Writes items.</param>
    /// <param name="playlists">Writes playlists.</param>
    /// <param name="access">Writes who sees what.</param>
    /// <param name="store">Keeps the synchronization state.</param>
    /// <param name="choices">What users chose for themselves.</param>
    /// <param name="libraryManager">Jellyfin's library manager.</param>
    /// <param name="userManager">Jellyfin's user manager.</param>
    /// <param name="logger">Logger.</param>
    public Synchronizer(
        YtdlSecretSource secrets,
        YtdlCatalogReader reader,
        LibraryFolderManager folders,
        ItemWriter items,
        PlaylistWriter playlists,
        AccessWriter access,
        SyncStateStore store,
        UserChoiceStore choices,
        ILibraryManager libraryManager,
        IUserManager userManager,
        ILogger<Synchronizer> logger)
    {
        _secrets = secrets;
        _reader = reader;
        _folders = folders;
        _items = items;
        _playlists = playlists;
        _access = access;
        _store = store;
        _choices = choices;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _logger = logger;
    }

    /// <summary>
    /// Runs one synchronization.
    /// </summary>
    /// <param name="configuration">The settings.</param>
    /// <param name="progress">Progress, from 0 to 100.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>What it did; <c>null</c> when the integration is switched off.</returns>
    public virtual async Task<SyncSummary?> RunAsync(PluginConfiguration configuration, IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(progress);

        if (!configuration.Enabled)
        {
            _logger.LogInformation("ytdl-material integration is switched off; the library is left as it is");
            return null;
        }

        if (string.IsNullOrWhiteSpace(configuration.YtdlUrl) || _secrets.ResolveApiKey(configuration) is null)
        {
            // Not set up yet, which is not a failure: the first save of the settings synchronizes.
            _logger.LogInformation("ytdl-material is not set up yet; enter its address and admin API key in the plugin's settings");
            return null;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Exchange(ref _running, 1);
        var state = _store.Load();
        state.LastAttemptUtc = DateTime.UtcNow;
        try
        {
            var summary = await RunLockedAsync(configuration, state, progress, cancellationToken).ConfigureAwait(false);
            state.LastSuccessUtc = DateTime.UtcNow;
            state.LastError = null;
            state.LastSummary = summary;
            return summary;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            state.LastError = Describe(ex);
            _logger.LogError(ex, "Synchronizing with ytdl-material failed: {Reason}", LogSanitizer.ForLog(state.LastError));
            throw;
        }
        finally
        {
            try
            {
                _store.Save(state);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not save the synchronization state");
            }

            Interlocked.Exchange(ref _running, 0);
            _gate.Release();
        }
    }

    /// <summary>
    /// Gets a value indicating whether a synchronization is running now.
    /// </summary>
    public bool IsRunning => Volatile.Read(ref _running) == 1;

    /// <summary>
    /// Turns a failure into a message for the status page.
    /// </summary>
    /// <param name="ex">The failure.</param>
    /// <returns>The message.</returns>
    internal static string Describe(Exception ex) => ex switch
    {
        YtdlConfigurationException or YtdlConnectionException or YtdlApiException => ex.Message,
        InvalidOperationException => ex.Message,
        _ => "Synchronization failed unexpectedly. See the Jellyfin log for details."
    };

    /// <summary>
    /// Hashes everything outside the catalog that decides what the library holds.
    /// </summary>
    /// <param name="connection">The server.</param>
    /// <param name="configuration">The settings.</param>
    /// <param name="linkBase">The base of every item's stream link.</param>
    /// <param name="showingAll">The users who chose to see every account's files, and may, which decides who playlists are shared with.</param>
    /// <returns>The hash.</returns>
    internal static string InputsFingerprint(YtdlConnection connection, PluginConfiguration configuration, string linkBase, IReadOnlySet<Guid> showingAll)
    {
        var options = ImportOptions.From(configuration);
        var text = string.Join(
            '\n',
            "v3",
            linkBase,
            connection.Fingerprint,
            options.ToString(),
            configuration.FilterContentByUser,
            configuration.SyncDeletions,
            configuration.GetLibraryName(),
            string.Join(',', showingAll.Order().Select(id => id.ToString("N"))));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static IReadOnlyList<YtdlUser> Accounts(SyncState state)
        => state.Accounts.Select(account => new YtdlUser(account.Uid, account.Name, account.LibraryShared)).ToArray();

    private static HashSet<string> Owners(SyncState state, IEnumerable<YtdlUser> accounts)
    {
        var owners = state.Items.Values.Select(record => record.Owner).OfType<string>().ToHashSet(StringComparer.Ordinal);
        owners.UnionWith(accounts.Select(account => account.Uid));
        return owners;
    }

    private async Task<SyncSummary> RunLockedAsync(PluginConfiguration configuration, SyncState state, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var connection = YtdlConnection.Create(configuration.YtdlUrl, _secrets.ResolveApiKey(configuration));
        var showingAll = _choices.ShowingAllLibraries(configuration);
        var inputs = InputsFingerprint(connection, configuration, _items.LinkBase, showingAll);
        var debug = configuration.DebugLogging;

        // Read before the catalog, so a change made while the catalog is read leaves the hash
        // stale and is picked up by the next synchronization rather than lost.
        var hash = await _reader.GetLibraryHashAsync(connection, cancellationToken).ConfigureAwait(false);
        progress.Report(2);

        var library = await _folders.EnsureAsync(configuration.GetLibraryName(), state.AppliedLibraryName, cancellationToken).ConfigureAwait(false);
        if (library.Problem is null)
        {
            state.AppliedLibraryName = configuration.GetLibraryName();
        }

        var summary = new SyncSummary();
        if (library.Problem is not null)
        {
            summary.Warnings.Add(library.Problem);
        }

        if (hash is not null
            && string.Equals(hash, state.LibraryHash, StringComparison.Ordinal)
            && string.Equals(inputs, state.InputsFingerprint, StringComparison.Ordinal)
            && state.LastError is null
            && !library.Changed
            && IsLibraryIntact(state, library.Folder))
        {
            Trace(debug, "ytdl-material's library hash is unchanged and every item is in place; nothing to read");
            summary.CatalogRead = false;
            summary.Items = state.Items.Count;
            summary.Playlists = state.Playlists.Count;

            // Cheap, and catches Jellyfin users created or renamed since the last synchronization.
            var accounts = Accounts(state);
            summary.UsersUpdated = await _access.ApplyAsync(accounts, Owners(state, accounts), configuration.FilterContentByUser && state.MultiUser, configuration.AllowUserUnfilter).ConfigureAwait(false);
            progress.Report(100);
            return summary;
        }

        Trace(debug, "Reading ytdl-material's catalog");
        var catalog = await _reader.ReadAsync(connection, cancellationToken).ConfigureAwait(false);
        summary.CatalogRead = true;
        progress.Report(10);
        Trace(debug, "Read {Files} files, {Playlists} playlists and {Subscriptions} subscriptions from {Accounts} accounts", catalog.Files.Count, catalog.Playlists.Count, catalog.Subscriptions.Count, catalog.Users.Count);

        var options = ImportOptions.From(configuration);
        var plan = CatalogPlanner.Plan(catalog, options);

        // Asked before any item is written, which replaces what the state holds. A catalog with
        // no files, while the library has items, is far more often a wrong address or an empty
        // test server than an emptied library, so neither the library nor its playlists change.
        var emptyCatalog = catalog.Files.Count == 0 && state.Items.Count > 0;
        if (emptyCatalog)
        {
            summary.Warnings.Add("ytdl-material reported no files at all, so the library, its playlists and who sees them were left as they were. Check the address and key.");
        }

        await WriteItemsAsync(connection, library.Folder, catalog, plan, options, emptyCatalog, state, summary, configuration, progress, cancellationToken).ConfigureAwait(false);
        progress.Report(85);

        // Every playlist would be planned without entries, or not at all, and written so.
        if (!emptyCatalog)
        {
            await WritePlaylistsAsync(connection, catalog, plan, state, summary, configuration, showingAll, cancellationToken).ConfigureAwait(false);
        }

        progress.Report(95);

        // Nor does an empty catalog say who sees what: the wrong server may have other accounts,
        // or be in single-user mode, which would switch filtering off. The accounts last read stay.
        if (!emptyCatalog)
        {
            state.MultiUser = catalog.MultiUser;
            state.Accounts = catalog.Users.Select(user => new AccountRecord { Uid = user.Uid, Name = user.Name, LibraryShared = user.LibraryShared }).ToList();
        }

        var known = Accounts(state);
        summary.UsersUpdated = await _access.ApplyAsync(known, Owners(state, known), configuration.FilterContentByUser && state.MultiUser, configuration.AllowUserUnfilter).ConfigureAwait(false);

        if (summary.Warnings.Count == 0)
        {
            state.LibraryHash = hash;
            state.InputsFingerprint = inputs;
        }
        else
        {
            // Something was left undone, so the next synchronization must not skip the catalog.
            state.LibraryHash = null;
        }

        summary.Items = state.Items.Count;
        summary.Playlists = state.Playlists.Count;
        _logger.LogInformation(
            "Synchronized with ytdl-material: {Items} items ({Added} added, {Updated} updated, {Removed} removed, {Restored} restored), {Playlists} playlists",
            summary.Items,
            summary.Added,
            summary.Updated,
            summary.Removed,
            summary.Restored,
            summary.Playlists);
        progress.Report(100);
        return summary;
    }

    private async Task WriteItemsAsync(
        YtdlConnection connection,
        Folder folder,
        YtdlCatalog catalog,
        CatalogPlan plan,
        ImportOptions options,
        bool emptyCatalog,
        SyncState state,
        SyncSummary summary,
        PluginConfiguration configuration,
        IProgress<double> progress,
        CancellationToken cancellationToken)
    {
        var written = new Dictionary<string, ItemRecord>(StringComparer.Ordinal);

        // Items kept to playlists live in a folder outside the library, made when first needed. An
        // item moves between the two when the setting changes, keeping its id and watch state.
        var playlistOnly = plan.Files.Any(options.InPlaylistsOnly) ? _folders.EnsurePlaylistOnlyFolder() : _folders.FindPlaylistOnlyFolder();
        var present = PresentItemIds(folder, playlistOnly);
        for (var index = 0; index < plan.Files.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = plan.Files[index];
            var target = options.InPlaylistsOnly(file) ? playlistOnly! : folder;
            state.Items.TryGetValue(file.Uid, out var record);
            try
            {
                var (change, updated) = await _items.WriteAsync(connection, target, file, record, present.Contains(_items.IdFor(file)), cancellationToken).ConfigureAwait(false);
                written[file.Uid] = updated;
                switch (change)
                {
                    case ItemChange.Added:
                        summary.Added++;
                        break;
                    case ItemChange.Updated:
                        summary.Updated++;
                        break;
                    case ItemChange.Restored:
                        summary.Restored++;
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One bad record never takes the rest of the library with it, and never loses
                // the item it already has.
                _logger.LogWarning(ex, "Could not write the item for {Uid}", LogSanitizer.ForLog(file.Uid));
                summary.Warnings.Add("Could not write \"" + file.Title + "\".");
                if (record is not null)
                {
                    written[file.Uid] = record;
                }
            }

            progress.Report(10 + (70.0 * (index + 1) / Math.Max(1, plan.Files.Count)));
        }

        var inCatalog = catalog.Files.Select(file => file.Uid).ToHashSet(StringComparer.Ordinal);
        foreach (var (uid, record) in state.Items)
        {
            if (written.ContainsKey(uid))
            {
                continue;
            }

            // Gone from ytdl-material: removed only when deletions are synchronized. Still there
            // but no longer imported, because a setting changed: always removed.
            var deletedUpstream = !inCatalog.Contains(uid);
            if (emptyCatalog || (deletedUpstream && !configuration.SyncDeletions))
            {
                written[uid] = record;
                continue;
            }

            try
            {
                _items.Remove(uid, record, folder);
                summary.Removed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not remove the item for {Uid}", LogSanitizer.ForLog(uid));
                summary.Warnings.Add("Could not remove an item ytdl-material no longer has.");
                written[uid] = record;
            }
        }

        state.Items = written;
    }

    private async Task WritePlaylistsAsync(
        YtdlConnection connection,
        YtdlCatalog catalog,
        CatalogPlan plan,
        SyncState state,
        SyncSummary summary,
        PluginConfiguration configuration,
        IReadOnlySet<Guid> showingAll,
        CancellationToken cancellationToken)
    {
        var filtering = configuration.FilterContentByUser && catalog.MultiUser;
        var users = _userManager.GetUsers().ToArray();
        var access = users.ToDictionary(user => user.Id, user => AccessPlanner.For(user.Username, catalog.Users, showingAll.Contains(user.Id)));
        var administrator = users
            .Where(user => user.HasPermission(PermissionKind.IsAdministrator))
            .OrderBy(user => user.Username, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        var itemIds = state.Items.ToDictionary(pair => pair.Key, pair => pair.Value.ItemId, StringComparer.Ordinal);
        var audioOnly = state.Items.ToDictionary(pair => pair.Key, pair => pair.Value.IsAudio, StringComparer.Ordinal);
        var accountNames = catalog.Users.ToDictionary(user => user.Uid, user => user.Name, StringComparer.Ordinal);

        var kept = new Dictionary<string, PlaylistRecord>(StringComparer.Ordinal);
        foreach (var planned in plan.Playlists)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var audience = Audience(planned, filtering, users, access, administrator);
            state.Playlists.TryGetValue(planned.Key, out var record);
            if (audience is null)
            {
                continue;
            }

            // A playlist other accounts see too is named for its owner, so two accounts' playlists
            // of the same name can be told apart.
            var named = planned;
            if (catalog.MultiUser && planned.Owner is not null && (audience.Public || audience.SharedWith.Count > 0))
            {
                named = planned with { Name = planned.Name + " (" + accountNames.GetValueOrDefault(planned.Owner, planned.Owner) + ")" };
            }

            var isAudioOnly = named.Uids.Count > 0 && named.Uids.All(uid => audioOnly.GetValueOrDefault(uid));
            try
            {
                var (written, _) = await _playlists.WriteAsync(connection, named, audience, itemIds, isAudioOnly, record, cancellationToken).ConfigureAwait(false);
                kept[planned.Key] = written;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not write playlist {Name}", LogSanitizer.ForLog(planned.Name));
                summary.Warnings.Add("Could not write the playlist \"" + planned.Name + "\".");
                if (record is not null)
                {
                    kept[planned.Key] = record;
                }
            }
        }

        foreach (var (key, record) in state.Playlists)
        {
            if (kept.ContainsKey(key))
            {
                continue;
            }

            try
            {
                _playlists.Remove(record);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not remove a playlist ytdl-material no longer has");
                kept[key] = record;
            }
        }

        state.Playlists = kept;
    }

    /// <summary>
    /// Works out who owns and sees a playlist.
    /// </summary>
    /// <returns>The audience, or <c>null</c> when nobody in Jellyfin should see it.</returns>
    private static PlaylistAudience? Audience(
        PlannedPlaylist planned,
        bool filtering,
        IReadOnlyList<User> users,
        IReadOnlyDictionary<Guid, UserAccess> access,
        User? administrator)
    {
        if (!filtering || planned.Owner is null)
        {
            // Everyone sees everything, so the playlist is public, owned by an administrator.
            return administrator is null ? null : new PlaylistAudience(administrator.Id, [], true);
        }

        var owner = users.FirstOrDefault(user => string.Equals(access[user.Id].MatchedAccount, planned.Owner, StringComparison.Ordinal));
        if (owner is null)
        {
            // Nobody in Jellyfin is this account, and a playlist cannot be shared without an owner.
            return null;
        }

        var shared = users
            .Where(user => !user.Id.Equals(owner.Id) && access[user.Id].Sees(planned.Owner))
            .Select(user => user.Id)
            .ToArray();
        return new PlaylistAudience(owner.Id, shared, false);
    }

    // The library's items and those kept to playlists outside it. Plain videos too: an earlier
    // version wrote videos as those, and each is still there, under the id its music video gets,
    // until a pass over the catalog makes it one.
    private HashSet<Guid> PresentItemIds(Folder folder, Folder? playlistOnly)
    {
        var present = new HashSet<Guid>();
        foreach (var parent in new[] { folder, playlistOnly }.OfType<Folder>())
        {
            present.UnionWith(_libraryManager.GetItemIds(new InternalItemsQuery
            {
                ParentId = parent.Id,
                IncludeItemTypes = [BaseItemKind.MusicVideo, BaseItemKind.Video, BaseItemKind.Audio]
            }));
        }

        return present;
    }

    private bool IsLibraryIntact(SyncState state, Folder folder)
    {
        var present = PresentItemIds(folder, _folders.FindPlaylistOnlyFolder());
        if (!state.Items.Values.All(record => present.Contains(record.ItemId)))
        {
            return false;
        }

        // A plain video is one an earlier version wrote, and the catalog is read to make it a
        // music video, which the library's views show.
        if (_libraryManager.GetItemIds(new InternalItemsQuery { ParentId = folder.Id, IncludeItemTypes = [BaseItemKind.Video] }).Count > 0)
        {
            return false;
        }

        return state.Playlists.Values.All(record => _libraryManager.GetItemById(record.PlaylistId) is not null);
    }

    private void Trace(bool debug, string message, params object[] args)
    {
#pragma warning disable CA2254 // The templates are this class's own constants.
        if (debug)
        {
            _logger.LogInformation(message, args);
        }
        else
        {
            _logger.LogDebug(message, args);
        }
#pragma warning restore CA2254
    }
}
