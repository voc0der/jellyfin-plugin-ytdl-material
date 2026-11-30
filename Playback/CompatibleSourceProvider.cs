using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Library;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.YtdlMaterial.Playback;

/// <summary>
/// Offers ytdl-material's H.264 and AAC copy of each video as a second media source.
/// </summary>
/// <remarks>
/// <para>
/// Jellyfin weighs every media source against the client's own description of what it plays, so a
/// client that cannot play a video's original codecs is matched against this copy too, which
/// nearly every client plays. <see cref="PlaybackInfoFilter"/> then puts the copy first for such a
/// client, after ytdl-material has finished making it.
/// </para>
/// <para>
/// The copy is described rather than probed: ytdl-material always makes 8-bit H.264 video and AAC
/// audio in an MP4 with its index at the front, at the original's size.
/// </para>
/// </remarks>
public class CompatibleSourceProvider : IMediaSourceProvider
{
    private readonly SyncStateStore _store;
    private readonly StreamLinks _links;
    private readonly IMediaSourceManager _mediaSourceManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="CompatibleSourceProvider"/> class.
    /// </summary>
    /// <param name="store">The synchronization state, to recognize the plugin's items.</param>
    /// <param name="links">Builds stream links.</param>
    /// <param name="mediaSourceManager">Jellyfin's media source manager, for the original's streams.</param>
    public CompatibleSourceProvider(SyncStateStore store, StreamLinks links, IMediaSourceManager mediaSourceManager)
    {
        _store = store;
        _links = links;
        _mediaSourceManager = mediaSourceManager;
    }

    /// <summary>
    /// Gets the id of a video's copy source.
    /// </summary>
    /// <param name="itemId">The video's item id.</param>
    /// <returns>The source id.</returns>
    public static string SourceIdFor(Guid itemId)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes("ytdl-material-compatible:" + itemId.ToString("N", CultureInfo.InvariantCulture)));
        return new Guid(hash).ToString("N", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Describes the copy's streams from the original's.
    /// </summary>
    /// <param name="original">The original's streams, possibly none yet.</param>
    /// <returns>The copy's streams.</returns>
    internal static List<MediaStream> DescribeStreams(IReadOnlyList<MediaStream> original)
    {
        var video = original.FirstOrDefault(stream => stream.Type == MediaStreamType.Video);
        var audio = original.FirstOrDefault(stream => stream.Type == MediaStreamType.Audio);
        var streams = new List<MediaStream>
        {
            new()
            {
                Type = MediaStreamType.Video,
                Index = 0,
                Codec = "h264",
                IsAVC = true,
                BitDepth = 8,
                PixelFormat = "yuv420p",
                Width = video?.Width,
                Height = video?.Height,
                AspectRatio = video?.AspectRatio,
                AverageFrameRate = video?.AverageFrameRate,
                RealFrameRate = video?.RealFrameRate,
                IsDefault = true
            }
        };

        // The copy keeps the first audio track, if the original has one at all. Probing may not
        // have happened yet, in which case audio is assumed, as nearly every video has it.
        if (audio is not null || video is null)
        {
            streams.Add(new MediaStream
            {
                Type = MediaStreamType.Audio,
                Index = 1,
                Codec = "aac",
                Channels = audio?.Channels ?? 2,
                ChannelLayout = audio?.ChannelLayout,
                SampleRate = audio?.SampleRate,
                BitRate = 192000,
                Language = audio?.Language,
                IsDefault = true
            });
        }

        return streams;
    }

    /// <inheritdoc />
    public Task<IEnumerable<MediaSourceInfo>> GetMediaSources(BaseItem item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (!configuration.Enabled
            || !configuration.AllowYtdlTranscoding
            || item is not Video
            || item.ProviderIds is null
            || !item.ProviderIds.TryGetValue(ItemWriter.FileIdProvider, out var uid)
            || _store.FindItem(uid) is not { IsAudio: false } record
            || !record.ItemId.Equals(item.Id))
        {
            return Task.FromResult(Enumerable.Empty<MediaSourceInfo>());
        }

        var source = new MediaSourceInfo
        {
            Id = SourceIdFor(item.Id),
            Name = "H.264 (ytdl-material)",
            Path = _links.For(uid, StreamVariant.Compatible),
            Protocol = MediaProtocol.Http,
            Container = "mp4",
            RunTimeTicks = item.RunTimeTicks,
            Type = MediaSourceType.Default,
            VideoType = VideoType.VideoFile,
            IsRemote = false,
            SupportsDirectPlay = true,
            SupportsDirectStream = true,
            SupportsTranscoding = true,
            SupportsProbing = false,
            RequiresOpening = false,
            RequiresClosing = false,
            MediaStreams = DescribeStreams(_mediaSourceManager.GetMediaStreams(item.Id))
        };

        return Task.FromResult<IEnumerable<MediaSourceInfo>>([source]);
    }

    /// <inheritdoc />
    public Task<ILiveStream> OpenMediaSource(string openToken, List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken)
        => throw new NotSupportedException("ytdl-material's copies need no opening.");
}
