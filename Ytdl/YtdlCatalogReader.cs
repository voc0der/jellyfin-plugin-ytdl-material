using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YtdlMaterial.Ytdl;

/// <summary>
/// Everything ytdl-material holds that the library mirrors, read at one moment.
/// </summary>
/// <param name="MultiUser">Whether ytdl-material runs in multi-user mode.</param>
/// <param name="Users">Its accounts; empty in single-user mode.</param>
/// <param name="Files">Every account's files.</param>
/// <param name="Playlists">Every account's playlists.</param>
/// <param name="Subscriptions">Every account's subscriptions.</param>
public sealed record YtdlCatalog(
    bool MultiUser,
    IReadOnlyList<YtdlUser> Users,
    IReadOnlyList<YtdlFile> Files,
    IReadOnlyList<YtdlPlaylist> Playlists,
    IReadOnlyList<YtdlSubscription> Subscriptions);

/// <summary>
/// What ytdl-material says about itself.
/// </summary>
/// <param name="Version">Its version, if it said.</param>
/// <param name="MultiUser">Whether it runs in multi-user mode.</param>
public sealed record YtdlServerInfo(string? Version, bool MultiUser);

/// <summary>
/// Reads ytdl-material's catalog.
/// </summary>
/// <remarks>
/// A read either returns everything or throws. Nothing here ever turns a failure into an empty
/// list: an empty catalog would tell the synchronizer to remove the whole library, so every
/// account's files, playlists and subscriptions must have been read in full, with the file count
/// ytdl-material reported, before anything is returned.
/// </remarks>
public sealed class YtdlCatalogReader
{
    /// <summary>
    /// Files per page. ytdl-material answers at most this many per request.
    /// </summary>
    internal const int PageSize = 250;

    /// <summary>
    /// How many times one account's files are read again when they change during the read.
    /// </summary>
    internal const int MaxFileReadAttempts = 3;

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    private readonly IYtdlClient _client;
    private readonly ILogger<YtdlCatalogReader> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="YtdlCatalogReader"/> class.
    /// </summary>
    /// <param name="client">The ytdl-material client.</param>
    /// <param name="logger">Logger.</param>
    public YtdlCatalogReader(IYtdlClient client, ILogger<YtdlCatalogReader> logger)
    {
        _client = client;
        _logger = logger;
    }

    /// <summary>
    /// Reads the server's version and mode, and checks that the key is the server admin key.
    /// </summary>
    /// <param name="connection">The server.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>What the server said.</returns>
    public async Task<YtdlServerInfo> GetServerInfoAsync(YtdlConnection connection, CancellationToken cancellationToken)
    {
        var config = await _client.GetJsonAsync(connection, "config", null, RequestTimeout, cancellationToken).ConfigureAwait(false);
        if (!JsonRead.Bool(config, "success") || JsonRead.Object(config, "config_file") is not { } file)
        {
            throw new YtdlApiException(HttpStatusCode.BadGateway, "ytdl-material did not return its configuration. Check that the key is the server admin API key.");
        }

        var root = JsonRead.Object(file, "YtdlMaterial") ?? JsonRead.Object(file, "YoutubeDLMaterial");
        var advanced = root is { } section ? JsonRead.Object(section, "Advanced") : null;
        var multiUser = advanced is { } settings && JsonRead.Bool(settings, "multi_user_mode");

        if (multiUser)
        {
            // Only an administrator can list accounts, so this is what proves the key is the
            // server admin key rather than a profile token, which would read one library only.
            await _client.PostJsonAsync(connection, "getUsers", null, null, RequestTimeout, cancellationToken).ConfigureAwait(false);
        }

        string? version = null;
        try
        {
            var info = await _client.GetJsonAsync(connection, "versionInfo", null, RequestTimeout, cancellationToken).ConfigureAwait(false);
            if (JsonRead.Object(info, "version_info") is { } versionInfo)
            {
                version = JsonRead.String(versionInfo, "version") ?? JsonRead.String(versionInfo, "tag");
            }
        }
        catch (YtdlApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Older servers: the version is informational only.
        }

        return new YtdlServerInfo(version, multiUser);
    }

    /// <summary>
    /// Asks ytdl-material for its library hash, which changes whenever anything the library
    /// mirrors does.
    /// </summary>
    /// <param name="connection">The server.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The hash, or <c>null</c> when the server is too old to have one.</returns>
    public async Task<string?> GetLibraryHashAsync(YtdlConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            var answer = await _client.GetJsonAsync(connection, "getLibraryHash", null, RequestTimeout, cancellationToken).ConfigureAwait(false);
            var hash = JsonRead.Text(answer, "hash");
            return string.IsNullOrWhiteSpace(hash) ? null : hash;
        }
        catch (YtdlApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the whole catalog.
    /// </summary>
    /// <param name="connection">The server.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The catalog.</returns>
    public async Task<YtdlCatalog> ReadAsync(YtdlConnection connection, CancellationToken cancellationToken)
    {
        var server = await GetServerInfoAsync(connection, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<YtdlUser> users = [];
        IReadOnlyList<string?> owners = [null];
        if (server.MultiUser)
        {
            var answer = await _client.PostJsonAsync(connection, "getUsers", null, null, RequestTimeout, cancellationToken).ConfigureAwait(false);
            users = RequireArray(answer, "users", "the account list")
                .Select(YtdlUser.Parse)
                .OfType<YtdlUser>()
                .DistinctBy(user => user.Uid, StringComparer.Ordinal)
                .ToArray();
            owners = users.Select(user => (string?)user.Uid).ToArray();
        }

        var files = new List<YtdlFile>();
        var playlists = new List<YtdlPlaylist>();
        var subscriptions = new List<YtdlSubscription>();
        foreach (var owner in owners)
        {
            files.AddRange(await ReadFilesAsync(connection, owner, cancellationToken).ConfigureAwait(false));

            var playlistAnswer = await _client.PostJsonAsync(connection, "getPlaylists", new Dictionary<string, object> { ["include_categories"] = false }, owner, RequestTimeout, cancellationToken).ConfigureAwait(false);
            playlists.AddRange(RequireArray(playlistAnswer, "playlists", "the playlists").Select(item => YtdlPlaylist.Parse(item, owner)).OfType<YtdlPlaylist>());

            var subscriptionAnswer = await _client.PostJsonAsync(connection, "getSubscriptions", null, owner, RequestTimeout, cancellationToken).ConfigureAwait(false);
            subscriptions.AddRange(RequireArray(subscriptionAnswer, "subscriptions", "the subscriptions").Select(item => YtdlSubscription.Parse(item, owner)).OfType<YtdlSubscription>());
        }

        // A file belongs to one account. In single-user mode a record can still carry an owner
        // from an earlier multi-user setup, which means nothing there.
        var unique = files
            .Select(file => server.MultiUser ? file : file with { Owner = null })
            .DistinctBy(file => file.Uid, StringComparer.Ordinal)
            .ToArray();

        return new YtdlCatalog(server.MultiUser, users, unique, playlists, subscriptions);
    }

    private static IEnumerable<JsonElement> RequireArray(JsonElement answer, string property, string what)
    {
        if (!JsonRead.TryGet(answer, property, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            throw new YtdlApiException(HttpStatusCode.BadGateway, "ytdl-material answered without " + what + ".");
        }

        return value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object).ToArray();
    }

    private async Task<IReadOnlyList<YtdlFile>> ReadFilesAsync(YtdlConnection connection, string? owner, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var result = await TryReadFilesOnceAsync(connection, owner, cancellationToken).ConfigureAwait(false);
            if (result is not null)
            {
                return result;
            }

            if (attempt >= MaxFileReadAttempts)
            {
                throw new YtdlApiException(HttpStatusCode.Conflict, "ytdl-material's library kept changing while it was read. The next synchronization will try again.");
            }

            _logger.LogInformation("ytdl-material's files changed while they were read; reading them again");
        }
    }

    /// <summary>
    /// Reads one account's files page by page, ordered by uid so pages never overlap.
    /// </summary>
    /// <returns>The files, or <c>null</c> when the count moved during the read.</returns>
    private async Task<IReadOnlyList<YtdlFile>?> TryReadFilesOnceAsync(YtdlConnection connection, string? owner, CancellationToken cancellationToken)
    {
        var files = new Dictionary<string, YtdlFile>(StringComparer.Ordinal);
        long? expected = null;
        long records = 0;
        for (var start = 0; ; start += PageSize)
        {
            var body = new Dictionary<string, object>
            {
                ["sort"] = new Dictionary<string, object> { ["by"] = "uid", ["order"] = 1 },
                ["range"] = new[] { start, start + PageSize },
                ["include_chapters"] = true
            };

            var answer = await _client.PostJsonAsync(connection, "getAllFiles", body, owner, RequestTimeout, cancellationToken).ConfigureAwait(false);
            var page = RequireArray(answer, "files", "the file list").ToArray();
            var count = JsonRead.Long(answer, "file_count")
                ?? throw new YtdlApiException(HttpStatusCode.BadGateway, "ytdl-material answered without a file count.");

            if (expected is { } previous && previous != count)
            {
                return null;
            }

            expected = count;
            records += page.Length;
            foreach (var element in page)
            {
                if (YtdlFile.Parse(element) is { } file && !files.TryAdd(file.Uid, file))
                {
                    // The same file on two pages means the order moved under the read.
                    return null;
                }
            }

            if (page.Length < PageSize || start + PageSize >= count)
            {
                break;
            }
        }

        // Records are counted as they came, so one ytdl-material cannot parse (it has no uid)
        // still counts towards the total rather than making every read look incomplete.
        if (records != expected)
        {
            _logger.LogDebug(
                "Read {Read} files for {Owner} where ytdl-material counted {Expected}",
                records,
                owner ?? "(single user)",
                expected.Value.ToString(CultureInfo.InvariantCulture));
            return null;
        }

        return files.Values.ToArray();
    }
}
