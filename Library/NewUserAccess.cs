using Jellyfin.Data.Events.Users;
using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Sync;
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

        await _access.ApplyAsync(eventArgs.Argument, state, configuration.FilterContentByUser && state.MultiUser, configuration.AllowUserUnfilter).ConfigureAwait(false);
    }
}
