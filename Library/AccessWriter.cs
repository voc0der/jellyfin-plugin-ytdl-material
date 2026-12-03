using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.YtdlMaterial.Catalog;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YtdlMaterial.Library;

/// <summary>
/// Keeps each Jellyfin user's blocked tags in step with what their ytdl-material account may see.
/// </summary>
/// <remarks>
/// <para>
/// Only this plugin's own owner tags are ever added or removed. Every other blocked tag is the
/// administrator's and is left exactly as it is. See <see cref="AccessPlanner"/> for the rules.
/// </para>
/// <para>
/// Whether a user chose to see every account's files is read as each user is written, one user
/// at a time, never from a copy taken earlier: a synchronization that started before a user
/// changed their mind must not put back what they had before when it reaches them.
/// </para>
/// </remarks>
public class AccessWriter
{
    private readonly IUserManager _userManager;
    private readonly UserChoiceStore _choices;
    private readonly ILogger<AccessWriter> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="AccessWriter"/> class.
    /// </summary>
    /// <param name="userManager">Jellyfin's user manager.</param>
    /// <param name="choices">What users chose for themselves.</param>
    /// <param name="logger">Logger.</param>
    public AccessWriter(IUserManager userManager, UserChoiceStore choices, ILogger<AccessWriter> logger)
    {
        _userManager = userManager;
        _choices = choices;
        _logger = logger;
    }

    /// <summary>
    /// Updates every Jellyfin user.
    /// </summary>
    /// <param name="accounts">ytdl-material's accounts.</param>
    /// <param name="owners">Every account that owns an item in the library.</param>
    /// <param name="filtering">Whether content is filtered by user.</param>
    /// <param name="usersMayUnfilter">Whether a user who chose to see every account's files may.</param>
    /// <returns>How many users changed.</returns>
    public virtual async Task<int> ApplyAsync(IReadOnlyList<YtdlUser> accounts, IReadOnlyCollection<string> owners, bool filtering, bool usersMayUnfilter)
    {
        var changed = 0;
        foreach (var user in _userManager.GetUsers().ToArray())
        {
            var userChanged = await ApplyAsync(user, accounts, owners, filtering, usersMayUnfilter).ConfigureAwait(false);
            changed += userChanged ? 1 : 0;
        }

        return changed;
    }

    /// <summary>
    /// Updates one Jellyfin user from what the last synchronization knew.
    /// </summary>
    /// <param name="user">The user.</param>
    /// <param name="state">The synchronization state.</param>
    /// <param name="filtering">Whether content is filtered by user.</param>
    /// <param name="usersMayUnfilter">Whether a user who chose to see every account's files may.</param>
    /// <returns><c>true</c> when the user's blocked tags changed.</returns>
    public virtual Task<bool> ApplyAsync(User user, SyncState state, bool filtering, bool usersMayUnfilter)
    {
        ArgumentNullException.ThrowIfNull(state);

        var accounts = state.Accounts.Select(account => new YtdlUser(account.Uid, account.Name, account.LibraryShared)).ToArray();
        var owners = state.Items.Values.Select(record => record.Owner).OfType<string>().Concat(accounts.Select(account => account.Uid)).ToHashSet(StringComparer.Ordinal);
        return ApplyAsync(user, accounts, owners, filtering, usersMayUnfilter);
    }

    /// <summary>
    /// Updates one Jellyfin user.
    /// </summary>
    /// <param name="user">The user.</param>
    /// <param name="accounts">ytdl-material's accounts.</param>
    /// <param name="owners">Every account that owns an item in the library.</param>
    /// <param name="filtering">Whether content is filtered by user.</param>
    /// <param name="usersMayUnfilter">Whether a user who chose to see every account's files may.</param>
    /// <returns><c>true</c> when the user's blocked tags changed.</returns>
    public virtual async Task<bool> ApplyAsync(User user, IReadOnlyList<YtdlUser> accounts, IReadOnlyCollection<string> owners, bool filtering, bool usersMayUnfilter)
    {
        ArgumentNullException.ThrowIfNull(user);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var showAll = filtering && usersMayUnfilter && _choices.ShowsAllLibraries(user.Id);
            var access = AccessPlanner.For(user.Username, accounts, showAll);
            var current = user.GetPreference(PreferenceKind.BlockedTags);
            var desired = AccessPlanner.BlockedTags(current, owners, access, filtering);
            if (current.SequenceEqual(desired, StringComparer.Ordinal))
            {
                return false;
            }

            user.SetPreference(PreferenceKind.BlockedTags, desired);
            await _userManager.UpdateUserAsync(user).ConfigureAwait(false);
            Log(user, access, filtering);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Log(User user, UserAccess access, bool filtering)
        => _logger.LogInformation(
            "Updated what {User} sees of the library: {Access}",
            user.Username,
            !filtering ? "everything"
            : access.SeesAll ? "everything, as they chose to"
            : access.MatchedAccount is null ? "nothing, as no ytdl-material account has that name"
            : "the files of " + string.Join(", ", access.VisibleOwners.Order(StringComparer.Ordinal)));
}
