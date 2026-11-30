using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using Jellyfin.Plugin.YtdlMaterial.Security;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YtdlMaterial.Playback;

/// <summary>
/// The outcome of asking ytdl-material for its H.264 and AAC copy of a file.
/// </summary>
/// <param name="Link">The copy's playback link, once it can be streamed; otherwise <c>null</c>.</param>
/// <param name="Problem">Why there is no link, for the log.</param>
public sealed record PreparedCopy(Uri? Link, string? Problem);

/// <summary>
/// Gets ytdl-material's H.264 and AAC playback copies ready.
/// </summary>
/// <remarks>
/// <para>
/// ytdl-material makes a copy when a playback link asks for one, and answers the link with 503
/// and a Retry-After until the copy is finished; a copy made before is ready at once. This waits
/// that out, with the delays ytdl-material asks for and never past the configured timeout, so a
/// client is only ever handed a copy that plays.
/// </para>
/// <para>
/// A link is a credential for one file that lasts six hours and does not survive a restart of
/// ytdl-material. Links are reused until shortly before they expire, and one that ytdl-material
/// no longer knows is replaced once.
/// </para>
/// </remarks>
public class PlaybackPreparer
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MinimumRetry = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaximumRetry = TimeSpan.FromSeconds(10);

    private readonly IYtdlClient _client;
    private readonly TimeProvider _time;
    private readonly ILogger<PlaybackPreparer> _logger;
    private readonly ConcurrentDictionary<string, CachedLink> _links = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackPreparer"/> class.
    /// </summary>
    /// <param name="client">The ytdl-material client.</param>
    /// <param name="logger">Logger.</param>
    public PlaybackPreparer(IYtdlClient client, ILogger<PlaybackPreparer> logger)
        : this(client, TimeProvider.System, logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackPreparer"/> class with a clock, for tests.
    /// </summary>
    /// <param name="client">The ytdl-material client.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">Logger.</param>
    internal PlaybackPreparer(IYtdlClient client, TimeProvider time, ILogger<PlaybackPreparer> logger)
    {
        _client = client;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Gets a file's copy ready, waiting until it can be streamed or the timeout passes.
    /// </summary>
    /// <param name="connection">The server.</param>
    /// <param name="uid">The file's id.</param>
    /// <param name="owner">The account that owns it, or <c>null</c> in single-user mode.</param>
    /// <param name="timeout">How long to wait in all.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The outcome.</returns>
    public virtual async Task<PreparedCopy> PrepareAsync(YtdlConnection connection, string uid, string? owner, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var deadline = _time.GetUtcNow() + timeout;
        var replaced = false;
        while (true)
        {
            Uri link;
            try
            {
                link = await GetLinkAsync(connection, uid, owner, deadline, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is YtdlApiException or YtdlConnectionException or YtdlConfigurationException)
            {
                return new PreparedCopy(null, ex.Message);
            }

            HttpStatusCode status;
            TimeSpan? retryAfter;
            try
            {
                using var response = await _client.OpenStreamAsync(connection, link, authenticate: false, HttpMethod.Head, null, RequestTimeout, cancellationToken).ConfigureAwait(false);
                status = response.StatusCode;
                retryAfter = response.Headers.RetryAfter?.Delta;
            }
            catch (Exception ex) when (ex is YtdlConnectionException or YtdlConfigurationException)
            {
                return new PreparedCopy(null, ex.Message);
            }

            switch (status)
            {
                case HttpStatusCode.OK:
                case HttpStatusCode.PartialContent:
                    return new PreparedCopy(link, null);
                case HttpStatusCode.ServiceUnavailable:
                    if (!await WaitAsync(retryAfter, deadline, cancellationToken).ConfigureAwait(false))
                    {
                        return new PreparedCopy(null, "ytdl-material did not finish its copy within the playback preparation timeout.");
                    }

                    continue;
                case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when !replaced:
                    // ytdl-material restarted, and forgot the link.
                    Invalidate(uid);
                    replaced = true;
                    continue;
                case HttpStatusCode.InternalServerError:
                    Invalidate(uid);
                    return new PreparedCopy(null, "ytdl-material could not make its copy.");
                default:
                    Invalidate(uid);
                    return new PreparedCopy(null, "ytdl-material answered HTTP " + ((int)status).ToString(CultureInfo.InvariantCulture) + " for its copy.");
            }
        }
    }

    /// <summary>
    /// Gets a link to a file's copy, without waiting for the copy, for streaming it.
    /// </summary>
    /// <param name="connection">The server.</param>
    /// <param name="uid">The file's id.</param>
    /// <param name="owner">The account that owns it, or <c>null</c> in single-user mode.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The link.</returns>
    public virtual Task<Uri> GetLinkAsync(YtdlConnection connection, string uid, string? owner, CancellationToken cancellationToken)
        => GetLinkAsync(connection, uid, owner, _time.GetUtcNow() + RequestTimeout, cancellationToken);

    /// <summary>
    /// Forgets a file's link, so the next request makes a new one.
    /// </summary>
    /// <param name="uid">The file's id.</param>
    public virtual void Invalidate(string uid) => _links.TryRemove(uid, out _);

    private async Task<bool> WaitAsync(TimeSpan? retryAfter, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        var delay = retryAfter ?? TimeSpan.FromSeconds(2);
        delay = delay < MinimumRetry ? MinimumRetry : delay > MaximumRetry ? MaximumRetry : delay;
        var remaining = deadline - _time.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            return false;
        }

        await Task.Delay(delay < remaining ? delay : remaining, _time, cancellationToken).ConfigureAwait(false);
        return _time.GetUtcNow() < deadline;
    }

    private async Task<Uri> GetLinkAsync(YtdlConnection connection, string uid, string? owner, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (_links.TryGetValue(uid, out var cached)
            && string.Equals(cached.Connection, connection.Fingerprint, StringComparison.Ordinal)
            && cached.Expires - ExpiryMargin > now)
        {
            return cached.Link;
        }

        var body = new Dictionary<string, object> { ["uid"] = uid, ["transcode"] = true };
        while (true)
        {
            try
            {
                var answer = await _client.PostJsonAsync(connection, "createPlaybackLink", body, owner, RequestTimeout, cancellationToken).ConfigureAwait(false);
                var link = connection.BuildPlaybackLink(JsonRead.String(answer, "stream_path"), uid)
                    ?? throw new YtdlApiException(HttpStatusCode.BadGateway, "ytdl-material answered with a playback link of an unexpected shape.");
                var expires = JsonRead.Number(answer, "expires_at") is { } milliseconds and > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds)
                    : now + TimeSpan.FromHours(1);
                _links[uid] = new CachedLink(link, expires, connection.Fingerprint);
                return link;
            }
            catch (YtdlApiException ex) when (ex.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                // ytdl-material holds a bounded number of links and answers 503 when full, until
                // old ones expire.
                _logger.LogDebug("ytdl-material has no playback link to spare for {Uid}; waiting", LogSanitizer.ForLog(uid));
                if (!await WaitAsync(null, deadline, cancellationToken).ConfigureAwait(false))
                {
                    throw;
                }
            }
        }
    }

    private sealed record CachedLink(Uri Link, DateTimeOffset Expires, string Connection);
}
