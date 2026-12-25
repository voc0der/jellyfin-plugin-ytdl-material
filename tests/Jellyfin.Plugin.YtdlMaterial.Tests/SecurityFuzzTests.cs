using System.Globalization;
using System.Net;
using System.Text;
using Jellyfin.Plugin.YtdlMaterial.Api;
using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Playback;
using Jellyfin.Plugin.YtdlMaterial.Security;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.YtdlMaterial.Tests;

/// <summary>
/// Mutation fuzzing of what stands between a stranger and ytdl-material: the stream endpoint asks
/// for no login, and behind it the plugin holds the admin key.
/// </summary>
/// <remarks>
/// The unit tests check one example of each attack. A check that refuses those and accepts a
/// variation passes all of them. See <see cref="FuzzCampaign"/> for seeds and replay.
/// </remarks>
[Collection("PluginInstance")]
[Trait("Category", "Fuzz")]
public sealed class SecurityFuzzTests : IDisposable
{
    private const string Uid = "dQw4w9WgXcQ-1";

    private static readonly string[] Variants = ["original", "compatible", "", "Original", "nonsense", "0", "original\n"];

    private static readonly string[] Addresses =
        ["127.0.0.1", "127.8.9.10", "::1", "::ffff:127.0.0.1", "192.168.1.5", "10.0.0.1", "203.0.113.7", "::ffff:192.168.1.5", "fe80::1", "0.0.0.0", "::", "128.0.0.1", "::127.0.0.1"];

    private static readonly string[] Headers =
        ["X-Forwarded-For", "x-forwarded-for", "X-FORWARDED-HOST", "X-Forwarded-Proto", "X-Original-For", "Forwarded", "forwarded", "X-Real-IP", "Accept", "User-Agent", "Range"];

    private readonly ITestOutputHelper _output;
    private readonly TempDirectory _directory = new();
    private readonly FakeYtdlClient _client = new();
    private readonly SyncStateStore _store;
    private readonly StreamSigner _signer;

    public SecurityFuzzTests(ITestOutputHelper output)
    {
        _output = output;
        var paths = new PluginPaths(_directory.Path);
        _store = new SyncStateStore(paths, new ListLogger<SyncStateStore>());
        _signer = new StreamSigner(paths, new ListLogger<StreamSigner>());
        var state = _store.Load();
        state.Items[Uid] = new ItemRecord { ItemId = Guid.NewGuid(), Owner = "alice" };
        state.Items["other"] = new ItemRecord { ItemId = Guid.NewGuid(), Owner = "bob" };
        _store.Save(state);
        PluginTestHost.WithConfiguration(new PluginConfiguration { YtdlUrl = "http://ytdl:17442", AdminApiKey = "ytdl_admin_test" });
    }

    public sealed record StreamCall(string Uid, string Variant, string Signature, string Address, string? Header);

    public void Dispose() => _directory.Dispose();

    /// <summary>
    /// Only Jellyfin itself, with the link this plugin signed for that file and that variant, gets
    /// anything. Everyone else gets the same 404, and ytdl-material never hears of them.
    /// </summary>
    [Fact]
    public Task Only_jellyfin_with_a_signed_link_streams_anything()
    {
        string[] signatures = [_signer.Sign(StreamVariant.Original, Uid), _signer.Sign(StreamVariant.Compatible, Uid), _signer.Sign(StreamVariant.Original, "other")];
        return new FuzzCampaign(_output).Run(
            "stream-link",
            (random, iteration) => new StreamCall(
                random.Next(3) > 0 ? Uid : FuzzInputs.Text(random, iteration, Uid, "other"),
                FuzzInputs.Pick(random, Variants),
                random.Next(3) > 0 ? FuzzInputs.Pick(random, signatures) : FuzzInputs.Text(random, iteration, signatures),
                random.Next(2) > 0 ? "127.0.0.1" : FuzzInputs.Pick(random, Addresses),
                random.Next(3) > 0 ? null : FuzzInputs.Pick(random, Headers)),
            async call =>
            {
                _client.Streams.Clear();
                _client.Calls.Clear();
                var context = new DefaultHttpContext();
                context.Connection.RemoteIpAddress = IPAddress.Parse(call.Address);
                context.Response.Body = new MemoryStream();
                if (call.Header is not null)
                {
                    context.Request.Headers[call.Header] = "127.0.0.1";
                }

                var controller = new StreamController(_store, _signer, new PlaybackPreparer(_client, new ListLogger<PlaybackPreparer>()), _client, new YtdlSecretSource(_ => null, _ => string.Empty), new ListLogger<StreamController>())
                {
                    ControllerContext = new ControllerContext { HttpContext = context }
                };
                var result = await controller.GetStream(call.Uid, call.Variant, call.Signature).ConfigureAwait(false);

                // Worked out again from the promise, not from the code that keeps it.
                var local = call.Address is "::1" || call.Address.StartsWith("127.", StringComparison.Ordinal) || call.Address.StartsWith("::ffff:127.", StringComparison.Ordinal);
                var proxied = call.Header is not (null or "Accept" or "User-Agent" or "Range");
                var signed = (call.Uid, call.Variant, Array.IndexOf(signatures, call.Signature)) is (Uid, "original" or "", 0) or (Uid, "compatible", 1) or ("other", "original" or "", 2);
                if (local && !proxied && signed)
                {
                    Assert.IsNotType<NotFoundResult>(result);
                    return;
                }

                Assert.IsType<NotFoundResult>(result);
                Assert.Empty(_client.Streams);
                Assert.Empty(_client.Calls);
            });
    }

    /// <summary>
    /// A playback link is one ytdl-material answered with. Whatever it says, what is fetched is that
    /// file, with a plain token, from the configured server.
    /// </summary>
    [Fact]
    public Task A_playback_link_leads_to_its_own_file_on_the_configured_server()
    {
        var connection = YtdlConnection.Create("http://ytdl:17442/base", "ytdl_admin_test");
        var token = new string('t', 43);
        string[] links =
        [
            $"/api/stream?uid={Uid}&playback_token={token}", $"/api/stream?playback_token={token}&uid={Uid}", $"/api/stream?uid=other&playback_token={token}",
            $"/api/stream?uid={Uid}&uid=other&playback_token={token}", $"/api/stream?uid={Uid}&playback_token={token}%26uid%3Dother", $"//evil.test/api/stream?uid={Uid}&playback_token={token}",
            $"/api/stream?uid={Uid}&playback_token={token}#", $"/api/stream/../admin?uid={Uid}&playback_token={token}", $"/api/stream?uid={Uid}&playback_token={token}&library=bob",
        ];
        Assert.NotNull(connection.BuildPlaybackLink(links[0], Uid));

        return new FuzzCampaign(_output).Run("playback-link", (random, iteration) => FuzzInputs.Text(random, iteration, links), link =>
        {
            if (connection.BuildPlaybackLink(link, Uid) is not { } url)
            {
                return;
            }

            Assert.Equal("http://ytdl:17442/base/api/stream", url.GetLeftPart(UriPartial.Path));
            Assert.Empty(url.UserInfo);
            Assert.Empty(url.Fragment);
            Assert.Matches($"^\\?uid={Uid}&playback_token=[A-Za-z0-9_-]{{16,128}}\\z", url.Query);
        });
    }

    /// <summary>Whatever a path or value holds, the admin key only ever goes to the configured server's API.</summary>
    [Fact]
    public Task Requests_never_leave_the_api_root()
    {
        string[] servers = ["http://ytdl:17442", "https://ytdl.test/base/", "http://10.0.0.2:17442/api"];
        return new FuzzCampaign(_output).Run(
            "api-url",
            (random, iteration) => (Path: FuzzInputs.Text(random, iteration, "stream", "thumbnail/x.jpg", "getAllFiles"), Value: FuzzInputs.Text(random, iteration)),
            input =>
            {
                foreach (var server in servers)
                {
                    var connection = YtdlConnection.Create(server, "ytdl_admin_test");
                    Uri url;
                    try
                    {
                        url = connection.Build(input.Path, [new("uid", input.Value)]);
                    }
                    catch (Exception error) when (error is YtdlConfigurationException or UriFormatException)
                    {
                        continue;
                    }

                    Assert.Equal(connection.ApiRoot.GetLeftPart(UriPartial.Authority), url.GetLeftPart(UriPartial.Authority));
                    Assert.StartsWith(connection.ApiRoot.AbsolutePath, url.AbsolutePath, StringComparison.Ordinal);
                    Assert.DoesNotContain("..", url.AbsolutePath.Split('/'));
                    Assert.StartsWith("?uid=", url.Query, StringComparison.Ordinal);
                    Assert.DoesNotContain('&', url.Query);
                }
            });
    }

    /// <summary>A sanitized value cannot start a new log entry or hide part of one, whatever it holds.</summary>
    [Fact]
    public Task Log_values_cannot_forge_or_disguise_an_entry()
        => new FuzzCampaign(_output).Run("log-sanitizer", (random, iteration) => FuzzInputs.Text(random, iteration), value =>
        {
            var logged = LogSanitizer.ForLog(value);

            Assert.NotEmpty(logged);
            Assert.True(logged.Length <= 256 + 3, $"{logged.Length} characters were logged");
            foreach (var rune in logged.EnumerateRunes())
            {
                var category = Rune.GetUnicodeCategory(rune);
                Assert.False(
                    category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator,
                    $"U+{rune.Value:X4} ({category}) survived sanitizing");
            }
        });
}
