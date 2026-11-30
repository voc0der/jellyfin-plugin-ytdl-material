using Jellyfin.Data.Enums;
using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Security;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YtdlMaterial.Playback;

/// <summary>
/// Decides how each of the library's videos plays on the client asking.
/// </summary>
/// <remarks>
/// <para>
/// It runs on Jellyfin's playback info answer, after Jellyfin has matched every media source
/// against the client's own description of what it plays, and acts on the plugin's items only:
/// </para>
/// <list type="bullet">
/// <item>The original plays as it is: it is offered, and the copy is not.</item>
/// <item>It does not, and ytdl-material's copy would: the copy is made first, waiting out
/// ytdl-material's "not ready yet" with the delays it asks for, up to the playback preparation
/// timeout. Then the copy alone is offered to play directly, with the original after it and not
/// transcodable, so clients that prefer the item's own source still choose the copy.</item>
/// <item>The copy fails or times out: Jellyfin transcodes the original, if that is allowed.</item>
/// <item>Nothing is left: Jellyfin's own "no compatible stream" error, which every client shows.</item>
/// </list>
/// <para>
/// With Jellyfin transcoding not allowed, no source of these items offers transcoding at all, so
/// no client asks for it. <see cref="ItemAccessFilter"/> refuses the transcoding endpoints too.
/// </para>
/// </remarks>
internal sealed class PlaybackInfoFilter : IAsyncResultFilter
{
    /// <summary>
    /// The playback info route, which Jellyfin cannot move without breaking every client.
    /// </summary>
    internal const string Route = "Items/{itemId}/PlaybackInfo";

    private readonly SyncStateStore _store;
    private readonly PlaybackPreparer _preparer;
    private readonly YtdlSecretSource _secrets;
    private readonly ILogger<PlaybackInfoFilter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackInfoFilter"/> class.
    /// </summary>
    /// <param name="store">The synchronization state, to recognize the plugin's items.</param>
    /// <param name="preparer">Gets playback copies ready.</param>
    /// <param name="secrets">Supplies the admin API key.</param>
    /// <param name="logger">Logger.</param>
    public PlaybackInfoFilter(SyncStateStore store, PlaybackPreparer preparer, YtdlSecretSource secrets, ILogger<PlaybackInfoFilter> logger)
    {
        _store = store;
        _preparer = preparer;
        _secrets = secrets;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        if (string.Equals(context.ActionDescriptor.AttributeRouteInfo?.Template, Route, StringComparison.OrdinalIgnoreCase)
            && context.Result is ObjectResult { Value: PlaybackInfoResponse info }
            && context.RouteData.Values.TryGetValue("itemId", out var value)
            && Guid.TryParse(value?.ToString(), out var itemId)
            && _store.FindByItemId(itemId) is { } found)
        {
            var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            await AdjustAsync(info, itemId, configuration, () => PrepareAsync(found.Uid, found.Record.Owner, configuration, context.HttpContext.RequestAborted)).ConfigureAwait(false);
        }

        await next().ConfigureAwait(false);
    }

    /// <summary>
    /// Adjusts a playback info answer for one of the plugin's items.
    /// </summary>
    /// <param name="info">The answer, changed in place.</param>
    /// <param name="itemId">The item's id.</param>
    /// <param name="configuration">The settings.</param>
    /// <param name="prepare">Gets ytdl-material's copy ready.</param>
    /// <returns>A task.</returns>
    internal static async Task AdjustAsync(PlaybackInfoResponse info, Guid itemId, PluginConfiguration configuration, Func<Task<PreparedCopy>> prepare)
    {
        if (!configuration.Enabled)
        {
            // Switched off: the library stays, but nothing new starts playing.
            info.MediaSources = [];
            info.ErrorCode = PlaybackErrorCode.NotAllowed;
            return;
        }

        var sources = info.MediaSources.ToList();
        var original = sources.FirstOrDefault(source => string.Equals(source.Id, itemId.ToString("N"), StringComparison.OrdinalIgnoreCase));
        var copy = sources.FirstOrDefault(source => string.Equals(source.Id, CompatibleSourceProvider.SourceIdFor(itemId), StringComparison.OrdinalIgnoreCase));

        if (!configuration.AllowJellyfinTranscoding)
        {
            foreach (var source in sources)
            {
                StripTranscoding(source);
            }
        }

        if (original is null && copy is null)
        {
            return;
        }

        if (original is not null && PlaysDirectly(original))
        {
            if (copy is not null)
            {
                sources.Remove(copy);
            }

            info.MediaSources = sources;
            return;
        }

        // A copy is only asked for when Jellyfin knows what the original is and found it
        // unplayable. With no video stream known, its probe failed, and "cannot play" says
        // nothing about the client: making ytdl-material transcode the whole file would be work
        // for nothing, and the probe failing is the problem to report.
        if (copy is not null && PlaysDirectly(copy) && (original is null || IsProbed(original)))
        {
            var prepared = await prepare().ConfigureAwait(false);
            if (prepared.Link is not null)
            {
                sources.Remove(copy);
                sources.Insert(0, copy);
                StripTranscoding(copy);
                if (original is not null)
                {
                    StripTranscoding(original);
                }

                info.MediaSources = sources;
                return;
            }
        }

        if (copy is not null)
        {
            sources.Remove(copy);
        }

        info.MediaSources = sources;
        if (!sources.Any(source => PlaysDirectly(source) || source.SupportsTranscoding))
        {
            info.MediaSources = [];
            info.ErrorCode = PlaybackErrorCode.NoCompatibleStream;
        }
    }

    private static bool PlaysDirectly(MediaSourceInfo source) => source.SupportsDirectPlay || source.SupportsDirectStream;

    private static bool IsProbed(MediaSourceInfo source)
        => source.MediaStreams?.Any(stream => stream.Type is MediaStreamType.Video or MediaStreamType.Audio) == true;

    private static void StripTranscoding(MediaSourceInfo source)
    {
        source.SupportsTranscoding = false;
        source.TranscodingUrl = null;
        source.TranscodingContainer = null;
        source.TranscodingSubProtocol = MediaStreamProtocol.http;
    }

    private async Task<PreparedCopy> PrepareAsync(string uid, string? owner, PluginConfiguration configuration, CancellationToken cancellationToken)
    {
        YtdlConnection connection;
        try
        {
            connection = YtdlConnection.Create(configuration.YtdlUrl, _secrets.ResolveApiKey(configuration));
        }
        catch (YtdlConfigurationException ex)
        {
            return new PreparedCopy(null, ex.Message);
        }

        _logger.LogInformation("The client cannot play {Uid} as it is; asking ytdl-material for its H.264 copy", LogSanitizer.ForLog(uid));
        var prepared = await _preparer.PrepareAsync(connection, uid, owner, configuration.GetPlaybackPreparationTimeout(), cancellationToken).ConfigureAwait(false);
        if (prepared.Link is null)
        {
            _logger.LogWarning("ytdl-material's copy of {Uid} is not available: {Reason}", LogSanitizer.ForLog(uid), prepared.Problem);
        }

        return prepared;
    }
}
