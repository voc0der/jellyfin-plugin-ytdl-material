using System.Globalization;
using System.Net;
using System.Net.Mime;
using System.Text.Json;
using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Library;
using Jellyfin.Plugin.YtdlMaterial.Models;
using Jellyfin.Plugin.YtdlMaterial.Security;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using YtdlMaterialPlugin = Jellyfin.Plugin.YtdlMaterial.Plugin;

namespace Jellyfin.Plugin.YtdlMaterial.Api;

/// <summary>
/// The settings page's endpoints: status, connection test, and synchronize now.
/// </summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("Plugins/YtdlMaterial")]
public class YtdlMaterialController : ControllerBase
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(20);

    private readonly IPluginManager _pluginManager;
    private readonly IYtdlClient _client;
    private readonly YtdlCatalogReader _reader;
    private readonly YtdlSecretSource _secrets;
    private readonly SyncStateStore _store;
    private readonly LibraryFolderManager _folders;
    private readonly ITaskManager _taskManager;
    private readonly AdminRateLimiter _rateLimiter;

    /// <summary>
    /// Initializes a new instance of the <see cref="YtdlMaterialController"/> class.
    /// </summary>
    /// <param name="pluginManager">Jellyfin's plugin manager, for the kill switch.</param>
    /// <param name="client">The ytdl-material client.</param>
    /// <param name="reader">Reads ytdl-material's catalog.</param>
    /// <param name="secrets">Supplies the admin API key.</param>
    /// <param name="store">The synchronization state.</param>
    /// <param name="folders">Finds the library.</param>
    /// <param name="taskManager">Jellyfin's task manager.</param>
    /// <param name="rateLimiter">Bounds the settings page's actions.</param>
    public YtdlMaterialController(
        IPluginManager pluginManager,
        IYtdlClient client,
        YtdlCatalogReader reader,
        YtdlSecretSource secrets,
        SyncStateStore store,
        LibraryFolderManager folders,
        ITaskManager taskManager,
        AdminRateLimiter rateLimiter)
    {
        _pluginManager = pluginManager;
        _client = client;
        _reader = reader;
        _secrets = secrets;
        _store = store;
        _folders = folders;
        _taskManager = taskManager;
        _rateLimiter = rateLimiter;
    }

    private static PluginConfiguration Configuration => YtdlMaterialPlugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Gets the plugin's state.
    /// </summary>
    /// <response code="200">The state.</response>
    /// <response code="404">The plugin is not active.</response>
    /// <returns>The state.</returns>
    [HttpGet("Status")]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(typeof(StatusResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<StatusResponse> GetStatus()
    {
        if (!IsPluginActive())
        {
            return NotFound();
        }

        var configuration = Configuration;
        var state = _store.Load();
        var fromEnvironment = _secrets.GetEnvironmentApiKey() is not null;
        var worker = _taskManager.ScheduledTasks.FirstOrDefault(task => task.ScheduledTask is SynchronizeTask);
        return new StatusResponse
        {
            Enabled = configuration.Enabled,
            Configured = !string.IsNullOrWhiteSpace(configuration.YtdlUrl) && _secrets.ResolveApiKey(configuration) is not null,
            ApiKeySource = fromEnvironment ? "environment" : string.IsNullOrWhiteSpace(configuration.AdminApiKey) ? "none" : "settings",
            LibraryName = _folders.FindLibrary()?.Name,
            Items = state.Items.Count,
            Playlists = state.Playlists.Count,
            MultiUser = state.MultiUser,
            LastAttempt = state.LastAttemptUtc,
            LastSuccess = state.LastSuccessUtc,
            LastError = state.LastError,
            Warnings = state.LastSummary?.Warnings ?? [],
            Running = worker?.State == TaskState.Running
        };
    }

    /// <summary>
    /// Queues a synchronization now.
    /// </summary>
    /// <response code="204">Queued, or already running.</response>
    /// <response code="404">The plugin is not active.</response>
    /// <response code="429">Too many requests; retry after the indicated delay.</response>
    /// <returns>Nothing.</returns>
    [HttpPost("Synchronize")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public ActionResult Synchronize()
    {
        if (!IsPluginActive())
        {
            return NotFound();
        }

        if (!_rateLimiter.TryAcquire(out var retryAfter))
        {
            return TooManyRequests(retryAfter);
        }

        _taskManager.QueueIfNotRunning<SynchronizeTask>();
        return NoContent();
    }

    /// <summary>
    /// Tests an address and key: that ytdl-material answers, accepts the key as its server admin
    /// key, speaks the API the plugin uses, and streams.
    /// </summary>
    /// <param name="request">The values to test.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <response code="200">The outcome, including a failed connection.</response>
    /// <response code="404">The plugin is not active.</response>
    /// <response code="429">Too many requests; retry after the indicated delay.</response>
    /// <returns>The outcome.</returns>
    [HttpPost("Test")]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(typeof(TestConnectionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<TestConnectionResponse>> TestConnection([FromBody] TestConnectionRequest? request, CancellationToken cancellationToken)
    {
        if (!IsPluginActive())
        {
            return NotFound();
        }

        if (!_rateLimiter.TryAcquire(out var retryAfter))
        {
            return TooManyRequests(retryAfter);
        }

        var response = new TestConnectionResponse();
        var configuration = Configuration;
        var url = request?.Url?.Trim() ?? string.Empty;
        var apiKey = request?.ApiKey?.Trim();
        if (string.IsNullOrEmpty(apiKey))
        {
            // The saved key, or the environment's, is only ever sent to the saved address.
            // Otherwise this button would post a key the administrator cannot read back, such as
            // one from the environment, to any host typed into the field.
            apiKey = IsSavedAddress(url, configuration) ? _secrets.ResolveApiKey(configuration) : null;
            if (apiKey is null)
            {
                Add(response, "Admin API key", "fail", "Enter ytdl-material's admin API key to test this address.");
                return response;
            }
        }

        YtdlConnection connection;
        try
        {
            connection = YtdlConnection.Create(url, apiKey);
        }
        catch (YtdlConfigurationException ex)
        {
            Add(response, "Address", "fail", ex.Message);
            return response;
        }

        YtdlServerInfo server;
        try
        {
            server = await _reader.GetServerInfoAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is YtdlApiException or YtdlConnectionException or YtdlConfigurationException)
        {
            Add(response, "Connection and authentication", "fail", ex.Message);
            return response;
        }

        var version = server.Version is { Length: <= 40 } v && v.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+') ? " " + v : string.Empty;
        Add(
            response,
            "Connection and authentication",
            "ok",
            server.MultiUser
                ? "Connected to ytdl-material" + version + " in multi-user mode, with the server admin key."
                : "Connected to ytdl-material" + version + " in single-user mode. It asks for no key, and every Jellyfin user sees the whole library.");

        await CheckApiAsync(response, connection, server, cancellationToken).ConfigureAwait(false);
        response.Ok = response.Checks.All(check => check.Result != "fail");
        return response;
    }

    private ObjectResult TooManyRequests(TimeSpan retryAfter)
    {
        Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return StatusCode(StatusCodes.Status429TooManyRequests, "Too many requests. Try again shortly.");
    }

    private static void Add(TestConnectionResponse response, string name, string result, string message)
        => response.Checks.Add(new TestCheck { Name = name, Result = result, Message = message });

    private static bool IsSavedAddress(string url, PluginConfiguration configuration)
    {
        try
        {
            return YtdlConnection.ParseBaseUri(url) == YtdlConnection.ParseBaseUri(configuration.YtdlUrl);
        }
        catch (YtdlConfigurationException)
        {
            return false;
        }
    }

    private async Task CheckApiAsync(TestConnectionResponse response, YtdlConnection connection, YtdlServerInfo server, CancellationToken cancellationToken)
    {
        try
        {
            var hash = await _reader.GetLibraryHashAsync(connection, cancellationToken).ConfigureAwait(false);
            Add(
                response,
                "Change detection",
                hash is null ? "info" : "ok",
                hash is null
                    ? "This ytdl-material cannot say when its library changed, so every synchronization reads the whole catalog. Update ytdl-material for lighter synchronizations."
                    : "ytdl-material reports when its library changes, so synchronizations with nothing to do are a single request.");

            IReadOnlyList<string?> owners = [null];
            if (server.MultiUser)
            {
                var users = await _client.PostJsonAsync(connection, "getUsers", null, null, TestTimeout, cancellationToken).ConfigureAwait(false);
                owners = JsonRead.Items(JsonRead.TryGet(users, "users", out var list) ? list : null)
                    .Select(user => JsonRead.Text(user, "uid"))
                    .Where(uid => !string.IsNullOrEmpty(uid))
                    .ToArray();
            }

            long files = 0;
            (string Uid, string? Owner)? sample = null;
            foreach (var owner in owners)
            {
                var body = new Dictionary<string, object> { ["range"] = new[] { 0, 1 }, ["file_type_filter"] = "video_only" };
                var answer = await _client.PostJsonAsync(connection, "getAllFiles", body, owner, TestTimeout, cancellationToken).ConfigureAwait(false);
                files += JsonRead.Long(answer, "file_count") ?? 0;
                if (sample is null && JsonRead.TryGet(answer, "files", out var page) && page.ValueKind == JsonValueKind.Array)
                {
                    var first = page.EnumerateArray().Select(element => JsonRead.Text(element, "uid")).FirstOrDefault(uid => !string.IsNullOrEmpty(uid));
                    if (first is not null)
                    {
                        sample = (first, owner);
                    }
                }
            }

            Add(
                response,
                "Library",
                "ok",
                server.MultiUser
                    ? owners.Count.ToString(CultureInfo.InvariantCulture) + " accounts with " + files.ToString(CultureInfo.InvariantCulture) + " videos between them."
                    : files.ToString(CultureInfo.InvariantCulture) + " videos.");

            if (sample is not { } file)
            {
                Add(response, "Playback", "info", "There is no video to test playback with yet.");
                return;
            }

            var streamUrl = connection.Build("stream", file.Owner is null ? [new("uid", file.Uid)] : [new("uid", file.Uid), new("library", file.Owner)]);
            using (var stream = await _client.OpenStreamAsync(connection, streamUrl, authenticate: true, HttpMethod.Head, null, TestTimeout, cancellationToken).ConfigureAwait(false))
            {
                if (stream.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
                {
                    Add(response, "Playback", "fail", "ytdl-material's stream endpoint answered HTTP " + ((int)stream.StatusCode).ToString(CultureInfo.InvariantCulture) + ".");
                    return;
                }
            }

            var link = await _client.PostJsonAsync(connection, "createPlaybackLink", new Dictionary<string, object> { ["uid"] = file.Uid }, file.Owner, TestTimeout, cancellationToken).ConfigureAwait(false);
            Add(
                response,
                "Playback",
                connection.BuildPlaybackLink(JsonRead.String(link, "stream_path"), file.Uid) is null ? "fail" : "ok",
                connection.BuildPlaybackLink(JsonRead.String(link, "stream_path"), file.Uid) is null
                    ? "ytdl-material streams, but its playback links are not of the shape the plugin expects."
                    : "ytdl-material streams videos and makes playback links for its H.264 copies.");
        }
        catch (Exception ex) when (ex is YtdlApiException or YtdlConnectionException or YtdlConfigurationException)
        {
            Add(response, "API", "fail", ex.Message);
        }
    }

    /// <summary>
    /// Determines whether Jellyfin currently considers this plugin fully active.
    /// </summary>
    /// <remarks>
    /// Controllers stay routed after the plugin is disabled at runtime, and a disabled plugin's
    /// in-memory status is <see cref="PluginStatus.Restart"/>, which <c>IsEnabledAndSupported</c>
    /// still counts as enabled. Fails closed when no record matches this assembly.
    /// </remarks>
    /// <returns><c>true</c> only if the plugin record is present, supported, and active.</returns>
    private bool IsPluginActive()
    {
        var plugin = _pluginManager.Plugins.FirstOrDefault(candidate => candidate.Id.Equals(YtdlMaterialPlugin.PluginId));
        return plugin is not null && plugin.IsEnabledAndSupported && plugin.Manifest.Status == PluginStatus.Active;
    }
}
