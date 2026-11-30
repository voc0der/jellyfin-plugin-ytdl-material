using System.Net;
using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Playback;
using Jellyfin.Plugin.YtdlMaterial.Security;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.YtdlMaterial.Api;

/// <summary>
/// Streams the library's media from ytdl-material, for Jellyfin itself.
/// </summary>
/// <remarks>
/// <para>
/// Each item's path is a signed link to this endpoint on Jellyfin's loopback address, so this is
/// what Jellyfin requests when it streams an item to a client, probes it, or transcodes it. It
/// answers nobody else: the caller must be on the loopback address, with no sign of having come
/// through a reverse proxy, and the link must carry this plugin's signature for that file. A
/// client never reaches this endpoint, never learns where ytdl-material is, and never holds the
/// admin key.
/// </para>
/// <para>
/// The original file streams with the admin key, acting as its owner's account. The H.264 and
/// AAC copy streams through a playback link, a credential for that one file. Range requests pass
/// through untouched, so seeking works as it does against ytdl-material directly.
/// </para>
/// </remarks>
[ApiController]
[AllowAnonymous]
[Route("Plugins/YtdlMaterial")]
public class StreamController : ControllerBase
{
    private static readonly TimeSpan HeadersTimeout = TimeSpan.FromSeconds(30);

    private static readonly string[] ForwardingHeaders = ["X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto", "X-Original-For", "Forwarded", "X-Real-IP"];

    private static readonly string[] PassedHeaders =
    [
        HeaderNames.ContentType,
        HeaderNames.ContentLength,
        HeaderNames.ContentRange,
        HeaderNames.AcceptRanges,
        HeaderNames.LastModified,
        HeaderNames.ETag
    ];

    private readonly SyncStateStore _store;
    private readonly StreamSigner _signer;
    private readonly PlaybackPreparer _preparer;
    private readonly IYtdlClient _client;
    private readonly YtdlSecretSource _secrets;
    private readonly ILogger<StreamController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamController"/> class.
    /// </summary>
    /// <param name="store">The synchronization state, to find a file's owner.</param>
    /// <param name="signer">Checks link signatures.</param>
    /// <param name="preparer">Gets playback copies ready.</param>
    /// <param name="client">The ytdl-material client.</param>
    /// <param name="secrets">Supplies the admin API key.</param>
    /// <param name="logger">Logger.</param>
    public StreamController(
        SyncStateStore store,
        StreamSigner signer,
        PlaybackPreparer preparer,
        IYtdlClient client,
        YtdlSecretSource secrets,
        ILogger<StreamController> logger)
    {
        _store = store;
        _signer = signer;
        _preparer = preparer;
        _client = client;
        _secrets = secrets;
        _logger = logger;
    }

    /// <summary>
    /// Streams a file.
    /// </summary>
    /// <param name="uid">The file's id.</param>
    /// <param name="variant">What to stream: <c>original</c> or <c>compatible</c>.</param>
    /// <param name="sig">The link's signature.</param>
    /// <response code="200">The file, or the requested range of it with 206.</response>
    /// <response code="404">Not a link this plugin signed, or not from Jellyfin itself.</response>
    /// <response code="503">The integration is switched off, or the copy is not ready.</response>
    /// <returns>The stream.</returns>
    [HttpGet("Stream/{uid}")]
    [HttpHead("Stream/{uid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status206PartialContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult> GetStream([FromRoute] string uid, [FromQuery] string? variant, [FromQuery] string? sig)
    {
        // One answer for every refusal, so the endpoint tells a stranger nothing.
        if (!IsLoopbackCaller(HttpContext)
            || !StreamLinks.TryParseVariant(variant, out var kind)
            || !_signer.Verify(kind, uid, sig))
        {
            return NotFound();
        }

        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (!configuration.Enabled)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var record = _store.FindItem(uid);
        if (record is null)
        {
            return NotFound();
        }

        YtdlConnection connection;
        try
        {
            connection = YtdlConnection.Create(configuration.YtdlUrl, _secrets.ResolveApiKey(configuration));
        }
        catch (YtdlConfigurationException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var method = HttpMethods.IsHead(Request.Method) ? HttpMethod.Head : HttpMethod.Get;
        var range = Request.Headers.Range.ToString();
        var aborted = HttpContext.RequestAborted;
        HttpResponseMessage? upstream = null;
        try
        {
            if (kind == StreamVariant.Original)
            {
                var url = connection.Build("stream", record.Owner is null ? [new("uid", uid)] : [new("uid", uid), new("library", record.Owner)]);
                upstream = await _client.OpenStreamAsync(connection, url, authenticate: true, method, range, HeadersTimeout, aborted).ConfigureAwait(false);
            }
            else
            {
                upstream = await OpenCopyAsync(connection, uid, record.Owner, method, range, configuration.GetPlaybackPreparationTimeout(), aborted).ConfigureAwait(false);
                if (upstream is null)
                {
                    return StatusCode(StatusCodes.Status503ServiceUnavailable);
                }
            }

            return await RelayAsync(upstream, method, aborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is YtdlConnectionException or YtdlConfigurationException or YtdlApiException)
        {
            _logger.LogWarning("Could not stream {Uid} from ytdl-material: {Reason}", LogSanitizer.ForLog(uid), ex.Message);
            return StatusCode(StatusCodes.Status502BadGateway);
        }
        finally
        {
            upstream?.Dispose();
        }
    }

    /// <summary>
    /// Gets a value indicating whether a request comes from Jellyfin itself.
    /// </summary>
    /// <remarks>
    /// Loopback alone is not enough: a reverse proxy on the same machine also connects from
    /// loopback. It adds forwarding headers, though, and Jellyfin itself never does, so any of
    /// them disqualifies the request.
    /// </remarks>
    /// <param name="context">The request.</param>
    /// <returns><c>true</c> for Jellyfin's own requests.</returns>
    internal static bool IsLoopbackCaller(HttpContext context)
    {
        var remote = context.Connection.RemoteIpAddress;
        if (remote is null || !IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote))
        {
            return false;
        }

        return !ForwardingHeaders.Any(context.Request.Headers.ContainsKey);
    }

    private async Task<HttpResponseMessage?> OpenCopyAsync(YtdlConnection connection, string uid, string? owner, HttpMethod method, string? range, TimeSpan timeout, CancellationToken cancellationToken)
    {
        // Normally ready already: playback info waits for the copy before offering it. This is
        // for a client that asks for the copy straight away anyway.
        var prepared = await _preparer.PrepareAsync(connection, uid, owner, timeout, cancellationToken).ConfigureAwait(false);
        if (prepared.Link is null)
        {
            _logger.LogWarning("ytdl-material's copy of {Uid} is not available: {Reason}", LogSanitizer.ForLog(uid), prepared.Problem);
            return null;
        }

        var response = await _client.OpenStreamAsync(connection, prepared.Link, authenticate: false, method, range, HeadersTimeout, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            response.Dispose();
            _preparer.Invalidate(uid);
            return null;
        }

        return response;
    }

    private async Task<ActionResult> RelayAsync(HttpResponseMessage upstream, HttpMethod method, CancellationToken cancellationToken)
    {
        var status = (int)upstream.StatusCode;
        if (status is not (200 or 206 or 416))
        {
            // An upstream error page is never passed on: only its status, mapped to what Jellyfin
            // should make of it.
            return StatusCode(status == 404 ? StatusCodes.Status404NotFound : StatusCodes.Status502BadGateway);
        }

        Response.StatusCode = status;
        foreach (var name in PassedHeaders)
        {
            if (upstream.Content.Headers.TryGetValues(name, out var contentValues))
            {
                Response.Headers[name] = contentValues.ToArray();
            }
            else if (upstream.Headers.TryGetValues(name, out var values))
            {
                Response.Headers[name] = values.ToArray();
            }
        }

        Response.Headers.CacheControl = "no-store";
        if (method == HttpMethod.Head || status == 416)
        {
            return new EmptyResult();
        }

        HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        try
        {
            await upstream.Content.CopyToAsync(Response.Body, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException)
        {
            // The player went away, seeking or stopping, which happens all the time; or
            // ytdl-material did. Either way the response is already under way and simply ends.
        }

        return new EmptyResult();
    }
}
