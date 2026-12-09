using Jellyfin.Plugin.YtdlMaterial.Library;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;
using AudioItem = MediaBrowser.Controller.Entities.Audio.Audio;

namespace Jellyfin.Plugin.YtdlMaterial.Tests;

public class ItemWriterTests
{
    private static YtdlFile File(string? owner = "alice") => new()
    {
        Uid = "u1",
        Owner = owner,
        Title = "Title",
        Description = "Overview",
        Uploader = "Channel",
        SourceUrl = "https://www.youtube.com/watch?v=abc",
        Duration = TimeSpan.FromMinutes(3),
        UploadDate = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc),
        Registered = new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc),
        Container = "webm",
        Category = "Science",
        Tags = ["one", "ytdl-material:forged"],
        Categories = ["Education", "science"]
    };

    [Fact]
    public void Apply_MapsYtdlMaterialsRecordOntoTheItem()
    {
        var video = new Video { Id = Guid.NewGuid() };

        ItemWriter.Apply(video, File(), "http://127.0.0.1:8096/Plugins/YtdlMaterial/Stream/u1?sig=x");

        Assert.Equal("Title", video.Name);
        Assert.Equal("Overview", video.Overview);
        Assert.Equal("http://127.0.0.1:8096/Plugins/YtdlMaterial/Stream/u1?sig=x", video.Path);
        Assert.Equal(new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), video.PremiereDate);
        Assert.Equal(2026, video.ProductionYear);
        Assert.Equal(new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc), video.DateCreated);
        Assert.Equal(TimeSpan.FromMinutes(3).Ticks, video.RunTimeTicks);
        Assert.Equal(["Channel"], video.Studios);
        Assert.Equal("webm", video.Container);
        Assert.Equal(VideoType.VideoFile, video.VideoType);
        Assert.Equal(video.Id.ToString("N"), video.PresentationUniqueKey);

        // The owner tag comes first and cannot be forged by a source tag of the same shape.
        Assert.Equal(["ytdl-material:alice", "one"], video.Tags);
        Assert.Equal(["Science", "Education"], video.Genres);
        Assert.Equal("u1", video.ProviderIds[ItemWriter.FileIdProvider]);
        Assert.Equal("https://www.youtube.com/watch?v=abc", video.ProviderIds[ItemWriter.SourceUrlProvider]);
    }

    [Fact]
    public void Apply_SingleUserItemsCarryNoOwnerTag_AndAudioNamesItsArtist()
    {
        var audio = new AudioItem { Id = Guid.NewGuid() };

        ItemWriter.Apply(audio, File(owner: null) with { IsAudio = true, SourceUrl = null }, "http://x");

        Assert.Equal(["one"], audio.Tags);
        Assert.Equal(["Channel"], audio.Artists);
        Assert.False(audio.ProviderIds.ContainsKey(ItemWriter.SourceUrlProvider));
    }

    [Fact]
    public void Fingerprint_ChangesWithAnythingWritten()
    {
        var file = File();
        var baseline = ItemWriter.Fingerprint(file, "path");

        Assert.Equal(baseline, ItemWriter.Fingerprint(file, "path"));
        Assert.NotEqual(baseline, ItemWriter.Fingerprint(file, "other path"));
        Assert.NotEqual(baseline, ItemWriter.Fingerprint(file with { Title = "New" }, "path"));
        Assert.NotEqual(baseline, ItemWriter.Fingerprint(file with { Owner = "bob" }, "path"));
        Assert.NotEqual(baseline, ItemWriter.Fingerprint(file with { Chapters = [new YtdlChapter(1, "c")] }, "path"));
    }
}

public class LibraryOptionsTests
{
    [Fact]
    public void NewLibraries_FetchNothing_AndNeverReadEveryVideo()
    {
        var options = LibraryFolderManager.CreateOptions("/data/ytdl-material/library");

        Assert.Equal("/data/ytdl-material/library", Assert.Single(options.PathInfos).Path);
        Assert.False(options.EnableRealtimeMonitor);
        Assert.False(options.EnablePhotos);
        Assert.False(options.EnableTrickplayImageExtraction);
        Assert.False(options.EnableChapterImageExtraction);
        Assert.False(options.SaveLocalMetadata);
        Assert.Empty(options.MetadataSavers!);
        Assert.Equal(["MusicVideo", "Video", "Audio"], options.TypeOptions.Select(type => type.Type));
        Assert.All(options.TypeOptions, type =>
        {
            Assert.Empty(type.MetadataFetchers);
            Assert.Empty(type.ImageFetchers);
        });
    }
}

public class SyncStateTests
{
    [Fact]
    public void State_RoundTrips_AndFindsItemsBothWays()
    {
        using var directory = new TempDirectory();
        var store = new SyncStateStore(new PluginPaths(directory.Path), new ListLogger<SyncStateStore>());
        var itemId = Guid.NewGuid();

        var state = store.Load();
        state.LibraryHash = "h";
        state.Items["u1"] = new ItemRecord { ItemId = itemId, Owner = "alice" };
        store.Save(state);

        var reopened = new SyncStateStore(new PluginPaths(directory.Path), new ListLogger<SyncStateStore>());
        Assert.Equal("h", reopened.Load().LibraryHash);
        Assert.Equal("alice", reopened.FindItem("u1")?.Owner);
        Assert.Equal("u1", reopened.FindByItemId(itemId)?.Uid);
        Assert.Null(reopened.FindByItemId(Guid.NewGuid()));
    }

    [Fact]
    public void Load_HandsOutCopies()
    {
        using var directory = new TempDirectory();
        var store = new SyncStateStore(new PluginPaths(directory.Path), new ListLogger<SyncStateStore>());

        store.Load().Items["u1"] = new ItemRecord();

        Assert.Empty(store.Load().Items);
    }

    [Fact]
    public void AnUnreadableState_StartsAfresh()
    {
        using var directory = new TempDirectory();
        var paths = new PluginPaths(directory.Path);
        System.IO.File.WriteAllText(paths.StateFile, "{ not json");

        var store = new SyncStateStore(paths, new ListLogger<SyncStateStore>());

        Assert.Empty(store.Load().Items);
    }

    [Theory]
    [InlineData("abc-DEF_123", "abc-DEF_123")]
    [InlineData("../../etc/passwd", null)]
    [InlineData("a/b", null)]
    public void FileNames_NeverLeaveTheImagesFolder(string id, string? expected)
    {
        var name = PluginPaths.SafeName(id);

        if (expected is not null)
        {
            Assert.Equal(expected, name);
        }

        Assert.DoesNotContain('/', name);
        Assert.DoesNotContain("..", name, StringComparison.Ordinal);
        Assert.NotEqual(PluginPaths.SafeName("a_b"), PluginPaths.SafeName("a/b"));
    }
}
