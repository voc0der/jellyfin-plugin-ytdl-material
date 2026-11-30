using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YtdlMaterial.Playback;

/// <summary>
/// What a stream link serves.
/// </summary>
public enum StreamVariant
{
    /// <summary>The file as ytdl-material holds it.</summary>
    Original,

    /// <summary>ytdl-material's H.264 and AAC copy of it.</summary>
    Compatible
}

/// <summary>
/// Signs and checks the links the library's items play from.
/// </summary>
/// <remarks>
/// An item's path is a link to this plugin's stream endpoint on Jellyfin's own loopback address.
/// The endpoint only answers loopback callers, and only for links it signed, so neither a path
/// read out of an item nor a guessed file id streams anything on its own. The key is generated on
/// first use and kept in the plugin's data folder, outside the configuration Jellyfin serves.
/// </remarks>
public sealed class StreamSigner
{
    private const int KeyBytes = 32;
    private const int SignatureBytes = 16;

    private readonly PluginPaths _paths;
    private readonly ILogger<StreamSigner> _logger;
    private readonly Lock _lock = new();
    private byte[]? _key;

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamSigner"/> class.
    /// </summary>
    /// <param name="paths">The plugin's paths.</param>
    /// <param name="logger">Logger.</param>
    public StreamSigner(PluginPaths paths, ILogger<StreamSigner> logger)
    {
        _paths = paths;
        _logger = logger;
    }

    /// <summary>
    /// Signs a link.
    /// </summary>
    /// <param name="variant">What the link serves.</param>
    /// <param name="uid">The file's id.</param>
    /// <returns>The signature, URL-safe.</returns>
    public string Sign(StreamVariant variant, string uid)
    {
        ArgumentException.ThrowIfNullOrEmpty(uid);
        var mac = HMACSHA256.HashData(GetKey(), Encoding.UTF8.GetBytes(variant.ToString() + "\n" + uid));
        return Base64UrlEncode(mac.AsSpan(0, SignatureBytes));
    }

    /// <summary>
    /// Checks a link's signature in constant time.
    /// </summary>
    /// <param name="variant">What the link serves.</param>
    /// <param name="uid">The file's id.</param>
    /// <param name="signature">The signature the link carried.</param>
    /// <returns><c>true</c> when the signature is this plugin's for that file and variant.</returns>
    public bool Verify(StreamVariant variant, string uid, string? signature)
    {
        if (string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(signature) || signature.Length > 64)
        {
            return false;
        }

        var expected = Encoding.ASCII.GetBytes(Sign(variant, uid));
        var actual = Encoding.ASCII.GetBytes(signature);
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    private static string Base64UrlEncode(ReadOnlySpan<byte> bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private byte[] GetKey()
    {
        lock (_lock)
        {
            if (_key is not null)
            {
                return _key;
            }

            try
            {
                if (File.Exists(_paths.StreamKeyFile))
                {
                    var stored = Convert.FromBase64String(File.ReadAllText(_paths.StreamKeyFile).Trim());
                    if (stored.Length == KeyBytes)
                    {
                        return _key = stored;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            {
                _logger.LogWarning(ex, "Could not read the stream signing key; generating a new one. The next synchronization updates every item");
            }

            var key = RandomNumberGenerator.GetBytes(KeyBytes);
            Directory.CreateDirectory(_paths.Root);
            var temporary = _paths.StreamKeyFile + ".tmp";
            File.WriteAllText(temporary, Convert.ToBase64String(key));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            File.Move(temporary, _paths.StreamKeyFile, overwrite: true);
            return _key = key;
        }
    }
}
