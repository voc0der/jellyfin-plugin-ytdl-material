using System.Net;

namespace Jellyfin.Plugin.YtdlMaterial.Ytdl;

/// <summary>
/// The configured address or key cannot be used, or ytdl-material answered in a way that only a
/// wrong address explains, such as a redirect.
/// </summary>
public sealed class YtdlConfigurationException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="YtdlConfigurationException"/> class.
    /// </summary>
    /// <param name="message">A message safe to show an administrator.</param>
    public YtdlConfigurationException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// ytdl-material could not be reached in time.
/// </summary>
public sealed class YtdlConnectionException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="YtdlConnectionException"/> class.
    /// </summary>
    /// <param name="message">A message safe to show an administrator.</param>
    /// <param name="innerException">The transport failure, for the log only.</param>
    public YtdlConnectionException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// ytdl-material answered, but not with something the plugin can use.
/// </summary>
public sealed class YtdlApiException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="YtdlApiException"/> class.
    /// </summary>
    /// <param name="statusCode">The status ytdl-material answered with, or 502 for an unusable body.</param>
    /// <param name="message">A message safe to show an administrator. Never carries an upstream body.</param>
    public YtdlApiException(HttpStatusCode statusCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
    }

    /// <summary>
    /// Gets the status ytdl-material answered with.
    /// </summary>
    public HttpStatusCode StatusCode { get; }
}
