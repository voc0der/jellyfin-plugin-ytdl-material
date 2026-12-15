using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.YtdlMaterial.Security;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YtdlMaterial.Ytdl;

/// <summary>
/// An image read from ytdl-material.
/// </summary>
/// <param name="Bytes">The image.</param>
/// <param name="ContentType">One of the allowlisted image types.</param>
public sealed record YtdlImage(byte[] Bytes, string ContentType);

/// <summary>
/// Talks to ytdl-material's API.
/// </summary>
public interface IYtdlClient
{
    /// <summary>
    /// Posts a JSON body to an API route and reads the JSON answer.
    /// </summary>
    /// <param name="connection">The server.</param>
    /// <param name="path">A path under <c>/api/</c>.</param>
    /// <param name="body">The body, serialized as JSON; <c>null</c> sends <c>{}</c>.</param>
    /// <param name="library">The account to act as, in multi-user mode; <c>null</c> for the server's own.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The parsed document's root, detached from the document.</returns>
    Task<JsonElement> PostJsonAsync(YtdlConnection connection, string path, object? body, string? library, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>
    /// Gets a JSON document from an API route.
    /// </summary>
    /// <param name="connection">The server.</param>
    /// <param name="path">A path under <c>/api/</c>.</param>
    /// <param name="library">The account to act as, in multi-user mode; <c>null</c> for the server's own.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The parsed document's root, detached from the document.</returns>
    Task<JsonElement> GetJsonAsync(YtdlConnection connection, string path, string? library, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>
    /// Gets an image, or <c>null</c> when there is none.
    /// </summary>
    /// <param name="connection">The server.</param>
    /// <param name="path">A path under <c>/api/</c>.</param>
    /// <param name="library">The account to act as, in multi-user mode; <c>null</c> for the server's own.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The image, or <c>null</c>.</returns>
    Task<YtdlImage?> GetImageAsync(YtdlConnection connection, string path, string? library, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>
    /// Opens a media stream and returns as soon as its headers arrive.
    /// </summary>
    /// <param name="connection">The server.</param>
    /// <param name="url">An absolute URL built by <paramref name="connection"/>.</param>
    /// <param name="authenticate">Whether to present the admin API key. Playback links carry their own credential.</param>
    /// <param name="method">GET or HEAD.</param>
    /// <param name="range">The Range header to forward, if any.</param>
    /// <param name="headersTimeout">How long to wait for the headers. The body has no deadline.</param>
    /// <param name="cancellationToken">Cancellation token, for the whole response.</param>
    /// <returns>The response, which the caller disposes.</returns>
    Task<HttpResponseMessage> OpenStreamAsync(
        YtdlConnection connection,
        Uri url,
        bool authenticate,
        HttpMethod method,
        string? range,
        TimeSpan headersTimeout,
        CancellationToken cancellationToken);
}

/// <inheritdoc />
public sealed class YtdlClient : IYtdlClient
{
    /// <summary>
    /// Most bytes read from one JSON answer.
    /// </summary>
    /// <remarks>
    /// The body is buffered before it is parsed, so without a bound a misbehaving upstream could
    /// spend the Jellyfin server's memory. Catalog pages are 250 files at most, descriptions
    /// included, which is a few megabytes even for long descriptions.
    /// </remarks>
    internal const int MaxJsonBytes = 32 * 1024 * 1024;

    /// <summary>
    /// Most bytes read from one image. Thumbnails are tens to hundreds of kilobytes.
    /// </summary>
    internal const int MaxImageBytes = 10 * 1024 * 1024;

    private const int ReadBufferSize = 8192;

    private static readonly string[] AllowedImageTypes = ["image/jpeg", "image/png", "image/webp", "image/gif"];

    private readonly HttpClient _httpClient;
    private readonly ILogger<YtdlClient> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="YtdlClient"/> class.
    /// </summary>
    /// <param name="httpClient">The client, built with <see cref="CreateHandler"/>.</param>
    /// <param name="logger">Logger.</param>
    public YtdlClient(HttpClient httpClient, ILogger<YtdlClient> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Builds the outbound handler. Its settings are security policy rather than tuning, so they
    /// are asserted directly by the tests.
    /// </summary>
    /// <returns>The handler.</returns>
    internal static SocketsHttpHandler CreateHandler()
    {
        return new SocketsHttpHandler
        {
            // The admin key is a bearer credential for every account. .NET strips Authorization
            // across a cross-origin redirect, but nothing ytdl-material's API answers redirects,
            // so refusing them outright costs nothing and leaves nothing to reason about.
            AllowAutoRedirect = false,

            // Media is passed through byte for byte, Range included, so it must not be
            // decompressed on the way. JSON answers are small enough to take as sent.
            AutomaticDecompression = DecompressionMethods.None,

            // A singleton client otherwise pins the first DNS answer for the life of the process,
            // so a container that moves stays unreachable until Jellyfin restarts.
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),

            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = LocalAddress.ValidateCertificate
            }
        };
    }

    /// <summary>
    /// Builds the client used in production.
    /// </summary>
    /// <returns>The client.</returns>
    internal static HttpClient CreateHttpClient()
    {
        return new HttpClient(CreateHandler(), disposeHandler: true)
        {
            // Per-request deadlines come from the caller. The client's own default would cut a
            // long video off part way through.
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    /// <inheritdoc />
    public async Task<JsonElement> PostJsonAsync(YtdlConnection connection, string path, object? body, string? library, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        using var request = new HttpRequestMessage(HttpMethod.Post, connection.Build(path, LibraryQuery(library)));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        Authenticate(request, connection);
        request.Content = new StringContent(JsonSerializer.Serialize(body ?? new Dictionary<string, object>()), Encoding.UTF8, "application/json");
        return await ReadJsonAsync(connection, request, timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<JsonElement> GetJsonAsync(YtdlConnection connection, string path, string? library, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        using var request = new HttpRequestMessage(HttpMethod.Get, connection.Build(path, LibraryQuery(library)));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        Authenticate(request, connection);
        return await ReadJsonAsync(connection, request, timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<YtdlImage?> GetImageAsync(YtdlConnection connection, string path, string? library, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        using var request = new HttpRequestMessage(HttpMethod.Get, connection.Build(path, LibraryQuery(library)));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));
        Authenticate(request, connection);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        using var response = await SendAsync(connection, request, timeout, timeoutSource.Token, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(request, response);
        var contentType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        if (contentType is null || !AllowedImageTypes.Contains(contentType))
        {
            return null;
        }

        var bytes = await ReadBoundedAsync(response, MaxImageBytes, timeout, timeoutSource.Token, cancellationToken).ConfigureAwait(false);
        return bytes.Length == 0 ? null : new YtdlImage(bytes, contentType);
    }

    /// <inheritdoc />
    public async Task<HttpResponseMessage> OpenStreamAsync(
        YtdlConnection connection,
        Uri url,
        bool authenticate,
        HttpMethod method,
        string? range,
        TimeSpan headersTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(url);

        // Only ever a URL under this connection's API root: the key must not leave it.
        if (!connection.ApiRoot.IsBaseOf(url))
        {
            throw new YtdlConfigurationException("Refusing to stream from outside ytdl-material's API.");
        }

        using var request = new HttpRequestMessage(method, url);
        if (authenticate)
        {
            Authenticate(request, connection);
        }

        if (!string.IsNullOrEmpty(range) && RangeHeaderValue.TryParse(range, out var parsedRange))
        {
            request.Headers.Range = parsedRange;
        }

        using var headersSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        headersSource.CancelAfter(headersTimeout);
        var response = await SendAsync(connection, request, headersTimeout, headersSource.Token, cancellationToken).ConfigureAwait(false);
        return response;
    }

    private static IEnumerable<KeyValuePair<string, string>>? LibraryQuery(string? library)
        => string.IsNullOrEmpty(library) ? null : [new("library", library)];

    private static void Authenticate(HttpRequestMessage request, YtdlConnection connection)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.ApiKey);
    }

    private static string Seconds(TimeSpan timeout)
    {
        var seconds = Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds));
        return seconds.ToString(CultureInfo.InvariantCulture) + (seconds == 1 ? " second" : " seconds");
    }

    private static async Task<byte[]> ReadBoundedAsync(
        HttpResponseMessage response,
        int limit,
        TimeSpan timeout,
        CancellationToken token,
        CancellationToken callerToken)
    {
        if (response.Content.Headers.ContentLength > limit)
        {
            throw new YtdlApiException(HttpStatusCode.BadGateway, "ytdl-material answered with more data than the plugin accepts.");
        }

        try
        {
            var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                using var accumulator = new MemoryStream();
                var buffer = new byte[ReadBufferSize];
                int read;
                while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    if (accumulator.Length + read > limit)
                    {
                        throw new YtdlApiException(HttpStatusCode.BadGateway, "ytdl-material answered with more data than the plugin accepts.");
                    }

                    accumulator.Write(buffer, 0, read);
                }

                return accumulator.ToArray();
            }
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
        {
            throw new YtdlConnectionException("ytdl-material did not answer within " + Seconds(timeout) + ".", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // A connection that drops mid-body surfaces from the content stream as an
            // IOException (HttpIOException), not as an HttpRequestException.
            throw new YtdlConnectionException("ytdl-material stopped answering part way through.", ex);
        }
    }

    private async Task<JsonElement> ReadJsonAsync(YtdlConnection connection, HttpRequestMessage request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        using var response = await SendAsync(connection, request, timeout, timeoutSource.Token, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(request, response);

        var body = await ReadBoundedAsync(response, MaxJsonBytes, timeout, timeoutSource.Token, cancellationToken).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            // Every route the plugin calls answers JSON. Anything else on a success status means
            // the request did not reach ytdl-material: a login page or error page from something
            // in front of it, which is never passed on.
            throw new YtdlApiException(HttpStatusCode.BadGateway, "ytdl-material answered with something other than JSON. Check the address, and that nothing in front of ytdl-material asks for a login.");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(
        YtdlConnection connection,
        HttpRequestMessage request,
        TimeSpan timeout,
        CancellationToken token,
        CancellationToken callerToken)
    {
        try
        {
            return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
        {
            throw new YtdlConnectionException("ytdl-material did not answer within " + Seconds(timeout) + ".", ex);
        }
        catch (HttpRequestException ex) when (!LocalAddress.AllowUntrustedCertificates && ex.InnerException is AuthenticationException)
        {
            throw new YtdlConnectionException("ytdl-material's HTTPS certificate is not trusted by the Jellyfin server. Self-signed certificates are accepted only when the address is a private IP, such as https://192.168.1.20.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new YtdlConnectionException("ytdl-material could not be reached at " + connection.BaseUri.GetLeftPart(UriPartial.Authority) + ".", ex);
        }
    }

    private void EnsureSuccess(HttpRequestMessage request, HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var status = (int)response.StatusCode;
        _logger.LogWarning(
            "ytdl-material answered HTTP {StatusCode} for {Path}",
            status,
            LogSanitizer.ForLog(request.RequestUri?.AbsolutePath));

        // Upstream bodies are never read into a message: an error page can hold anything.
        if (status is >= 300 and < 400)
        {
            throw new YtdlConfigurationException("ytdl-material answered with a redirect. Check the address, including http or https and any URL base.");
        }

        throw status switch
        {
            401 => new YtdlApiException(HttpStatusCode.Unauthorized, "ytdl-material rejected the admin API key."),
            403 => new YtdlApiException(HttpStatusCode.Forbidden, "ytdl-material refused the request. Check that the key is the server admin API key, not a profile token."),
            404 => new YtdlApiException(HttpStatusCode.NotFound, "ytdl-material has no such route at this address. Check the port and any URL base, and that ytdl-material is up to date."),
            _ => new YtdlApiException(response.StatusCode, "ytdl-material answered HTTP " + status.ToString(CultureInfo.InvariantCulture) + ".")
        };
    }
}
