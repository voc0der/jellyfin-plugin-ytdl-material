using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.YtdlMaterial.Playback;

/// <summary>
/// Guards every Jellyfin endpoint that names one of the library's items.
/// </summary>
/// <remarks>
/// <para>
/// Jellyfin hides items a user may not see from every list, and refuses them on most endpoints
/// that take an item id, but its streaming endpoints look an item up without asking who wants it.
/// Hiding a video is not enough when content is filtered by user, so for the plugin's items this
/// asks on every endpoint: a signed-in user who may not see the item gets the same 404 as for an
/// item that does not exist. Requests with no user, such as Jellyfin's anonymous image endpoints,
/// pass, as they do for every other library.
/// </para>
/// <para>
/// With Jellyfin transcoding not allowed, it also refuses Jellyfin's transcoding and remuxing
/// endpoints for these items, so the setting holds even for a client that asks for them anyway.
/// Static streams, which Jellyfin passes through untouched, are always allowed.
/// </para>
/// </remarks>
internal sealed class ItemAccessFilter : IAsyncActionFilter
{
    private readonly SyncStateStore _store;
    private readonly ILibraryManager _libraryManager;
    private readonly IAuthorizationContext _authorizationContext;

    /// <summary>
    /// Initializes a new instance of the <see cref="ItemAccessFilter"/> class.
    /// </summary>
    /// <param name="store">The synchronization state, to recognize the plugin's items.</param>
    /// <param name="libraryManager">Jellyfin's library manager.</param>
    /// <param name="authorizationContext">Jellyfin's authorization context, for the signed-in user.</param>
    public ItemAccessFilter(SyncStateStore store, ILibraryManager libraryManager, IAuthorizationContext authorizationContext)
    {
        _store = store;
        _libraryManager = libraryManager;
        _authorizationContext = authorizationContext;
    }

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!TryGetItemId(context, out var itemId) || _store.FindByItemId(itemId) is null)
        {
            await next().ConfigureAwait(false);
            return;
        }

        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var template = context.ActionDescriptor.AttributeRouteInfo?.Template;
        var isStream = IsStreamRoute(template);
        if (isStream && !configuration.Enabled)
        {
            context.Result = new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
            return;
        }

        if (isStream && !configuration.AllowJellyfinTranscoding && IsTranscodingRequest(template, context.HttpContext.Request))
        {
            context.Result = new ObjectResult("Jellyfin transcoding is not allowed for ytdl-material media.") { StatusCode = StatusCodes.Status403Forbidden };
            return;
        }

        var authorization = await _authorizationContext.GetAuthorizationInfo(context.HttpContext).ConfigureAwait(false);
        if (authorization.User is { } user && _libraryManager.GetItemById<BaseItem>(itemId, user) is null)
        {
            context.Result = new NotFoundResult();
            return;
        }

        await next().ConfigureAwait(false);
    }

    /// <summary>
    /// Gets a value indicating whether a route streams media.
    /// </summary>
    /// <param name="template">The route's template.</param>
    /// <returns><c>true</c> for Jellyfin's video, audio, HLS and universal audio endpoints.</returns>
    internal static bool IsStreamRoute(string? template)
    {
        if (string.IsNullOrEmpty(template))
        {
            return false;
        }

        return template.StartsWith("Videos/{itemId}/", StringComparison.OrdinalIgnoreCase)
            || template.StartsWith("Audio/{itemId}/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Gets a value indicating whether a streaming request makes Jellyfin transcode or remux.
    /// </summary>
    /// <param name="template">The route's template.</param>
    /// <param name="request">The request.</param>
    /// <returns><c>true</c> unless it is a static stream, or not a stream of media at all.</returns>
    internal static bool IsTranscodingRequest(string? template, HttpRequest request)
    {
        if (string.IsNullOrEmpty(template))
        {
            return false;
        }

        // HLS is always made by ffmpeg.
        if (template.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)
            || template.Contains("/hls", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Progressive streams are passed through only when static; otherwise ffmpeg makes them.
        var tail = template[(template.IndexOf('/', template.IndexOf('/') + 1) + 1)..];
        if (tail.StartsWith("stream", StringComparison.OrdinalIgnoreCase))
        {
            return !string.Equals(request.Query["static"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool TryGetItemId(ActionExecutingContext context, out Guid itemId)
    {
        itemId = Guid.Empty;
        return context.RouteData.Values.TryGetValue("itemId", out var value)
            && Guid.TryParse(value?.ToString(), out itemId)
            && !itemId.Equals(Guid.Empty);
    }
}
