using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;

namespace Jellyfin.Plugin.YtdlMaterial.Library;

/// <summary>
/// Links each item to the page it was downloaded from, such as its YouTube video.
/// </summary>
public class SourceUrlProvider : IExternalUrlProvider
{
    /// <inheritdoc />
    public string Name => "Source";

    /// <inheritdoc />
    public IEnumerable<string> GetExternalUrls(BaseItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.ProviderIds is not null
            && item.ProviderIds.TryGetValue(ItemWriter.SourceUrlProvider, out var url)
            && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            yield return uri.AbsoluteUri;
        }
    }
}
