using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YtdlMaterial.Sync;

/// <summary>
/// What the plugin remembers between synchronizations.
/// </summary>
public sealed class SyncState
{
    /// <summary>Gets or sets ytdl-material's library hash at the last complete synchronization.</summary>
    public string? LibraryHash { get; set; }

    /// <summary>Gets or sets what the last complete synchronization was made with: server, key, settings.</summary>
    public string? InputsFingerprint { get; set; }

    /// <summary>Gets or sets the library name the plugin last applied, so a rename made in Jellyfin is left alone.</summary>
    public string? AppliedLibraryName { get; set; }

    /// <summary>Gets or sets whether ytdl-material ran in multi-user mode at the last synchronization.</summary>
    public bool MultiUser { get; set; }

    /// <summary>Gets or sets when the last synchronization started.</summary>
    public DateTime? LastAttemptUtc { get; set; }

    /// <summary>Gets or sets when the last complete synchronization finished.</summary>
    public DateTime? LastSuccessUtc { get; set; }

    /// <summary>Gets or sets why the last synchronization failed, or <c>null</c> when it did not.</summary>
    public string? LastError { get; set; }

    /// <summary>Gets or sets what the last synchronization changed.</summary>
    public SyncSummary? LastSummary { get; set; }

    /// <summary>Gets or sets the library's items, by ytdl-material file id.</summary>
    public Dictionary<string, ItemRecord> Items { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Gets or sets the library's playlists, by source key.</summary>
    public Dictionary<string, PlaylistRecord> Playlists { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Gets or sets ytdl-material's accounts at the last synchronization, so a Jellyfin user created in between is filtered at once.</summary>
    public List<AccountRecord> Accounts { get; set; } = [];
}

/// <summary>
/// A ytdl-material account, as last read.
/// </summary>
public sealed class AccountRecord
{
    /// <summary>Gets or sets the account's id.</summary>
    public string Uid { get; set; } = string.Empty;

    /// <summary>Gets or sets the account's user name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets whether the account shares its library with everyone.</summary>
    public bool LibraryShared { get; set; }
}

/// <summary>
/// One item the plugin made.
/// </summary>
public sealed class ItemRecord
{
    /// <summary>Gets or sets the item's id in Jellyfin.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets the ytdl-material account that owns the file, or <c>null</c> in single-user mode.</summary>
    public string? Owner { get; set; }

    /// <summary>Gets or sets whether the file is audio only.</summary>
    public bool IsAudio { get; set; }

    /// <summary>Gets or sets a hash of the metadata last written, to skip items that did not change.</summary>
    public string? Fingerprint { get; set; }

    /// <summary>Gets or sets the thumbnail version last downloaded.</summary>
    public string? ThumbnailVersion { get; set; }
}

/// <summary>
/// One playlist the plugin made.
/// </summary>
public sealed class PlaylistRecord
{
    /// <summary>Gets or sets the playlist's id in Jellyfin.</summary>
    public Guid PlaylistId { get; set; }

    /// <summary>Gets or sets the Jellyfin user that owns it.</summary>
    public Guid OwnerUserId { get; set; }

    /// <summary>Gets or sets a hash of the name, entries and sharing last written.</summary>
    public string? Fingerprint { get; set; }

    /// <summary>Gets or sets the file whose thumbnail is the cover now.</summary>
    public string? CoverFileUid { get; set; }
}

/// <summary>
/// What one synchronization did.
/// </summary>
public sealed class SyncSummary
{
    /// <summary>Gets or sets whether the catalog was read, rather than skipped because nothing changed.</summary>
    public bool CatalogRead { get; set; }

    /// <summary>Gets or sets how many items the library holds.</summary>
    public int Items { get; set; }

    /// <summary>Gets or sets how many items were added.</summary>
    public int Added { get; set; }

    /// <summary>Gets or sets how many items were updated.</summary>
    public int Updated { get; set; }

    /// <summary>Gets or sets how many items were removed.</summary>
    public int Removed { get; set; }

    /// <summary>Gets or sets how many items deleted in Jellyfin were put back.</summary>
    public int Restored { get; set; }

    /// <summary>Gets or sets how many playlists the library holds.</summary>
    public int Playlists { get; set; }

    /// <summary>Gets or sets how many Jellyfin users had their access changed.</summary>
    public int UsersUpdated { get; set; }

    /// <summary>Gets or sets problems that did not stop the synchronization.</summary>
    public List<string> Warnings { get; set; } = [];
}

/// <summary>
/// Loads and saves <see cref="SyncState"/>.
/// </summary>
/// <remarks>
/// The state is written to a temporary file and renamed over the old one, so a crash part way
/// through a write leaves the previous state rather than a truncated one.
/// </remarks>
public sealed class SyncStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly PluginPaths _paths;
    private readonly ILogger<SyncStateStore> _logger;
    private readonly Lock _lock = new();
    private SyncState? _cached;
    private Dictionary<Guid, string> _uidByItemId = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="SyncStateStore"/> class.
    /// </summary>
    /// <param name="paths">The plugin's paths.</param>
    /// <param name="logger">Logger.</param>
    public SyncStateStore(PluginPaths paths, ILogger<SyncStateStore> logger)
    {
        _paths = paths;
        _logger = logger;
    }

    /// <summary>
    /// Gets a copy of the current state.
    /// </summary>
    /// <returns>The state; a fresh one when none was saved or it cannot be read.</returns>
    public SyncState Load()
    {
        lock (_lock)
        {
            return Clone(Current());
        }
    }

    /// <summary>
    /// Finds the item the plugin made for a file, without copying the whole state.
    /// </summary>
    /// <param name="uid">The file's id.</param>
    /// <returns>A copy of the record, or <c>null</c>.</returns>
    public ItemRecord? FindItem(string uid)
    {
        lock (_lock)
        {
            return Current().Items.TryGetValue(uid, out var record)
                ? new ItemRecord { ItemId = record.ItemId, Owner = record.Owner, IsAudio = record.IsAudio, Fingerprint = record.Fingerprint, ThumbnailVersion = record.ThumbnailVersion }
                : null;
        }
    }

    /// <summary>
    /// Finds which file an item was made for.
    /// </summary>
    /// <param name="itemId">The item's id.</param>
    /// <returns>The file's id and record, or <c>null</c> when the item is not one of this plugin's.</returns>
    public (string Uid, ItemRecord Record)? FindByItemId(Guid itemId)
    {
        lock (_lock)
        {
            var state = Current();
            return _uidByItemId.TryGetValue(itemId, out var uid) && state.Items.TryGetValue(uid, out var record)
                ? (uid, new ItemRecord { ItemId = record.ItemId, Owner = record.Owner, IsAudio = record.IsAudio })
                : null;
        }
    }

    /// <summary>
    /// Saves the state.
    /// </summary>
    /// <param name="state">The state.</param>
    public void Save(SyncState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_lock)
        {
            Directory.CreateDirectory(_paths.Root);
            var temporary = _paths.StateFile + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(state, JsonOptions));
            File.Move(temporary, _paths.StateFile, overwrite: true);
            Remember(Clone(state));
        }
    }

    private SyncState Current()
    {
        if (_cached is null)
        {
            Remember(ReadFromDisk());
        }

        return _cached!;
    }

    private void Remember(SyncState state)
    {
        _cached = state;
        _uidByItemId = new Dictionary<Guid, string>(state.Items.Count);
        foreach (var (uid, record) in state.Items)
        {
            _uidByItemId[record.ItemId] = uid;
        }
    }

    private static SyncState Clone(SyncState state)
        => JsonSerializer.Deserialize<SyncState>(JsonSerializer.Serialize(state, JsonOptions), JsonOptions) ?? new SyncState();

    private SyncState ReadFromDisk()
    {
        try
        {
            if (!File.Exists(_paths.StateFile))
            {
                return new SyncState();
            }

            var state = JsonSerializer.Deserialize<SyncState>(File.ReadAllText(_paths.StateFile), JsonOptions) ?? new SyncState();
            state.Items = new Dictionary<string, ItemRecord>(state.Items ?? [], StringComparer.Ordinal);
            state.Playlists = new Dictionary<string, PlaylistRecord>(state.Playlists ?? [], StringComparer.Ordinal);
            return state;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // An unreadable state only costs a full synchronization: items are found again by
            // their ids, which derive from file ids, so nothing is duplicated.
            _logger.LogWarning(ex, "Could not read the synchronization state; the next synchronization starts afresh");
            return new SyncState();
        }
    }
}
