using System.Xml.Serialization;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.YtdlMaterial.Configuration;

/// <summary>
/// ytdl-material plugin configuration.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Library name used when none is configured.
    /// </summary>
    public const string DefaultLibraryName = "YouTube";

    /// <summary>
    /// Minutes between synchronization checks when none, or a nonsensical value, is configured.
    /// </summary>
    public const int DefaultSyncIntervalMinutes = 60;

    /// <summary>
    /// Shortest interval between synchronization checks.
    /// </summary>
    public const int MinimumSyncIntervalMinutes = 5;

    /// <summary>
    /// Longest interval between synchronization checks: one week.
    /// </summary>
    public const int MaximumSyncIntervalMinutes = 7 * 24 * 60;

    /// <summary>
    /// Seconds to wait for ytdl-material to prepare a playback copy when none is configured.
    /// </summary>
    public const int DefaultPlaybackPreparationTimeoutSeconds = 120;

    /// <summary>
    /// Longest wait for a playback copy.
    /// </summary>
    public const int MaximumPlaybackPreparationTimeoutSeconds = 900;

    /// <summary>
    /// Longest library name accepted. Jellyfin uses it as a folder name.
    /// </summary>
    public const int MaximumLibraryNameLength = 100;

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginConfiguration"/> class.
    /// </summary>
    public PluginConfiguration()
    {
        Enabled = true;
        YtdlUrl = string.Empty;
        AdminApiKey = string.Empty;
        LibraryName = DefaultLibraryName;
        SyncIntervalMinutes = DefaultSyncIntervalMinutes;
        ImportChannels = true;
        ImportPlaylists = true;
        ImportStandaloneVideos = true;
        ImportSubscriptions = true;
        ImportAudio = false;
        AudioOnlyInPlaylists = true;
        ImportShorts = true;
        SyncDeletions = true;
        AllowYtdlTranscoding = true;
        AllowJellyfinTranscoding = false;
        PlaybackPreparationTimeoutSeconds = DefaultPlaybackPreparationTimeoutSeconds;
        FilterContentByUser = true;
        AllowUserUnfilter = false;
        DebugLogging = false;
    }

    /// <summary>
    /// Gets or sets a value indicating whether synchronization and playback run.
    /// </summary>
    /// <remarks>
    /// Switching it off stops synchronization and refuses new playback. The library and
    /// everything in it stay as they are, so switching it back on resumes where it left off.
    /// </remarks>
    public bool Enabled { get; set; }

    /// <summary>
    /// Gets or sets ytdl-material's address as the Jellyfin server reaches it, including any URL base.
    /// </summary>
    public string YtdlUrl { get; set; }

    /// <summary>
    /// Gets or sets ytdl-material's server admin API key.
    /// </summary>
    /// <remarks>
    /// Only used when the deployment does not supply the key through the environment. A key
    /// stored here is readable by any caller that can reach Jellyfin's plugin configuration
    /// endpoint; see <c>docs/DESIGN.md</c> for the environment-supplied alternative.
    /// </remarks>
    public string AdminApiKey { get; set; }

    /// <summary>
    /// Gets or sets the name the library has in Jellyfin.
    /// </summary>
    public string LibraryName { get; set; }

    /// <summary>
    /// Gets or sets how often, in minutes, the plugin asks ytdl-material whether anything changed.
    /// </summary>
    public int SyncIntervalMinutes { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether videos of channel subscriptions are imported, each
    /// channel as a playlist.
    /// </summary>
    public bool ImportChannels { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether ytdl-material playlists are imported as playlists.
    /// </summary>
    public bool ImportPlaylists { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether videos downloaded on their own, outside any
    /// subscription, are imported.
    /// </summary>
    public bool ImportStandaloneVideos { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether videos of playlist subscriptions are imported, each
    /// subscription as a playlist.
    /// </summary>
    public bool ImportSubscriptions { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether audio-only downloads are imported alongside videos.
    /// </summary>
    public bool ImportAudio { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether imported audio-only files are kept out of the
    /// library and reached only through the playlists that hold them.
    /// </summary>
    /// <remarks>
    /// The library then lists videos alone, in every client, while a playlist of songs still plays
    /// them. An audio-only file no playlist holds could not be reached at all, so it is not imported.
    /// Only counts while <see cref="ImportAudio"/> is on.
    /// </remarks>
    public bool AudioOnlyInPlaylists { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether YouTube Shorts are imported.
    /// </summary>
    public bool ImportShorts { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether media removed from ytdl-material is removed from
    /// the library too. Off, it stays in the library until removed by hand.
    /// </summary>
    public bool SyncDeletions { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether each video also offers ytdl-material's H.264 and AAC
    /// copy, which clients that cannot play the original choose instead.
    /// </summary>
    public bool AllowYtdlTranscoding { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether Jellyfin itself may transcode or remux these videos.
    /// </summary>
    public bool AllowJellyfinTranscoding { get; set; }

    /// <summary>
    /// Gets or sets how long, in seconds, playback waits for ytdl-material to prepare its copy.
    /// </summary>
    public int PlaybackPreparationTimeoutSeconds { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether each Jellyfin user sees only what their own
    /// ytdl-material account can see.
    /// </summary>
    public bool FilterContentByUser { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether, with content filtered by user, each user may choose
    /// to see every account's library instead, under jellyfin-web's Home settings.
    /// </summary>
    /// <remarks>
    /// Filtering stays the rule: a user sees everything only after choosing to, and only while
    /// this is on. Switching it off sets every user back to what their own account can see,
    /// keeping their choice for if it is switched on again.
    /// </remarks>
    public bool AllowUserUnfilter { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the plugin logs each step of a synchronization.
    /// </summary>
    public bool DebugLogging { get; set; }

    /// <summary>
    /// Gets a value indicating whether the admin API key comes from the environment.
    /// </summary>
    /// <remarks>
    /// Purely informational, for the settings page, which makes the field inert when this is
    /// <c>true</c>. Excluded from XML so it never round-trips to disk.
    /// </remarks>
    [XmlIgnore]
    public bool AdminApiKeyFromEnvironment => YtdlSecretSource.Default.GetEnvironmentApiKey() is not null;

    /// <summary>
    /// Gets the library name, trimmed, with the default for an empty one.
    /// </summary>
    /// <returns>The name.</returns>
    public string GetLibraryName()
    {
        var name = (LibraryName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            return DefaultLibraryName;
        }

        return name.Length > MaximumLibraryNameLength ? name[..MaximumLibraryNameLength].TrimEnd() : name;
    }

    /// <summary>
    /// Gets the synchronization interval clamped to a safe range.
    /// </summary>
    /// <returns>The interval.</returns>
    public TimeSpan GetSyncInterval()
    {
        var minutes = SyncIntervalMinutes <= 0 ? DefaultSyncIntervalMinutes : SyncIntervalMinutes;
        return TimeSpan.FromMinutes(Math.Clamp(minutes, MinimumSyncIntervalMinutes, MaximumSyncIntervalMinutes));
    }

    /// <summary>
    /// Gets the playback preparation timeout clamped to a safe range.
    /// </summary>
    /// <returns>The timeout.</returns>
    public TimeSpan GetPlaybackPreparationTimeout()
    {
        var seconds = PlaybackPreparationTimeoutSeconds <= 0 ? DefaultPlaybackPreparationTimeoutSeconds : PlaybackPreparationTimeoutSeconds;
        return TimeSpan.FromSeconds(Math.Min(seconds, MaximumPlaybackPreparationTimeoutSeconds));
    }
}
