using System.Globalization;
using System.Net.Mime;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Library;
using Jellyfin.Plugin.YtdlMaterial.Models;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using YtdlMaterialPlugin = Jellyfin.Plugin.YtdlMaterial.Plugin;

namespace Jellyfin.Plugin.YtdlMaterial.Api;

/// <summary>
/// What a signed-in user chooses for themselves, and the script that offers the choice on
/// jellyfin-web's Home settings.
/// </summary>
/// <remarks>
/// Any signed-in user may read and make their own choice, and only their own: the user is the one
/// the request is signed in as, never one it names. The choice counts only while content is
/// filtered by user and the administrator lets users unfilter it; otherwise it is refused here
/// and ignored everywhere else.
/// </remarks>
[ApiController]
[Authorize]
[Route("Plugins/YtdlMaterial")]
public class UserSettingsController : ControllerBase
{
    /// <summary>
    /// The embedded script's resource name.
    /// </summary>
    internal const string ClientScriptResource = "Jellyfin.Plugin.YtdlMaterial.Web.userSettings.js";

    private readonly IPluginManager _pluginManager;
    private readonly IAuthorizationContext _authorizationContext;
    private readonly UserChoiceStore _choices;
    private readonly SyncStateStore _store;
    private readonly LibraryFolderManager _folders;
    private readonly AccessWriter _access;
    private readonly ITaskManager _taskManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="UserSettingsController"/> class.
    /// </summary>
    /// <param name="pluginManager">Jellyfin's plugin manager, for the kill switch.</param>
    /// <param name="authorizationContext">Jellyfin's authorization context, for the signed-in user.</param>
    /// <param name="choices">What users chose for themselves.</param>
    /// <param name="store">The synchronization state.</param>
    /// <param name="folders">Finds the library.</param>
    /// <param name="access">Writes who sees what.</param>
    /// <param name="taskManager">Jellyfin's task manager.</param>
    public UserSettingsController(
        IPluginManager pluginManager,
        IAuthorizationContext authorizationContext,
        UserChoiceStore choices,
        SyncStateStore store,
        LibraryFolderManager folders,
        AccessWriter access,
        ITaskManager taskManager)
    {
        _pluginManager = pluginManager;
        _authorizationContext = authorizationContext;
        _choices = choices;
        _store = store;
        _folders = folders;
        _access = access;
        _taskManager = taskManager;
    }

    private static PluginConfiguration Configuration => YtdlMaterialPlugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Gets what the signed-in user chose.
    /// </summary>
    /// <response code="200">The choice, and whether the user may make it.</response>
    /// <response code="404">The plugin is not active.</response>
    /// <returns>The choice.</returns>
    [HttpGet("UserSettings")]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(typeof(UserSettingsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UserSettingsResponse>> GetUserSettings()
    {
        if (!YtdlMaterialPlugin.IsActive(_pluginManager))
        {
            return NotFound();
        }

        var user = await SignedInUserAsync().ConfigureAwait(false);
        return Describe(user, Configuration, _store.Load());
    }

    /// <summary>
    /// Records the signed-in user's choice, and applies it.
    /// </summary>
    /// <remarks>
    /// Videos follow at once. Playlists are shared by a synchronization, queued behind any that is
    /// running, so however often users switch, one runs and at most one waits.
    /// </remarks>
    /// <param name="request">The choice.</param>
    /// <response code="200">Recorded; the choice as it now is.</response>
    /// <response code="400">No choice was sent.</response>
    /// <response code="403">The user may not make this choice now.</response>
    /// <response code="404">The plugin is not active.</response>
    /// <returns>The choice.</returns>
    [HttpPost("UserSettings")]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(typeof(UserSettingsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UserSettingsResponse>> SetUserSettings([FromBody] UserSettingsRequest? request)
    {
        if (!YtdlMaterialPlugin.IsActive(_pluginManager))
        {
            return NotFound();
        }

        var user = await SignedInUserAsync().ConfigureAwait(false);
        var configuration = Configuration;
        var state = _store.Load();
        if (user is null || !IsAvailable(configuration, state))
        {
            return StatusCode(StatusCodes.Status403Forbidden, "The administrator does not let users unfilter ytdl-material content.");
        }

        if (request is null)
        {
            return BadRequest();
        }

        if (_choices.SetShowAllLibraries(user.Id, request.ShowAllLibraries))
        {
            await _access.ApplyAsync(user, state, filtering: true, usersMayUnfilter: true).ConfigureAwait(false);
            _taskManager.QueueScheduledTask<SynchronizeTask>();
        }

        return Describe(user, configuration, state);
    }

    /// <summary>
    /// Gets the script that offers the choice on jellyfin-web's Home settings.
    /// </summary>
    /// <remarks>
    /// Anonymous, as jellyfin-web loads it before anyone signs in. It holds nothing but the page
    /// logic; everything it shows comes from <see cref="GetUserSettings"/>.
    /// </remarks>
    /// <response code="200">The script.</response>
    /// <response code="404">The plugin is not active.</response>
    /// <returns>The script.</returns>
    [HttpGet("ClientScript")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult GetClientScript()
    {
        var script = YtdlMaterialPlugin.IsActive(_pluginManager)
            ? typeof(UserSettingsController).Assembly.GetManifestResourceStream(ClientScriptResource)
            : null;
        if (script is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-cache";
        return File(script, "text/javascript; charset=utf-8");
    }

    /// <summary>
    /// Gets a value indicating whether users may choose to see every account's library.
    /// </summary>
    /// <param name="configuration">The settings.</param>
    /// <param name="state">The synchronization state.</param>
    /// <returns><c>true</c> while the integration is on, ytdl-material has accounts to filter by, content is filtered by user, and users may unfilter it.</returns>
    internal static bool IsAvailable(PluginConfiguration configuration, SyncState state)
        => configuration.Enabled && configuration.FilterContentByUser && configuration.AllowUserUnfilter && state.MultiUser;

    private UserSettingsResponse Describe(User? user, PluginConfiguration configuration, SyncState state)
    {
        var available = user is not null && IsAvailable(configuration, state);
        var library = available ? _folders.FindLibrary() : null;
        return new UserSettingsResponse
        {
            Available = available && library is not null,
            ShowAllLibraries = available && _choices.ShowsAllLibraries(user!.Id),
            LibraryId = Guid.TryParse(library?.ItemId, out var id) ? id.ToString("N", CultureInfo.InvariantCulture) : null
        };
    }

    private async Task<User?> SignedInUserAsync()
        => (await _authorizationContext.GetAuthorizationInfo(HttpContext).ConfigureAwait(false)).User;
}
