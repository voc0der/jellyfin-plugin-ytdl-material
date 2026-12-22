using System.Net;
using System.Net.Http.Headers;
using Jellyfin.Plugin.YtdlMaterial.Api;
using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Library;
using Jellyfin.Plugin.YtdlMaterial.Models;
using Jellyfin.Plugin.YtdlMaterial.Playback;
using Jellyfin.Plugin.YtdlMaterial.Security;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;

namespace Jellyfin.Plugin.YtdlMaterial.Tests;

[Collection("PluginInstance")]
public sealed class StreamControllerTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly FakeYtdlClient _client = new();
    private readonly SyncStateStore _store;
    private readonly StreamSigner _signer;

    public StreamControllerTests()
    {
        var paths = new PluginPaths(_directory.Path);
        _store = new SyncStateStore(paths, new ListLogger<SyncStateStore>());
        _signer = new StreamSigner(paths, new ListLogger<StreamSigner>());
        var state = _store.Load();
        state.Items["u1"] = new ItemRecord { ItemId = Guid.NewGuid(), Owner = "alice" };
        _store.Save(state);
        PluginTestHost.WithConfiguration(new PluginConfiguration { YtdlUrl = "http://ytdl:17442", AdminApiKey = "ytdl_admin_test" });
    }

    public void Dispose() => _directory.Dispose();

    private StreamController Controller(string address = "127.0.0.1", string method = "GET", string? range = null)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(address);
        context.Request.Method = method;
        context.Response.Body = new MemoryStream();
        if (range is not null)
        {
            context.Request.Headers.Range = range;
        }

        return new StreamController(_store, _signer, new PlaybackPreparer(_client, new ListLogger<PlaybackPreparer>()), _client, new YtdlSecretSource(_ => null, _ => string.Empty), new ListLogger<StreamController>())
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
    }

    private static HttpResponseMessage Media(HttpStatusCode status, byte[] body)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        if (status == HttpStatusCode.PartialContent)
        {
            content.Headers.ContentRange = new ContentRangeHeaderValue(10, 10 + body.Length - 1, 1000);
        }

        var response = new HttpResponseMessage(status) { Content = content };
        response.Headers.AcceptRanges.Add("bytes");
        return response;
    }

    [Fact]
    public async Task TheOriginal_StreamsAsItsOwner_WithTheRangePassedThrough()
    {
        _client.Stream = (_, _) => Media(HttpStatusCode.PartialContent, [1, 2, 3, 4]);
        var controller = Controller(range: "bytes=10-13");

        var result = await controller.GetStream("u1", "original", _signer.Sign(StreamVariant.Original, "u1"));

        Assert.IsType<EmptyResult>(result);
        var response = controller.HttpContext.Response;
        Assert.Equal(206, response.StatusCode);
        Assert.Equal("video/mp4", response.Headers.ContentType.ToString());
        Assert.Equal("bytes 10-13/1000", response.Headers.ContentRange.ToString());
        Assert.Equal([1, 2, 3, 4], ((MemoryStream)response.Body).ToArray());

        var request = Assert.Single(_client.Streams);
        Assert.Equal("http://ytdl:17442/api/stream?uid=u1&library=alice", request.Url.AbsoluteUri);
        Assert.True(request.Authenticated);
        Assert.Equal("bytes=10-13", request.Range);
    }

    [Fact]
    public async Task Head_SendsHeadersOnly()
    {
        _client.Stream = (_, _) => Media(HttpStatusCode.OK, [1, 2, 3]);
        var controller = Controller(method: "HEAD");

        await controller.GetStream("u1", null, _signer.Sign(StreamVariant.Original, "u1"));

        Assert.Equal(HttpMethod.Head, Assert.Single(_client.Streams).Method);
        Assert.Empty(((MemoryStream)controller.HttpContext.Response.Body).ToArray());
    }

    [Theory]
    [InlineData("192.168.1.5", "original", true)]
    [InlineData("127.0.0.1", "original", false)]
    [InlineData("127.0.0.1", "nonsense", true)]
    public async Task Strangers_GetNothing(string address, string variant, bool signed)
    {
        var controller = Controller(address);

        var result = await controller.GetStream("u1", variant, signed ? _signer.Sign(StreamVariant.Original, "u1") : "forged");

        Assert.IsType<NotFoundResult>(result);
        Assert.Empty(_client.Streams);
    }

    [Fact]
    public async Task AFileThePluginDidNotImport_IsNotFound()
    {
        var result = await Controller().GetStream("other", "original", _signer.Sign(StreamVariant.Original, "other"));

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task AnUpstreamErrorPage_IsNeverPassedOn()
    {
        _client.Stream = (_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("stack trace") };
        var controller = Controller();

        var result = await controller.GetStream("u1", "original", _signer.Sign(StreamVariant.Original, "u1"));

        Assert.Equal(502, Assert.IsType<StatusCodeResult>(result).StatusCode);
        Assert.Empty(((MemoryStream)controller.HttpContext.Response.Body).ToArray());
    }

    [Fact]
    public async Task TheCopy_StreamsThroughItsPlaybackLink_WithoutTheKey()
    {
        var token = new string('t', 43);
        _client.Json["POST createPlaybackLink"] = (_, _) => FakeYtdlClient.Parse("{\"stream_path\":\"/api/stream?uid=u1&playback_token=" + token + "\",\"expires_at\":" + DateTimeOffset.UtcNow.AddHours(6).ToUnixTimeMilliseconds() + "}");
        _client.Stream = (_, _) => Media(HttpStatusCode.OK, [9, 9]);
        var controller = Controller();

        await controller.GetStream("u1", "compatible", _signer.Sign(StreamVariant.Compatible, "u1"));

        Assert.Equal(200, controller.HttpContext.Response.StatusCode);
        Assert.All(_client.Streams, stream =>
        {
            Assert.False(stream.Authenticated);
            Assert.Contains("playback_token=" + token, stream.Url.Query, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task SwitchedOff_NothingStreams()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration { Enabled = false, YtdlUrl = "http://ytdl:17442", AdminApiKey = "k" });

        var result = await Controller().GetStream("u1", "original", _signer.Sign(StreamVariant.Original, "u1"));

        Assert.Equal(503, Assert.IsType<StatusCodeResult>(result).StatusCode);
    }

    [Fact]
    public async Task NotSetUp_NothingStreams()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration());

        var result = await Controller().GetStream("u1", "original", _signer.Sign(StreamVariant.Original, "u1"));

        Assert.Equal(503, Assert.IsType<StatusCodeResult>(result).StatusCode);
        Assert.Empty(_client.Streams);
    }

    [Fact]
    public async Task AnUnreachableYtdlMaterial_IsABadGateway()
    {
        _client.Stream = (_, _) => throw new YtdlConnectionException("ytdl-material could not be reached.", null);

        var result = await Controller().GetStream("u1", "original", _signer.Sign(StreamVariant.Original, "u1"));

        Assert.Equal(502, Assert.IsType<StatusCodeResult>(result).StatusCode);
    }

    // By then the status and headers have gone out, so the response can only end early.
    [Fact]
    public async Task AStreamThatBreaksOffPartWay_JustEnds()
    {
        _client.Stream = (_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new BreakingContent([1, 2, 3]) };
        var controller = Controller();

        var result = await controller.GetStream("u1", "original", _signer.Sign(StreamVariant.Original, "u1"));

        Assert.IsType<EmptyResult>(result);
        Assert.Equal(200, controller.HttpContext.Response.StatusCode);
        Assert.Equal([1, 2, 3], ((MemoryStream)controller.HttpContext.Response.Body).ToArray());
    }

    private sealed class BreakingContent(byte[] beforeTheBreak) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(beforeTheBreak);
            throw new IOException("connection reset");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Fact]
    public async Task ACopyYtdlMaterialCannotMake_IsUnavailable()
    {
        // No createPlaybackLink answer: ytdl-material refuses the link.
        var result = await Controller().GetStream("u1", "compatible", _signer.Sign(StreamVariant.Compatible, "u1"));

        Assert.Equal(503, Assert.IsType<StatusCodeResult>(result).StatusCode);
        Assert.Empty(_client.Streams);
    }

    // ytdl-material forgets its links when it restarts. The forgotten link must not be kept, or
    // every later request for the copy would fail the same way until it expired.
    [Fact]
    public async Task ACopyLinkYtdlMaterialRejects_IsDropped()
    {
        var token = new string('t', 43);
        _client.Json["POST createPlaybackLink"] = (_, _) => FakeYtdlClient.Parse("{\"stream_path\":\"/api/stream?uid=u1&playback_token=" + token + "\",\"expires_at\":" + DateTimeOffset.UtcNow.AddHours(6).ToUnixTimeMilliseconds() + "}");
        _client.Stream = (_, method) => method == HttpMethod.Head ? Media(HttpStatusCode.OK, []) : new HttpResponseMessage(HttpStatusCode.Forbidden);
        var controller = Controller();

        var first = await controller.GetStream("u1", "compatible", _signer.Sign(StreamVariant.Compatible, "u1"));
        var second = await controller.GetStream("u1", "compatible", _signer.Sign(StreamVariant.Compatible, "u1"));

        Assert.Equal(503, Assert.IsType<StatusCodeResult>(first).StatusCode);
        Assert.Equal(503, Assert.IsType<StatusCodeResult>(second).StatusCode);
        Assert.Equal(2, _client.Calls.Count(call => call.Path == "createPlaybackLink"));
    }
}

[Collection("PluginInstance")]
public sealed class YtdlMaterialControllerTests : IDisposable
{
    private const string MultiUserConfig = "{\"success\":true,\"config_file\":{\"YtdlMaterial\":{\"Advanced\":{\"multi_user_mode\":true}}}}";

    private readonly TempDirectory _directory = new();
    private readonly FakeYtdlClient _client = new();
    private readonly ITaskManager _taskManager = Substitute.For<ITaskManager>();
    private readonly List<LocalPlugin> _plugins = [];
    private readonly SyncStateStore _store;
    private readonly LibraryFolderManager _folders;

    public YtdlMaterialControllerTests()
    {
        var paths = new PluginPaths(_directory.Path);
        _store = new SyncStateStore(paths, new ListLogger<SyncStateStore>());
        _folders = Substitute.For<LibraryFolderManager>(Substitute.For<ILibraryManager>(), paths, Substitute.For<LibraryRenamer>(Substitute.For<IServiceProvider>(), new ListLogger<LibraryRenamer>()), new ListLogger<LibraryFolderManager>());
        _plugins.Add(new LocalPlugin("/plugins/ytdl-material", true, new PluginManifest { Id = Plugin.PluginId, Status = PluginStatus.Active, Name = "ytdl-material" }));
        _taskManager.ScheduledTasks.Returns([]);

        var token = new string('t', 43);
        _client.Json["GET config"] = (_, _) => FakeYtdlClient.Parse(MultiUserConfig);
        _client.Json["GET versionInfo"] = (_, _) => FakeYtdlClient.Parse("{\"version_info\":{\"version\":\"1.3.7\"}}");
        _client.Json["POST getUsers"] = (_, _) => FakeYtdlClient.Parse("{\"users\":[{\"uid\":\"alice\"},{\"uid\":\"bob\"}]}");
        _client.Json["POST getAllFiles"] = (library, _) => FakeYtdlClient.Parse("{\"files\":[{\"uid\":\"" + library + "-1\"}],\"file_count\":3}");
        _client.Json["POST createPlaybackLink"] = (_, body) => FakeYtdlClient.Parse("{\"stream_path\":\"/api/stream?uid=" + body.GetProperty("uid").GetString() + "&playback_token=" + token + "\"}");
        _client.Stream = (_, _) => new HttpResponseMessage(HttpStatusCode.OK);
    }

    public void Dispose() => _directory.Dispose();

    private YtdlMaterialController Controller(YtdlSecretSource? secrets = null, AdminRateLimiter? limiter = null)
    {
        var pluginManager = Substitute.For<IPluginManager>();
        pluginManager.Plugins.Returns(_plugins);
        return new YtdlMaterialController(
            pluginManager,
            _client,
            new YtdlCatalogReader(_client, new ListLogger<YtdlCatalogReader>()),
            secrets ?? new YtdlSecretSource(_ => null, _ => string.Empty),
            _store,
            _folders,
            _taskManager,
            limiter ?? new AdminRateLimiter())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    [Fact]
    public async Task Test_ChecksConnectionKeyApiAndPlayback()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration());

        var result = (await Controller().TestConnection(new TestConnectionRequest { Url = "http://ytdl:17442", ApiKey = "ytdl_admin_test" }, CancellationToken.None)).Value!;

        Assert.True(result.Ok);
        Assert.Equal(["Connection and authentication", "Change detection", "Library", "Playback"], result.Checks.Select(check => check.Name));
        Assert.Contains("1.3.7", result.Checks[0].Message, StringComparison.Ordinal);
        Assert.Equal("info", result.Checks[1].Result);
        Assert.Contains("2 accounts with 6 videos", result.Checks[2].Message, StringComparison.Ordinal);
        Assert.Equal("ok", result.Checks[3].Result);
    }

    [Fact]
    public async Task Test_TheSavedKeyGoesOnlyToTheSavedAddress()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration { YtdlUrl = "http://ytdl:17442", AdminApiKey = "ytdl_admin_saved" });

        var elsewhere = (await Controller().TestConnection(new TestConnectionRequest { Url = "http://evil.example" }, CancellationToken.None)).Value!;
        var saved = (await Controller().TestConnection(new TestConnectionRequest { Url = "http://ytdl:17442/" }, CancellationToken.None)).Value!;

        Assert.False(elsewhere.Ok);
        Assert.Equal("Admin API key", Assert.Single(elsewhere.Checks).Name);
        Assert.True(saved.Ok);
    }

    [Fact]
    public async Task Test_ReportsAKeyThatIsNotTheAdminKey()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration());
        _client.Json["POST getUsers"] = (_, _) => throw new YtdlApiException(HttpStatusCode.Forbidden, "ytdl-material refused the request.");

        var result = (await Controller().TestConnection(new TestConnectionRequest { Url = "http://ytdl:17442", ApiKey = "profile_token" }, CancellationToken.None)).Value!;

        Assert.False(result.Ok);
        Assert.Equal("fail", Assert.Single(result.Checks).Result);
    }

    [Fact]
    public async Task Test_AnEmptyLibrary_HasNothingToTestPlaybackWith()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration());
        _client.Json["POST getAllFiles"] = (_, _) => FakeYtdlClient.Parse("{\"files\":[],\"file_count\":0}");

        var result = (await Controller().TestConnection(new TestConnectionRequest { Url = "http://ytdl:17442", ApiKey = "ytdl_admin_test" }, CancellationToken.None)).Value!;

        var playback = Assert.Single(result.Checks, check => check.Name == "Playback");
        Assert.Equal("info", playback.Result);
        Assert.Empty(_client.Streams);
    }

    [Fact]
    public async Task Test_ReportsAStreamEndpointThatRefuses()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration());
        _client.Stream = (_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden);

        var result = (await Controller().TestConnection(new TestConnectionRequest { Url = "http://ytdl:17442", ApiKey = "ytdl_admin_test" }, CancellationToken.None)).Value!;

        Assert.False(result.Ok);
        var playback = Assert.Single(result.Checks, check => check.Name == "Playback");
        Assert.Equal("fail", playback.Result);
        Assert.Contains("HTTP 403", playback.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_client.Calls, call => call.Path == "createPlaybackLink");
    }

    [Fact]
    public async Task Test_ReportsYtdlMaterialFailingPartWay()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration());
        _client.Json["POST getAllFiles"] = (_, _) => throw new YtdlConnectionException("ytdl-material stopped answering.", null);

        var result = (await Controller().TestConnection(new TestConnectionRequest { Url = "http://ytdl:17442", ApiKey = "ytdl_admin_test" }, CancellationToken.None)).Value!;

        Assert.False(result.Ok);
        var api = Assert.Single(result.Checks, check => check.Name == "API");
        Assert.Equal("fail", api.Result);
        Assert.Equal("ytdl-material stopped answering.", api.Message);
    }

    [Fact]
    public async Task Test_ReportsABadAddress()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration());

        var result = (await Controller().TestConnection(new TestConnectionRequest { Url = "ytdl", ApiKey = "k" }, CancellationToken.None)).Value!;

        Assert.Equal("Address", Assert.Single(result.Checks).Name);
    }

    [Fact]
    public async Task Test_IsRateLimited()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration());
        using var limiter = new AdminRateLimiter(1, TimeSpan.FromMinutes(1));
        var controller = Controller(limiter: limiter);

        await controller.TestConnection(new TestConnectionRequest { Url = "http://ytdl:17442", ApiKey = "k" }, CancellationToken.None);
        var second = await controller.TestConnection(new TestConnectionRequest { Url = "http://ytdl:17442", ApiKey = "k" }, CancellationToken.None);

        Assert.Equal(429, Assert.IsType<ObjectResult>(second.Result).StatusCode);
    }

    [Fact]
    public void Status_DescribesTheLibraryAndTheLastSynchronization()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration { YtdlUrl = "http://ytdl:17442", AdminApiKey = "k" });
        var state = _store.Load();
        state.Items["u1"] = new ItemRecord();
        state.LastError = "down";
        state.MultiUser = true;
        _store.Save(state);

        var status = Controller().GetStatus().Value!;

        Assert.True(status.Configured);
        Assert.Equal("settings", status.ApiKeySource);
        Assert.Equal(1, status.Items);
        Assert.Equal("down", status.LastError);
        Assert.True(status.MultiUser);
    }

    [Fact]
    public void Status_SaysWhenTheKeyComesFromTheEnvironment()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration { YtdlUrl = "http://ytdl:17442" });

        var status = Controller(new YtdlSecretSource(name => name == YtdlSecretSource.ApiKeyVariable ? "env" : null, _ => string.Empty)).GetStatus().Value!;

        Assert.Equal("environment", status.ApiKeySource);
        Assert.True(status.Configured);
    }

    [Fact]
    public void Synchronize_IsRateLimited()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration());
        using var limiter = new AdminRateLimiter(1, TimeSpan.FromMinutes(1));
        var controller = Controller(limiter: limiter);

        controller.Synchronize();

        Assert.Equal(429, Assert.IsType<ObjectResult>(controller.Synchronize()).StatusCode);
        _taskManager.Received(1).QueueIfNotRunning<SynchronizeTask>();
    }

    // Without a typed key the saved one is only sent to the saved address, and an address that
    // cannot be read is never the saved one.
    [Fact]
    public async Task Test_AnUnreadableAddressNeverGetsTheSavedKey()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration { YtdlUrl = "http://ytdl:17442", AdminApiKey = "ytdl_admin_saved" });

        var result = (await Controller().TestConnection(new TestConnectionRequest { Url = "ytdl without a scheme" }, CancellationToken.None)).Value!;

        Assert.False(result.Ok);
        Assert.Empty(_client.Calls);
    }

    [Fact]
    public void Synchronize_QueuesTheTask()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration());

        Assert.IsType<NoContentResult>(Controller().Synchronize());
        _taskManager.Received(1).QueueIfNotRunning<SynchronizeTask>();
    }

    [Fact]
    public async Task AnInactivePlugin_AnswersNothing()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration());
        _plugins[0].Manifest.Status = PluginStatus.Disabled;
        var controller = Controller();

        Assert.IsType<NotFoundResult>(controller.GetStatus().Result);
        Assert.IsType<NotFoundResult>(controller.Synchronize());
        Assert.IsType<NotFoundResult>((await controller.TestConnection(new TestConnectionRequest(), CancellationToken.None)).Result);
    }
}
