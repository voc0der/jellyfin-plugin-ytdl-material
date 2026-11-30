using System.Threading.RateLimiting;

namespace Jellyfin.Plugin.YtdlMaterial.Security;

/// <summary>
/// Bounds how often the settings page's actions reach ytdl-material, however well-credentialed
/// the caller is.
/// </summary>
/// <remarks>
/// The same bound as Arr Calendar's: a connection test makes several requests to ytdl-material,
/// so one looping caller could otherwise turn the plugin into an amplifier pointed at it. The
/// window is process-local and resets when Jellyfin restarts: an abuse bound, not a quota.
/// </remarks>
public sealed class AdminRateLimiter : IDisposable
{
    /// <summary>Administrator requests per minute, process-wide: someone pressing Test or Synchronize now.</summary>
    public const int DefaultPermitLimit = 30;

    private readonly FixedWindowRateLimiter _limiter;

    /// <summary>
    /// Initializes a new instance of the <see cref="AdminRateLimiter"/> class with the default limit.
    /// </summary>
    public AdminRateLimiter()
        : this(DefaultPermitLimit, TimeSpan.FromMinutes(1))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AdminRateLimiter"/> class.
    /// </summary>
    /// <param name="limit">Requests per window.</param>
    /// <param name="window">The window.</param>
    public AdminRateLimiter(int limit, TimeSpan window)
    {
        _limiter = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
        {
            PermitLimit = limit,
            Window = window,
            QueueLimit = 0,
            AutoReplenishment = true
        });
    }

    /// <summary>Takes a permit for one administrator request.</summary>
    /// <param name="retryAfter">How long to wait, when refused.</param>
    /// <returns><c>true</c> if the request may proceed.</returns>
    public bool TryAcquire(out TimeSpan retryAfter)
    {
        using var lease = _limiter.AttemptAcquire();
        if (lease.IsAcquired)
        {
            retryAfter = TimeSpan.Zero;
            return true;
        }

        retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan metadata) ? metadata : TimeSpan.FromSeconds(1);
        return false;
    }

    /// <inheritdoc />
    public void Dispose() => _limiter.Dispose();
}
