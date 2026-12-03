using Jellyfin.Plugin.YtdlMaterial.Ytdl;

namespace Jellyfin.Plugin.YtdlMaterial.Catalog;

/// <summary>
/// What one Jellyfin user may see.
/// </summary>
/// <param name="MatchedAccount">The ytdl-material account with the user's name, or <c>null</c>.</param>
/// <param name="VisibleOwners">The accounts whose files the user sees: their own, and those shared with everyone.</param>
/// <param name="SeesAll">Whether the user chose to see every account's files, as the administrator allows.</param>
public sealed record UserAccess(string? MatchedAccount, IReadOnlySet<string> VisibleOwners, bool SeesAll = false)
{
    /// <summary>
    /// Gets a value indicating whether the user sees an account's files.
    /// </summary>
    /// <param name="owner">The account's id.</param>
    /// <returns><c>true</c> when they do.</returns>
    public bool Sees(string owner) => SeesAll || VisibleOwners.Contains(owner);
}

/// <summary>
/// Decides who sees whose files when content is filtered by user.
/// </summary>
/// <remarks>
/// <para>
/// Every item carries a tag naming the account that owns it. A Jellyfin user is kept from the
/// files of every account they may not see by adding those accounts' tags to the user's blocked
/// tags, which Jellyfin enforces itself: in browsing, search, recommendations, latest and resume
/// rows, playlists, and on any request that names an item by id.
/// </para>
/// <para>
/// A user sees their own account's files, matched by user name, and the files of every account
/// that shares its library. A user with no matching account sees nothing at all: there is never
/// a fallback to the administrator's view, or to anyone else's.
/// </para>
/// <para>
/// When the administrator allows it, a user may choose to see every account's files instead.
/// That is the user's own choice, made in jellyfin-web, never something they fall back to.
/// </para>
/// </remarks>
public static class AccessPlanner
{
    /// <summary>
    /// Prefix of the tags that name an item's owner.
    /// </summary>
    public const string OwnerTagPrefix = "ytdl-material:";

    /// <summary>
    /// Gets the tag naming an owner.
    /// </summary>
    /// <param name="owner">The owning account's id.</param>
    /// <returns>The tag.</returns>
    public static string OwnerTag(string owner) => OwnerTagPrefix + owner;

    /// <summary>
    /// Gets a value indicating whether a tag is one of this plugin's owner tags.
    /// </summary>
    /// <param name="tag">The tag.</param>
    /// <returns><c>true</c> for an owner tag.</returns>
    public static bool IsOwnerTag(string? tag) => tag is not null && tag.StartsWith(OwnerTagPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Finds the ytdl-material account a Jellyfin user is.
    /// </summary>
    /// <remarks>
    /// User names match ignoring case, the way Jellyfin compares them. The sign-in name wins; the
    /// account id is the fallback. A name two accounts could claim matches neither: a guess here
    /// would show one person another's library.
    /// </remarks>
    /// <param name="userName">The Jellyfin user name.</param>
    /// <param name="accounts">The ytdl-material accounts.</param>
    /// <returns>The account's id, or <c>null</c>.</returns>
    public static string? Match(string? userName, IReadOnlyList<YtdlUser> accounts)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var byName = accounts.Where(account => string.Equals(account.Name, userName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (byName.Length > 0)
        {
            return byName.Length == 1 ? byName[0].Uid : null;
        }

        var byUid = accounts.Where(account => string.Equals(account.Uid, userName, StringComparison.OrdinalIgnoreCase)).ToArray();
        return byUid.Length == 1 ? byUid[0].Uid : null;
    }

    /// <summary>
    /// Works out what a Jellyfin user may see.
    /// </summary>
    /// <param name="userName">The Jellyfin user name.</param>
    /// <param name="accounts">The ytdl-material accounts.</param>
    /// <param name="showAll">Whether the user chose to see every account's files, and may.</param>
    /// <returns>The user's access.</returns>
    public static UserAccess For(string? userName, IReadOnlyList<YtdlUser> accounts, bool showAll = false)
    {
        var matched = Match(userName, accounts);
        if (showAll)
        {
            return new UserAccess(matched, accounts.Select(account => account.Uid).ToHashSet(StringComparer.Ordinal), SeesAll: true);
        }

        if (matched is null)
        {
            return new UserAccess(null, new HashSet<string>(StringComparer.Ordinal));
        }

        var visible = accounts.Where(account => account.LibraryShared).Select(account => account.Uid).ToHashSet(StringComparer.Ordinal);
        visible.Add(matched);
        return new UserAccess(matched, visible);
    }

    /// <summary>
    /// Works out a user's blocked tags.
    /// </summary>
    /// <remarks>
    /// Tags that are not this plugin's are kept exactly as the administrator set them. With
    /// filtering off, or for a user who chose to see everything, this plugin's tags are all taken
    /// out again.
    /// </remarks>
    /// <param name="current">The user's blocked tags now.</param>
    /// <param name="owners">Every account that owns an item in the library.</param>
    /// <param name="access">What the user may see.</param>
    /// <param name="filtering">Whether content is filtered by user.</param>
    /// <returns>The blocked tags, the administrator's first and in their order.</returns>
    public static string[] BlockedTags(IEnumerable<string> current, IEnumerable<string> owners, UserAccess access, bool filtering)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(owners);
        ArgumentNullException.ThrowIfNull(access);

        var kept = current.Where(tag => !string.IsNullOrWhiteSpace(tag) && !IsOwnerTag(tag));
        if (!filtering || access.SeesAll)
        {
            return kept.ToArray();
        }

        var blocked = owners
            .Where(owner => !access.Sees(owner))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(OwnerTag);
        return kept.Concat(blocked).ToArray();
    }
}
