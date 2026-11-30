using System.Globalization;
using System.Text.Json;

namespace Jellyfin.Plugin.YtdlMaterial.Ytdl;

/// <summary>
/// A ytdl-material account.
/// </summary>
/// <param name="Uid">The account's id, which owns its files.</param>
/// <param name="Name">The account's user name, which it signs in with.</param>
/// <param name="LibraryShared">Whether every other account may browse and watch this account's library.</param>
public sealed record YtdlUser(string Uid, string Name, bool LibraryShared)
{
    /// <summary>
    /// Reads an account from <c>/api/getUsers</c>.
    /// </summary>
    /// <param name="element">One entry of the <c>users</c> array.</param>
    /// <returns>The account, or <c>null</c> when it has no id.</returns>
    public static YtdlUser? Parse(JsonElement element)
    {
        var uid = JsonRead.Text(element, "uid");
        if (string.IsNullOrWhiteSpace(uid))
        {
            return null;
        }

        var name = JsonRead.String(element, "name");
        return new YtdlUser(uid, string.IsNullOrWhiteSpace(name) ? uid : name, JsonRead.Bool(element, "library_shared"));
    }
}

/// <summary>
/// A chapter of a downloaded file.
/// </summary>
/// <param name="StartSeconds">Where it starts.</param>
/// <param name="Title">Its title.</param>
public sealed record YtdlChapter(double StartSeconds, string Title);

/// <summary>
/// A downloaded file, as ytdl-material's file list describes it.
/// </summary>
/// <remarks>
/// Only what the library shows is kept. The server-side path is reduced to its extension, which
/// names the container; the path itself never leaves this record's parser.
/// </remarks>
public sealed record YtdlFile
{
    /// <summary>Gets the file's id, stable for its life in ytdl-material.</summary>
    public required string Uid { get; init; }

    /// <summary>Gets the account that owns the file, or <c>null</c> in single-user mode.</summary>
    public string? Owner { get; init; }

    /// <summary>Gets the title.</summary>
    public required string Title { get; init; }

    /// <summary>Gets the description.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the uploader, usually the channel's name.</summary>
    public string? Uploader { get; init; }

    /// <summary>Gets the page the file was downloaded from.</summary>
    public string? SourceUrl { get; init; }

    /// <summary>Gets the source site's own id for the video, such as a YouTube video id.</summary>
    public string? SourceId { get; init; }

    /// <summary>Gets the yt-dlp extractor that downloaded it, such as <c>youtube</c>.</summary>
    public string? SourceExtractor { get; init; }

    /// <summary>Gets a value indicating whether the file is audio only.</summary>
    public bool IsAudio { get; init; }

    /// <summary>Gets the duration.</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>Gets the day the source published it.</summary>
    public DateTime? UploadDate { get; init; }

    /// <summary>Gets when ytdl-material downloaded it.</summary>
    public DateTime? Registered { get; init; }

    /// <summary>Gets the subscription it was downloaded for, if any.</summary>
    public string? SubscriptionId { get; init; }

    /// <summary>Gets the video height in pixels.</summary>
    public int? Height { get; init; }

    /// <summary>Gets the container, from the file's extension.</summary>
    public string? Container { get; init; }

    /// <summary>Gets the ytdl-material category's name, if the file has one.</summary>
    public string? Category { get; init; }

    /// <summary>Gets the source's tags, when ytdl-material provides them.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>Gets the source's categories, when ytdl-material provides them.</summary>
    public IReadOnlyList<string> Categories { get; init; } = [];

    /// <summary>Gets the chapters.</summary>
    public IReadOnlyList<YtdlChapter> Chapters { get; init; } = [];

    /// <summary>Gets a value that changes when the thumbnail does.</summary>
    public string? ThumbnailVersion { get; init; }

    /// <summary>Gets a value indicating whether the file is a YouTube Short, as far as can be told.</summary>
    public bool IsShort { get; init; }

    /// <summary>
    /// Reads a file from <c>/api/getAllFiles</c>.
    /// </summary>
    /// <param name="element">One entry of the <c>files</c> array.</param>
    /// <returns>The file, or <c>null</c> when it has no id.</returns>
    public static YtdlFile? Parse(JsonElement element)
    {
        var uid = JsonRead.Text(element, "uid");
        if (string.IsNullOrWhiteSpace(uid))
        {
            return null;
        }

        var title = JsonRead.String(element, "title");
        var url = JsonRead.String(element, "url");
        var duration = ParseDuration(element);
        var chapters = JsonRead.Items(JsonRead.TryGet(element, "chapters", out var list) ? list : null)
            .Select(chapter => (Start: JsonRead.Number(chapter, "start_time"), Title: JsonRead.String(chapter, "title")))
            .Where(chapter => chapter.Start is >= 0 && !string.IsNullOrWhiteSpace(chapter.Title))
            .Select(chapter => new YtdlChapter(chapter.Start!.Value, chapter.Title!.Trim()))
            .OrderBy(chapter => chapter.StartSeconds)
            .ToArray();

        return new YtdlFile
        {
            Uid = uid,
            Owner = NullIfBlank(JsonRead.Text(element, "user_uid")),
            Title = string.IsNullOrWhiteSpace(title) ? uid : title.Trim(),
            Description = NullIfBlank(JsonRead.String(element, "description")),
            Uploader = NullIfBlank(JsonRead.String(element, "uploader")),
            SourceUrl = IsWebAddress(url) ? url : null,
            SourceId = NullIfBlank(JsonRead.Text(element, "source_id")),
            SourceExtractor = NullIfBlank(JsonRead.String(element, "source_extractor"))?.ToLowerInvariant(),
            IsAudio = JsonRead.Bool(element, "isAudio"),
            Duration = duration,
            UploadDate = ParseUploadDate(JsonRead.String(element, "upload_date")),
            Registered = ParseTimestamp(JsonRead.Number(element, "registered")),
            SubscriptionId = NullIfBlank(JsonRead.Text(element, "sub_id")),
            Height = JsonRead.PositiveInt(element, "height"),
            Container = ParseContainer(JsonRead.String(element, "path")),
            Category = NullIfBlank(JsonRead.Object(element, "category") is { } category ? JsonRead.String(category, "name") : null),
            Tags = Distinct(JsonRead.Strings(element, "tags")),
            Categories = Distinct(JsonRead.Strings(element, "categories")),
            Chapters = chapters,
            ThumbnailVersion = JsonRead.Text(element, "thumbnail_updated_at") ?? JsonRead.String(element, "thumbnailURL"),
            IsShort = JsonRead.NullableBool(element, "is_short")
                ?? (JsonRead.String(element, "media_type") is { } mediaType ? string.Equals(mediaType, "short", StringComparison.OrdinalIgnoreCase) : IsShortVideo(url, duration))
        };
    }

    /// <summary>
    /// Decides whether a video is a YouTube Short.
    /// </summary>
    /// <remarks>
    /// Used only when the record does not say itself, through <c>is_short</c> or yt-dlp's
    /// <c>media_type</c>. ytdl-material does not record a video's shape, only its height. A Shorts
    /// address is conclusive; otherwise a YouTube video of a minute or less is taken for a Short,
    /// which is what Shorts were for most of their life and what almost all of them still are.
    /// </remarks>
    /// <param name="url">The page the file was downloaded from.</param>
    /// <param name="duration">The duration.</param>
    /// <returns><c>true</c> for a Short.</returns>
    internal static bool IsShortVideo(string? url, TimeSpan? duration)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        var youtube = host is "youtube.com" or "www.youtube.com" or "m.youtube.com" or "youtu.be";
        if (!youtube)
        {
            return false;
        }

        if (uri.AbsolutePath.StartsWith("/shorts/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return duration is { } length && length > TimeSpan.Zero && length <= TimeSpan.FromSeconds(60);
    }

    internal static TimeSpan? ParseDuration(JsonElement element)
    {
        if (!JsonRead.TryGet(element, "duration", out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var seconds))
        {
            return seconds > 0 && seconds < TimeSpan.MaxValue.TotalSeconds ? TimeSpan.FromSeconds(seconds) : null;
        }

        // Records written by older versions hold "m:ss" or "h:mm:ss".
        if (value.ValueKind == JsonValueKind.String)
        {
            var parts = (value.GetString() ?? string.Empty).Split(':');
            if (parts.Length is < 1 or > 3)
            {
                return null;
            }

            double total = 0;
            foreach (var part in parts)
            {
                if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || number < 0)
                {
                    return null;
                }

                total = (total * 60) + number;
            }

            return total > 0 ? TimeSpan.FromSeconds(total) : null;
        }

        return null;
    }

    internal static DateTime? ParseUploadDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        string[] formats = ["yyyy-MM-dd", "yyyyMMdd"];
        return DateTime.TryParseExact(trimmed.Length > 10 ? trimmed[..10] : trimmed, formats, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var date)
            ? DateTime.SpecifyKind(date, DateTimeKind.Utc)
            : null;
    }

    internal static DateTime? ParseTimestamp(double? milliseconds)
    {
        // Anything before 2000 or after 2200 is not a download time.
        if (milliseconds is not { } value || value < 946684800000d || value > 7258118400000d)
        {
            return null;
        }

        return DateTimeOffset.FromUnixTimeMilliseconds((long)value).UtcDateTime;
    }

    internal static string? ParseContainer(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var extension = Path.GetExtension(path.Replace('\\', '/')).TrimStart('.').ToLowerInvariant();
        return extension.Length is > 0 and <= 5 && extension.All(char.IsAsciiLetterOrDigit) ? extension : null;
    }

    private static bool IsWebAddress(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string[] Distinct(IEnumerable<string> values)
        => values.Select(value => value.Trim()).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
}

/// <summary>
/// A ytdl-material playlist.
/// </summary>
/// <param name="Id">The playlist's id.</param>
/// <param name="Owner">The account that owns it, or <c>null</c> in single-user mode.</param>
/// <param name="Name">Its name.</param>
/// <param name="Uids">Its files, in order.</param>
/// <param name="CoverFileUid">The file whose thumbnail is its cover.</param>
public sealed record YtdlPlaylist(string Id, string? Owner, string Name, IReadOnlyList<string> Uids, string? CoverFileUid)
{
    /// <summary>
    /// Reads a playlist from <c>/api/getPlaylists</c>.
    /// </summary>
    /// <param name="element">One entry of the <c>playlists</c> array.</param>
    /// <param name="owner">The account it was listed for.</param>
    /// <returns>The playlist, or <c>null</c> when it has no id. Categories listed as playlists are skipped.</returns>
    public static YtdlPlaylist? Parse(JsonElement element, string? owner)
    {
        var id = JsonRead.Text(element, "id");
        if (string.IsNullOrWhiteSpace(id) || JsonRead.Bool(element, "auto"))
        {
            return null;
        }

        var uids = JsonRead.Strings(element, "uids").ToArray();
        var name = JsonRead.String(element, "name");
        return new YtdlPlaylist(
            id,
            owner,
            string.IsNullOrWhiteSpace(name) ? id : name.Trim(),
            uids,
            JsonRead.String(element, "thumbnailFileUid") ?? uids.FirstOrDefault());
    }
}

/// <summary>
/// A ytdl-material subscription: a channel, or a playlist, that ytdl-material keeps downloading.
/// </summary>
/// <param name="Id">The subscription's id.</param>
/// <param name="Owner">The account that owns it, or <c>null</c> in single-user mode.</param>
/// <param name="Name">Its name.</param>
/// <param name="IsPlaylist">Whether it follows a playlist rather than a channel.</param>
public sealed record YtdlSubscription(string Id, string? Owner, string Name, bool IsPlaylist)
{
    /// <summary>
    /// Reads a subscription from <c>/api/getSubscriptions</c>.
    /// </summary>
    /// <param name="element">One entry of the <c>subscriptions</c> array.</param>
    /// <param name="owner">The account it was listed for.</param>
    /// <returns>The subscription, or <c>null</c> when it has no id.</returns>
    public static YtdlSubscription? Parse(JsonElement element, string? owner)
    {
        var id = JsonRead.Text(element, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var name = JsonRead.String(element, "name");
        return new YtdlSubscription(id, owner, string.IsNullOrWhiteSpace(name) ? id : name.Trim(), JsonRead.Bool(element, "isPlaylist"));
    }
}
