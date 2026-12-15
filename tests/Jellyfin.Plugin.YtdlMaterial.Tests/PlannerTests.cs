using Jellyfin.Plugin.YtdlMaterial.Catalog;
using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;

namespace Jellyfin.Plugin.YtdlMaterial.Tests;

public class CatalogPlannerTests
{
    private static readonly ImportOptions Everything = new(true, true, true, true, true, true, false);

    private static YtdlFile File(string uid, string? owner = "alice", string? sub = null, bool audio = false, bool shortVideo = false, string? upload = null, long? registered = null) => new()
    {
        Uid = uid,
        Owner = owner,
        Title = uid,
        SubscriptionId = sub,
        IsAudio = audio,
        IsShort = shortVideo,
        UploadDate = upload is null ? null : DateTime.Parse(upload, System.Globalization.CultureInfo.InvariantCulture),
        Registered = registered is null ? null : DateTimeOffset.FromUnixTimeSeconds(registered.Value).UtcDateTime
    };

    private static YtdlCatalog Catalog(IEnumerable<YtdlFile> files, IEnumerable<YtdlPlaylist>? playlists = null, IEnumerable<YtdlSubscription>? subscriptions = null)
        => new(true, [new YtdlUser("alice", "alice", false), new YtdlUser("bob", "bob", true)], files.ToArray(), (playlists ?? []).ToArray(), (subscriptions ?? []).ToArray());

    [Fact]
    public void Options_ComeFromTheSettings()
    {
        var options = ImportOptions.From(new PluginConfiguration());

        Assert.Equal(new ImportOptions(true, true, true, true, false, true, false), options);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void AudioIsKeptToPlaylists_OnlyWhileAudioIsImported(bool importAudio, bool onlyInPlaylists, bool expected)
    {
        var options = ImportOptions.From(new PluginConfiguration { ImportAudio = importAudio, AudioOnlyInPlaylists = onlyInPlaylists });

        Assert.Equal(expected, options.AudioOnlyInPlaylists);
        Assert.Equal(expected, options.InPlaylistsOnly(File("a", audio: true)));
        Assert.False(options.InPlaylistsOnly(File("v")));
    }

    [Fact]
    public void AudioKeptToPlaylists_IsImportedOnlyWhenAPlaylistHoldsIt()
    {
        var catalog = Catalog(
            [File("v"), File("loose", audio: true), File("listed", audio: true), File("channel", sub: "c", audio: true)],
            playlists: [new YtdlPlaylist("p", "alice", "Songs", ["listed", "v"], null)],
            subscriptions: [new YtdlSubscription("c", "alice", "Chan", false)]);

        string[] Uids(ImportOptions options) => CatalogPlanner.Plan(catalog, options).Files.Select(file => file.Uid).ToArray();

        // A song in no playlist could not be reached, so only the library takes it.
        Assert.Equal(["channel", "listed", "v"], Uids(Everything with { AudioOnlyInPlaylists = true }));
        Assert.Equal(["channel", "listed", "loose", "v"], Uids(Everything));
        Assert.Equal(["listed", "v"], CatalogPlanner.Plan(catalog, Everything with { AudioOnlyInPlaylists = true }).Playlists.Single(playlist => playlist.Name == "Songs").Uids);
    }

    [Fact]
    public void EachSourceImportsItsOwnFiles()
    {
        var catalog = Catalog(
            [File("standalone"), File("channel", sub: "c"), File("playlistsub", sub: "p"), File("orphan", sub: "gone")],
            subscriptions: [new YtdlSubscription("c", "alice", "Chan", false), new YtdlSubscription("p", "alice", "List", true)]);

        string[] Uids(ImportOptions options) => CatalogPlanner.Plan(catalog, options).Files.Select(file => file.Uid).ToArray();

        Assert.Equal(["channel", "orphan", "playlistsub", "standalone"], Uids(Everything));
        Assert.Equal(["orphan", "standalone"], Uids(Everything with { Channels = false, Subscriptions = false }));
        Assert.Equal(["channel"], Uids(Everything with { Standalone = false, Subscriptions = false }));
        Assert.Equal(["playlistsub"], Uids(Everything with { Standalone = false, Channels = false }));
    }

    [Fact]
    public void APlaylistBringsInItsFiles_EvenWhenTheirOwnSourceIsOff()
    {
        var catalog = Catalog([File("a"), File("b")], playlists: [new YtdlPlaylist("p", "alice", "Mix", ["b"], null)]);

        var plan = CatalogPlanner.Plan(catalog, Everything with { Standalone = false });

        Assert.Equal(["b"], plan.Files.Select(file => file.Uid));
        Assert.Equal(["b"], Assert.Single(plan.Playlists).Uids);
    }

    [Fact]
    public void AudioAndShorts_AreLeftOutEverywhereUnlessOn()
    {
        var catalog = Catalog([File("v"), File("a", audio: true), File("s", shortVideo: true)], playlists: [new YtdlPlaylist("p", "alice", "Mix", ["a", "s", "v"], null)]);

        var plan = CatalogPlanner.Plan(catalog, Everything with { Audio = false, Shorts = false });

        Assert.Equal(["v"], plan.Files.Select(file => file.Uid));
        Assert.Equal(["v"], plan.Playlists.Single().Uids);
    }

    [Fact]
    public void APlaylistOnlyEverNamesItsOwnAccountsFiles()
    {
        var catalog = Catalog([File("mine"), File("theirs", owner: "bob")], playlists: [new YtdlPlaylist("p", "alice", "Mix", ["theirs", "mine"], "theirs")]);

        var playlist = CatalogPlanner.Plan(catalog, Everything).Playlists.Single();

        Assert.Equal(["mine"], playlist.Uids);
        Assert.Equal("mine", playlist.CoverFileUid);
    }

    [Fact]
    public void PlaylistsKeepYtdlMaterialsOrder_AndDuplicates()
    {
        var catalog = Catalog([File("a"), File("b"), File("c")], playlists: [new YtdlPlaylist("p", "alice", "Mix", ["c", "a", "b", "a"], null)]);

        Assert.Equal(["c", "a", "b", "a"], CatalogPlanner.Plan(catalog, Everything).Playlists.Single().Uids);
    }

    [Fact]
    public void ChannelsReadNewestFirst_PlaylistSubscriptionsInDownloadOrder()
    {
        var catalog = Catalog(
            [
                File("old", sub: "c", upload: "2024-01-01"),
                File("new", sub: "c", upload: "2026-01-01"),
                File("second", sub: "p", registered: 2000),
                File("first", sub: "p", registered: 1000)
            ],
            subscriptions: [new YtdlSubscription("c", "alice", "Chan", false), new YtdlSubscription("p", "alice", "List", true)]);

        var plan = CatalogPlanner.Plan(catalog, Everything);

        var channel = plan.Playlists.Single(playlist => playlist.Source == PlaylistSource.Channel);
        var subscription = plan.Playlists.Single(playlist => playlist.Source == PlaylistSource.Subscription);
        Assert.Equal(["new", "old"], channel.Uids);
        Assert.Equal(["first", "second"], subscription.Uids);
        Assert.Equal("c", channel.SubscriptionId);
        Assert.Equal("channel:alice:c", channel.Key);
        Assert.Equal("subscription:alice:p", subscription.Key);
    }

    [Fact]
    public void AFileInSeveralSourcesIsOneFile()
    {
        var catalog = Catalog(
            [File("shared", sub: "c")],
            playlists: [new YtdlPlaylist("p1", "alice", "One", ["shared"], null), new YtdlPlaylist("p2", "alice", "Two", ["shared"], null)],
            subscriptions: [new YtdlSubscription("c", "alice", "Chan", false)]);

        var plan = CatalogPlanner.Plan(catalog, Everything);

        Assert.Single(plan.Files);
        Assert.Equal(3, plan.Playlists.Count);
        Assert.All(plan.Playlists, playlist => Assert.Equal(["shared"], playlist.Uids));
    }
}

public class AccessPlannerTests
{
    private static readonly YtdlUser[] Accounts =
    [
        new("alice", "Alice", false),
        new("bob-uid", "bob", true),
        new("carol", "carol", false)
    ];

    [Theory]
    [InlineData("alice", "alice")]
    [InlineData("ALICE", "alice")]
    [InlineData("Bob", "bob-uid")]
    [InlineData("bob-uid", "bob-uid")]
    [InlineData("dave", null)]
    [InlineData("", null)]
    public void Match_ByUserNameThenByAccountId(string userName, string? expected)
    {
        Assert.Equal(expected, AccessPlanner.Match(userName, Accounts));
    }

    [Fact]
    public void Match_NeverGuessesBetweenTwoAccounts()
    {
        YtdlUser[] twins = [new("u1", "sam", false), new("u2", "SAM", false)];

        Assert.Null(AccessPlanner.Match("sam", twins));
    }

    [Fact]
    public void Access_OwnPlusShared_AndNothingForStrangers()
    {
        Assert.Equal(["alice", "bob-uid"], AccessPlanner.For("alice", Accounts).VisibleOwners.Order());
        Assert.Equal(["bob-uid"], AccessPlanner.For("bob", Accounts).VisibleOwners.Order());
        Assert.Empty(AccessPlanner.For("dave", Accounts).VisibleOwners);
        Assert.Null(AccessPlanner.For("dave", Accounts).MatchedAccount);
    }

    [Fact]
    public void BlockedTags_KeepTheAdministratorsAndBlockEveryoneElses()
    {
        var access = AccessPlanner.For("bob", Accounts);

        var blocked = AccessPlanner.BlockedTags(["Horror", "ytdl-material:stale"], ["alice", "bob-uid", "carol"], access, filtering: true);

        Assert.Equal(["Horror", "ytdl-material:alice", "ytdl-material:carol"], blocked);
    }

    [Fact]
    public void BlockedTags_WithFilteringOffTakeOnlyThisPluginsOut()
    {
        var blocked = AccessPlanner.BlockedTags(["Horror", "ytdl-material:alice"], ["alice"], AccessPlanner.For("dave", Accounts), filtering: false);

        Assert.Equal(["Horror"], blocked);
    }

    [Fact]
    public void Access_ChosenToSeeEverything_SeesEveryAccount_AndKeepsTheirOwn()
    {
        var bob = AccessPlanner.For("bob", Accounts, showAll: true);
        var dave = AccessPlanner.For("dave", Accounts, showAll: true);

        Assert.True(bob.SeesAll);
        Assert.Equal("bob-uid", bob.MatchedAccount);
        Assert.True(bob.Sees("alice"));
        Assert.True(dave.Sees("someone-new"));
        Assert.Null(dave.MatchedAccount);
        Assert.False(AccessPlanner.For("bob", Accounts).Sees("alice"));
    }

    [Fact]
    public void BlockedTags_ChosenToSeeEverything_TakeOnlyThisPluginsOut()
    {
        var blocked = AccessPlanner.BlockedTags(["Horror", "ytdl-material:alice"], ["alice", "bob-uid", "carol"], AccessPlanner.For("dave", Accounts, showAll: true), filtering: true);

        Assert.Equal(["Horror"], blocked);
    }

    [Fact]
    public void BlockedTags_AnUnmatchedUserIsBlockedFromEveryAccount()
    {
        var blocked = AccessPlanner.BlockedTags([], ["alice", "bob-uid"], AccessPlanner.For("dave", Accounts), filtering: true);

        Assert.Equal(["ytdl-material:alice", "ytdl-material:bob-uid"], blocked);
    }
}
