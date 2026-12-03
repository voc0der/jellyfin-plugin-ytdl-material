using Jellyfin.Plugin.YtdlMaterial.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.YtdlMaterial;

/// <summary>
/// Main ytdl-material plugin entry point.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// Plugin unique identifier.
    /// </summary>
    public static readonly Guid PluginId = Guid.Parse("cc042ae4-6079-43ed-ba0c-5a6a4ac3306d");

    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Jellyfin application paths.</param>
    /// <param name="xmlSerializer">Jellyfin XML serializer.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    /// <inheritdoc />
    public override string Name => "ytdl-material";

    /// <inheritdoc />
    public override Guid Id => PluginId;

    /// <inheritdoc />
    public override string Description =>
        "Brings a ytdl-material library into Jellyfin as a library of its own, with its playlists, channels and subscriptions as playlists. Videos stream from ytdl-material through Jellyfin.";

    /// <summary>
    /// Gets the active plugin instance.
    /// </summary>
    public static Plugin? Instance { get; private set; }

    /// <summary>
    /// Determines whether Jellyfin currently considers this plugin fully active.
    /// </summary>
    /// <remarks>
    /// Controllers and middleware stay in place after the plugin is disabled at runtime, and a
    /// disabled plugin's in-memory status is <see cref="PluginStatus.Restart"/>, which
    /// <c>IsEnabledAndSupported</c> still counts as enabled. Fails closed when no record matches
    /// this assembly.
    /// </remarks>
    /// <param name="pluginManager">Jellyfin's plugin manager.</param>
    /// <returns><c>true</c> only if the plugin record is present, supported, and active.</returns>
    public static bool IsActive(IPluginManager pluginManager)
    {
        ArgumentNullException.ThrowIfNull(pluginManager);
        var plugin = pluginManager.Plugins.FirstOrDefault(candidate => candidate.Id.Equals(PluginId));
        return plugin is not null && plugin.IsEnabledAndSupported && plugin.Manifest.Status == PluginStatus.Active;
    }

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html"
            }
        };
    }
}
