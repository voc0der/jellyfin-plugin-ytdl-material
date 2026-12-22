using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Data.Events.Users;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.YtdlMaterial.Catalog;
using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Library;
using Jellyfin.Plugin.YtdlMaterial.Playback;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using MediaBrowser.Controller.Chapters;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Playlists;
using MediaBrowser.Model.Tasks;
using NSubstitute;

namespace Jellyfin.Plugin.YtdlMaterial.Tests;

/// <summary>
/// Tests that set Jellyfin's static services on <see cref="BaseItem"/>, which items use to save
/// themselves, so they never run alongside each other.
/// </summary>
[CollectionDefinition("JellyfinStatics")]
public sealed class JellyfinStaticsCollection
{
}

[Collection("JellyfinStatics")]
public sealed class ItemWriterWriteTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly ILibraryManager _libraryManager = Substitute.For<ILibraryManager>();
    private readonly IChapterManager _chapters = Substitute.For<IChapterManager>();
    private readonly IUserManager _users = Substitute.For<IUserManager>();
    private readonly IUserDataManager _userData = Substitute.For<IUserDataManager>();
    private readonly FakeYtdlClient _client = new();
    private readonly Folder _folder = new() { Id = Guid.NewGuid(), Name = "library" };
    private readonly ItemWriter _writer;

    public ItemWriterWriteTests()
    {
        BaseItem.LibraryManager = _libraryManager;
        _libraryManager.GetNewItemId(default!, default!).ReturnsForAnyArgs(call => new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(call.ArgAt<string>(0)))));
        _libraryManager.GetItemById(_folder.Id).Returns(_folder);
        _chapters.GetChapters(default).ReturnsForAnyArgs([]);
        var paths = new PluginPaths(_directory.Path);
        var links = new StreamLinks(() => "http://127.0.0.1:8096", new StreamSigner(paths, new ListLogger<StreamSigner>()));
        _users.GetUsers().Returns([]);
        _writer = new ItemWriter(_libraryManager, _chapters, _client, paths, links, _users, _userData, new ListLogger<ItemWriter>());
    }

    public void Dispose() => _directory.Dispose();

    private static YtdlFile File(string title = "Title") => new()
    {
        Uid = "u1",
        Owner = "alice",
        Title = title,
        ThumbnailVersion = "1",
        Chapters = [new YtdlChapter(0, "Intro"), new YtdlChapter(12.5, "Main")]
    };

    [Fact]
    public async Task ANewFile_BecomesAnItemUnderTheLibraryFolder_WithItsThumbnailAndChapters()
    {
        var (change, record) = await _writer.WriteAsync(Connections.Default(), _folder, File(), null, false, CancellationToken.None);

        Assert.Equal(ItemChange.Added, change);
        Assert.Equal(_writer.IdFor(File()), record.ItemId);
        Assert.Equal("alice", record.Owner);
        Assert.Equal("1", record.ThumbnailVersion);
        _libraryManager.Received(1).CreateItem(Arg.Is<BaseItem>(item => item is MusicVideo && item.Id == record.ItemId && item.ParentId == _folder.Id && item.Name == "Title"), _folder);
        await _libraryManager.Received(1).UpdateImagesAsync(Arg.Is<BaseItem>(item => item.GetImageInfo(ImageType.Primary, 0) != null), true);
        _chapters.Received(1).SaveChapters(Arg.Any<BaseItem>(), Arg.Is<IReadOnlyList<ChapterInfo>>(chapters => chapters.Count == 2 && chapters[1].StartPositionTicks == TimeSpan.FromSeconds(12.5).Ticks));
        Assert.Contains(_client.Calls, call => call.Path == "thumbnail/u1" && call.Library == "alice");
    }

    [Fact]
    public async Task AFileWhoseItemWasDeleted_IsRestoredWithItsOldId()
    {
        var (_, first) = await _writer.WriteAsync(Connections.Default(), _folder, File(), null, false, CancellationToken.None);

        // Jellyfin still holds the deleted item in memory, but its database does not.
        _libraryManager.GetItemById(first.ItemId).Returns(new Video { Id = first.ItemId });
        var (change, record) = await _writer.WriteAsync(Connections.Default(), _folder, File(), first, false, CancellationToken.None);

        Assert.Equal(ItemChange.Restored, change);
        Assert.Equal(first.ItemId, record.ItemId);
        _libraryManager.Received(2).CreateItem(Arg.Any<BaseItem>(), _folder);
    }

    [Fact]
    public async Task AnUnchangedFile_IsLeftAlone()
    {
        var (_, first) = await _writer.WriteAsync(Connections.Default(), _folder, File(), null, false, CancellationToken.None);
        var existing = new MusicVideo { Id = first.ItemId, ParentId = _folder.Id };
        ItemWriter.Apply(existing, File(), "ignored");
        existing.Path = _libraryManager.ReceivedCalls().Select(call => call.GetArguments()[0]).OfType<Video>().First().Path;
        existing.SetImage(new ItemImageInfo { Path = Directory.GetFiles(Path.Combine(_directory.Path, "images", "files")).Single(), Type = ImageType.Primary }, 0);
        _libraryManager.GetItemById(first.ItemId).Returns(existing);
        _chapters.GetChapters(first.ItemId).Returns([new ChapterInfo()]);
        _libraryManager.ClearReceivedCalls();
        _client.Calls.Clear();

        var (change, _) = await _writer.WriteAsync(Connections.Default(), _folder, File(), first, true, CancellationToken.None);

        Assert.Equal(ItemChange.None, change);
        _libraryManager.DidNotReceiveWithAnyArgs().CreateItem(default!, default);
        await _libraryManager.DidNotReceiveWithAnyArgs().UpdateItemAsync(default!, default!, default, default);
        Assert.DoesNotContain(_client.Calls, call => call.Method == "IMAGE");
    }

    [Fact]
    public async Task AChangedFile_IsUpdatedInPlace()
    {
        var (_, first) = await _writer.WriteAsync(Connections.Default(), _folder, File(), null, false, CancellationToken.None);
        var existing = new MusicVideo { Id = first.ItemId, ParentId = _folder.Id };
        _libraryManager.GetItemById(first.ItemId).Returns(existing);

        var (change, _) = await _writer.WriteAsync(Connections.Default(), _folder, File("Renamed"), first, true, CancellationToken.None);

        Assert.Equal(ItemChange.Updated, change);
        Assert.Equal("Renamed", existing.Name);
        await _libraryManager.Received(1).UpdateItemAsync(existing, _folder, ItemUpdateType.MetadataImport, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task APlainVideoAnEarlierVersionWrote_BecomesAMusicVideo_UnderTheSameId()
    {
        var (_, first) = await _writer.WriteAsync(Connections.Default(), _folder, File(), null, false, CancellationToken.None);
        var existing = new Video { Id = first.ItemId, ParentId = _folder.Id };
        ItemWriter.Apply(existing, File(), "ignored");
        _libraryManager.GetItemById(first.ItemId).Returns(existing);
        _libraryManager.ClearReceivedCalls();
        _client.Calls.Clear();

        // Removing the plain video removes its watch state, so the music video is given it back.
        var watcher = new User("alice", "Default", "Default");
        var idle = new User("bob", "Default", "Default");
        _users.GetUsers().Returns([watcher, idle]);
        var watched = new UserItemData { Key = "k", Played = true, IsFavorite = true, PlaybackPositionTicks = 1234 };
        _userData.GetUserData(watcher, existing).Returns(watched);
        _userData.GetUserData(idle, existing).Returns(new UserItemData { Key = "k" });

        var (change, record) = await _writer.WriteAsync(Connections.Default(), _folder, File(), first, true, CancellationToken.None);

        Assert.Equal(ItemChange.Updated, change);
        Assert.Equal(first.ItemId, record.ItemId);
        Received.InOrder(() =>
        {
            _userData.GetUserData(watcher, existing);
            _libraryManager.DeleteItem(existing, Arg.Is<DeleteOptions>(options => !options.DeleteFileLocation), _folder, true);
            _libraryManager.CreateItem(Arg.Is<BaseItem>(item => item is MusicVideo && item.Id == first.ItemId), _folder);
            _userData.SaveUserData(watcher, Arg.Is<BaseItem>(item => item is MusicVideo && item.Id == first.ItemId), watched, UserDataSaveReason.Import, Arg.Any<CancellationToken>());
        });
        _userData.DidNotReceive().SaveUserData(idle, Arg.Any<BaseItem>(), Arg.Any<UserItemData>(), Arg.Any<UserDataSaveReason>(), Arg.Any<CancellationToken>());
        Assert.Contains(_client.Calls, call => call.Path == "thumbnail/u1");
    }

    [Theory]
    [InlineData(false, "MusicVideo", true)]
    [InlineData(false, "Video", false)]
    [InlineData(true, "Audio", true)]
    [InlineData(true, "MusicVideo", false)]
    public void AnItem_HasItsTypeOnlyAsAMusicVideoOrAudio(bool isAudio, string type, bool expected)
    {
        BaseItem item = type switch
        {
            "MusicVideo" => new MusicVideo(),
            "Audio" => new MediaBrowser.Controller.Entities.Audio.Audio(),
            _ => new Video()
        };

        Assert.Equal(expected, ItemWriter.HasItsType(item, new YtdlFile { Uid = "u1", Title = "Title", IsAudio = isAudio }));
    }

    [Fact]
    public async Task AMissingThumbnail_NeverFailsTheItem()
    {
        _client.Image = (_, _) => throw new YtdlConnectionException("down", null);

        var (change, record) = await _writer.WriteAsync(Connections.Default(), _folder, File(), null, false, CancellationToken.None);

        Assert.Equal(ItemChange.Added, change);
        Assert.Null(record.ThumbnailVersion);
    }

    [Theory]
    [InlineData("image/webp", ".webp")]
    [InlineData("image/gif", ".gif")]
    [InlineData("image/avif", ".jpg")]
    public async Task AThumbnail_IsSavedUnderTheExtensionOfItsType(string contentType, string extension)
    {
        _client.Image = (_, _) => new YtdlImage([1, 2, 3], contentType);

        await _writer.WriteAsync(Connections.Default(), _folder, File(), null, false, CancellationToken.None);

        var saved = Assert.Single(Directory.GetFiles(Path.Combine(_directory.Path, "images", "files")));
        Assert.EndsWith(extension, saved, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileWithoutAThumbnail_HasNoThumbnailVersion()
    {
        _client.Image = (_, _) => null;

        var (_, record) = await _writer.WriteAsync(Connections.Default(), _folder, File(), null, false, CancellationToken.None);

        Assert.Null(record.ThumbnailVersion);
        await _libraryManager.DidNotReceiveWithAnyArgs().UpdateImagesAsync(default!, default);
    }

    [Fact]
    public async Task AFileWithoutChapters_LeavesTheItemsChaptersAlone()
    {
        var file = File() with { Chapters = [] };

        await _writer.WriteAsync(Connections.Default(), _folder, file, null, false, CancellationToken.None);

        _chapters.DidNotReceiveWithAnyArgs().SaveChapters(default!, default!);
        Assert.StartsWith("http://127.0.0.1:8096", _writer.LinkBase, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnItemInTheOtherFolder_MovesUnderTheSameId_AndBothFoldersReadTheirChildrenAgain()
    {
        var song = File() with { IsAudio = true };
        var (_, first) = await _writer.WriteAsync(Connections.Default(), _folder, song, null, false, CancellationToken.None);
        var existing = new MediaBrowser.Controller.Entities.Audio.Audio { Id = first.ItemId, ParentId = _folder.Id };
        _libraryManager.GetItemById(first.ItemId).Returns(existing);
        var outside = new Folder { Id = Guid.NewGuid() };
        _libraryManager.GetItemById(outside.Id).Returns(outside);
        _folder.Children = [existing];
        outside.Children = [];

        var (change, record) = await _writer.WriteAsync(Connections.Default(), outside, song, first, true, CancellationToken.None);

        Assert.Equal(ItemChange.Updated, change);
        Assert.Equal(first.ItemId, record.ItemId);
        Assert.Equal(outside.Id, existing.ParentId);
        await _libraryManager.Received(1).UpdateItemAsync(existing, outside, ItemUpdateType.MetadataImport, Arg.Any<CancellationToken>());
        var children = typeof(Folder).GetField("_children", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        Assert.Null(children.GetValue(_folder));
        Assert.Null(children.GetValue(outside));
    }

    [Fact]
    public async Task AnItemWithNoFolder_IsPutInItsFolder()
    {
        var (_, first) = await _writer.WriteAsync(Connections.Default(), _folder, File(), null, false, CancellationToken.None);
        var existing = new MusicVideo { Id = first.ItemId };
        _libraryManager.GetItemById(first.ItemId).Returns(existing);

        var (change, _) = await _writer.WriteAsync(Connections.Default(), _folder, File(), first, true, CancellationToken.None);

        Assert.Equal(ItemChange.Updated, change);
        Assert.Equal(_folder.Id, existing.ParentId);
        _libraryManager.DidNotReceive().GetItemById(Guid.Empty);
    }

    [Fact]
    public void Remove_TellsTheFolderTheItemIsIn()
    {
        var outside = new Folder { Id = Guid.NewGuid() };
        _libraryManager.GetItemById(outside.Id).Returns(outside);
        var song = new MediaBrowser.Controller.Entities.Audio.Audio { Id = Guid.NewGuid(), ParentId = outside.Id };
        var stray = new Video { Id = Guid.NewGuid(), ParentId = Guid.NewGuid() };
        _libraryManager.GetItemById(song.Id).Returns(song);
        _libraryManager.GetItemById(stray.Id).Returns(stray);

        Assert.True(_writer.Remove("u1", new ItemRecord { ItemId = song.Id }, _folder));
        Assert.True(_writer.Remove("u2", new ItemRecord { ItemId = stray.Id }, _folder));

        _libraryManager.Received(1).DeleteItem(song, Arg.Any<DeleteOptions>(), outside, true);
        _libraryManager.Received(1).DeleteItem(stray, Arg.Any<DeleteOptions>(), _folder, true);
    }

    [Fact]
    public void Remove_DeletesTheItemButNothingElsewhere()
    {
        var item = new Video { Id = Guid.NewGuid() };
        _libraryManager.GetItemById(item.Id).Returns(item);

        Assert.True(_writer.Remove("u1", new ItemRecord { ItemId = item.Id }, _folder));
        _libraryManager.Received(1).DeleteItem(item, Arg.Is<DeleteOptions>(options => !options.DeleteFileLocation), _folder, true);
        Assert.False(_writer.Remove("u1", new ItemRecord { ItemId = Guid.NewGuid() }, _folder));
    }
}

[Collection("JellyfinStatics")]
public sealed class PlaylistWriterTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly IPlaylistManager _playlistManager = Substitute.For<IPlaylistManager>();
    private readonly ILibraryManager _libraryManager = Substitute.For<ILibraryManager>();
    private readonly FakeYtdlClient _client = new();
    private readonly PlaylistWriter _writer;
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _playlistId = Guid.NewGuid();

    public PlaylistWriterTests()
    {
        BaseItem.LibraryManager = _libraryManager;
        _writer = new PlaylistWriter(_playlistManager, _libraryManager, _client, new PluginPaths(_directory.Path), new ListLogger<PlaylistWriter>());
        _playlistManager.CreatePlaylist(default!).ReturnsForAnyArgs(Task.FromResult(new PlaylistCreationResult(_playlistId.ToString("N"))));
    }

    public void Dispose() => _directory.Dispose();

    private static PlannedPlaylist Planned(params string[] uids) => new("playlist:alice:p", PlaylistSource.Playlist, "alice", "Mix", uids, uids.FirstOrDefault(), null);

    [Fact]
    public async Task ANewPlaylist_IsCreatedInOrder_ForItsOwner_SharedReadOnly()
    {
        var shared = Guid.NewGuid();
        var ids = new Dictionary<string, Guid> { ["a"] = Guid.NewGuid(), ["b"] = Guid.NewGuid() };
        _libraryManager.GetItemById(_playlistId).Returns(new Playlist { Id = _playlistId });

        var (record, changed) = await _writer.WriteAsync(Connections.Default(), Planned("b", "a", "missing"), new PlaylistAudience(_owner, [shared, _owner], false), ids, false, null, CancellationToken.None);

        Assert.True(changed);
        Assert.Equal(_playlistId, record.PlaylistId);
        await _playlistManager.Received(1).CreatePlaylist(Arg.Is<PlaylistCreationRequest>(request =>
            request.Name == "Mix"
            && request.UserId == _owner
            && request.ItemIdList.SequenceEqual(new[] { ids["b"], ids["a"] })
            && request.Users.Count == 1 && request.Users[0].UserId == shared && !request.Users[0].CanEdit
            && request.Public == false
            && request.MediaType == MediaType.Video));
        Assert.Equal("b", record.CoverFileUid);
    }

    [Fact]
    public async Task AChangedPlaylist_IsUpdated_AndAnUnchangedOneIsNot()
    {
        var ids = new Dictionary<string, Guid> { ["a"] = Guid.NewGuid(), ["b"] = Guid.NewGuid() };
        var playlist = new Playlist { Id = _playlistId, OwnerUserId = _owner, LinkedChildren = [new LinkedChild { ItemId = ids["a"] }] };
        _libraryManager.GetItemById(_playlistId).Returns(playlist);
        var audience = new PlaylistAudience(_owner, [], true);
        var (first, _) = await _writer.WriteAsync(Connections.Default(), Planned("a"), audience, ids, false, new PlaylistRecord { PlaylistId = _playlistId, OwnerUserId = _owner }, CancellationToken.None);
        _playlistManager.ClearReceivedCalls();

        var (_, unchanged) = await _writer.WriteAsync(Connections.Default(), Planned("a"), audience, ids, false, first, CancellationToken.None);
        var (_, changed) = await _writer.WriteAsync(Connections.Default(), Planned("a", "b"), audience, ids, false, first, CancellationToken.None);

        Assert.False(unchanged);
        Assert.True(changed);

        // The name and sharing go first and alone: replacing the items queues a refresh that reads
        // the saved name back, so it must already be the new one.
        Received.InOrder(async () =>
        {
            await _playlistManager.UpdatePlaylist(Arg.Is<PlaylistUpdateRequest>(request => request.Ids == null && request.Name == "Mix" && request.Public == true));
            await _playlistManager.UpdatePlaylist(Arg.Is<PlaylistUpdateRequest>(request => request.Ids!.SequenceEqual(new[] { ids["a"], ids["b"] }) && request.Name == null));
        });
    }

    [Fact]
    public async Task APlaylistWhoseSharingChanged_IsUpdatedWithoutReplacingItsItems()
    {
        var ids = new Dictionary<string, Guid> { ["a"] = Guid.NewGuid() };
        var playlist = new Playlist { Id = _playlistId, OwnerUserId = _owner, LinkedChildren = [new LinkedChild { ItemId = ids["a"] }] };
        _libraryManager.GetItemById(_playlistId).Returns(playlist);
        var (first, _) = await _writer.WriteAsync(Connections.Default(), Planned("a"), new PlaylistAudience(_owner, [], false), ids, false, new PlaylistRecord { PlaylistId = _playlistId, OwnerUserId = _owner }, CancellationToken.None);
        _playlistManager.ClearReceivedCalls();

        var (_, changed) = await _writer.WriteAsync(Connections.Default(), Planned("a"), new PlaylistAudience(_owner, [], true), ids, false, first, CancellationToken.None);

        Assert.True(changed);
        await _playlistManager.Received(1).UpdatePlaylist(Arg.Any<PlaylistUpdateRequest>());
        await _playlistManager.Received(1).UpdatePlaylist(Arg.Is<PlaylistUpdateRequest>(request => request.Ids == null && request.Public == true));
    }

    [Fact]
    public async Task ANewOwner_GetsTheirOwnPlaylist()
    {
        var old = new Playlist { Id = Guid.NewGuid(), OwnerUserId = Guid.NewGuid() };
        _libraryManager.GetItemById(old.Id).Returns(old);

        await _writer.WriteAsync(Connections.Default(), Planned(), new PlaylistAudience(_owner, [], false), new Dictionary<string, Guid>(), false, new PlaylistRecord { PlaylistId = old.Id }, CancellationToken.None);

        _libraryManager.Received(1).DeleteItem(old, Arg.Any<DeleteOptions>(), true);
        await _playlistManager.Received(1).CreatePlaylist(Arg.Is<PlaylistCreationRequest>(request => request.UserId == _owner));
    }

    [Theory]
    [InlineData("image/webp", ".webp")]
    [InlineData("image/gif", ".gif")]
    [InlineData("image/avif", ".jpg")]
    public async Task ACover_IsSavedUnderTheExtensionOfItsType(string contentType, string extension)
    {
        _libraryManager.GetItemById(_playlistId).Returns(new Playlist { Id = _playlistId });
        _client.Image = (_, _) => new YtdlImage([1, 2, 3], contentType);

        await _writer.WriteAsync(Connections.Default(), Planned("a"), new PlaylistAudience(_owner, [], false), new Dictionary<string, Guid> { ["a"] = Guid.NewGuid() }, false, null, CancellationToken.None);

        var saved = Assert.Single(Directory.GetFiles(Path.Combine(_directory.Path, "images", "playlists")));
        Assert.EndsWith(extension, saved, StringComparison.Ordinal);
    }

    // A cover is decoration: one that cannot be fetched, or that ytdl-material does not have,
    // keeps whatever the playlist had.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACoverThatCannotBeFetched_KeepsThePreviousOne(bool fails)
    {
        var ids = new Dictionary<string, Guid> { ["a"] = Guid.NewGuid() };
        _libraryManager.GetItemById(_playlistId).Returns(new Playlist { Id = _playlistId, OwnerUserId = _owner, LinkedChildren = [new LinkedChild { ItemId = ids["a"] }] });
        _client.Image = fails ? (_, _) => throw new YtdlConnectionException("down", null) : (_, _) => null;

        var (record, _) = await _writer.WriteAsync(Connections.Default(), Planned("a"), new PlaylistAudience(_owner, [], false), ids, false, new PlaylistRecord { PlaylistId = _playlistId, OwnerUserId = _owner, CoverFileUid = "old" }, CancellationToken.None);

        Assert.Equal("old", record.CoverFileUid);
    }

    [Fact]
    public async Task AnUpdatedPlaylist_IsSharedReadOnlyWithItsAudience()
    {
        var shared = Guid.NewGuid();
        var ids = new Dictionary<string, Guid> { ["a"] = Guid.NewGuid() };
        _libraryManager.GetItemById(_playlistId).Returns(new Playlist { Id = _playlistId, OwnerUserId = _owner, LinkedChildren = [new LinkedChild { ItemId = ids["a"] }] });

        await _writer.WriteAsync(Connections.Default(), Planned("a"), new PlaylistAudience(_owner, [shared, _owner], false), ids, false, new PlaylistRecord { PlaylistId = _playlistId, OwnerUserId = _owner }, CancellationToken.None);

        await _playlistManager.Received(1).UpdatePlaylist(Arg.Is<PlaylistUpdateRequest>(request =>
            request.Users!.Count == 1 && request.Users[0].UserId == shared && !request.Users[0].CanEdit));
    }

    [Fact]
    public async Task AChannel_UsesItsOwnArtwork()
    {
        _libraryManager.GetItemById(_playlistId).Returns(new Playlist { Id = _playlistId });
        var channel = new PlannedPlaylist("channel:alice:c", PlaylistSource.Channel, "alice", "Chan", ["a"], "a", "c");

        var (record, _) = await _writer.WriteAsync(Connections.Default(), channel, new PlaylistAudience(_owner, [], false), new Dictionary<string, Guid> { ["a"] = Guid.NewGuid() }, false, null, CancellationToken.None);

        Assert.Contains(_client.Calls, call => call.Path == "subscriptionArtwork/c" && call.Library == "alice");
        Assert.Equal("subscription:c", record.CoverFileUid);
    }
}

public sealed class AccessWriterTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly IUserManager _userManager = Substitute.For<IUserManager>();
    private readonly UserChoiceStore _choices;
    private readonly AccessWriter _writer;

    public AccessWriterTests()
    {
        _choices = new UserChoiceStore(new PluginPaths(_directory.Path), new ListLogger<UserChoiceStore>());
        _writer = new AccessWriter(_userManager, _choices, new ListLogger<AccessWriter>());
    }

    public void Dispose() => _directory.Dispose();

    private static User Person(string name, params string[] blocked)
    {
        var user = new User(name, "Default", "Default") { Id = Guid.NewGuid() };
        user.SetPreference(PreferenceKind.BlockedTags, blocked);
        return user;
    }

    [Fact]
    public async Task EveryUser_GetsTheirBlockedTags_AndOnlyChangedOnesAreSaved()
    {
        var alice = Person("alice");
        var carol = Person("carol", "Horror");
        _userManager.GetUsers().Returns([alice, carol]);
        YtdlUser[] accounts = [new("alice", "alice", false), new("bob", "bob", true)];

        var changed = await _writer.ApplyAsync(accounts, ["alice", "bob"], filtering: true, usersMayUnfilter: false);

        Assert.Equal(1, changed);
        Assert.Empty(alice.GetPreference(PreferenceKind.BlockedTags));
        Assert.Equal(["Horror", "ytdl-material:alice", "ytdl-material:bob"], carol.GetPreference(PreferenceKind.BlockedTags));
        await _userManager.Received(1).UpdateUserAsync(carol);
        await _userManager.DidNotReceive().UpdateUserAsync(alice);
    }

    [Fact]
    public async Task FilteringOff_GivesEveryoneBackTheLibrary()
    {
        var carol = Person("carol", "Horror", "ytdl-material:alice");

        Assert.True(await _writer.ApplyAsync(carol, [], ["alice"], filtering: false, usersMayUnfilter: false));
        Assert.Equal(["Horror"], carol.GetPreference(PreferenceKind.BlockedTags));
    }

    [Fact]
    public async Task AUserWhoChoseToSeeEverything_IsBlockedFromNoAccount()
    {
        var carol = Person("carol", "Horror", "ytdl-material:alice");
        var dave = Person("dave");
        _userManager.GetUsers().Returns([carol, dave]);
        _choices.SetShowAllLibraries(carol.Id, true);
        YtdlUser[] accounts = [new("alice", "alice", false), new("bob", "bob", true)];

        var changed = await _writer.ApplyAsync(accounts, ["alice", "bob"], filtering: true, usersMayUnfilter: true);

        Assert.Equal(2, changed);
        Assert.Equal(["Horror"], carol.GetPreference(PreferenceKind.BlockedTags));
        Assert.Equal(["ytdl-material:alice", "ytdl-material:bob"], dave.GetPreference(PreferenceKind.BlockedTags));
    }

    [Fact]
    public async Task AChoice_CountsForNothing_UnlessUsersMayUnfilter()
    {
        var carol = Person("carol");
        _choices.SetShowAllLibraries(carol.Id, true);

        await _writer.ApplyAsync(carol, [new("alice", "alice", false)], ["alice"], filtering: true, usersMayUnfilter: false);

        Assert.Equal(["ytdl-material:alice"], carol.GetPreference(PreferenceKind.BlockedTags));
    }

    [Fact]
    public async Task OneUser_IsUpdatedFromWhatTheLastSynchronizationKnew_AndTheirChoiceAsItIsNow()
    {
        var carol = Person("carol");
        var state = new SyncState { MultiUser = true, Accounts = [new AccountRecord { Uid = "alice", Name = "alice" }] };
        state.Items["u1"] = new ItemRecord { ItemId = Guid.NewGuid(), Owner = "gone" };

        Assert.True(await _writer.ApplyAsync(carol, state, filtering: true, usersMayUnfilter: true));
        Assert.Equal(["ytdl-material:alice", "ytdl-material:gone"], carol.GetPreference(PreferenceKind.BlockedTags));

        // The same call, once she has chosen: the choice is read as she is written.
        _choices.SetShowAllLibraries(carol.Id, true);
        Assert.True(await _writer.ApplyAsync(carol, state, filtering: true, usersMayUnfilter: true));
        Assert.Empty(carol.GetPreference(PreferenceKind.BlockedTags));
        await _userManager.Received(2).UpdateUserAsync(carol);
    }
}

[Collection("PluginInstance")]
public sealed class NewUserAccessTests : IDisposable
{
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public async Task ANewUser_IsFilteredAtOnce_FromWhatTheLastSynchronizationKnew()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration());
        var store = new SyncStateStore(new PluginPaths(_directory.Path), new ListLogger<SyncStateStore>());
        var state = store.Load();
        state.MultiUser = true;
        state.Accounts = [new AccountRecord { Uid = "alice", Name = "alice" }];
        state.Items["u1"] = new ItemRecord { ItemId = Guid.NewGuid(), Owner = "alice" };
        store.Save(state);
        var userManager = Substitute.For<IUserManager>();
        var dave = new User("dave", "Default", "Default");

        var choices = new UserChoiceStore(new PluginPaths(_directory.Path), new ListLogger<UserChoiceStore>());

        await new NewUserAccess(new AccessWriter(userManager, choices, new ListLogger<AccessWriter>()), store).OnEvent(new UserCreatedEventArgs(dave));

        Assert.Equal(["ytdl-material:alice"], dave.GetPreference(PreferenceKind.BlockedTags));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ANewUser_IsLeftAlone_WhileThereIsNothingToFilter(bool enabled, bool synchronized)
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration { Enabled = enabled });
        var paths = new PluginPaths(_directory.Path);
        var store = new SyncStateStore(paths, new ListLogger<SyncStateStore>());
        var state = store.Load();
        state.MultiUser = true;
        state.Accounts = [new AccountRecord { Uid = "alice", Name = "alice" }];
        if (synchronized)
        {
            state.Items["u1"] = new ItemRecord { ItemId = Guid.NewGuid(), Owner = "alice" };
        }

        store.Save(state);
        var userManager = Substitute.For<IUserManager>();
        var dave = new User("dave", "Default", "Default");
        var access = new AccessWriter(userManager, new UserChoiceStore(paths, new ListLogger<UserChoiceStore>()), new ListLogger<AccessWriter>());

        await new NewUserAccess(access, store).OnEvent(new UserCreatedEventArgs(dave));

        Assert.Empty(dave.GetPreference(PreferenceKind.BlockedTags));
        await userManager.DidNotReceiveWithAnyArgs().UpdateUserAsync(default!);
    }
}

[Collection("PluginInstance")]
public sealed class SchedulingTests : IDisposable
{
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void Triggers_RunAtStartupAndEveryInterval()
    {
        var triggers = SynchronizeTask.TriggersFor(TimeSpan.FromMinutes(45));

        Assert.Equal(TaskTriggerInfoType.StartupTrigger, triggers[0].Type);
        Assert.Equal(TimeSpan.FromMinutes(45).Ticks, triggers[1].IntervalTicks);
    }

    [Fact]
    public void TheTask_DescribesItself()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration { SyncIntervalMinutes = 30 });
        var task = new SynchronizeTask(null!);

        Assert.Equal("Synchronize ytdl-material", task.Name);
        Assert.Equal(SynchronizeTask.TaskKey, task.Key);
        Assert.Equal(TimeSpan.FromMinutes(30).Ticks, task.GetDefaultTriggers().Last().IntervalTicks);
    }

    [Fact]
    public void SavedSettings_SetTheIntervalAndQueueASynchronization()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration());
        var worker = Substitute.For<IScheduledTaskWorker>();
        worker.ScheduledTask.Returns(new SynchronizeTask(null!));
        worker.Triggers.Returns(SynchronizeTask.TriggersFor(TimeSpan.FromMinutes(60)));
        var taskManager = Substitute.For<ITaskManager>();
        taskManager.ScheduledTasks.Returns([worker]);
        var paths = new PluginPaths(_directory.Path);
        using var scheduler = new SyncScheduler(taskManager, Substitute.For<ILibraryManager>(), new SyncStateStore(paths, new ListLogger<SyncStateStore>()), null!, paths, new ListLogger<SyncScheduler>());

        scheduler.Apply(new PluginConfiguration { SyncIntervalMinutes = 15 });

        worker.Received().Triggers = Arg.Is<IReadOnlyList<TaskTriggerInfo>>(triggers => triggers.Any(trigger => trigger.IntervalTicks == TimeSpan.FromMinutes(15).Ticks));
        taskManager.Received(1).QueueIfNotRunning<SynchronizeTask>();
    }
}

public class SmallPiecesTests
{
    [Fact]
    public void SourceLinks_OnlyWebAddresses()
    {
        var provider = new SourceUrlProvider();
        var video = new Video { ProviderIds = new Dictionary<string, string> { [ItemWriter.SourceUrlProvider] = "https://www.youtube.com/watch?v=abc" } };
        var hostile = new Video { ProviderIds = new Dictionary<string, string> { [ItemWriter.SourceUrlProvider] = "javascript:alert(1)" } };

        Assert.Equal("Source", provider.Name);
        Assert.Equal(["https://www.youtube.com/watch?v=abc"], provider.GetExternalUrls(video));
        Assert.Empty(provider.GetExternalUrls(hostile));
        Assert.Empty(provider.GetExternalUrls(new Video()));
    }

    [Fact]
    public async Task Renaming_ReportsItselfUnavailableOutsideJellyfin()
    {
        // The test process has no Jellyfin.Api assembly, which stands for a Jellyfin that moved it.
        var problem = await new LibraryRenamer(Substitute.For<IServiceProvider>(), new ListLogger<LibraryRenamer>()).RenameAsync("YouTube", "Clips");

        Assert.Contains("Dashboard", problem, StringComparison.Ordinal);
    }
}

[Collection("PluginInstance")]
public sealed class SelfHealTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly ITaskManager _taskManager = Substitute.For<ITaskManager>();
    private readonly ILibraryManager _libraryManager = Substitute.For<ILibraryManager>();
    private readonly PluginPaths _paths;
    private readonly SyncStateStore _store;
    private readonly Guid _itemId = Guid.NewGuid();

    public SelfHealTests()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration());
        _paths = new PluginPaths(_directory.Path);
        _store = new SyncStateStore(_paths, new ListLogger<SyncStateStore>());
        var state = _store.Load();
        state.Items["u1"] = new ItemRecord { ItemId = _itemId };
        _store.Save(state);
        _taskManager.ScheduledTasks.Returns([]);
    }

    public void Dispose() => _directory.Dispose();

    private SyncScheduler Scheduler()
    {
        var synchronizer = Substitute.For<Synchronizer>(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ListLogger<Synchronizer>());
        return new SyncScheduler(_taskManager, _libraryManager, _store, synchronizer, _paths, new ListLogger<SyncScheduler>(), TimeSpan.FromMilliseconds(20));
    }

    [Fact]
    public async Task AnItemRemovedOutsideASynchronization_QueuesOne()
    {
        using var scheduler = Scheduler();
        await scheduler.StartAsync(CancellationToken.None);

        _libraryManager.ItemRemoved += Raise.Event<EventHandler<ItemChangeEventArgs>>(null, new ItemChangeEventArgs { Item = new Video { Id = _itemId } });
        await Task.Delay(500);

        _taskManager.Received(1).QueueIfNotRunning<SynchronizeTask>();
        await scheduler.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task OtherRemovals_AreIgnored()
    {
        using var scheduler = Scheduler();
        await scheduler.StartAsync(CancellationToken.None);

        _libraryManager.ItemRemoved += Raise.Event<EventHandler<ItemChangeEventArgs>>(null, new ItemChangeEventArgs { Item = new Video { Id = Guid.NewGuid() } });
        await Task.Delay(300);

        _taskManager.DidNotReceive().QueueIfNotRunning<SynchronizeTask>();
        await scheduler.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task OtherAdditions_AreIgnored()
    {
        using var scheduler = Scheduler();
        await scheduler.StartAsync(CancellationToken.None);

        _libraryManager.ItemAdded += Raise.Event<EventHandler<ItemChangeEventArgs>>(null, new ItemChangeEventArgs { Item = new Video { Id = Guid.NewGuid() } });
        await Task.Delay(300);

        _taskManager.DidNotReceive().QueueIfNotRunning<SynchronizeTask>();
        await scheduler.StopAsync(CancellationToken.None);
    }

    // Saved settings take effect straight away: a new address or key is tried at once, not at
    // the next scheduled run.
    [Fact]
    public async Task SavingTheSettings_SynchronizesStraightAway()
    {
        var plugin = PluginTestHost.WithConfiguration(new PluginConfiguration());
        using var scheduler = Scheduler();
        await scheduler.StartAsync(CancellationToken.None);

        plugin.UpdateConfiguration(new PluginConfiguration { YtdlUrl = "http://ytdl:17442", AdminApiKey = "ytdl_admin_test" });

        _taskManager.Received(1).QueueIfNotRunning<SynchronizeTask>();
        await scheduler.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TheLibraryComingBackRenamed_QueuesOne()
    {
        using var scheduler = Scheduler();
        await scheduler.StartAsync(CancellationToken.None);
        var renamed = new CollectionFolder { Id = Guid.NewGuid(), Path = "/config/root/default/Clips", PhysicalLocationsList = [_paths.LibraryFolder] };

        _libraryManager.ItemAdded += Raise.Event<EventHandler<ItemChangeEventArgs>>(null, new ItemChangeEventArgs { Item = renamed });
        await Task.Delay(500);

        _taskManager.Received(1).QueueIfNotRunning<SynchronizeTask>();
        await scheduler.StopAsync(CancellationToken.None);
    }
}
