using Jellyfin.Plugin.YtdlMaterial.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YtdlMaterial.Sync;

/// <summary>
/// Keeps the synchronization task's schedule in step with the settings.
/// </summary>
/// <remarks>
/// <para>
/// Saving the settings sets the task's interval to the configured one and queues a
/// synchronization, so a new address, key or import choice takes effect straight away.
/// </para>
/// <para>
/// When one of the library's items is removed by anything but a synchronization (deleted in
/// Jellyfin, or taken along when the library is renamed in the dashboard), a synchronization is
/// queued shortly after, which puts it back with its old id and its watch state.
/// </para>
/// </remarks>
public sealed class SyncScheduler : IHostedService, IDisposable
{
    /// <summary>
    /// How long after the last removal to wait, so a burst of removals queues one synchronization.
    /// </summary>
    internal static readonly TimeSpan RestoreDelay = TimeSpan.FromSeconds(30);

    private readonly ITaskManager _taskManager;
    private readonly ILibraryManager _libraryManager;
    private readonly SyncStateStore _store;
    private readonly Synchronizer _synchronizer;
    private readonly PluginPaths _paths;
    private readonly ILogger<SyncScheduler> _logger;
    private readonly Timer _restoreTimer;
    private readonly TimeSpan _restoreDelay;
    private Plugin? _plugin;

    /// <summary>
    /// Initializes a new instance of the <see cref="SyncScheduler"/> class.
    /// </summary>
    /// <param name="taskManager">Jellyfin's task manager.</param>
    /// <param name="libraryManager">Jellyfin's library manager, for removals.</param>
    /// <param name="store">The synchronization state, to recognize the plugin's items.</param>
    /// <param name="synchronizer">The synchronizer, to tell its own removals from others.</param>
    /// <param name="paths">The plugin's paths, to recognize its library.</param>
    /// <param name="logger">Logger.</param>
    public SyncScheduler(ITaskManager taskManager, ILibraryManager libraryManager, SyncStateStore store, Synchronizer synchronizer, PluginPaths paths, ILogger<SyncScheduler> logger)
        : this(taskManager, libraryManager, store, synchronizer, paths, logger, RestoreDelay)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SyncScheduler"/> class with a restore delay, for tests.
    /// </summary>
    /// <param name="taskManager">Jellyfin's task manager.</param>
    /// <param name="libraryManager">Jellyfin's library manager, for removals.</param>
    /// <param name="store">The synchronization state, to recognize the plugin's items.</param>
    /// <param name="synchronizer">The synchronizer, to tell its own removals from others.</param>
    /// <param name="paths">The plugin's paths, to recognize its library.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="restoreDelay">How long to wait after a removal.</param>
    internal SyncScheduler(ITaskManager taskManager, ILibraryManager libraryManager, SyncStateStore store, Synchronizer synchronizer, PluginPaths paths, ILogger<SyncScheduler> logger, TimeSpan restoreDelay)
    {
        _restoreDelay = restoreDelay;
        _taskManager = taskManager;
        _libraryManager = libraryManager;
        _store = store;
        _synchronizer = synchronizer;
        _paths = paths;
        _logger = logger;
        _restoreTimer = new Timer(_ => QueueRestore(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _plugin = Plugin.Instance;
        if (_plugin is not null)
        {
            _plugin.ConfigurationChanged += OnConfigurationChanged;
        }

        _libraryManager.ItemRemoved += OnItemRemoved;
        _libraryManager.ItemAdded += OnItemAdded;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (_plugin is not null)
        {
            _plugin.ConfigurationChanged -= OnConfigurationChanged;
        }

        _libraryManager.ItemRemoved -= OnItemRemoved;
        _libraryManager.ItemAdded -= OnItemAdded;
        _restoreTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose() => _restoreTimer.Dispose();

    /// <summary>
    /// Applies saved settings to the task.
    /// </summary>
    /// <param name="configuration">The saved settings.</param>
    internal void Apply(PluginConfiguration configuration)
    {
        var worker = _taskManager.ScheduledTasks.FirstOrDefault(task => task.ScheduledTask is SynchronizeTask);
        if (worker is not null)
        {
            var interval = configuration.GetSyncInterval();
            var current = worker.Triggers.FirstOrDefault(trigger => trigger.Type == TaskTriggerInfoType.IntervalTrigger);
            if (current?.IntervalTicks != interval.Ticks)
            {
                worker.Triggers = SynchronizeTask.TriggersFor(interval);
                _logger.LogInformation("ytdl-material now synchronizes every {Minutes} minutes", (int)interval.TotalMinutes);
            }
        }

        if (configuration.Enabled)
        {
            _taskManager.QueueIfNotRunning<SynchronizeTask>();
        }
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is null || _synchronizer.IsRunning || _store.FindByItemId(e.Item.Id) is null)
        {
            return;
        }

        _restoreTimer.Change(_restoreDelay, Timeout.InfiniteTimeSpan);
    }

    // A library renamed in the dashboard comes back as a new library, and Jellyfin removes the old
    // one together with everything filed under it, without a removal event for each item. The new
    // library's arrival is the sign.
    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is not CollectionFolder library || _synchronizer.IsRunning)
        {
            return;
        }

        var folder = Path.GetFullPath(_paths.LibraryFolder).TrimEnd(Path.DirectorySeparatorChar);
        if (library.PhysicalLocations.Any(location => string.Equals(Path.GetFullPath(location).TrimEnd(Path.DirectorySeparatorChar), folder, StringComparison.Ordinal)))
        {
            _restoreTimer.Change(_restoreDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void QueueRestore()
    {
        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (configuration.Enabled)
        {
            _logger.LogInformation("Items of the library were removed outside a synchronization; synchronizing to put them back");
            _taskManager.QueueIfNotRunning<SynchronizeTask>();
        }
    }

    private void OnConfigurationChanged(object? sender, BasePluginConfiguration configuration)
    {
        if (configuration is PluginConfiguration settings)
        {
            Apply(settings);
        }
    }
}
