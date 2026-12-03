using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.YtdlMaterial.Models;

/// <summary>
/// A connection test from the settings page, with the values as typed, saved or not.
/// </summary>
public sealed class TestConnectionRequest
{
    /// <summary>Gets or sets the address to test.</summary>
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    /// <summary>
    /// Gets or sets the admin API key to test. Left empty, the saved key is used, but only for the
    /// saved address.
    /// </summary>
    [JsonPropertyName("apiKey")]
    public string? ApiKey { get; set; }
}

/// <summary>
/// One check of a connection test.
/// </summary>
public sealed class TestCheck
{
    /// <summary>Gets or sets what was checked.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets <c>ok</c>, <c>info</c> or <c>fail</c>.</summary>
    [JsonPropertyName("result")]
    public string Result { get; set; } = "fail";

    /// <summary>Gets or sets what was found.</summary>
    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;
}

/// <summary>
/// The result of a connection test.
/// </summary>
public sealed class TestConnectionResponse
{
    /// <summary>Gets or sets a value indicating whether every required check passed.</summary>
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    /// <summary>Gets or sets the checks, in the order they ran.</summary>
    [JsonPropertyName("checks")]
    public List<TestCheck> Checks { get; set; } = [];
}

/// <summary>
/// The plugin's state, for the settings page.
/// </summary>
public sealed class StatusResponse
{
    /// <summary>Gets or sets a value indicating whether the integration is switched on.</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    /// <summary>Gets or sets a value indicating whether an address and a key are set.</summary>
    [JsonPropertyName("configured")]
    public bool Configured { get; set; }

    /// <summary>Gets or sets where the key comes from: <c>environment</c>, <c>settings</c> or <c>none</c>.</summary>
    [JsonPropertyName("apiKeySource")]
    public string ApiKeySource { get; set; } = "none";

    /// <summary>Gets or sets the library's name, or <c>null</c> when it does not exist yet.</summary>
    [JsonPropertyName("libraryName")]
    public string? LibraryName { get; set; }

    /// <summary>Gets or sets how many items the library holds.</summary>
    [JsonPropertyName("items")]
    public int Items { get; set; }

    /// <summary>Gets or sets how many playlists the plugin keeps.</summary>
    [JsonPropertyName("playlists")]
    public int Playlists { get; set; }

    /// <summary>Gets or sets whether ytdl-material ran in multi-user mode at the last synchronization.</summary>
    [JsonPropertyName("multiUser")]
    public bool MultiUser { get; set; }

    /// <summary>Gets or sets when the last synchronization started, as ISO 8601.</summary>
    [JsonPropertyName("lastAttempt")]
    public DateTime? LastAttempt { get; set; }

    /// <summary>Gets or sets when the last complete synchronization finished, as ISO 8601.</summary>
    [JsonPropertyName("lastSuccess")]
    public DateTime? LastSuccess { get; set; }

    /// <summary>Gets or sets why the last synchronization failed, if it did.</summary>
    [JsonPropertyName("lastError")]
    public string? LastError { get; set; }

    /// <summary>Gets or sets problems the last synchronization worked around.</summary>
    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; set; } = [];

    /// <summary>Gets or sets whether the synchronization task is running now.</summary>
    [JsonPropertyName("running")]
    public bool Running { get; set; }
}

/// <summary>
/// What the signed-in user chose for the library, for jellyfin-web's Home settings.
/// </summary>
public sealed class UserSettingsResponse
{
    /// <summary>
    /// Gets or sets a value indicating whether the user may choose: content is filtered by user,
    /// and the administrator lets users unfilter it.
    /// </summary>
    [JsonPropertyName("available")]
    public bool Available { get; set; }

    /// <summary>Gets or sets a value indicating whether the user sees every account's library.</summary>
    [JsonPropertyName("showAllLibraries")]
    public bool ShowAllLibraries { get; set; }

    /// <summary>Gets or sets the library's id, whose section of the Home settings the choice belongs in.</summary>
    [JsonPropertyName("libraryId")]
    public string? LibraryId { get; set; }
}

/// <summary>
/// A choice the signed-in user makes for themselves.
/// </summary>
public sealed class UserSettingsRequest
{
    /// <summary>Gets or sets a value indicating whether the user sees every account's library.</summary>
    [JsonPropertyName("showAllLibraries")]
    public bool ShowAllLibraries { get; set; }
}
