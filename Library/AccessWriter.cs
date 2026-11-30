using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.YtdlMaterial.Catalog;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YtdlMaterial.Library;

/// <summary>
/// Keeps each Jellyfin user's blocked tags in step with what their ytdl-material account may see.
/// </summary>
/// <remarks>
/// Only this plugin's own owner tags are ever added or removed. Every other blocked tag is the
/// administrator's and is left exactly as it is. See <see cref="AccessPlanner"/> for the rules.
/// </remarks>
public class AccessWriter
{
    private readonly IUserManager _userManager;
    private readonly ILogger<AccessWriter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AccessWriter"/> class.
    /// </summary>
    /// <param name="userManager">Jellyfin's user manager.</param>
    /// <param name="logger">Logger.</param>
    public AccessWriter(IUserManager userManager, ILogger<AccessWriter> logger)
    {
        _userManager = userManager;
        _logger = logger;
    }

    /// <summary>
    /// Updates every Jellyfin user.
    /// </summary>
    /// <param name="accounts">ytdl-material's accounts.</param>
    /// <param name="owners">Every account that owns an item in the library.</param>
    /// <param name="filtering">Whether content is filtered by user.</param>
    /// <returns>How many users changed.</returns>
    public virtual async Task<int> ApplyAsync(IReadOnlyList<YtdlUser> accounts, IReadOnlyCollection<string> owners, bool filtering)
    {
        var changed = 0;
        foreach (var user in _userManager.GetUsers().ToArray())
        {
            var userChanged = await ApplyAsync(user, accounts, owners, filtering).ConfigureAwait(false);
            changed += userChanged ? 1 : 0;
        }

        return changed;
    }

    /// <summary>
    /// Updates one Jellyfin user.
    /// </summary>
    /// <param name="user">The user.</param>
    /// <param name="accounts">ytdl-material's accounts.</param>
    /// <param name="owners">Every account that owns an item in the library.</param>
    /// <param name="filtering">Whether content is filtered by user.</param>
    /// <returns><c>true</c> when the user's blocked tags changed.</returns>
    public virtual async Task<bool> ApplyAsync(User user, IReadOnlyList<YtdlUser> accounts, IReadOnlyCollection<string> owners, bool filtering)
    {
        ArgumentNullException.ThrowIfNull(user);

        var access = AccessPlanner.For(user.Username, accounts);
        var current = user.GetPreference(PreferenceKind.BlockedTags);
        var desired = AccessPlanner.BlockedTags(current, owners, access, filtering);
        if (current.SequenceEqual(desired, StringComparer.Ordinal))
        {
            return false;
        }

        user.SetPreference(PreferenceKind.BlockedTags, desired);
        await _userManager.UpdateUserAsync(user).ConfigureAwait(false);
        _logger.LogInformation(
            "Updated what {User} sees of the library: {Access}",
            user.Username,
            !filtering ? "everything" : access.MatchedAccount is null ? "nothing, as no ytdl-material account has that name" : "the files of " + string.Join(", ", access.VisibleOwners.Order(StringComparer.Ordinal)));
        return true;
    }
}
