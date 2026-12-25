using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.YtdlMaterial.Ytdl;

/// <summary>
/// A validated address and admin API key for ytdl-material.
/// </summary>
/// <remarks>
/// Every URL the plugin requests is composed here, under the server's <c>/api/</c> root, and
/// checked to still be under it. The key travels only to that root: the HTTP client refuses
/// redirects, so a bearer credential is never carried to another host.
/// </remarks>
public sealed class YtdlConnection
{
    private const int MaxApiKeyLength = 512;

    private YtdlConnection(Uri baseUri, string apiKey)
    {
        BaseUri = baseUri;
        ApiRoot = new Uri(baseUri, "api/");
        ApiKey = apiKey;
        Fingerprint = baseUri.AbsoluteUri + "|" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)))[..16];
    }

    /// <summary>
    /// Gets the server's address, always ending in <c>/</c>.
    /// </summary>
    public Uri BaseUri { get; }

    /// <summary>
    /// Gets the server's API root, always ending in <c>/api/</c>.
    /// </summary>
    public Uri ApiRoot { get; }

    /// <summary>
    /// Gets a value that changes whenever the address or the key does, for cache keys. Holds a
    /// short hash of the key, never the key.
    /// </summary>
    public string Fingerprint { get; }

    /// <summary>
    /// Gets the admin API key.
    /// </summary>
    internal string ApiKey { get; }

    /// <summary>
    /// Validates an address and key.
    /// </summary>
    /// <param name="url">The address as an administrator typed it.</param>
    /// <param name="apiKey">The admin API key.</param>
    /// <returns>The connection.</returns>
    /// <exception cref="YtdlConfigurationException">The address or key cannot be used.</exception>
    public static YtdlConnection Create(string? url, string? apiKey)
    {
        var baseUri = ParseBaseUri(url);
        var key = apiKey?.Trim() ?? string.Empty;
        if (key.Length == 0)
        {
            throw new YtdlConfigurationException("ytdl-material's admin API key is not set.");
        }

        // The key reaches an HTTP header verbatim, so anything outside visible ASCII could split
        // or corrupt it. Generated keys are ytdl_admin_ followed by base64url.
        if (key.Length > MaxApiKeyLength || !key.All(character => character is >= '!' and <= '~'))
        {
            throw new YtdlConfigurationException("ytdl-material's admin API key must be one line of letters, numbers and punctuation, as shown when it was generated.");
        }

        return new YtdlConnection(baseUri, key);
    }

    /// <summary>
    /// Resolves an address to the server's base, ending in <c>/</c>.
    /// </summary>
    /// <param name="url">The address, with or without a URL base or a trailing <c>/api</c>.</param>
    /// <returns>The base address.</returns>
    /// <exception cref="YtdlConfigurationException">The address cannot be used.</exception>
    public static Uri ParseBaseUri(string? url)
    {
        var trimmed = url?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new YtdlConfigurationException("ytdl-material's address is not set.");
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(uri.Host))
        {
            throw new YtdlConfigurationException("Enter ytdl-material's address starting with http:// or https://, for example http://ytdl-material:17442.");
        }

        // Credentials in the address would go out with every request and into any log line
        // that names it. A query or fragment means something was pasted that is not a base URL,
        // such as a player link.
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new YtdlConfigurationException("ytdl-material's address must not contain a user name or password.");
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new YtdlConfigurationException("ytdl-material's address must not contain ? or #.");
        }

        var path = uri.AbsolutePath.Trim('/');
        if (path.Equals("api", StringComparison.OrdinalIgnoreCase))
        {
            path = string.Empty;
        }
        else if (path.EndsWith("/api", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^4];
        }

        return new UriBuilder(uri)
        {
            Path = path.Length == 0 ? "/" : "/" + path + "/",
            Query = string.Empty,
            Fragment = string.Empty
        }.Uri;
    }

    /// <summary>
    /// Builds an absolute API URL.
    /// </summary>
    /// <param name="relativePath">A path under <c>/api/</c>, such as <c>getAllFiles</c>.</param>
    /// <param name="query">Query values, escaped here.</param>
    /// <returns>The URL.</returns>
    /// <exception cref="YtdlConfigurationException">The path would leave the API root.</exception>
    public Uri Build(string relativePath, IEnumerable<KeyValuePair<string, string>>? query = null)
    {
        ArgumentNullException.ThrowIfNull(relativePath);

        var resolved = new Uri(ApiRoot, relativePath.TrimStart('/'));

        // Uri resolution honours dot segments, so this is what makes leaving the API root
        // impossible rather than merely unlikely, whatever a caller passed.
        if (!ApiRoot.IsBaseOf(resolved) || resolved.AbsolutePath.Contains("/../", StringComparison.Ordinal))
        {
            throw new YtdlConfigurationException("Refusing to build a URL outside ytdl-material's API.");
        }

        var parts = (query ?? []).Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)).ToArray();
        return parts.Length == 0 ? resolved : new UriBuilder(resolved) { Query = string.Join('&', parts) }.Uri;
    }

    /// <summary>
    /// Builds the absolute URL of a playback link ytdl-material returned.
    /// </summary>
    /// <remarks>
    /// The link names exactly one file and carries its own short-lived credential, so it is held
    /// to the shape ytdl-material documents: <c>/api/stream</c> with a <c>uid</c> and a
    /// <c>playback_token</c> and nothing else. Anything else is refused rather than requested.
    /// </remarks>
    /// <param name="streamPath">The link's <c>stream_path</c>.</param>
    /// <param name="expectedUid">The file the link was asked for.</param>
    /// <returns>The URL, or <c>null</c> when the link is not of that shape.</returns>
    public Uri? BuildPlaybackLink(string? streamPath, string expectedUid)
    {
        if (string.IsNullOrEmpty(streamPath) || !streamPath.StartsWith("/api/stream?", StringComparison.Ordinal))
        {
            return null;
        }

        var query = streamPath["/api/stream?".Length..];
        string? uid = null;
        string? token = null;
        foreach (var part in query.Split('&'))
        {
            var separator = part.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0)
            {
                return null;
            }

            var name = part[..separator];
            var value = Uri.UnescapeDataString(part[(separator + 1)..]);
            if (name == "uid" && uid is null)
            {
                uid = value;
            }
            else if (name == "playback_token" && token is null)
            {
                token = value;
            }
            else
            {
                return null;
            }
        }

        if (uid is null || token is null || !string.Equals(uid, expectedUid, StringComparison.Ordinal) || !IsPlainToken(token))
        {
            return null;
        }

        return Build("stream", [new("uid", uid), new("playback_token", token)]);
    }

    /// <inheritdoc />
    public override string ToString() => "ytdl-material at " + BaseUri.GetLeftPart(UriPartial.Authority);

    // Base64url, at a length ytdl-material could have issued.
    private static bool IsPlainToken(string token)
        => token.Length is >= 16 and <= 128
            && token.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');
}
