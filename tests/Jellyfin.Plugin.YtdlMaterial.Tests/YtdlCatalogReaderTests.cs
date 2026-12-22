using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;

namespace Jellyfin.Plugin.YtdlMaterial.Tests;

public class YtdlCatalogReaderTests
{
    private const string MultiUserConfig = "{\"success\":true,\"config_file\":{\"YtdlMaterial\":{\"Advanced\":{\"multi_user_mode\":true}}}}";
    private const string SingleUserConfig = "{\"success\":true,\"config_file\":{\"YtdlMaterial\":{\"Advanced\":{\"multi_user_mode\":false}}}}";

    private static string Files(IEnumerable<string> uids, string? owner, int count)
        => JsonSerializer.Serialize(new { files = uids.Select(uid => new { uid, user_uid = owner, title = uid }), file_count = count });

    private static FakeYtdlClient Server(string config, Func<string?, int, string> files)
    {
        var client = new FakeYtdlClient();
        client.Json["GET config"] = (_, _) => FakeYtdlClient.Parse(config);
        client.Json["GET versionInfo"] = (_, _) => FakeYtdlClient.Parse("{\"version_info\":{\"version\":\"1.3.7\"}}");
        client.Json["POST getUsers"] = (_, _) => FakeYtdlClient.Parse("{\"users\":[{\"uid\":\"alice\",\"name\":\"alice\"},{\"uid\":\"bob\",\"name\":\"bob\",\"library_shared\":true}]}");
        client.Json["POST getAllFiles"] = (library, body) => FakeYtdlClient.Parse(files(library, body.GetProperty("range")[0].GetInt32()));
        client.Json["POST getPlaylists"] = (library, _) => FakeYtdlClient.Parse("{\"playlists\":[{\"id\":\"p-" + library + "\",\"name\":\"Mix\",\"uids\":[]}]}");
        client.Json["POST getSubscriptions"] = (library, _) => FakeYtdlClient.Parse("{\"subscriptions\":[{\"id\":\"s-" + library + "\",\"name\":\"Chan\"}]}");
        return client;
    }

    [Fact]
    public async Task MultiUser_ReadsEveryAccountAsThatAccount()
    {
        var client = Server(MultiUserConfig, (library, _) => Files([library + "-1", library + "-2"], library, 2));
        var reader = new YtdlCatalogReader(client, new ListLogger<YtdlCatalogReader>());

        var catalog = await reader.ReadAsync(Connections.Default(), CancellationToken.None);

        Assert.True(catalog.MultiUser);
        Assert.Equal(["alice", "bob"], catalog.Users.Select(user => user.Uid));
        Assert.Equal(["alice-1", "alice-2", "bob-1", "bob-2"], catalog.Files.Select(file => file.Uid).Order());
        Assert.Equal(["p-alice", "p-bob"], catalog.Playlists.Select(playlist => playlist.Id));
        Assert.Equal(["alice", "bob"], catalog.Subscriptions.Select(sub => sub.Owner));
        Assert.All(client.Calls.Where(call => call.Path == "getAllFiles"), call => Assert.Contains(call.Library, new[] { "alice", "bob" }));
    }

    [Fact]
    public async Task SingleUser_ReadsOneLibraryWithNoOwners()
    {
        var client = Server(SingleUserConfig, (_, _) => Files(["a"], "leftover-owner", 1));
        var reader = new YtdlCatalogReader(client, new ListLogger<YtdlCatalogReader>());

        var catalog = await reader.ReadAsync(Connections.Default(), CancellationToken.None);

        Assert.False(catalog.MultiUser);
        Assert.Empty(catalog.Users);
        Assert.Null(Assert.Single(catalog.Files).Owner);
        Assert.DoesNotContain(client.Calls, call => call.Path == "getUsers");
        Assert.All(client.Calls, call => Assert.Null(call.Library));
    }

    [Fact]
    public async Task Files_ArePagedUntilTheCountIsReached()
    {
        var all = Enumerable.Range(0, 600).Select(i => "f" + i.ToString("D4")).ToArray();
        var client = Server(SingleUserConfig, (_, start) => Files(all.Skip(start).Take(YtdlCatalogReader.PageSize), null, all.Length));
        var reader = new YtdlCatalogReader(client, new ListLogger<YtdlCatalogReader>());

        var catalog = await reader.ReadAsync(Connections.Default(), CancellationToken.None);

        Assert.Equal(600, catalog.Files.Count);
        Assert.Equal(3, client.Calls.Count(call => call.Path == "getAllFiles"));
        Assert.All(client.Calls.Where(call => call.Path == "getAllFiles"), call => Assert.Contains("\"by\":\"uid\"", call.Body, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACountThatMovesDuringTheRead_IsReadAgain()
    {
        // The first read counts a file that was removed before its page was read; the second
        // read finds the count and the pages agreeing.
        var reads = 0;
        var client = Server(SingleUserConfig, (_, _) => Files(["a", "b"], null, ++reads == 1 ? 3 : 2));
        var reader = new YtdlCatalogReader(client, new ListLogger<YtdlCatalogReader>());

        var catalog = await reader.ReadAsync(Connections.Default(), CancellationToken.None);

        Assert.Equal(2, catalog.Files.Count);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task ACountThatMovesBetweenPages_IsReadAgain()
    {
        // A file is removed after the first page of the first read, so the pages that follow
        // may have shifted past one that was never seen.
        var all = Enumerable.Range(0, 600).Select(i => "f" + i.ToString("D4")).ToArray();
        var pages = 0;
        var client = Server(SingleUserConfig, (_, start) =>
        {
            var current = ++pages == 1 ? all : all[1..];
            return Files(current.Skip(start).Take(YtdlCatalogReader.PageSize), null, current.Length);
        });
        var reader = new YtdlCatalogReader(client, new ListLogger<YtdlCatalogReader>());

        var catalog = await reader.ReadAsync(Connections.Default(), CancellationToken.None);

        Assert.Equal(all[1..], catalog.Files.Select(file => file.Uid).Order());
        Assert.Equal(2, client.Calls.Count(call => call.Path == "getAllFiles" && call.Body.Contains("[0,", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ALibraryThatNeverHoldsStill_FailsRatherThanReturningPart()
    {
        var client = Server(SingleUserConfig, (_, _) => Files(["a"], null, 5));
        var reader = new YtdlCatalogReader(client, new ListLogger<YtdlCatalogReader>());

        var error = await Assert.ThrowsAsync<YtdlApiException>(() => reader.ReadAsync(Connections.Default(), CancellationToken.None));
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
    }

    [Fact]
    public async Task AnAnswerWithoutItsList_FailsRatherThanReadingAsEmpty()
    {
        var client = Server(MultiUserConfig, (library, _) => Files([library + "-1"], library, 1));
        client.Json["POST getSubscriptions"] = (_, _) => FakeYtdlClient.Parse("{\"success\":false}");
        var reader = new YtdlCatalogReader(client, new ListLogger<YtdlCatalogReader>());

        await Assert.ThrowsAsync<YtdlApiException>(() => reader.ReadAsync(Connections.Default(), CancellationToken.None));
    }

    [Fact]
    public async Task AFailureOnAnyAccount_FailsTheWholeRead()
    {
        var client = Server(MultiUserConfig, (library, _) => library == "bob"
            ? throw new YtdlConnectionException("down", null)
            : Files(["a"], library, 1));
        var reader = new YtdlCatalogReader(client, new ListLogger<YtdlCatalogReader>());

        await Assert.ThrowsAsync<YtdlConnectionException>(() => reader.ReadAsync(Connections.Default(), CancellationToken.None));
    }

    [Fact]
    public async Task ServerInfo_ProvesTheKeyIsTheAdminKey()
    {
        var client = Server(MultiUserConfig, (_, _) => Files([], null, 0));
        client.Json["POST getUsers"] = (_, _) => throw new YtdlApiException(HttpStatusCode.Forbidden, "Administrator access required");
        var reader = new YtdlCatalogReader(client, new ListLogger<YtdlCatalogReader>());

        await Assert.ThrowsAsync<YtdlApiException>(() => reader.GetServerInfoAsync(Connections.Default(), CancellationToken.None));
    }

    [Fact]
    public async Task ServerInfo_ReadsVersionAndMode()
    {
        var reader = new YtdlCatalogReader(Server(SingleUserConfig, (_, _) => Files([], null, 0)), new ListLogger<YtdlCatalogReader>());

        var info = await reader.GetServerInfoAsync(Connections.Default(), CancellationToken.None);

        Assert.Equal(new YtdlServerInfo("1.3.7", false), info);
    }

    // A profile token reads a configuration without success, which is how a key that is not
    // the server admin key shows itself on a single-user server.
    [Fact]
    public async Task ServerInfo_NoConfigurationMeansTheWrongKey()
    {
        var client = Server("{\"success\":false}", (_, _) => Files([], null, 0));
        var reader = new YtdlCatalogReader(client, new ListLogger<YtdlCatalogReader>());

        var error = await Assert.ThrowsAsync<YtdlApiException>(() => reader.GetServerInfoAsync(Connections.Default(), CancellationToken.None));

        Assert.Contains("server admin API key", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServerInfo_AnOlderServerWithoutVersionInfoStillConnects()
    {
        var client = Server(SingleUserConfig, (_, _) => Files([], null, 0));
        client.Json.Remove("GET versionInfo");
        var reader = new YtdlCatalogReader(client, new ListLogger<YtdlCatalogReader>());

        var info = await reader.GetServerInfoAsync(Connections.Default(), CancellationToken.None);

        Assert.Equal(new YtdlServerInfo(null, false), info);
    }

    // A file on two pages means the order moved under the read; the pass starts again rather
    // than keeping a list with something counted twice and something else missed.
    [Fact]
    public async Task AFileSeenOnTwoPages_ReadsTheLibraryAgain()
    {
        var all = Enumerable.Range(0, 400).Select(i => "f" + i.ToString("D4")).ToArray();
        var passes = 0;
        var client = Server(SingleUserConfig, (_, start) =>
        {
            if (start == 0)
            {
                passes++;
            }

            // On the first pass the second page starts one file early, as it would if a file
            // ahead of it had been removed between the two requests.
            var from = passes == 1 && start > 0 ? start - 1 : start;
            return Files(all.Skip(from).Take(YtdlCatalogReader.PageSize), null, all.Length);
        });
        var reader = new YtdlCatalogReader(client, new ListLogger<YtdlCatalogReader>());

        var catalog = await reader.ReadAsync(Connections.Default(), CancellationToken.None);

        Assert.Equal(400, catalog.Files.Count);
        Assert.Equal(2, passes);
    }

    [Fact]
    public async Task LibraryHash_IsNullOnServersWithoutIt()
    {
        var client = Server(SingleUserConfig, (_, _) => Files([], null, 0));
        var reader = new YtdlCatalogReader(client, new ListLogger<YtdlCatalogReader>());

        Assert.Null(await reader.GetLibraryHashAsync(Connections.Default(), CancellationToken.None));

        client.Json["GET getLibraryHash"] = (_, _) => FakeYtdlClient.Parse("{\"hash\":\"abc\"}");
        Assert.Equal("abc", await reader.GetLibraryHashAsync(Connections.Default(), CancellationToken.None));
    }
}
