using Jellyfin.Plugin.YtdlMaterial.Configuration;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.YtdlMaterial.Sync;

/// <summary>
/// The one scheduled task: synchronize the library with ytdl-material.
/// </summary>
/// <remarks>
/// It runs on Jellyfin's start and then at the configured interval. Each run first asks
/// ytdl-material whether anything changed, so a run with nothing to do costs one small request.
/// The interval follows the plugin's setting: saving the settings rewrites this task's triggers.
/// </remarks>
public class SynchronizeTask : IScheduledTask
{
    /// <summary>
    /// The task's key.
    /// </summary>
    public const string TaskKey = "YtdlMaterialSynchronize";

    private readonly Synchronizer _synchronizer;

    /// <summary>
    /// Initializes a new instance of the <see cref="SynchronizeTask"/> class.
    /// </summary>
    /// <param name="synchronizer">The synchronizer.</param>
    public SynchronizeTask(Synchronizer synchronizer)
    {
        _synchronizer = synchronizer;
    }

    /// <inheritdoc />
    public string Name => "Synchronize ytdl-material";

    /// <inheritdoc />
    public string Key => TaskKey;

    /// <inheritdoc />
    public string Description => "Imports new media and changes from ytdl-material, updates playlists and who sees what, and removes what ytdl-material no longer has. Nothing in ytdl-material is ever changed.";

    /// <inheritdoc />
    public string Category => "ytdl-material";

    /// <summary>
    /// Builds the triggers for an interval.
    /// </summary>
    /// <param name="interval">How often to synchronize.</param>
    /// <returns>The triggers: at startup, and every interval.</returns>
    public static TaskTriggerInfo[] TriggersFor(TimeSpan interval) =>
    [
        new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger },
        new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = interval.Ticks }
    ];

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        => TriggersFor((Plugin.Instance?.Configuration ?? new PluginConfiguration()).GetSyncInterval());

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        await _synchronizer.RunAsync(configuration, progress, cancellationToken).ConfigureAwait(false);
    }
}
