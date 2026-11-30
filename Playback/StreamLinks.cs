using System.Globalization;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;

namespace Jellyfin.Plugin.YtdlMaterial.Playback;

/// <summary>
/// Builds the links the library's items play from.
/// </summary>
/// <remarks>
/// Links point at this plugin's stream endpoint on Jellyfin's loopback HTTP address. Jellyfin
/// itself is the only thing that ever requests them: it proxies the stream to clients through its
/// own <c>/Videos/{id}/stream</c>, and probes and transcodes from them. jellyfin-web never plays a
/// loopback address directly from another machine, so clients never need to reach ytdl-material,
/// and never see where it is or the key that opens it.
/// </remarks>
public sealed class StreamLinks
{
    /// <summary>
    /// The route of the stream endpoint, relative to Jellyfin's base URL.
    /// </summary>
    public const string Route = "Plugins/YtdlMaterial/Stream";

    private readonly Func<string> _getBaseUrl;
    private readonly StreamSigner _signer;

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamLinks"/> class.
    /// </summary>
    /// <remarks>
    /// The base is put together here rather than asked of Jellyfin's
    /// <c>GetApiUrlForLocalAccess</c>, which is not loopback-only: it answers with a published
    /// server URL when one is configured, and otherwise with a LAN interface's address. Jellyfin
    /// would then fetch its own streams through the reverse proxy, or from an address that is
    /// not loopback, and the stream endpoint refuses both.
    /// </remarks>
    /// <param name="appHost">Jellyfin's application host, for its HTTP port.</param>
    /// <param name="configuration">Jellyfin's configuration, for its base URL and address families.</param>
    /// <param name="signer">The link signer.</param>
    public StreamLinks(IServerApplicationHost appHost, IServerConfigurationManager configuration, StreamSigner signer)
        : this(
            () =>
            {
                var network = configuration.GetNetworkConfiguration();
                return LoopbackBase(appHost.HttpPort, network.BaseUrl, useIPv6: !network.EnableIPv4 && network.EnableIPv6);
            },
            signer)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamLinks"/> class with a fixed base, for tests.
    /// </summary>
    /// <param name="getBaseUrl">Supplies Jellyfin's loopback base URL.</param>
    /// <param name="signer">The link signer.</param>
    internal StreamLinks(Func<string> getBaseUrl, StreamSigner signer)
    {
        _getBaseUrl = getBaseUrl;
        _signer = signer;
    }

    /// <summary>
    /// Builds Jellyfin's own base URL on the loopback address.
    /// </summary>
    /// <param name="port">Jellyfin's HTTP port.</param>
    /// <param name="baseUrl">Jellyfin's base URL, such as <c>/jellyfin</c>, or empty.</param>
    /// <param name="useIPv6">Whether Jellyfin listens on IPv6 only.</param>
    /// <returns>The base, without a trailing slash.</returns>
    internal static string LoopbackBase(int port, string? baseUrl, bool useIPv6)
    {
        var path = (baseUrl ?? string.Empty).Trim().Trim('/');
        var host = useIPv6 ? "[::1]" : "127.0.0.1";
        return "http://" + host + ":" + port.ToString(CultureInfo.InvariantCulture) + (path.Length == 0 ? string.Empty : "/" + path);
    }

    /// <summary>
    /// Gets the base every link starts with, without a trailing slash.
    /// </summary>
    public string Base => _getBaseUrl().TrimEnd('/');

    /// <summary>
    /// Builds a file's stream link.
    /// </summary>
    /// <param name="uid">The file's id.</param>
    /// <param name="variant">What the link serves.</param>
    /// <returns>The absolute link.</returns>
    public string For(string uid, StreamVariant variant)
    {
        var baseUrl = Base;
        var kind = variant == StreamVariant.Compatible ? "compatible" : "original";
        return baseUrl + "/" + Route + "/" + Uri.EscapeDataString(uid) + "?variant=" + kind + "&sig=" + _signer.Sign(variant, uid);
    }

    /// <summary>
    /// Reads a variant named in a link.
    /// </summary>
    /// <param name="value">The <c>variant</c> query value.</param>
    /// <param name="variant">The variant.</param>
    /// <returns><c>true</c> when the value names one.</returns>
    public static bool TryParseVariant(string? value, out StreamVariant variant)
    {
        switch (value)
        {
            case null or "" or "original":
                variant = StreamVariant.Original;
                return true;
            case "compatible":
                variant = StreamVariant.Compatible;
                return true;
            default:
                variant = StreamVariant.Original;
                return false;
        }
    }
}
