using Jellyfin.Data.Events.Users;
using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using MediaBrowser.Controller.Events;

namespace Jellyfin.Plugin.YtdlMaterial.Library;

/// <summary>
/// Filters a Jellyfin user the moment the account is created.
/// </summary>
/// <remarks>
/// Without this, a user created between two synchronizations would see every account's files
/// until the next one ran. The accounts known at the last synchronization decide what they see.
/// </remarks>
public class NewUserAccess : IEventConsumer<UserCreatedEventArgs>
{
    private readonly AccessWriter _access;
    private readonly SyncStateStore _store;

    /// <summary>
    /// Initializes a new instance of the <see cref="NewUserAccess"/> class.
    /// </summary>
    /// <param name="access">Writes who sees what.</param>
    /// <param name="store">The synchronization state.</param>
    public NewUserAccess(AccessWriter access, SyncStateStore store)
    {
        _access = access;
        _store = store;
    }

    /// <inheritdoc />
    public async Task OnEvent(UserCreatedEventArgs eventArgs)
    {
        ArgumentNullException.ThrowIfNull(eventArgs);
        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var state = _store.Load();
        if (!configuration.Enabled || state.Items.Count == 0)
        {
            return;
        }

        var accounts = state.Accounts.Select(account => new YtdlUser(account.Uid, account.Name, account.LibraryShared)).ToArray();
        var owners = state.Items.Values.Select(record => record.Owner).OfType<string>().Concat(accounts.Select(account => account.Uid)).ToHashSet(StringComparer.Ordinal);
        await _access.ApplyAsync(eventArgs.Argument, accounts, owners, configuration.FilterContentByUser && state.MultiUser).ConfigureAwait(false);
    }
}
