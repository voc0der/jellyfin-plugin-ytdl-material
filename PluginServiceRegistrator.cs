using Jellyfin.Data.Events.Users;
using Jellyfin.Plugin.YtdlMaterial.Library;
using Jellyfin.Plugin.YtdlMaterial.Playback;
using Jellyfin.Plugin.YtdlMaterial.Security;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using Jellyfin.Plugin.YtdlMaterial.Web;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YtdlMaterial;

/// <summary>
/// Registers plugin services.
/// </summary>
/// <remarks>
/// The scheduled task, the media source provider and the external link provider are not
/// registered here: Jellyfin finds those itself, in every plugin assembly.
/// </remarks>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<PluginPaths>();
        serviceCollection.AddSingleton<YtdlSecretSource>();
        serviceCollection.AddSingleton<SyncStateStore>();
        serviceCollection.AddSingleton<UserChoiceStore>();
        serviceCollection.AddSingleton<StreamSigner>();
        serviceCollection.AddSingleton<StreamLinks>();
        serviceCollection.AddSingleton<AdminRateLimiter>();

        // Built here rather than registering a bare HttpClient: the handler's settings are
        // security policy, and a shared registration would hand them to unrelated consumers.
        serviceCollection.AddSingleton<IYtdlClient>(provider => new YtdlClient(
            YtdlClient.CreateHttpClient(),
            provider.GetRequiredService<ILogger<YtdlClient>>()));
        serviceCollection.AddSingleton<YtdlCatalogReader>();
        serviceCollection.AddSingleton<PlaybackPreparer>();

        serviceCollection.AddSingleton<LibraryRenamer>();
        serviceCollection.AddSingleton<LibraryFolderManager>();
        serviceCollection.AddSingleton<ItemWriter>();
        serviceCollection.AddSingleton<PlaylistWriter>();
        serviceCollection.AddSingleton<AccessWriter>();
        serviceCollection.AddSingleton<Synchronizer>();

        serviceCollection.AddHostedService<SyncScheduler>();
        serviceCollection.AddScoped<IEventConsumer<UserCreatedEventArgs>, NewUserAccess>();

        // Global filters rather than middleware: they see which action a request was routed to,
        // so the server's base URL, a path's case and anything else routing forgives cannot
        // carry a request past them. Both pass every request for anything but this plugin's
        // items straight through.
        serviceCollection.AddSingleton<ItemAccessFilter>();
        serviceCollection.AddSingleton<PlaybackInfoFilter>();
        serviceCollection.Configure<MvcOptions>(options =>
        {
            options.Filters.AddService<ItemAccessFilter>();
            options.Filters.AddService<PlaybackInfoFilter>();
        });

        // jellyfin-web's page is a static file, served before routing, so the script that puts a
        // user's choice on its Home settings is added in front of Jellyfin's whole pipeline.
        serviceCollection.AddTransient<IStartupFilter, ClientScriptStartupFilter>();
    }
}
