using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Data;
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
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NSubstitute.Extensions;

namespace Jellyfin.Plugin.YtdlMaterial.Tests;

public sealed class SynchronizerTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly FakeYtdlClient _client = new();
    private readonly ILibraryManager _libraryManager = Substitute.For<ILibraryManager>();
    private readonly IUserManager _userManager = Substitute.For<IUserManager>();
    private readonly Folder _folder = new() { Id = Guid.NewGuid() };
    private readonly SyncStateStore _store;
    private readonly UserChoiceStore _choices;
    private readonly LibraryFolderManager _folders;
    private readonly ItemWriter _items;
    private readonly PlaylistWriter _playlists;
    private readonly AccessWriter _access;
    private readonly Synchronizer _synchronizer;
    private readonly ListLogger<Synchronizer> _logger = new();
    private readonly HashSet<Guid> _present = [];
    private readonly HashSet<Guid> _plainVideos = [];
    private readonly List<string> _files = ["a", "b"];

    public SynchronizerTests()
    {
        var paths = new PluginPaths(_directory.Path);
        _store = new SyncStateStore(paths, new ListLogger<SyncStateStore>());
        _choices = new UserChoiceStore(paths, new ListLogger<UserChoiceStore>());
        var links = new StreamLinks(() => "http://127.0.0.1:8096", new StreamSigner(paths, new ListLogger<StreamSigner>()));

        _folders = Substitute.For<LibraryFolderManager>(_libraryManager, paths, Substitute.For<LibraryRenamer>(Substitute.For<IServiceProvider>(), new ListLogger<LibraryRenamer>()), new ListLogger<LibraryFolderManager>());
        _folders.EnsureAsync(default!, default, default).ReturnsForAnyArgs(Task.FromResult(new LibraryHandle(_folder, "YouTube", false, null)));

        _items = Substitute.For<ItemWriter>(_libraryManager, Substitute.For<IChapterManager>(), _client, paths, links, _userManager, Substitute.For<IUserDataManager>(), new ListLogger<ItemWriter>());
        _items.IdFor(default!).ReturnsForAnyArgs(call => IdOf(call.Arg<YtdlFile>().Uid));
        _items.WriteAsync(default!, default!, default!, default, default, default).ReturnsForAnyArgs(call =>
        {
            var file = call.Arg<YtdlFile>();
            _present.Add(IdOf(file.Uid));
            var change = call.ArgAt<ItemRecord?>(3) is null ? ItemChange.Added : ItemChange.None;
            return Task.FromResult((change, new ItemRecord { ItemId = IdOf(file.Uid), Owner = file.Owner, Fingerprint = "f" }));
        });
        _items.Remove(default!, default!, default!).ReturnsForAnyArgs(call =>
        {
            _present.Remove(call.Arg<ItemRecord>().ItemId);
            return true;
        });

        _playlists = Substitute.For<PlaylistWriter>(Substitute.For<IPlaylistManager>(), _libraryManager, _client, paths, new ListLogger<PlaylistWriter>());
        _access = Substitute.For<AccessWriter>(_userManager, _choices, new ListLogger<AccessWriter>());
        _access.ApplyAsync(default(IReadOnlyList<YtdlUser>)!, default!, default, default!).ReturnsForAnyArgs(Task.FromResult(0));

        _libraryManager.GetItemIds(default!).ReturnsForAnyArgs(call => call.Arg<InternalItemsQuery>().IncludeItemTypes is [Jellyfin.Data.Enums.BaseItemKind.Video] ? _plainVideos.ToList() : _present.ToList());
        _userManager.GetUsers().Returns([]);

        _client.Json["GET config"] = (_, _) => FakeYtdlClient.Parse("{\"success\":true,\"config_file\":{\"YtdlMaterial\":{\"Advanced\":{\"multi_user_mode\":false}}}}");
        _client.Json["GET versionInfo"] = (_, _) => FakeYtdlClient.Parse("{}");
        _client.Json["GET getLibraryHash"] = (_, _) => FakeYtdlClient.Parse("{\"hash\":\"" + string.Join(",", _files) + "\"}");
        _client.Json["POST getAllFiles"] = (_, _) => FakeYtdlClient.Parse(JsonSerializer.Serialize(new { files = _files.Select(uid => new { uid, title = uid }), file_count = _files.Count }));
        _client.Json["POST getPlaylists"] = (_, _) => FakeYtdlClient.Parse("{\"playlists\":[]}");
        _client.Json["POST getSubscriptions"] = (_, _) => FakeYtdlClient.Parse("{\"subscriptions\":[]}");

        _synchronizer = new Synchronizer(
            new YtdlSecretSource(_ => null, _ => string.Empty),
            new YtdlCatalogReader(_client, new ListLogger<YtdlCatalogReader>()),
            _folders,
            _items,
            _playlists,
            _access,
            _store,
            _choices,
            _libraryManager,
            _userManager,
            _logger);
    }

    private static PluginConfiguration Settings => new() { YtdlUrl = "http://ytdl:17442", AdminApiKey = "ytdl_admin_test" };

    public void Dispose() => _directory.Dispose();

    [Fact]
    public async Task NotSetUp_IsNotAFailure_AndDoesNothing()
    {
        var summary = await _synchronizer.RunAsync(new PluginConfiguration(), new Progress<double>(), CancellationToken.None);

        Assert.Null(summary);
        Assert.Empty(_client.Calls);
    }

    [Fact]
    public async Task SwitchedOff_DoesNothing()
    {
        var summary = await _synchronizer.RunAsync(new PluginConfiguration { Enabled = false, YtdlUrl = "http://ytdl", AdminApiKey = "k" }, new Progress<double>(), CancellationToken.None);

        Assert.Null(summary);
        Assert.Empty(_client.Calls);
    }

    [Fact]
    public async Task FirstSynchronization_AddsEveryFile()
    {
        var summary = await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

        Assert.Equal(2, summary!.Added);
        Assert.Equal(["a", "b"], _store.Load().Items.Keys.Order());
        Assert.Equal("a,b", _store.Load().LibraryHash);
    }

    [Fact]
    public async Task AnUnchangedHash_SkipsTheCatalog()
    {
        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);
        _client.Calls.Clear();

        var summary = await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

        Assert.False(summary!.CatalogRead);
        Assert.DoesNotContain(_client.Calls, call => call.Path == "getAllFiles");
    }

    [Fact]
    public async Task ANewStreamLinkBase_ReadsTheCatalogDespiteAnUnchangedHash()
    {
        // Every item's path is a stream link, so a new port or base URL must rewrite them all.
        _items.LinkBase.Returns("http://127.0.0.1:8096");
        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);
        _items.LinkBase.Returns("http://127.0.0.1:8920/jellyfin");

        var summary = await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

        Assert.True(summary!.CatalogRead);
    }

    [Fact]
    public async Task AUsersChoiceToSeeEverything_ReadsTheCatalogDespiteAnUnchangedHash()
    {
        // Who sees everything decides who playlists are shared with, which only a read rewrites.
        var settings = Settings;
        settings.AllowUserUnfilter = true;
        await _synchronizer.RunAsync(settings, new Progress<double>(), CancellationToken.None);
        var carol = Guid.NewGuid();
        _choices.SetShowAllLibraries(carol, true);

        var summary = await _synchronizer.RunAsync(settings, new Progress<double>(), CancellationToken.None);

        Assert.True(summary!.CatalogRead);
        await _access.Received().ApplyAsync(Arg.Any<IReadOnlyList<YtdlUser>>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<bool>(), usersMayUnfilter: true);
    }

    [Fact]
    public async Task AChoiceTheSettingsDoNotAllow_ChangesNothing()
    {
        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);
        _choices.SetShowAllLibraries(Guid.NewGuid(), true);

        var summary = await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

        Assert.False(summary!.CatalogRead);
        await _access.DidNotReceive().ApplyAsync(Arg.Any<IReadOnlyList<YtdlUser>>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<bool>(), usersMayUnfilter: true);
    }

    [Fact]
    public async Task AMissingItem_ReadsTheCatalogDespiteAnUnchangedHash()
    {
        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);
        _present.Clear();

        var summary = await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

        Assert.True(summary!.CatalogRead);
    }

    [Fact]
    public async Task APlainVideoAnEarlierVersionWrote_ReadsTheCatalogDespiteAnUnchangedHash()
    {
        // Only a pass over the catalog makes it a music video, which the library's views show.
        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);
        _plainVideos.Add(_present.First());

        var summary = await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

        Assert.True(summary!.CatalogRead);
    }

    [Fact]
    public async Task AFailedRead_ChangesNothing_AndIsRecorded()
    {
        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);
        _items.ClearReceivedCalls();
        _files.Add("c");
        _client.Json["POST getAllFiles"] = (_, _) => throw new YtdlConnectionException("ytdl-material could not be reached.", null);

        await Assert.ThrowsAsync<YtdlConnectionException>(() => _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None));

        _items.DidNotReceiveWithAnyArgs().Remove(default!, default!, default!);
        await _items.DidNotReceiveWithAnyArgs().WriteAsync(default!, default!, default!, default, default, default);
        var state = _store.Load();
        Assert.Equal(["a", "b"], state.Items.Keys.Order());
        Assert.Equal("ytdl-material could not be reached.", state.LastError);
    }

    [Fact]
    public async Task AnEmptyCatalog_RemovesNothing()
    {
        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);
        _files.Clear();

        var summary = await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

        _items.DidNotReceiveWithAnyArgs().Remove(default!, default!, default!);
        Assert.Single(summary!.Warnings);
        Assert.Null(_store.Load().LibraryHash);
    }

    // The wrong server, in single-user mode, would switch filtering off for everyone; with other
    // accounts, it would leave every user matched to none, seeing nothing.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEmptyCatalog_LeavesWhoSeesWhatAsItWas(bool multiUserServer)
    {
        var multiUser = true;
        var users = "{\"users\":[{\"uid\":\"alice\",\"name\":\"alice\"},{\"uid\":\"bob\",\"name\":\"bob\",\"library_shared\":true}]}";
        _client.Json["GET config"] = (_, _) => FakeYtdlClient.Parse("{\"success\":true,\"config_file\":{\"YtdlMaterial\":{\"Advanced\":{\"multi_user_mode\":" + (multiUser ? "true" : "false") + "}}}}");
        _client.Json["POST getUsers"] = (_, _) => FakeYtdlClient.Parse(users);
        _client.Json["POST getAllFiles"] = (library, _) =>
        {
            var files = library == "alice" ? _files : [];
            return FakeYtdlClient.Parse(JsonSerializer.Serialize(new { files = files.Select(uid => new { uid, title = uid, user_uid = "alice" }), file_count = files.Count }));
        };
        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);
        _access.ClearReceivedCalls();

        _files.Clear();
        multiUser = multiUserServer;
        users = "{\"users\":[{\"uid\":\"zoe\",\"name\":\"zoe\"}]}";
        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

        await _access.Received(1).ApplyAsync(
            Arg.Is<IReadOnlyList<YtdlUser>>(accounts => accounts.Select(account => account.Uid).SequenceEqual(new[] { "alice", "bob" })),
            Arg.Any<IReadOnlyCollection<string>>(),
            true,
            Arg.Any<bool>());
        var state = _store.Load();
        Assert.True(state.MultiUser);
        Assert.Equal(["alice", "bob"], state.Accounts.Select(account => account.Uid));
    }

    // Planned from no files, every playlist would be written empty, and one the reply no longer
    // names would be removed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEmptyCatalog_LeavesEveryPlaylistAsItWas_UntilTheFilesAreBack(bool noPlaylistsEither)
    {
        var first = await SynchronizeOnePlaylist();
        var playlists = _client.Json["POST getPlaylists"];
        _playlists.ClearReceivedCalls();
        _files.Clear();
        if (noPlaylistsEither)
        {
            _client.Json["POST getPlaylists"] = (_, _) => FakeYtdlClient.Parse("{\"playlists\":[]}");
        }

        var summary = await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

        Assert.Contains("were left as they were", Assert.Single(summary!.Warnings), StringComparison.Ordinal);
        Assert.Equal(1, summary.Playlists);
        Assert.Equal(first.PlaylistId, Assert.Single(_store.Load().Playlists).Value.PlaylistId);
        Assert.Empty(_playlists.ReceivedCalls());

        // The warning left the hash unset, so the files coming back are read, and written.
        _files.AddRange(["a", "b"]);
        _client.Json["POST getPlaylists"] = playlists;
        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

        await _playlists.Received(1).WriteAsync(Arg.Any<YtdlConnection>(), Arg.Is<PlannedPlaylist>(planned => planned.Uids.SequenceEqual(new[] { "a" })), Arg.Any<PlaylistAudience>(), Arg.Any<IReadOnlyDictionary<string, Guid>>(), Arg.Any<bool>(), Arg.Any<PlaylistRecord?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AFileGoneUpstream_IsRemoved_WhenDeletionsAreSynchronized()
    {
        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);
        _files.Remove("b");

        var summary = await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

        Assert.Equal(1, summary!.Removed);
        Assert.Equal(["a"], _store.Load().Items.Keys);
    }

    [Fact]
    public async Task AFileGoneUpstream_Stays_WhenDeletionsAreNotSynchronized()
    {
        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);
        _files.Remove("b");

        var settings = Settings;
        settings.SyncDeletions = false;
        var summary = await _synchronizer.RunAsync(settings, new Progress<double>(), CancellationToken.None);

        Assert.Equal(0, summary!.Removed);
        Assert.Equal(["a", "b"], _store.Load().Items.Keys.Order());
    }

    [Fact]
    public async Task AFileNoLongerImported_IsRemoved_WhateverTheDeletionSetting()
    {
        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

        var settings = Settings;
        settings.SyncDeletions = false;
        settings.ImportStandaloneVideos = false;
        var summary = await _synchronizer.RunAsync(settings, new Progress<double>(), CancellationToken.None);

        Assert.Equal(2, summary!.Removed);
        Assert.Empty(_store.Load().Items);
    }

    [Fact]
    public async Task OneBadFile_KeepsItsItem_AndTheNextSynchronizationTriesAgain()
    {
        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);
        _files.Add("c");
        _items.WriteAsync(default!, default!, Arg.Is<YtdlFile>(file => file.Uid == "a"), default, default, default)
            .ReturnsForAnyArgs(call => call.Arg<YtdlFile>().Uid == "a"
                ? Task.FromException<(ItemChange, ItemRecord)>(new InvalidOperationException("boom"))
                : Task.FromResult((ItemChange.Added, new ItemRecord { ItemId = IdOf(call.Arg<YtdlFile>().Uid) })));

        var summary = await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

        Assert.Single(summary!.Warnings);
        Assert.Equal(["a", "b", "c"], _store.Load().Items.Keys.Order());
        Assert.Null(_store.Load().LibraryHash);
    }

    [Fact]
    public async Task AnItemThatCannotBeRemoved_IsKept_AndTheNextSynchronizationTriesAgain()
    {
        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);
        _files.Remove("b");
        _items.Configure().Remove(default!, default!, default!).ThrowsForAnyArgs(new IOException("in use"));

        var summary = await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

        Assert.Equal(0, summary!.Removed);
        Assert.Single(summary.Warnings);
        Assert.Equal(["a", "b"], _store.Load().Items.Keys.Order());
    }

    [Fact]
    public async Task UpdatedAndRestoredItems_AreCountedApart()
    {
        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);
        _files.Add("c");
        _items.Configure().WriteAsync(default!, default!, default!, default, default, default).ReturnsForAnyArgs(call =>
        {
            var uid = call.Arg<YtdlFile>().Uid;
            var change = uid switch { "a" => ItemChange.Updated, "b" => ItemChange.Restored, _ => ItemChange.Added };
            return Task.FromResult((change, new ItemRecord { ItemId = IdOf(uid), Fingerprint = "f" }));
        });

        var summary = await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

        Assert.Equal(1, summary!.Added);
        Assert.Equal(1, summary.Updated);
        Assert.Equal(1, summary.Restored);
    }

    [Fact]
    public async Task APlaylistGoneUpstream_IsRemoved()
    {
        var first = await SynchronizeOnePlaylist();
        _client.Json["POST getPlaylists"] = (_, _) => FakeYtdlClient.Parse("{\"playlists\":[]}");
        _files.Add("c");

        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

        _playlists.Received(1).Remove(Arg.Is<PlaylistRecord>(record => record.PlaylistId == first.PlaylistId));
        Assert.Empty(_store.Load().Playlists);
    }

    [Fact]
    public async Task APlaylistThatCannotBeRemoved_IsKept_AndTheNextSynchronizationTriesAgain()
    {
        var first = await SynchronizeOnePlaylist();
        _client.Json["POST getPlaylists"] = (_, _) => FakeYtdlClient.Parse("{\"playlists\":[]}");
        _files.Add("c");
        _playlists.When(writer => writer.Remove(Arg.Any<PlaylistRecord>())).Throw(new IOException("in use"));

        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

        Assert.Equal(first.PlaylistId, Assert.Single(_store.Load().Playlists).Value.PlaylistId);
    }

    [Fact]
    public async Task APlaylistThatCannotBeWritten_KeepsWhatItWas_AndIsReported()
    {
        var first = await SynchronizeOnePlaylist();
        _files.Add("c");
        _playlists.WriteAsync(default!, default!, default!, default!, default, default, default)
            .ThrowsAsyncForAnyArgs(new IOException("disk full"));

        var summary = await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

        Assert.Contains("Could not write the playlist \"Mix\".", summary!.Warnings);
        Assert.Equal(first.PlaylistId, Assert.Single(_store.Load().Playlists).Value.PlaylistId);
        _playlists.DidNotReceiveWithAnyArgs().Remove(default!);
    }

    // Without filtering, a playlist is public and belongs to an administrator, so one must exist.
    private async Task<PlaylistRecord> SynchronizeOnePlaylist()
    {
        var admin = new Jellyfin.Database.Implementations.Entities.User("admin", "Default", "Default") { Id = Guid.NewGuid() };
        admin.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsAdministrator, true);
        _userManager.GetUsers().Returns([admin]);
        _client.Json["POST getPlaylists"] = (_, _) => FakeYtdlClient.Parse("{\"playlists\":[{\"id\":\"p\",\"name\":\"Mix\",\"uids\":[\"a\"]}]}");
        _playlists.WriteAsync(default!, default!, default!, default!, default, default, default)
            .ReturnsForAnyArgs(_ => Task.FromResult((new PlaylistRecord { PlaylistId = Guid.NewGuid() }, true)));

        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);
        return Assert.Single(_store.Load().Playlists).Value;
    }

    // Stopping the task is not a failure: nothing is recorded as the last error.
    [Fact]
    public async Task ACancelledSynchronization_IsNotRecordedAsAFailure()
    {
        using var cancel = new CancellationTokenSource();
        _client.Json["POST getAllFiles"] = (_, _) =>
        {
            cancel.Cancel();
            throw new OperationCanceledException(cancel.Token);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _synchronizer.RunAsync(Settings, new Progress<double>(), cancel.Token));

        Assert.Null(_store.Load().LastError);
        Assert.False(_synchronizer.IsRunning);
    }

    [Fact]
    public async Task AProblemWithTheLibraryFolder_IsAWarningNotAFailure()
    {
        _folders.EnsureAsync(default!, default, default).ReturnsForAnyArgs(Task.FromResult(new LibraryHandle(_folder, "YouTube", false, "Renaming the library failed. Rename it under Dashboard, Libraries.")));

        var summary = await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

        Assert.Contains("Renaming the library failed. Rename it under Dashboard, Libraries.", summary!.Warnings);
        Assert.Equal(2, summary.Added);
    }

    [Fact]
    public async Task DebugLogging_TracesEachStepAtInformation()
    {
        var settings = Settings;
        settings.DebugLogging = true;

        await _synchronizer.RunAsync(settings, new Progress<double>(), CancellationToken.None);

        Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Information
            && entry.Message.Contains("Reading ytdl-material's catalog", StringComparison.Ordinal));
    }

    // The state file is the plugin's own bookkeeping; a disk that will not take it must not
    // turn a synchronization that worked into one that failed.
    [Fact]
    public async Task AStateFileThatCannotBeSaved_IsLoggedAndTheSummaryStands()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess, "Needs a directory this user cannot write to.");
        await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);
        File.SetUnixFileMode(_directory.Path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var summary = await _synchronizer.RunAsync(Settings, new Progress<double>(), CancellationToken.None);

            Assert.NotNull(summary);
            Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Warning
                && entry.Message.Contains("Could not save the synchronization state", StringComparison.Ordinal));
        }
        finally
        {
            File.SetUnixFileMode(_directory.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private Folder ServeSongs()
    {
        var outside = new Folder { Id = Guid.NewGuid() };
        _folders.EnsurePlaylistOnlyFolder().Returns(outside);
        _files.AddRange(["listed", "loose"]);
        _client.Json["POST getAllFiles"] = (_, _) => FakeYtdlClient.Parse(JsonSerializer.Serialize(new { files = _files.Select(uid => new { uid, title = uid, isAudio = uid is "listed" or "loose" }), file_count = _files.Count }));
        _client.Json["POST getPlaylists"] = (_, _) => FakeYtdlClient.Parse("{\"playlists\":[{\"id\":\"p\",\"name\":\"Songs\",\"uids\":[\"listed\",\"a\"]}]}");
        return outside;
    }

    [Fact]
    public async Task AudioKeptToPlaylists_IsWrittenOutsideTheLibrary_AndThereCountsAsInPlace()
    {
        var outside = ServeSongs();
        var settings = Settings;
        settings.ImportAudio = true;

        await _synchronizer.RunAsync(settings, new Progress<double>(), CancellationToken.None);

        await _items.Received(1).WriteAsync(Arg.Any<YtdlConnection>(), outside, Arg.Is<YtdlFile>(file => file.Uid == "listed"), Arg.Any<ItemRecord?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await _items.Received(1).WriteAsync(Arg.Any<YtdlConnection>(), _folder, Arg.Is<YtdlFile>(file => file.Uid == "a"), Arg.Any<ItemRecord?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        Assert.Equal(["a", "b", "listed"], _store.Load().Items.Keys.Order());
        _libraryManager.Received().GetItemIds(Arg.Is<InternalItemsQuery>(query => query.ParentId == outside.Id));

        // Next time the folder is found, not made, and what is in it counts as in place.
        _folders.FindPlaylistOnlyFolder().Returns(outside);
        var summary = await _synchronizer.RunAsync(settings, new Progress<double>(), CancellationToken.None);

        Assert.False(summary!.CatalogRead);
        _folders.Received(1).EnsurePlaylistOnlyFolder();
    }

    [Fact]
    public async Task AudioNotKeptToPlaylists_IsInTheLibrary_AndNoFolderIsMade()
    {
        ServeSongs();
        var settings = Settings;
        settings.ImportAudio = true;
        settings.AudioOnlyInPlaylists = false;

        await _synchronizer.RunAsync(settings, new Progress<double>(), CancellationToken.None);

        await _items.Received(1).WriteAsync(Arg.Any<YtdlConnection>(), _folder, Arg.Is<YtdlFile>(file => file.Uid == "loose"), Arg.Any<ItemRecord?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await _items.DidNotReceive().WriteAsync(Arg.Any<YtdlConnection>(), Arg.Is<Folder>(folder => folder != _folder), Arg.Any<YtdlFile>(), Arg.Any<ItemRecord?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        Assert.Equal(["a", "b", "listed", "loose"], _store.Load().Items.Keys.Order());
        _folders.DidNotReceive().EnsurePlaylistOnlyFolder();
    }

    [Fact]
    public void Describe_NeverLeaksAnUnexpectedException()
    {
        Assert.Equal("down", Synchronizer.Describe(new YtdlConnectionException("down", null)));
        Assert.Equal("The library folder is in use.", Synchronizer.Describe(new InvalidOperationException("The library folder is in use.")));
        Assert.DoesNotContain("secret", Synchronizer.Describe(new NullReferenceException("secret")), StringComparison.Ordinal);
    }

    private static Guid IdOf(string uid) => new(MD5.HashData(Encoding.UTF8.GetBytes(uid)));
}

public sealed class PlaylistAudienceTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly FakeYtdlClient _client = new();
    private readonly ILibraryManager _libraryManager = Substitute.For<ILibraryManager>();
    private readonly IUserManager _userManager = Substitute.For<IUserManager>();
    private readonly PlaylistWriter _playlists;
    private readonly UserChoiceStore _choices;
    private readonly PluginPaths _paths;
    private readonly LibraryFolderManager _folders;
    private readonly ItemWriter _items;
    private readonly Synchronizer _synchronizer;
    private readonly List<(PlannedPlaylist Playlist, PlaylistAudience Audience)> _written = [];
    private readonly Jellyfin.Database.Implementations.Entities.User _admin = new("admin", "Default", "Default");
    private readonly Jellyfin.Database.Implementations.Entities.User _alice = new("alice", "Default", "Default");
    private readonly Jellyfin.Database.Implementations.Entities.User _bob = new("bob", "Default", "Default");
    private readonly Jellyfin.Database.Implementations.Entities.User _carol = new("carol", "Default", "Default");

    public PlaylistAudienceTests()
    {
        _admin.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsAdministrator, true);
        foreach (var user in new[] { _admin, _alice, _bob, _carol })
        {
            user.Id = Guid.NewGuid();
        }

        _userManager.GetUsers().Returns([_admin, _alice, _bob, _carol]);
        var paths = _paths = new PluginPaths(_directory.Path);
        var links = new StreamLinks(() => "http://127.0.0.1:8096", new StreamSigner(paths, new ListLogger<StreamSigner>()));
        var folders = _folders = Substitute.For<LibraryFolderManager>(_libraryManager, paths, Substitute.For<LibraryRenamer>(Substitute.For<IServiceProvider>(), new ListLogger<LibraryRenamer>()), new ListLogger<LibraryFolderManager>());
        folders.EnsureAsync(default!, default, default).ReturnsForAnyArgs(Task.FromResult(new LibraryHandle(new Folder { Id = Guid.NewGuid() }, "YouTube", false, null)));
        var items = _items = Substitute.For<ItemWriter>(_libraryManager, Substitute.For<IChapterManager>(), _client, paths, links, _userManager, Substitute.For<IUserDataManager>(), new ListLogger<ItemWriter>());
        items.WriteAsync(default!, default!, default!, default, default, default).ReturnsForAnyArgs(call =>
            Task.FromResult((ItemChange.Added, new ItemRecord { ItemId = Guid.NewGuid(), Owner = call.Arg<YtdlFile>().Owner })));
        _playlists = Substitute.For<PlaylistWriter>(Substitute.For<IPlaylistManager>(), _libraryManager, _client, paths, new ListLogger<PlaylistWriter>());
        _playlists.WriteAsync(default!, default!, default!, default!, default, default, default).ReturnsForAnyArgs(call =>
        {
            _written.Add((call.ArgAt<PlannedPlaylist>(1), call.ArgAt<PlaylistAudience>(2)));
            return Task.FromResult((new PlaylistRecord { PlaylistId = Guid.NewGuid() }, true));
        });
        _choices = new UserChoiceStore(paths, new ListLogger<UserChoiceStore>());
        var access = Substitute.For<AccessWriter>(_userManager, _choices, new ListLogger<AccessWriter>());
        _libraryManager.GetItemIds(default!).ReturnsForAnyArgs([]);

        _client.Json["GET config"] = (_, _) => FakeYtdlClient.Parse("{\"success\":true,\"config_file\":{\"YtdlMaterial\":{\"Advanced\":{\"multi_user_mode\":true}}}}");
        _client.Json["GET versionInfo"] = (_, _) => FakeYtdlClient.Parse("{}");
        _client.Json["POST getUsers"] = (_, _) => FakeYtdlClient.Parse("{\"users\":[{\"uid\":\"alice\",\"name\":\"alice\"},{\"uid\":\"bob\",\"name\":\"bob\",\"library_shared\":true},{\"uid\":\"zoe\",\"name\":\"zoe\"}]}");
        _client.Json["POST getAllFiles"] = (library, _) => FakeYtdlClient.Parse("{\"files\":[{\"uid\":\"" + library + "-1\",\"user_uid\":\"" + library + "\"}],\"file_count\":1}");
        _client.Json["POST getPlaylists"] = (library, _) => FakeYtdlClient.Parse("{\"playlists\":[{\"id\":\"p\",\"name\":\"Mix\",\"uids\":[\"" + library + "-1\"]}]}");
        _client.Json["POST getSubscriptions"] = (_, _) => FakeYtdlClient.Parse("{\"subscriptions\":[]}");

        _synchronizer = new Synchronizer(new YtdlSecretSource(_ => null, _ => string.Empty), new YtdlCatalogReader(_client, new ListLogger<YtdlCatalogReader>()), folders, items, _playlists, access, new SyncStateStore(paths, new ListLogger<SyncStateStore>()), _choices, _libraryManager, _userManager, new ListLogger<Synchronizer>());
    }

    public void Dispose() => _directory.Dispose();

    private Task Run(bool filtering, bool allowUnfilter = false) => _synchronizer.RunAsync(new PluginConfiguration { YtdlUrl = "http://ytdl:17442", AdminApiKey = "k", FilterContentByUser = filtering, AllowUserUnfilter = allowUnfilter }, new Progress<double>(), CancellationToken.None);

    [Fact]
    public async Task Filtering_EachPlaylistBelongsToItsAccountsUser_AndIsSharedOnlyWhenTheLibraryIs()
    {
        await Run(filtering: true);

        var alices = _written.Single(entry => entry.Playlist.Owner == "alice");
        Assert.Equal(_alice.Id, alices.Audience.Owner);
        Assert.Empty(alices.Audience.SharedWith);
        Assert.False(alices.Audience.Public);
        Assert.Equal("Mix", alices.Playlist.Name);

        // bob shares his library, so alice, the only other user with an account, sees his.
        var bobs = _written.Single(entry => entry.Playlist.Owner == "bob");
        Assert.Equal(_bob.Id, bobs.Audience.Owner);
        Assert.Equal([_alice.Id], bobs.Audience.SharedWith);
        Assert.Equal("Mix (bob)", bobs.Playlist.Name);

        // zoe has no Jellyfin user, so nobody owns her playlist and it is not made.
        Assert.DoesNotContain(_written, entry => entry.Playlist.Owner == "zoe");
    }

    [Fact]
    public async Task AUserWhoChoseToSeeEverything_SharesEveryOwnedPlaylist_WhenAllowed()
    {
        _choices.SetShowAllLibraries(_carol.Id, true);

        await Run(filtering: true, allowUnfilter: true);

        // carol has no account, so owns nothing, but every playlist with an owner is shared with her.
        var alices = _written.Single(entry => entry.Playlist.Owner == "alice");
        Assert.Equal(_alice.Id, alices.Audience.Owner);
        Assert.Equal([_carol.Id], alices.Audience.SharedWith);
        Assert.Equal("Mix (alice)", alices.Playlist.Name);
        Assert.Equal(new[] { _alice.Id, _carol.Id }.Order(), _written.Single(entry => entry.Playlist.Owner == "bob").Audience.SharedWith.Order());
        Assert.DoesNotContain(_written, entry => entry.Playlist.Owner == "zoe");
    }

    [Fact]
    public async Task AChoiceMadeWhileASynchronizationRuns_IsNotUndoneWhenItWritesAccess()
    {
        var access = new AccessWriter(_userManager, _choices, new ListLogger<AccessWriter>());
        var synchronizer = new Synchronizer(new YtdlSecretSource(_ => null, _ => string.Empty), new YtdlCatalogReader(_client, new ListLogger<YtdlCatalogReader>()), _folders, _items, _playlists, access, new SyncStateStore(_paths, new ListLogger<SyncStateStore>()), _choices, _libraryManager, _userManager, new ListLogger<Synchronizer>());
        var files = _client.Json["POST getAllFiles"];
        _client.Json["POST getAllFiles"] = (library, body) =>
        {
            // carol chooses while the catalog is read, after the synchronization began.
            _choices.SetShowAllLibraries(_carol.Id, true);
            return files(library, body);
        };

        await synchronizer.RunAsync(new PluginConfiguration { YtdlUrl = "http://ytdl:17442", AdminApiKey = "k", AllowUserUnfilter = true }, new Progress<double>(), CancellationToken.None);

        Assert.Empty(_carol.GetPreference(Jellyfin.Database.Implementations.Enums.PreferenceKind.BlockedTags));
        Assert.Equal(["ytdl-material:alice", "ytdl-material:zoe"], _bob.GetPreference(Jellyfin.Database.Implementations.Enums.PreferenceKind.BlockedTags));
    }

    [Fact]
    public async Task AUsersChoice_CountsForNothing_UntilTheAdministratorAllowsIt()
    {
        _choices.SetShowAllLibraries(_carol.Id, true);

        await Run(filtering: true);

        Assert.Empty(_written.Single(entry => entry.Playlist.Owner == "alice").Audience.SharedWith);
    }

    [Fact]
    public async Task NoFiltering_EveryPlaylistIsPublic_OwnedByAnAdministrator()
    {
        await Run(filtering: false);

        Assert.Equal(3, _written.Count);
        Assert.All(_written, entry =>
        {
            Assert.Equal(_admin.Id, entry.Audience.Owner);
            Assert.True(entry.Audience.Public);
        });
        Assert.Contains(_written, entry => entry.Playlist.Name == "Mix (zoe)");
    }
}
