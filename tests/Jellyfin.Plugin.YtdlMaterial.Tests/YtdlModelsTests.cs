using Jellyfin.Plugin.YtdlMaterial.Ytdl;

namespace Jellyfin.Plugin.YtdlMaterial.Tests;

public class YtdlModelsTests
{
    [Fact]
    public void File_ReadsWhatTheLibraryShows()
    {
        var file = YtdlFile.Parse(FakeYtdlClient.Parse("""
            {
              "uid": "u1", "user_uid": "alice", "title": "  A title ", "description": "Words",
              "uploader": "Channel", "url": "https://www.youtube.com/watch?v=abcdefghijk",
              "source_id": "abcdefghijk", "source_extractor": "YouTube", "isAudio": false,
              "duration": 754.5, "upload_date": "2026-03-04", "registered": 1793361600000,
              "sub_id": "s1", "height": 1080, "path": "/app/video/alice/Some Title.webm",
              "category": { "name": "Science", "uid": "c1" }, "tags": ["a", "A", " b "],
              "chapters": [ { "start_time": 30, "end_time": 60, "title": "Two" }, { "start_time": 0, "end_time": 30, "title": "One" }, { "start_time": -1, "title": "bad" } ],
              "thumbnail_updated_at": 5
            }
            """))!;

        Assert.Equal("u1", file.Uid);
        Assert.Equal("alice", file.Owner);
        Assert.Equal("A title", file.Title);
        Assert.Equal("youtube", file.SourceExtractor);
        Assert.Equal(TimeSpan.FromSeconds(754.5), file.Duration);
        Assert.Equal(new DateTime(2026, 3, 4, 0, 0, 0, DateTimeKind.Utc), file.UploadDate);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1793361600000).UtcDateTime, file.Registered);
        Assert.Equal("webm", file.Container);
        Assert.Equal("Science", file.Category);
        Assert.Equal(["a", "b"], file.Tags);
        Assert.Equal(["One", "Two"], file.Chapters.Select(chapter => chapter.Title));
        Assert.Equal("5", file.ThumbnailVersion);
        Assert.False(file.IsShort);
    }

    [Fact]
    public void File_WithoutAUidIsSkipped()
    {
        Assert.Null(YtdlFile.Parse(FakeYtdlClient.Parse("{\"title\":\"no id\"}")));
    }

    [Theory]
    [InlineData("\"3:05\"", 185)]
    [InlineData("\"1:02:03\"", 3723)]
    [InlineData("42", 42)]
    public void Duration_ReadsNumbersAndOldClockStrings(string json, double seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), YtdlFile.ParseDuration(FakeYtdlClient.Parse("{\"duration\":" + json + "}")));
    }

    [Theory]
    [InlineData("20260304")]
    [InlineData("2026-03-04")]
    [InlineData("2026-03-04T10:00:00Z")]
    public void UploadDate_ReadsBothFormats(string value)
    {
        Assert.Equal(new DateTime(2026, 3, 4, 0, 0, 0, DateTimeKind.Utc), YtdlFile.ParseUploadDate(value));
    }

    [Fact]
    public void Registered_IgnoresNonsense()
    {
        Assert.Null(YtdlFile.ParseTimestamp(12));
        Assert.Null(YtdlFile.ParseTimestamp(null));
    }

    [Theory]
    [InlineData("https://www.youtube.com/shorts/abc", 600, true)]
    [InlineData("https://www.youtube.com/watch?v=abc", 45, true)]
    [InlineData("https://www.youtube.com/watch?v=abc", 61, false)]
    [InlineData("https://vimeo.com/123", 30, false)]
    [InlineData(null, 30, false)]
    public void Shorts_AreRecognizedByAddressOrLength(string? url, double seconds, bool expected)
    {
        Assert.Equal(expected, YtdlFile.IsShortVideo(url, TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void Shorts_AnExplicitFlagWins()
    {
        var notShort = YtdlFile.Parse(FakeYtdlClient.Parse("{\"uid\":\"u\",\"url\":\"https://www.youtube.com/watch?v=a\",\"duration\":20,\"media_type\":\"video\"}"))!;
        var isShort = YtdlFile.Parse(FakeYtdlClient.Parse("{\"uid\":\"u\",\"url\":\"https://www.youtube.com/watch?v=a\",\"duration\":200,\"is_short\":true}"))!;

        Assert.False(notShort.IsShort);
        Assert.True(isShort.IsShort);
    }

    [Theory]
    [InlineData("/a/b/c.MP4", "mp4")]
    [InlineData("C:\\videos\\c.mkv", "mkv")]
    [InlineData("/a/b/noextension", null)]
    [InlineData(null, null)]
    public void Container_ComesFromTheExtensionOnly(string? path, string? expected)
    {
        Assert.Equal(expected, YtdlFile.ParseContainer(path));
    }

    [Fact]
    public void Playlist_SkipsCategoriesAndFindsItsCover()
    {
        Assert.Null(YtdlPlaylist.Parse(FakeYtdlClient.Parse("{\"id\":\"c\",\"auto\":true,\"uids\":[]}"), "alice"));

        var playlist = YtdlPlaylist.Parse(FakeYtdlClient.Parse("{\"id\":\"p\",\"name\":\"Mix\",\"uids\":[\"b\",\"a\"]}"), "alice")!;
        Assert.Equal(["b", "a"], playlist.Uids);
        Assert.Equal("b", playlist.CoverFileUid);
        Assert.Equal("alice", playlist.Owner);
    }

    [Fact]
    public void UserAndSubscription_Parse()
    {
        var user = YtdlUser.Parse(FakeYtdlClient.Parse("{\"uid\":\"u1\",\"name\":\"Alice\",\"library_shared\":true,\"passhash\":\"x\"}"))!;
        Assert.Equal(new YtdlUser("u1", "Alice", true), user);

        var subscription = YtdlSubscription.Parse(FakeYtdlClient.Parse("{\"id\":\"s\",\"name\":\"Chan\",\"isPlaylist\":false}"), "alice")!;
        Assert.Equal(new YtdlSubscription("s", "alice", "Chan", false), subscription);
    }
    // Records written by older ytdl-material versions hold the duration as "m:ss" text.
    [Theory]
    [InlineData("{\"duration\":\"1:02:03\"}", 3723d)]
    [InlineData("{\"duration\":\"4:05\"}", 245d)]
    [InlineData("{\"duration\":\"1:2:3:4\"}", null)]
    [InlineData("{\"duration\":\"1:xx\"}", null)]
    [InlineData("{\"duration\":\"-1:00\"}", null)]
    [InlineData("{\"duration\":\"0:00\"}", null)]
    [InlineData("{\"duration\":true}", null)]
    [InlineData("{}", null)]
    public void Duration_ReadsSecondsOrOlderClockText(string json, double? expectedSeconds)
    {
        var duration = YtdlFile.ParseDuration(FakeYtdlClient.Parse(json));

        Assert.Equal(expectedSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null, duration);
    }

    [Fact]
    public void AccountsAndSubscriptionsWithoutAnId_AreSkipped()
    {
        Assert.Null(YtdlUser.Parse(FakeYtdlClient.Parse("{\"name\":\"nobody\"}")));
        Assert.Null(YtdlSubscription.Parse(FakeYtdlClient.Parse("{\"name\":\"Channel\"}"), "alice"));
    }

    // ytdl-material's field names have changed case between versions.
    [Fact]
    public void Json_FindsAPropertyInAnyCase_AndOnlyInAnObject()
    {
        Assert.True(JsonRead.TryGet(FakeYtdlClient.Parse("{\"Uid\":\"a\"}"), "uid", out var value));
        Assert.Equal("a", value.GetString());
        Assert.False(JsonRead.TryGet(FakeYtdlClient.Parse("{\"name\":\"a\"}"), "uid", out _));
        Assert.False(JsonRead.TryGet(FakeYtdlClient.Parse("[1]"), "uid", out _));
    }

    [Theory]
    [InlineData("{\"shared\":true}", true)]
    [InlineData("{\"shared\":false}", false)]
    [InlineData("{\"shared\":\"yes\"}", null)]
    [InlineData("{}", null)]
    public void Json_ReadsOnlyARealBooleanAsOne(string json, bool? expected)
    {
        Assert.Equal(expected, JsonRead.NullableBool(FakeYtdlClient.Parse(json), "shared"));
    }
}
