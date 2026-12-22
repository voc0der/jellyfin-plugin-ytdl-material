using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Library;
using Jellyfin.Plugin.YtdlMaterial.Playback;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Jellyfin.Plugin.YtdlMaterial.Tests;

[Collection("JellyfinStatics")]
public sealed class LibraryFolderManagerTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly ILibraryManager _libraryManager = Substitute.For<ILibraryManager>();
    private readonly PluginPaths _paths;
    private readonly LibraryRenamer _renamer;
    private readonly AggregateFolder _root = new();
    private readonly List<VirtualFolderInfo> _libraries = [];
    private readonly MediaBrowser.Model.Serialization.IXmlSerializer _xmlSerializer = CollectionFolder.XmlSerializer;

    public LibraryFolderManagerTests()
    {
        _paths = new PluginPaths(_directory.Path);
        _renamer = Substitute.For<LibraryRenamer>(Substitute.For<IServiceProvider>(), new ListLogger<LibraryRenamer>());
        _libraryManager.GetVirtualFolders().Returns(_ => _libraries.ToList());
        _libraryManager.RootFolder.Returns(_root);
        _root.Children = [new Folder { Id = Guid.NewGuid(), Path = _paths.LibraryFolder }];
    }

    public void Dispose()
    {
        CollectionFolder.XmlSerializer = _xmlSerializer;
        _directory.Dispose();
    }

    private LibraryFolderManager Manager() => new(_libraryManager, _paths, _renamer, new ListLogger<LibraryFolderManager>());

    [Fact]
    public void ThePlaylistOnlyFolder_IsMadeOnce_UnderTheRoot_AtAPathNoScanRemoves()
    {
        BaseItem.LibraryManager = _libraryManager;
        var id = Guid.NewGuid();
        _libraryManager.GetNewItemId(LibraryFolderManager.PlaylistOnlyFolderPath, typeof(Folder)).Returns(id);
        var manager = Manager();

        Assert.Null(manager.FindPlaylistOnlyFolder());
        var folder = manager.EnsurePlaylistOnlyFolder();

        Assert.Equal(id, folder.Id);
        Assert.Equal(_root.Id, folder.ParentId);
        Assert.Equal("ytdl-material://playlists-only", folder.Path);
        Assert.DoesNotContain(folder.Path, _libraries.SelectMany(library => library.Locations));
        _libraryManager.Received(1).CreateItem(folder, _root);

        _libraryManager.GetItemById(id).Returns(folder);
        Assert.Same(folder, manager.EnsurePlaylistOnlyFolder());
        _libraryManager.Received(1).CreateItem(Arg.Any<BaseItem>(), Arg.Any<BaseItem>());
    }

    // A library as this version makes it.
    private VirtualFolderInfo Library(string name, string? location = null) => new()
    {
        Name = name,
        Locations = [location ?? _paths.LibraryFolder],
        CollectionType = CollectionTypeOptions.musicvideos,
        LibraryOptions = LibraryFolderManager.CreateOptions(location ?? _paths.LibraryFolder)
    };

    [Fact]
    public async Task TheFirstSynchronization_CreatesAMusicVideosLibrary_OverAFolderThatIsNeverEmpty()
    {
        _libraryManager.AddVirtualFolder(default!, default, default!, default).ReturnsForAnyArgs(call =>
        {
            _libraries.Add(new VirtualFolderInfo
            {
                Name = call.ArgAt<string>(0),
                Locations = [_paths.LibraryFolder],
                CollectionType = call.ArgAt<CollectionTypeOptions?>(1),
                LibraryOptions = call.ArgAt<LibraryOptions>(2)
            });
            return Task.CompletedTask;
        });

        var handle = await Manager().EnsureAsync("YouTube", null, CancellationToken.None);

        Assert.True(handle.Changed);
        Assert.Equal("YouTube", handle.Name);
        Assert.True(File.Exists(_paths.LibraryMarkerFile));
        Assert.Null(handle.Problem);
        await _libraryManager.Received(1).AddVirtualFolder(
            "YouTube",
            CollectionTypeOptions.musicvideos,
            Arg.Is<LibraryOptions>(options => options.PathInfos[0].Path == _paths.LibraryFolder && options.GetTypeOptions("MusicVideo")!.MetadataFetchers.Length == 0),
            false);
    }

    [Fact]
    public async Task AHomeVideosLibraryAnEarlierVersionMade_BecomesAMusicVideosLibrary_InPlace()
    {
        var folder = Path.Combine(_directory.Path, "root", "default", "YouTube");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "homevideos.collection"), string.Empty);
        var collection = new CollectionFolder { Id = Guid.NewGuid(), Path = folder, CollectionType = Jellyfin.Data.Enums.CollectionType.homevideos };
        var earlier = LibraryFolderManager.CreateOptions(_paths.LibraryFolder);
        earlier.TypeOptions = [LibraryFolderManager.NoFetchers("Video"), LibraryFolderManager.NoFetchers("Audio")];
        _libraries.Add(new VirtualFolderInfo
        {
            Name = "YouTube",
            Locations = [_paths.LibraryFolder],
            CollectionType = CollectionTypeOptions.homevideos,
            ItemId = collection.Id.ToString("N"),
            LibraryOptions = earlier
        });
        _libraryManager.GetItemById(collection.Id).Returns(collection);
        BaseItem.LibraryManager = _libraryManager;
        var serializer = Substitute.For<MediaBrowser.Model.Serialization.IXmlSerializer>();
        serializer.DeserializeFromFile(typeof(LibraryOptions), Arg.Any<string>()).Returns(earlier);
        CollectionFolder.XmlSerializer = serializer;
        CollectionFolder.ApplicationHost = Substitute.For<MediaBrowser.Controller.IServerApplicationHost>();

        var handle = await Manager().EnsureAsync("YouTube", "YouTube", CancellationToken.None);

        Assert.False(handle.Changed);
        Assert.Null(handle.Problem);
        Assert.Equal(Jellyfin.Data.Enums.CollectionType.musicvideos, collection.CollectionType);
        await _libraryManager.Received(1).UpdateItemAsync(collection, Arg.Any<BaseItem>(), ItemUpdateType.MetadataEdit, Arg.Any<CancellationToken>());
        Assert.Equal(["musicvideos.collection"], Directory.GetFiles(folder, "*.collection").Select(Path.GetFileName));
        serializer.Received(1).SerializeToFile(
            Arg.Is<LibraryOptions>(options => options.GetTypeOptions("MusicVideo")!.MetadataFetchers.Length == 0 && options.GetTypeOptions("Video") != null),
            Path.Combine(folder, "options.xml"));
    }

    [Fact]
    public async Task ALibraryJellyfinHasNoItemForYet_IsSwitchedOverByALaterSynchronization()
    {
        _libraries.Add(new VirtualFolderInfo { Name = "YouTube", Locations = [_paths.LibraryFolder], CollectionType = CollectionTypeOptions.homevideos, ItemId = Guid.NewGuid().ToString("N") });

        var handle = await Manager().EnsureAsync("YouTube", "YouTube", CancellationToken.None);

        Assert.Contains("could not be made a Music Videos library yet", handle.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChangedSetting_RenamesTheLibrary_AndReplacesItAtOnce()
    {
        _libraries.Add(Library("YouTube"));
        _renamer.RenameAsync("YouTube", "Clips").Returns(Task.FromResult<string?>(null));

        var handle = await Manager().EnsureAsync("Clips", "YouTube", CancellationToken.None);

        Assert.True(handle.Changed);
        Assert.Null(handle.Problem);
        await _libraryManager.Received(2).ValidateTopLibraryFolders(Arg.Any<CancellationToken>(), true);
    }

    [Fact]
    public async Task ARenameInTheDashboard_IsLeftAlone()
    {
        _libraries.Add(Library("Renamed By Hand"));

        var handle = await Manager().EnsureAsync("YouTube", "YouTube", CancellationToken.None);

        Assert.False(handle.Changed);
        Assert.Equal("Renamed By Hand", handle.Name);
        await _renamer.DidNotReceiveWithAnyArgs().RenameAsync(default!, default!);
    }

    [Fact]
    public async Task ARefusedRename_IsAProblemForTheStatusPage_NotAFailure()
    {
        _libraries.Add(Library("YouTube"));
        _renamer.RenameAsync("YouTube", "Clips").Returns(Task.FromResult<string?>("Another library is already named Clips."));

        var handle = await Manager().EnsureAsync("Clips", "YouTube", CancellationToken.None);

        Assert.False(handle.Changed);
        Assert.Equal("Another library is already named Clips.", handle.Problem);
    }

    [Fact]
    public async Task ALibraryWhoseFolderJellyfinHasNotMadeYet_IsTriedAgainLater()
    {
        _libraries.Add(Library("YouTube"));
        _root.Children = [];

        await Assert.ThrowsAsync<InvalidOperationException>(() => Manager().EnsureAsync("YouTube", "YouTube", CancellationToken.None));
    }

    [Fact]
    public void OtherLibraries_AreNeverMistakenForThisOne()
    {
        _libraries.Add(Library("YouTube", "/media/youtube"));

        Assert.Null(Manager().FindLibrary());
    }
}

[Collection("PluginInstance")]
public sealed class CompatibleSourceProviderTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly SyncStateStore _store;
    private readonly CompatibleSourceProvider _provider;
    private readonly Guid _itemId = Guid.NewGuid();

    public CompatibleSourceProviderTests()
    {
        var paths = new PluginPaths(_directory.Path);
        _store = new SyncStateStore(paths, new ListLogger<SyncStateStore>());
        var state = _store.Load();
        state.Items["u1"] = new ItemRecord { ItemId = _itemId, Owner = "alice" };
        state.Items["a1"] = new ItemRecord { ItemId = Guid.NewGuid(), IsAudio = true };
        _store.Save(state);
        var mediaSources = Substitute.For<IMediaSourceManager>();
        mediaSources.GetMediaStreams(default(Guid)).ReturnsForAnyArgs([]);
        _provider = new CompatibleSourceProvider(_store, new StreamLinks(() => "http://127.0.0.1:8096", new StreamSigner(paths, new ListLogger<StreamSigner>())), mediaSources);
    }

    public void Dispose() => _directory.Dispose();

    private Video Item(string uid, Guid? id = null) => new() { Id = id ?? _itemId, ProviderIds = new Dictionary<string, string> { [ItemWriter.FileIdProvider] = uid }, RunTimeTicks = 42 };

    [Fact]
    public async Task ThePluginsVideos_OfferTheCopy()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration());

        var source = Assert.Single(await _provider.GetMediaSources(Item("u1"), CancellationToken.None));

        Assert.Equal(CompatibleSourceProvider.SourceIdFor(_itemId), source.Id);
        Assert.Equal("mp4", source.Container);
        Assert.Equal(MediaProtocol.Http, source.Protocol);
        Assert.Contains("variant=compatible", source.Path, StringComparison.Ordinal);
        Assert.False(source.RequiresOpening);
        Assert.Equal(42, source.RunTimeTicks);
    }

    [Fact]
    public async Task NothingElse_OffersIt()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration());

        Assert.Empty(await _provider.GetMediaSources(new Video { Id = Guid.NewGuid() }, CancellationToken.None));
        Assert.Empty(await _provider.GetMediaSources(Item("u1", Guid.NewGuid()), CancellationToken.None));
        Assert.Empty(await _provider.GetMediaSources(Item("a1"), CancellationToken.None));

        PluginTestHost.WithConfiguration(new PluginConfiguration { AllowYtdlTranscoding = false });
        Assert.Empty(await _provider.GetMediaSources(Item("u1"), CancellationToken.None));
    }

    // Every source is offered with RequiresOpening off, so Jellyfin never has cause to ask.
    [Fact]
    public async Task OpeningASource_IsNotSupported()
    {
        await Assert.ThrowsAsync<NotSupportedException>(() => _provider.OpenMediaSource("token", [], CancellationToken.None));
    }
}

[Collection("PluginInstance")]
public sealed class FilterTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly SyncStateStore _store;
    private readonly ILibraryManager _libraryManager = Substitute.For<ILibraryManager>();
    private readonly IAuthorizationContext _authorization = Substitute.For<IAuthorizationContext>();
    private readonly Guid _itemId = Guid.NewGuid();
    private readonly User _bob = new("bob", "Default", "Default");

    public FilterTests()
    {
        _store = new SyncStateStore(new PluginPaths(_directory.Path), new ListLogger<SyncStateStore>());
        var state = _store.Load();
        state.Items["u1"] = new ItemRecord { ItemId = _itemId, Owner = "alice" };
        _store.Save(state);
        _authorization.GetAuthorizationInfo(Arg.Any<HttpContext>()).Returns(Task.FromResult(new AuthorizationInfo { User = _bob }));
        PluginTestHost.WithConfiguration(new PluginConfiguration());
    }

    public void Dispose() => _directory.Dispose();

    private static ActionContext Context(string template, Guid itemId, string query = "")
    {
        var http = new DefaultHttpContext();
        http.Request.QueryString = new QueryString(query);
        var route = new RouteData();
        route.Values["itemId"] = itemId.ToString("N");
        var descriptor = new ControllerActionDescriptor { AttributeRouteInfo = new AttributeRouteInfo { Template = template } };
        return new ActionContext(http, route, descriptor);
    }

    private async Task<(IActionResult? Result, bool Continued)> RunAction(string template, Guid itemId, string query = "")
    {
        var filter = new ItemAccessFilter(_store, _libraryManager, _authorization);
        var context = new ActionExecutingContext(Context(template, itemId, query), [], new Dictionary<string, object?>(), null!);
        var continued = false;
        await filter.OnActionExecutionAsync(context, () =>
        {
            continued = true;
            return Task.FromResult(new ActionExecutedContext(context, [], null!));
        });
        return (context.Result, continued);
    }

    [Fact]
    public async Task AnItemTheUserMayNotSee_IsNotFound_OnEveryEndpoint()
    {
        _libraryManager.GetItemById<BaseItem>(_itemId, _bob).Returns((BaseItem?)null);

        var (result, continued) = await RunAction("Videos/{itemId}/stream", _itemId, "?static=true");

        Assert.IsType<NotFoundResult>(result);
        Assert.False(continued);
    }

    [Fact]
    public async Task AnItemTheUserMaySee_PassesThrough()
    {
        _libraryManager.GetItemById<BaseItem>(_itemId, _bob).Returns(new Video { Id = _itemId });

        var (result, continued) = await RunAction("Videos/{itemId}/stream", _itemId, "?static=true");

        Assert.Null(result);
        Assert.True(continued);
    }

    // Switched off, the library stays visible but nothing in it plays.
    [Fact]
    public async Task SwitchedOff_ThePluginsItemsDoNotStream()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration { Enabled = false });
        _libraryManager.GetItemById<BaseItem>(_itemId, _bob).Returns(new Video { Id = _itemId });

        var (result, continued) = await RunAction("Videos/{itemId}/stream", _itemId, "?static=true");

        Assert.Equal(503, Assert.IsType<StatusCodeResult>(result).StatusCode);
        Assert.False(continued);
    }

    [Fact]
    public async Task JellyfinTranscoding_IsRefusedForThePluginsItems()
    {
        _libraryManager.GetItemById<BaseItem>(_itemId, _bob).Returns(new Video { Id = _itemId });

        var (result, _) = await RunAction("Videos/{itemId}/master.m3u8", _itemId);

        Assert.Equal(403, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Fact]
    public async Task OtherItems_AreNeverTouched()
    {
        var (result, continued) = await RunAction("Videos/{itemId}/master.m3u8", Guid.NewGuid());

        Assert.Null(result);
        Assert.True(continued);
        await _authorization.DidNotReceiveWithAnyArgs().GetAuthorizationInfo(default(HttpContext)!);
    }

    [Fact]
    public async Task PlaybackInfo_ForThePluginsItems_IsAdjusted()
    {
        var filter = new PlaybackInfoFilter(_store, new PlaybackPreparer(new FakeYtdlClient(), new ListLogger<PlaybackPreparer>()), new YtdlSecretSource(_ => null, _ => string.Empty), new ListLogger<PlaybackInfoFilter>());
        var info = new PlaybackInfoResponse
        {
            MediaSources =
            [
                new MediaSourceInfo { Id = _itemId.ToString("N"), SupportsDirectPlay = true, SupportsTranscoding = true, TranscodingUrl = "/x" },
                new MediaSourceInfo { Id = CompatibleSourceProvider.SourceIdFor(_itemId), SupportsDirectPlay = true }
            ]
        };
        var context = new ResultExecutingContext(Context(PlaybackInfoFilter.Route, _itemId), [], new ObjectResult(info), null!);
        var continued = false;

        await filter.OnResultExecutionAsync(context, () =>
        {
            continued = true;
            return Task.FromResult(new ResultExecutedContext(context, [], context.Result, null!));
        });

        Assert.True(continued);
        var only = Assert.Single(info.MediaSources);
        Assert.False(only.SupportsTranscoding);
        Assert.Null(info.ErrorCode);
    }

    // The original was probed and the client cannot play it, which is when the filter asks
    // ytdl-material for its H.264 copy.
    private PlaybackInfoResponse UnplayableOriginal() => new()
    {
        MediaSources =
        [
            new MediaSourceInfo
            {
                Id = _itemId.ToString("N"),
                MediaStreams = [new MediaStream { Type = MediaStreamType.Video, Codec = "av1" }],
                SupportsDirectPlay = false,
                SupportsDirectStream = false,
                SupportsTranscoding = false
            },
            new MediaSourceInfo { Id = CompatibleSourceProvider.SourceIdFor(_itemId), SupportsDirectPlay = true }
        ]
    };

    private async Task RunPlaybackInfo(PlaybackPreparer preparer, PlaybackInfoResponse info, ListLogger<PlaybackInfoFilter>? logger = null)
    {
        var filter = new PlaybackInfoFilter(_store, preparer, new YtdlSecretSource(_ => null, _ => string.Empty), logger ?? new ListLogger<PlaybackInfoFilter>());
        var context = new ResultExecutingContext(Context(PlaybackInfoFilter.Route, _itemId), [], new ObjectResult(info), null!);
        await filter.OnResultExecutionAsync(context, () => Task.FromResult(new ResultExecutedContext(context, [], context.Result, null!)));
    }

    private static PluginConfiguration Connected() => new() { YtdlUrl = "http://ytdl.example:17442", AdminApiKey = "ytdl_admin_test-key" };

    [Fact]
    public async Task PlaybackInfo_UnplayableOriginal_WithoutAConnection_ReportsNoCompatibleStream()
    {
        var preparer = new CannedPreparer(new PreparedCopy(new Uri("http://ytdl.example/copy"), null));
        var info = UnplayableOriginal();

        await RunPlaybackInfo(preparer, info);

        // The address and key are checked before ytdl-material is asked anything.
        Assert.Empty(preparer.Asked);
        Assert.Empty(info.MediaSources);
        Assert.Equal(PlaybackErrorCode.NoCompatibleStream, info.ErrorCode);
    }

    [Fact]
    public async Task PlaybackInfo_UnplayableOriginal_OffersYtdlsCopyFirst()
    {
        PluginTestHost.WithConfiguration(Connected());
        var preparer = new CannedPreparer(new PreparedCopy(new Uri("http://ytdl.example/copy"), null));
        var info = UnplayableOriginal();

        await RunPlaybackInfo(preparer, info);

        var asked = Assert.Single(preparer.Asked);
        Assert.Equal(("u1", "alice"), asked);
        Assert.Equal(CompatibleSourceProvider.SourceIdFor(_itemId), info.MediaSources[0].Id);
        Assert.All(info.MediaSources, source => Assert.False(source.SupportsTranscoding));
        Assert.Null(info.ErrorCode);
    }

    [Fact]
    public async Task PlaybackInfo_UnplayableOriginal_CopyUnavailable_LogsWhyAndDropsTheCopy()
    {
        PluginTestHost.WithConfiguration(Connected());
        var preparer = new CannedPreparer(new PreparedCopy(null, "ytdl-material could not make its copy."));
        var logger = new ListLogger<PlaybackInfoFilter>();
        var info = UnplayableOriginal();

        await RunPlaybackInfo(preparer, info, logger);

        Assert.Single(preparer.Asked);
        Assert.DoesNotContain(info.MediaSources, source => source.Id == CompatibleSourceProvider.SourceIdFor(_itemId));
        Assert.Equal(PlaybackErrorCode.NoCompatibleStream, info.ErrorCode);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("could not make its copy", StringComparison.Ordinal));
    }

    private sealed class CannedPreparer(PreparedCopy answer) : PlaybackPreparer(new FakeYtdlClient(), new ListLogger<PlaybackPreparer>())
    {
        public List<(string Uid, string? Owner)> Asked { get; } = new();

        public override Task<PreparedCopy> PrepareAsync(YtdlConnection connection, string uid, string? owner, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Asked.Add((uid, owner));
            return Task.FromResult(answer);
        }
    }
}
