using Jellyfin.Plugin.YtdlMaterial.Configuration;

namespace Jellyfin.Plugin.YtdlMaterial.Ytdl;

/// <summary>
/// Supplies ytdl-material's admin API key, preferring the deployment environment.
/// </summary>
/// <remarks>
/// The key is a full administrator credential for ytdl-material: with it, a caller can act as
/// any account. One stored in plugin configuration is written in plaintext to Jellyfin's
/// configuration XML and is readable back through <c>GET /Plugins/{id}/Configuration</c>. An
/// operator who sets the environment variables instead keeps the key out of both. The key may
/// be given directly or as a path to a file holding it; the file form wins, and only its path
/// ever reaches a log.
/// <para>
/// The names are deliberately not prefixed <c>JELLYFIN_</c>: Jellyfin logs every environment
/// variable starting with JELLYFIN_, DOTNET_ or ASPNETCORE_, with its value, at startup.
/// </para>
/// <para>
/// Values are read on each call, so rotating a file takes effect without any plugin action.
/// </para>
/// </remarks>
public sealed class YtdlSecretSource
{
    /// <summary>Environment variable holding the admin API key.</summary>
    public const string ApiKeyVariable = "YTDL_MATERIAL_ADMIN_API_KEY";

    /// <summary>Environment variable holding a path to a file containing the admin API key.</summary>
    public const string ApiKeyFileVariable = "YTDL_MATERIAL_ADMIN_API_KEY_FILE";

    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string, string> _readAllText;

    /// <summary>
    /// Initializes a new instance of the <see cref="YtdlSecretSource"/> class.
    /// </summary>
    public YtdlSecretSource()
        : this(Environment.GetEnvironmentVariable, File.ReadAllText)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="YtdlSecretSource"/> class with explicit
    /// environment and file accessors, for testing.
    /// </summary>
    /// <param name="getEnvironmentVariable">Reads an environment variable.</param>
    /// <param name="readAllText">Reads the full contents of a file.</param>
    public YtdlSecretSource(Func<string, string?> getEnvironmentVariable, Func<string, string> readAllText)
    {
        _getEnvironmentVariable = getEnvironmentVariable ?? throw new ArgumentNullException(nameof(getEnvironmentVariable));
        _readAllText = readAllText ?? throw new ArgumentNullException(nameof(readAllText));
    }

    /// <summary>
    /// Gets a process-wide instance for callers that cannot take one by injection.
    /// </summary>
    /// <remarks>
    /// Only <see cref="PluginConfiguration"/> needs this, because Jellyfin constructs
    /// configuration objects itself. The source is stateless, so two instances behave the same.
    /// </remarks>
    public static YtdlSecretSource Default { get; } = new();

    /// <summary>
    /// Gets the API key the environment supplies, or <c>null</c>.
    /// </summary>
    /// <returns>The key, or <c>null</c> when the environment supplies none.</returns>
    public string? GetEnvironmentApiKey()
    {
        var path = _getEnvironmentVariable(ApiKeyFileVariable);
        if (!string.IsNullOrWhiteSpace(path))
        {
            try
            {
                var fromFile = _readAllText(path).Trim();
                return fromFile.Length == 0 ? null : fromFile;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                return null;
            }
        }

        var fromEnvironment = _getEnvironmentVariable(ApiKeyVariable)?.Trim();
        return string.IsNullOrEmpty(fromEnvironment) ? null : fromEnvironment;
    }

    /// <summary>
    /// Resolves the API key to present to ytdl-material, preferring the environment.
    /// </summary>
    /// <param name="configuration">The configuration to fall back to.</param>
    /// <returns>The key, or <c>null</c> when neither source supplies one.</returns>
    public string? ResolveApiKey(PluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var fromEnvironment = GetEnvironmentApiKey();
        if (fromEnvironment is not null)
        {
            return fromEnvironment;
        }

        var stored = (configuration.AdminApiKey ?? string.Empty).Trim();
        return stored.Length == 0 ? null : stored;
    }
}
