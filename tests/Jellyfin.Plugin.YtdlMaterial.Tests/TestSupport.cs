using System.Net;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Jellyfin.Plugin.YtdlMaterial.Tests;

/// <summary>
/// Stands a <see cref="Plugin"/> instance up around a given configuration.
/// </summary>
/// <remarks>
/// Jellyfin loads a plugin's configuration lazily through <see cref="IXmlSerializer"/>, so
/// answering <c>DeserializeFromFile</c> with the desired object installs it without touching
/// disk. The constructor assigns the process-wide <c>Plugin.Instance</c>, so every test class that
/// constructs a plugin joins the <c>PluginInstance</c> collection.
/// </remarks>
internal static class PluginTestHost
{
    public static Plugin WithConfiguration(PluginConfiguration configuration)
    {
        var applicationPaths = Substitute.For<IApplicationPaths>();
        applicationPaths.PluginConfigurationsPath.Returns(Path.Combine(Path.GetTempPath(), "ytdl-material-tests"));

        var xmlSerializer = Substitute.For<IXmlSerializer>();
        xmlSerializer.DeserializeFromFile(typeof(PluginConfiguration), Arg.Any<string>())
            .Returns(configuration);

        var plugin = new Plugin(applicationPaths, xmlSerializer);
        _ = plugin.Configuration;
        return plugin;
    }
}

[CollectionDefinition("PluginInstance")]
public sealed class PluginInstanceCollection
{
}

internal sealed class ListLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message)> Entries { get; } = new();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
        => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
        => Entries.Add((logLevel, formatter(state, exception)));
}

/// <summary>
/// Answers outbound requests from a script, and remembers them.
/// </summary>
internal sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;

    public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : this((request, _) => Task.FromResult(respond(request)))
    {
    }

    public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
    {
        _respond = respond;
    }

    public List<HttpRequestMessage> Requests { get; } = new();

    public List<string?> Bodies { get; } = new();

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Bytes(byte[] bytes, string contentType, HttpStatusCode status = HttpStatusCode.OK)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        return new HttpResponseMessage(status) { Content = content };
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        Bodies.Add(request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        return await _respond(request, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Stands in for ytdl-material above the HTTP layer, counting what was asked.
/// </summary>
internal sealed class FakeYtdlClient : IYtdlClient
{
    /// <summary>Gets the answers to JSON requests, by <c>METHOD path</c>.</summary>
    public Dictionary<string, Func<string?, JsonElement, JsonElement>> Json { get; } = new(StringComparer.Ordinal);

    public Func<string, string?, YtdlImage?> Image { get; set; } = (_, _) => new YtdlImage([1, 2, 3], "image/png");

    public Func<Uri, HttpMethod, HttpResponseMessage> Stream { get; set; } = (_, _) => new HttpResponseMessage(HttpStatusCode.OK);

    public List<(string Method, string Path, string? Library, string Body)> Calls { get; } = new();

    public List<(Uri Url, bool Authenticated, HttpMethod Method, string? Range)> Streams { get; } = new();

    public static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    public Task<JsonElement> PostJsonAsync(YtdlConnection connection, string path, object? body, string? library, TimeSpan timeout, CancellationToken cancellationToken)
        => Answer("POST", path, library, JsonSerializer.Serialize(body ?? new Dictionary<string, object>()));

    public Task<JsonElement> GetJsonAsync(YtdlConnection connection, string path, string? library, TimeSpan timeout, CancellationToken cancellationToken)
        => Answer("GET", path, library, "{}");

    public Task<YtdlImage?> GetImageAsync(YtdlConnection connection, string path, string? library, TimeSpan timeout, CancellationToken cancellationToken)
    {
        lock (Calls)
        {
            Calls.Add(("IMAGE", path, library, string.Empty));
        }

        return Task.FromResult(Image(path, library));
    }

    public Task<HttpResponseMessage> OpenStreamAsync(YtdlConnection connection, Uri url, bool authenticate, HttpMethod method, string? range, TimeSpan headersTimeout, CancellationToken cancellationToken)
    {
        lock (Streams)
        {
            Streams.Add((url, authenticate, method, range));
        }

        return Task.FromResult(Stream(url, method));
    }

    private Task<JsonElement> Answer(string method, string path, string? library, string body)
    {
        lock (Calls)
        {
            Calls.Add((method, path, library, body));
        }

        if (!Json.TryGetValue(method + " " + path, out var answer))
        {
            return Task.FromException<JsonElement>(new YtdlApiException(HttpStatusCode.NotFound, "no stub for " + method + " " + path));
        }

        try
        {
            return Task.FromResult(answer(library, Parse(body)));
        }
        catch (Exception ex)
        {
            return Task.FromException<JsonElement>(ex);
        }
    }
}

/// <summary>
/// A folder under the system temp folder, removed when disposed.
/// </summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ytdl-material-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

internal static class Connections
{
    public static YtdlConnection Default() => YtdlConnection.Create("http://ytdl:17442", "ytdl_admin_test");
}
