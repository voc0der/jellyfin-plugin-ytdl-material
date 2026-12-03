using System.Text.Json;
using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YtdlMaterial.Sync;

/// <summary>
/// What Jellyfin users chose for themselves.
/// </summary>
public sealed class UserChoices
{
    /// <summary>Gets or sets the users who chose to see every account's library.</summary>
    public List<Guid> ShowAllLibraries { get; set; } = [];
}

/// <summary>
/// Loads and saves <see cref="UserChoices"/>.
/// </summary>
/// <remarks>
/// Kept apart from the synchronization state, which a synchronization loads when it starts and
/// saves when it ends: a choice made while one ran would be written over. Written to a temporary
/// file and renamed, like the state. Losing it costs only the choices: every user is filtered
/// again, which is the default.
/// </remarks>
public sealed class UserChoiceStore
{
    private static readonly IReadOnlySet<Guid> NoOne = new HashSet<Guid>();

    private readonly PluginPaths _paths;
    private readonly ILogger<UserChoiceStore> _logger;
    private readonly Lock _lock = new();
    private HashSet<Guid>? _showingAll;

    /// <summary>
    /// Initializes a new instance of the <see cref="UserChoiceStore"/> class.
    /// </summary>
    /// <param name="paths">The plugin's paths.</param>
    /// <param name="logger">Logger.</param>
    public UserChoiceStore(PluginPaths paths, ILogger<UserChoiceStore> logger)
    {
        _paths = paths;
        _logger = logger;
    }

    /// <summary>
    /// Gets a value indicating whether a user chose to see every account's library, whether or
    /// not the settings let that choice count.
    /// </summary>
    /// <param name="userId">The Jellyfin user's id.</param>
    /// <returns><c>true</c> when they chose to.</returns>
    public bool ShowsAllLibraries(Guid userId)
    {
        lock (_lock)
        {
            return Current().Contains(userId);
        }
    }

    /// <summary>
    /// Records whether a user sees every account's library.
    /// </summary>
    /// <param name="userId">The Jellyfin user's id.</param>
    /// <param name="showAll">The choice.</param>
    /// <returns><c>true</c> when it differs from what they had chosen before.</returns>
    public bool SetShowAllLibraries(Guid userId, bool showAll)
    {
        lock (_lock)
        {
            var updated = new HashSet<Guid>(Current());
            if (!(showAll ? updated.Add(userId) : updated.Remove(userId)))
            {
                return false;
            }

            Directory.CreateDirectory(_paths.Root);
            var temporary = _paths.UserChoicesFile + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(new UserChoices { ShowAllLibraries = updated.Order().ToList() }));
            File.Move(temporary, _paths.UserChoicesFile, overwrite: true);
            _showingAll = updated;
            return true;
        }
    }

    /// <summary>
    /// Gets the users who see every account's library under these settings: those who chose to,
    /// while content is filtered by user and users may unfilter it, and no one otherwise.
    /// </summary>
    /// <param name="configuration">The settings.</param>
    /// <returns>The users' ids.</returns>
    public IReadOnlySet<Guid> ShowingAllLibraries(PluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (!configuration.FilterContentByUser || !configuration.AllowUserUnfilter)
        {
            return NoOne;
        }

        lock (_lock)
        {
            return new HashSet<Guid>(Current());
        }
    }

    private HashSet<Guid> Current() => _showingAll ??= ReadFromDisk();

    private HashSet<Guid> ReadFromDisk()
    {
        try
        {
            if (!File.Exists(_paths.UserChoicesFile))
            {
                return [];
            }

            var choices = JsonSerializer.Deserialize<UserChoices>(File.ReadAllText(_paths.UserChoicesFile));
            return [.. choices?.ShowAllLibraries ?? []];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Filtered is the safe side: a user who chose otherwise only has to choose again.
            _logger.LogWarning(ex, "Could not read what users chose for the library; every user is filtered until they choose again");
            return [];
        }
    }
}
