using System.Text;
using Jellyfin.Plugin.YtdlMaterial.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.YtdlMaterial.Web;

/// <summary>
/// Puts <see cref="ClientScriptMiddleware"/> in front of Jellyfin's own request pipeline.
/// </summary>
internal sealed class ClientScriptStartupFilter : IStartupFilter
{
    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            app.UseMiddleware<ClientScriptMiddleware>();
            next(app);
        };
}

/// <summary>
/// Adds this plugin's script to jellyfin-web, so that a user's choice to see every account's
/// library sits on jellyfin-web's own Home settings, in the library's section.
/// </summary>
/// <remarks>
/// <para>
/// jellyfin-web has no way for a server plugin to add to its pages, so the script is added where
/// jellyfin-web is served: the page Jellyfin answers <c>/web/</c> and <c>/web/index.html</c> with
/// gets one before <c>&lt;/head&gt;</c>. Nothing on disk changes, so removing the plugin removes it.
/// </para>
/// <para>
/// Anyone can read that page, so what is added to it does not say that this plugin is installed: it
/// waits until someone is signed in, and then asks for the page again with their login. That request
/// is answered with the script itself, and only when the login is valid. Any other gets the page.
/// </para>
/// <para>
/// Only while users may unfilter content: otherwise every request passes straight through and
/// jellyfin-web is served exactly as it is. The page is asked of Jellyfin whole and uncompressed,
/// so there is something to add to, and never as a 304, so a browser holding a copy from before
/// gets the script too; Jellyfin serves it <c>no-cache</c> either way.
/// </para>
/// </remarks>
internal sealed class ClientScriptMiddleware
{
    /// <summary>
    /// The resource name of the script that offers the choice, for signed-in users.
    /// </summary>
    internal const string ClientScriptResource = "Jellyfin.Plugin.YtdlMaterial.Web.userSettings.js";

    private const string LoaderResource = "Jellyfin.Plugin.YtdlMaterial.Web.pageLoader.js";
    private const string ScriptType = "text/javascript";

    private readonly RequestDelegate _next;
    private readonly IPluginManager _pluginManager;
    private readonly string _root;
    private readonly string _index;

    /// <summary>
    /// Initializes a new instance of the <see cref="ClientScriptMiddleware"/> class.
    /// </summary>
    /// <param name="next">The rest of the pipeline.</param>
    /// <param name="pluginManager">Jellyfin's plugin manager, for the kill switch.</param>
    /// <param name="configurationManager">Jellyfin's configuration, for its base URL.</param>
    public ClientScriptMiddleware(RequestDelegate next, IPluginManager pluginManager, IConfigurationManager configurationManager)
        : this(next, pluginManager, configurationManager.GetNetworkConfiguration().BaseUrl)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ClientScriptMiddleware"/> class with a fixed base URL, for tests.
    /// </summary>
    /// <param name="next">The rest of the pipeline.</param>
    /// <param name="pluginManager">Jellyfin's plugin manager, for the kill switch.</param>
    /// <param name="baseUrl">Jellyfin's base URL, read once as Jellyfin itself does when it starts.</param>
    internal ClientScriptMiddleware(RequestDelegate next, IPluginManager pluginManager, string? baseUrl)
    {
        _next = next;
        _pluginManager = pluginManager;
        var trimmed = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        var prefix = trimmed.Length == 0 || trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
        _root = prefix + "/web/";
        _index = prefix + "/web/index.html";
    }

    /// <summary>
    /// Gets what is added to jellyfin-web's page: the loader, without its comments.
    /// </summary>
    internal static string ScriptTag { get; } = "<script>"
        + string.Join('\n', Read(LoaderResource).Split('\n').Where(line => line.Length > 0 && !line.StartsWith("//", StringComparison.Ordinal)))
        + "</script>";

    /// <summary>
    /// Handles one request.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="authService">Jellyfin's check of a request's login.</param>
    /// <returns>A task.</returns>
    public async Task InvokeAsync(HttpContext context, IAuthService authService)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(authService);
        if (!IsWebClientPage(context.Request) || !IsWanted())
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        if (context.Request.Headers.Accept == ScriptType && await IsSignedInAsync(context.Request, authService).ConfigureAwait(false))
        {
            context.Response.ContentType = ScriptType + "; charset=utf-8";
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsync(Read(ClientScriptResource), context.RequestAborted).ConfigureAwait(false);
            return;
        }

        var headers = context.Request.Headers;
        headers.Remove(HeaderNames.AcceptEncoding);
        headers.Remove(HeaderNames.IfNoneMatch);
        headers.Remove(HeaderNames.IfModifiedSince);
        headers.Remove(HeaderNames.Range);
        headers.Remove(HeaderNames.IfRange);

        // Captured through the body feature, not only the body stream: Jellyfin's static files
        // are sent with SendFileAsync, which writes past a replaced Response.Body.
        var original = context.Features.Get<IHttpResponseBodyFeature>()!;
        using var buffer = new MemoryStream();
        var capture = new StreamResponseBodyFeature(buffer);
        context.Features.Set<IHttpResponseBodyFeature>(capture);
        try
        {
            await _next(context).ConfigureAwait(false);
            await capture.CompleteAsync().ConfigureAwait(false);
        }
        finally
        {
            context.Features.Set(original);
        }

        var body = buffer.ToArray();
        if (context.Response.StatusCode == StatusCodes.Status200OK
            && IsHtml(context.Response.ContentType)
            && TryAddScript(body, out var withScript))
        {
            body = withScript;
            context.Response.Headers.Remove(HeaderNames.ETag);
            context.Response.Headers.Remove(HeaderNames.LastModified);
        }

        context.Response.ContentLength = body.Length;
        await original.Stream.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds the script tag to a page.
    /// </summary>
    /// <param name="page">The page, as UTF-8.</param>
    /// <param name="withScript">The page with the tag, when it was added.</param>
    /// <returns><c>true</c> when the page has a head to add it to, and does not have it already.</returns>
    internal static bool TryAddScript(byte[] page, out byte[] withScript)
    {
        withScript = page;
        var text = Encoding.UTF8.GetString(page);
        var head = text.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (head < 0 || text.Contains(ScriptTag, StringComparison.Ordinal))
        {
            return false;
        }

        withScript = Encoding.UTF8.GetBytes(text.Insert(head, ScriptTag));
        return true;
    }

    private static string Read(string resource)
    {
        using var reader = new StreamReader(typeof(ClientScriptMiddleware).Assembly.GetManifestResourceStream(resource)!);
        return reader.ReadToEnd();
    }

    private static async Task<bool> IsSignedInAsync(HttpRequest request, IAuthService authService)
    {
        try
        {
            return (await authService.Authenticate(request).ConfigureAwait(false)).User is not null;
        }
        catch (Exception ex) when (ex is AuthenticationException or SecurityException)
        {
            return false;
        }
    }

    private static bool IsHtml(string? contentType)
        => contentType is not null && contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase);

    private static bool IsWanted()
    {
        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        return configuration.Enabled && configuration.FilterContentByUser && configuration.AllowUserUnfilter;
    }

    private bool IsWebClientPage(HttpRequest request)
    {
        if (!HttpMethods.IsGet(request.Method))
        {
            return false;
        }

        var path = request.PathBase.Add(request.Path).Value ?? string.Empty;
        return (path.Equals(_root, StringComparison.OrdinalIgnoreCase) || path.Equals(_index, StringComparison.OrdinalIgnoreCase))
            && Plugin.IsActive(_pluginManager);
    }
}
