using System.Net;
using Jellyfin.Plugin.YtdlMaterial.Api;
using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Playback;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using NSubstitute;

namespace Jellyfin.Plugin.YtdlMaterial.Tests;

public class StreamLinkTests
{
    [Fact]
    public void Signatures_AreBoundToTheFileAndTheVariant()
    {
        using var directory = new TempDirectory();
        var signer = new StreamSigner(new PluginPaths(directory.Path), new ListLogger<StreamSigner>());

        var signature = signer.Sign(StreamVariant.Original, "abc");

        Assert.True(signer.Verify(StreamVariant.Original, "abc", signature));
        Assert.False(signer.Verify(StreamVariant.Compatible, "abc", signature));
        Assert.False(signer.Verify(StreamVariant.Original, "abd", signature));
        Assert.False(signer.Verify(StreamVariant.Original, "abc", null));
        Assert.False(signer.Verify(StreamVariant.Original, "abc", signature + "x"));
    }

    [Fact]
    public void TheKey_SurvivesARestart_AndIsNotTheConfiguration()
    {
        using var directory = new TempDirectory();
        var paths = new PluginPaths(directory.Path);

        var before = new StreamSigner(paths, new ListLogger<StreamSigner>()).Sign(StreamVariant.Original, "abc");
        var after = new StreamSigner(paths, new ListLogger<StreamSigner>()).Sign(StreamVariant.Original, "abc");

        Assert.Equal(before, after);
        Assert.True(File.Exists(paths.StreamKeyFile));
    }

    // A damaged key file costs every item its link once, at the next synchronization; it must
    // never stop playback from being signed at all.
    [Fact]
    public void AKeyFileThatCannotBeRead_IsReplaced()
    {
        using var directory = new TempDirectory();
        var paths = new PluginPaths(directory.Path);
        File.WriteAllText(paths.StreamKeyFile, "not base64 at all!");
        var logger = new ListLogger<StreamSigner>();
        var signer = new StreamSigner(paths, logger);

        var signature = signer.Sign(StreamVariant.Original, "abc");

        Assert.True(new StreamSigner(paths, new ListLogger<StreamSigner>()).Verify(StreamVariant.Original, "abc", signature));
        Assert.Contains(logger.Entries, entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Warning
            && entry.Message.Contains("generating a new one", StringComparison.Ordinal));
    }

    [Fact]
    public void Links_PointAtJellyfinsLoopbackEndpoint()
    {
        using var directory = new TempDirectory();
        var signer = new StreamSigner(new PluginPaths(directory.Path), new ListLogger<StreamSigner>());
        var links = new StreamLinks(() => "http://127.0.0.1:8096/jf/", signer);

        var link = links.For("a b", StreamVariant.Compatible);

        Assert.StartsWith("http://127.0.0.1:8096/jf/Plugins/YtdlMaterial/Stream/a%20b?variant=compatible&sig=", link, StringComparison.Ordinal);
        Assert.True(signer.Verify(StreamVariant.Compatible, "a b", link.Split("sig=")[1]));
    }

    [Theory]
    [InlineData(8096, "", false, "http://127.0.0.1:8096")]
    [InlineData(8096, "/jellyfin/", false, "http://127.0.0.1:8096/jellyfin")]
    [InlineData(9000, "media", false, "http://127.0.0.1:9000/media")]
    [InlineData(8096, null, true, "http://[::1]:8096")]
    public void TheBase_IsAlwaysLoopback(int port, string? baseUrl, bool ipv6, string expected)
    {
        Assert.Equal(expected, StreamLinks.LoopbackBase(port, baseUrl, ipv6));
    }

    [Fact]
    public void ThePublishedServerUrl_NeverReachesALink()
    {
        // Jellyfin's GetApiUrlForLocalAccess answers with the published URL when one is set,
        // which sent Jellyfin's own stream requests through the reverse proxy.
        using var directory = new TempDirectory();
        var appHost = Substitute.For<IServerApplicationHost>();
        appHost.HttpPort.Returns(8096);
        appHost.GetApiUrlForLocalAccess(default, default).ReturnsForAnyArgs("https://jellyfin.example.com");
        var configuration = Substitute.For<IServerConfigurationManager>();
        configuration.GetConfiguration("network").Returns(new NetworkConfiguration { BaseUrl = "/jf", EnableIPv4 = true });
        var links = new StreamLinks(appHost, configuration, new StreamSigner(new PluginPaths(directory.Path), new ListLogger<StreamSigner>()));

        Assert.StartsWith("http://127.0.0.1:8096/jf/Plugins/YtdlMaterial/Stream/u1?", links.For("u1", StreamVariant.Original), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, true, StreamVariant.Original)]
    [InlineData("original", true, StreamVariant.Original)]
    [InlineData("compatible", true, StreamVariant.Compatible)]
    [InlineData("transcoded", false, StreamVariant.Original)]
    public void Variants_Parse(string? value, bool ok, StreamVariant expected)
    {
        Assert.Equal(ok, StreamLinks.TryParseVariant(value, out var variant));
        Assert.Equal(expected, variant);
    }

    [Theory]
    [InlineData("127.0.0.1", null, true)]
    [InlineData("::1", null, true)]
    [InlineData("::ffff:127.0.0.1", null, true)]
    [InlineData("127.0.0.1", "X-Forwarded-For", false)]
    [InlineData("127.0.0.1", "Forwarded", false)]
    [InlineData("192.168.1.10", null, false)]
    public void TheStreamEndpoint_AnswersOnlyJellyfinItself(string address, string? header, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(address);
        if (header is not null)
        {
            context.Request.Headers[header] = "203.0.113.5";
        }

        Assert.Equal(expected, StreamController.IsLoopbackCaller(context));
    }
}

public class CompatibleSourceTests
{
    [Fact]
    public void SourceIds_AreStableAndDistinctFromTheItem()
    {
        var item = Guid.NewGuid();

        Assert.Equal(CompatibleSourceProvider.SourceIdFor(item), CompatibleSourceProvider.SourceIdFor(item));
        Assert.NotEqual(item.ToString("N"), CompatibleSourceProvider.SourceIdFor(item));
    }

    [Fact]
    public void TheCopy_IsH264AndAac_AtTheOriginalsSize()
    {
        var streams = CompatibleSourceProvider.DescribeStreams(
        [
            new MediaStream { Type = MediaStreamType.Video, Codec = "hevc", Width = 1920, Height = 1080, BitDepth = 10 },
            new MediaStream { Type = MediaStreamType.Audio, Codec = "opus", Channels = 6, Language = "eng" }
        ]);

        var video = streams.Single(stream => stream.Type == MediaStreamType.Video);
        var audio = streams.Single(stream => stream.Type == MediaStreamType.Audio);
        Assert.Equal(("h264", 1920, 1080, 8), (video.Codec, video.Width!.Value, video.Height!.Value, video.BitDepth!.Value));
        Assert.Equal(("aac", 6, "eng"), (audio.Codec, audio.Channels!.Value, audio.Language));
    }

    [Fact]
    public void TheCopy_AssumesAudioUntilProbed_AndHasNoneWhenTheOriginalHasNone()
    {
        Assert.Contains(CompatibleSourceProvider.DescribeStreams([]), stream => stream.Type == MediaStreamType.Audio);
        Assert.DoesNotContain(CompatibleSourceProvider.DescribeStreams([new MediaStream { Type = MediaStreamType.Video, Codec = "vp9" }]), stream => stream.Type == MediaStreamType.Audio);
    }
}

public class PlaybackInfoFilterTests
{
    private static readonly Guid ItemId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static MediaSourceInfo Original(bool direct, bool transcode = true, bool probed = true) => new()
    {
        Id = ItemId.ToString("N"),
        MediaStreams = probed ? [new MediaStream { Type = MediaStreamType.Video, Codec = "hevc" }] : [],
        SupportsDirectPlay = direct,
        SupportsDirectStream = direct,
        SupportsTranscoding = transcode,
        TranscodingUrl = transcode ? "/videos/x/master.m3u8" : null
    };

    private static MediaSourceInfo Copy(bool direct = true) => new()
    {
        Id = CompatibleSourceProvider.SourceIdFor(ItemId),
        SupportsDirectPlay = direct,
        SupportsDirectStream = direct,
        SupportsTranscoding = true
    };

    private static Func<Task<PreparedCopy>> Ready(List<int> calls) => () =>
    {
        calls.Add(1);
        return Task.FromResult(new PreparedCopy(new Uri("http://ytdl/api/stream?uid=x&playback_token=t"), null));
    };

    private static Task<PreparedCopy> Fails() => Task.FromResult(new PreparedCopy(null, "failed"));

    [Fact]
    public async Task AnOriginalThatPlays_IsOfferedAlone_AndNothingIsPrepared()
    {
        var calls = new List<int>();
        var info = new PlaybackInfoResponse { MediaSources = [Original(direct: true), Copy()] };

        await PlaybackInfoFilter.AdjustAsync(info, ItemId, new PluginConfiguration(), Ready(calls));

        Assert.Equal([ItemId.ToString("N")], info.MediaSources.Select(source => source.Id));
        Assert.Empty(calls);
    }

    [Fact]
    public async Task AnOriginalThatDoesNotPlay_GetsTheCopyFirst_OnceItIsReady()
    {
        var calls = new List<int>();
        var info = new PlaybackInfoResponse { MediaSources = [Original(direct: false), Copy()] };

        await PlaybackInfoFilter.AdjustAsync(info, ItemId, new PluginConfiguration { AllowJellyfinTranscoding = true }, Ready(calls));

        Assert.Single(calls);
        Assert.Equal(CompatibleSourceProvider.SourceIdFor(ItemId), info.MediaSources[0].Id);
        Assert.False(info.MediaSources[1].SupportsTranscoding);
        Assert.Null(info.ErrorCode);
    }

    [Fact]
    public async Task AnOriginalJellyfinCouldNotProbe_NeverMakesYtdlMaterialTranscode()
    {
        // A failed probe leaves no streams, so Jellyfin cannot say the client plays the
        // original; that is no reason to transcode the whole file.
        var calls = new List<int>();
        var info = new PlaybackInfoResponse { MediaSources = [Original(direct: false, probed: false), Copy()] };

        await PlaybackInfoFilter.AdjustAsync(info, ItemId, new PluginConfiguration(), Ready(calls));

        Assert.Empty(calls);
        Assert.Equal(PlaybackErrorCode.NoCompatibleStream, info.ErrorCode);
    }

    [Fact]
    public async Task ACopyThatFails_FallsBackToJellyfinTranscoding_WhenAllowed()
    {
        var info = new PlaybackInfoResponse { MediaSources = [Original(direct: false), Copy()] };

        await PlaybackInfoFilter.AdjustAsync(info, ItemId, new PluginConfiguration { AllowJellyfinTranscoding = true }, Fails);

        var only = Assert.Single(info.MediaSources);
        Assert.True(only.SupportsTranscoding);
        Assert.Null(info.ErrorCode);
    }

    [Fact]
    public async Task ACopyThatFails_WithJellyfinTranscodingOff_IsAPlaybackError()
    {
        var info = new PlaybackInfoResponse { MediaSources = [Original(direct: false), Copy()] };

        await PlaybackInfoFilter.AdjustAsync(info, ItemId, new PluginConfiguration(), Fails);

        Assert.Empty(info.MediaSources);
        Assert.Equal(PlaybackErrorCode.NoCompatibleStream, info.ErrorCode);
    }

    [Fact]
    public async Task JellyfinTranscodingOff_StripsTranscodingFromEverySource()
    {
        var info = new PlaybackInfoResponse { MediaSources = [Original(direct: true), Copy()] };

        await PlaybackInfoFilter.AdjustAsync(info, ItemId, new PluginConfiguration(), () => Task.FromResult(new PreparedCopy(null, null)));

        Assert.All(info.MediaSources, source =>
        {
            Assert.False(source.SupportsTranscoding);
            Assert.Null(source.TranscodingUrl);
        });
    }

    [Fact]
    public async Task WithoutACopy_JellyfinTranscodesWhenAllowed()
    {
        var info = new PlaybackInfoResponse { MediaSources = [Original(direct: false)] };

        await PlaybackInfoFilter.AdjustAsync(info, ItemId, new PluginConfiguration { AllowYtdlTranscoding = false, AllowJellyfinTranscoding = true }, Fails);

        Assert.True(Assert.Single(info.MediaSources).SupportsTranscoding);
    }

    [Fact]
    public async Task SwitchedOff_NothingNewPlays()
    {
        var info = new PlaybackInfoResponse { MediaSources = [Original(direct: true)] };

        await PlaybackInfoFilter.AdjustAsync(info, ItemId, new PluginConfiguration { Enabled = false }, Fails);

        Assert.Empty(info.MediaSources);
        Assert.Equal(PlaybackErrorCode.NotAllowed, info.ErrorCode);
    }

    // Another plugin's source for the item is neither the original nor the copy, so whether it
    // plays is not this plugin's to decide.
    [Fact]
    public async Task ASourceThatIsNotThePlugins_IsLeftOffered()
    {
        var calls = new List<int>();
        var other = new MediaSourceInfo { Id = "another-plugins-source", SupportsDirectPlay = false };
        var info = new PlaybackInfoResponse { MediaSources = [other] };

        await PlaybackInfoFilter.AdjustAsync(info, ItemId, new PluginConfiguration(), Ready(calls));

        Assert.Same(other, Assert.Single(info.MediaSources));
        Assert.Null(info.ErrorCode);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task AskingForTheCopyAlone_PreparesIt()
    {
        var calls = new List<int>();
        var info = new PlaybackInfoResponse { MediaSources = [Copy()] };

        await PlaybackInfoFilter.AdjustAsync(info, ItemId, new PluginConfiguration(), Ready(calls));

        Assert.Single(calls);
        Assert.Single(info.MediaSources);
    }
}

public class ItemAccessFilterTests
{
    [Theory]
    [InlineData("Videos/{itemId}/stream", true)]
    [InlineData("Audio/{itemId}/universal", true)]
    [InlineData("Videos/{itemId}/master.m3u8", true)]
    [InlineData("Items/{itemId}/PlaybackInfo", false)]
    [InlineData("Items/{itemId}/Images/{imageType}", false)]
    [InlineData(null, false)]
    public void StreamRoutes(string? template, bool expected)
    {
        Assert.Equal(expected, ItemAccessFilter.IsStreamRoute(template));
    }

    [Theory]
    [InlineData("Videos/{itemId}/master.m3u8", "", true)]
    [InlineData("Videos/{itemId}/main.m3u8", "", true)]
    [InlineData("Videos/{itemId}/hls1/{playlistId}/{segmentId}.{container}", "", true)]
    [InlineData("Videos/{itemId}/stream", "?static=true", false)]
    [InlineData("Videos/{itemId}/stream.{container}", "?static=TRUE", false)]
    [InlineData("Videos/{itemId}/stream.{container}", "", true)]
    [InlineData("Audio/{itemId}/stream", "?static=false", true)]
    [InlineData("Videos/{itemId}/{mediaSourceId}/Subtitles/{index}/Stream.{routeFormat}", "", false)]
    [InlineData("", "", false)]
    [InlineData(null, "", false)]
    public void TranscodingRequests(string? template, string query, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString(query);

        Assert.Equal(expected, ItemAccessFilter.IsTranscodingRequest(template, context.Request));
    }
}

public class PlaybackPreparerTests
{
    private static readonly string Token = new('t', 43);

    private static FakeYtdlClient Server(Func<int, HttpStatusCode> headStatus, List<int>? links = null)
    {
        var client = new FakeYtdlClient();
        var heads = 0;
        client.Json["POST createPlaybackLink"] = (_, body) =>
        {
            links?.Add(1);
            return FakeYtdlClient.Parse("{\"uid\":\"" + body.GetProperty("uid").GetString() + "\",\"expires_at\":" + DateTimeOffset.UtcNow.AddHours(6).ToUnixTimeMilliseconds()
                + ",\"stream_path\":\"/api/stream?uid=" + body.GetProperty("uid").GetString() + "&playback_token=" + Token + "\",\"transcode\":true}");
        };
        client.Stream = (_, _) =>
        {
            var response = new HttpResponseMessage(headStatus(++heads));
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
            }

            return response;
        };
        return client;
    }

    [Fact]
    public async Task WaitsOutNotReady_ThenHandsTheLinkOver()
    {
        var client = Server(n => n <= 2 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        var preparer = new PlaybackPreparer(client, new ListLogger<PlaybackPreparer>());

        var prepared = await preparer.PrepareAsync(Connections.Default(), "u1", "alice", TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.NotNull(prepared.Link);
        Assert.Equal(3, client.Streams.Count);
        Assert.All(client.Streams, stream => Assert.False(stream.Authenticated));
        Assert.Contains(client.Calls, call => call.Path == "createPlaybackLink" && call.Library == "alice" && call.Body.Contains("\"transcode\":true", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GivesUpAtTheTimeout()
    {
        var preparer = new PlaybackPreparer(Server(_ => HttpStatusCode.ServiceUnavailable), new ListLogger<PlaybackPreparer>());

        var prepared = await preparer.PrepareAsync(Connections.Default(), "u1", null, TimeSpan.FromMilliseconds(1500), CancellationToken.None);

        Assert.Null(prepared.Link);
        Assert.Contains("timeout", prepared.Problem, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AFailedCopy_IsReported()
    {
        var preparer = new PlaybackPreparer(Server(_ => HttpStatusCode.InternalServerError), new ListLogger<PlaybackPreparer>());

        Assert.Null((await preparer.PrepareAsync(Connections.Default(), "u1", null, TimeSpan.FromSeconds(5), CancellationToken.None)).Link);
    }

    [Fact]
    public async Task ALinkYtdlMaterialForgot_IsReplacedOnce()
    {
        var links = new List<int>();
        var preparer = new PlaybackPreparer(Server(n => n == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK, links), new ListLogger<PlaybackPreparer>());

        var prepared = await preparer.PrepareAsync(Connections.Default(), "u1", null, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.NotNull(prepared.Link);
        Assert.Equal(2, links.Count);
    }

    [Fact]
    public async Task Links_AreReusedUntilTheyNearExpiry()
    {
        var links = new List<int>();
        var preparer = new PlaybackPreparer(Server(_ => HttpStatusCode.OK, links), new ListLogger<PlaybackPreparer>());

        await preparer.PrepareAsync(Connections.Default(), "u1", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        await preparer.PrepareAsync(Connections.Default(), "u1", null, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Single(links);
    }

    [Fact]
    public async Task AnUnexpectedAnswer_IsReported_AndItsLinkIsNotReused()
    {
        var links = new List<int>();
        var preparer = new PlaybackPreparer(Server(_ => HttpStatusCode.NotFound, links), new ListLogger<PlaybackPreparer>());

        var prepared = await preparer.PrepareAsync(Connections.Default(), "u1", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        await preparer.PrepareAsync(Connections.Default(), "u1", null, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Null(prepared.Link);
        Assert.Equal("ytdl-material answered HTTP 404 for its copy.", prepared.Problem);
        Assert.Equal(2, links.Count);
    }

    [Fact]
    public async Task NoLinkFromYtdlMaterial_IsReportedNotThrown()
    {
        var client = new FakeYtdlClient();
        client.Json["POST createPlaybackLink"] = (_, _) => throw new YtdlConnectionException("ytdl-material could not be reached.", null);
        var preparer = new PlaybackPreparer(client, new ListLogger<PlaybackPreparer>());

        var prepared = await preparer.PrepareAsync(Connections.Default(), "u1", null, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Null(prepared.Link);
        Assert.Equal("ytdl-material could not be reached.", prepared.Problem);
        Assert.Empty(client.Streams);
    }

    [Fact]
    public async Task ACopyThatCannotBeChecked_IsReportedNotThrown()
    {
        var client = Server(_ => HttpStatusCode.OK);
        client.Stream = (_, _) => throw new YtdlConnectionException("ytdl-material stopped answering.", null);
        var preparer = new PlaybackPreparer(client, new ListLogger<PlaybackPreparer>());

        var prepared = await preparer.PrepareAsync(Connections.Default(), "u1", null, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Null(prepared.Link);
        Assert.Equal("ytdl-material stopped answering.", prepared.Problem);
    }

    // ytdl-material holds a bounded number of playback links and answers 503 while they are all
    // in use, so a full pool is waited out rather than reported straight away.
    [Fact]
    public async Task AFullLinkPool_IsWaitedOut()
    {
        var client = Server(_ => HttpStatusCode.OK);
        var answer = client.Json["POST createPlaybackLink"];
        var asked = 0;
        client.Json["POST createPlaybackLink"] = (library, body) => ++asked == 1
            ? throw new YtdlApiException(HttpStatusCode.ServiceUnavailable, "no playback links to spare")
            : answer(library, body);
        var preparer = new PlaybackPreparer(client, new ListLogger<PlaybackPreparer>());

        var prepared = await preparer.PrepareAsync(Connections.Default(), "u1", null, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.NotNull(prepared.Link);
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task ALinkPoolStillFullAtTheTimeout_IsReported()
    {
        var client = new FakeYtdlClient();
        client.Json["POST createPlaybackLink"] = (_, _) => throw new YtdlApiException(HttpStatusCode.ServiceUnavailable, "no playback links to spare");
        var preparer = new PlaybackPreparer(client, new ListLogger<PlaybackPreparer>());

        var prepared = await preparer.PrepareAsync(Connections.Default(), "u1", null, TimeSpan.Zero, CancellationToken.None);

        Assert.Null(prepared.Link);
        Assert.Equal("no playback links to spare", prepared.Problem);
        Assert.Single(client.Calls);
        Assert.Empty(client.Streams);
    }
}
