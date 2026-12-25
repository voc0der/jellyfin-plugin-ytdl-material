using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;

namespace Jellyfin.Plugin.YtdlMaterial.Tests;

public class YtdlConnectionTests
{
    [Theory]
    [InlineData("http://ytdl:17442", "http://ytdl:17442/")]
    [InlineData("http://ytdl:17442/", "http://ytdl:17442/")]
    [InlineData("http://ytdl:17442/api", "http://ytdl:17442/")]
    [InlineData("https://example.org/ytdl", "https://example.org/ytdl/")]
    [InlineData("https://example.org/ytdl/api/", "https://example.org/ytdl/")]
    [InlineData("  http://192.168.1.20:17442  ", "http://192.168.1.20:17442/")]
    public void ParseBaseUri_KeepsTheUrlBaseAndDropsATrailingApi(string input, string expected)
    {
        Assert.Equal(expected, YtdlConnection.ParseBaseUri(input).AbsoluteUri);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ytdl:17442")]
    [InlineData("ftp://ytdl")]
    [InlineData("http://user:pass@ytdl:17442")]
    [InlineData("http://ytdl:17442/?x=1")]
    [InlineData("http://ytdl:17442/#/player")]
    public void ParseBaseUri_RefusesWhatIsNotABaseAddress(string input)
    {
        Assert.Throws<YtdlConfigurationException>(() => YtdlConnection.ParseBaseUri(input));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("key with spaces")]
    [InlineData("line\nbreak")]
    [InlineData("ключ")]
    public void Create_RefusesKeysThatCannotTravelInAHeader(string key)
    {
        Assert.Throws<YtdlConfigurationException>(() => YtdlConnection.Create("http://ytdl:17442", key));
    }

    [Fact]
    public void Create_RefusesAKeyTooLongToBeOne()
    {
        Assert.Equal(512, YtdlConnection.Create("http://ytdl:17442", new string('k', 512)).ApiKey.Length);
        Assert.Throws<YtdlConfigurationException>(() => YtdlConnection.Create("http://ytdl:17442", new string('k', 513)));
    }

    [Fact]
    public void Build_StaysUnderTheApiRoot()
    {
        var connection = YtdlConnection.Create("https://example.org/ytdl", "ytdl_admin_x");

        Assert.Equal("https://example.org/ytdl/api/getAllFiles", connection.Build("getAllFiles").AbsoluteUri);
        Assert.Equal("https://example.org/ytdl/api/stream?uid=a%20b&library=alice", connection.Build("stream", [new("uid", "a b"), new("library", "alice")]).AbsoluteUri);
        Assert.Throws<YtdlConfigurationException>(() => connection.Build("../../etc/passwd"));
    }

    [Fact]
    public void Fingerprint_ChangesWithTheKeyButNeverHoldsIt()
    {
        var one = YtdlConnection.Create("http://ytdl:17442", "ytdl_admin_one");
        var two = YtdlConnection.Create("http://ytdl:17442", "ytdl_admin_two");

        Assert.NotEqual(one.Fingerprint, two.Fingerprint);
        Assert.DoesNotContain("ytdl_admin_one", one.Fingerprint, StringComparison.Ordinal);
        Assert.DoesNotContain("ytdl_admin", one.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void BuildPlaybackLink_AcceptsOnlyTheDocumentedShape()
    {
        var connection = Connections.Default();
        var token = new string('a', 43);

        var link = connection.BuildPlaybackLink("/api/stream?uid=abc&playback_token=" + token, "abc");
        Assert.Equal("http://ytdl:17442/api/stream?uid=abc&playback_token=" + token, link?.AbsoluteUri);

        Assert.Null(connection.BuildPlaybackLink("/api/stream?uid=other&playback_token=" + token, "abc"));
        Assert.Null(connection.BuildPlaybackLink("/api/stream?uid=abc&playback_token=" + token + "&library=x", "abc"));
        Assert.Null(connection.BuildPlaybackLink("https://evil.example/api/stream?uid=abc&playback_token=" + token, "abc"));
        Assert.Null(connection.BuildPlaybackLink("/api/stream?uid=abc&playback_token=short", "abc"));
        Assert.Null(connection.BuildPlaybackLink("/api/stream?uid=abc&playback_token", "abc"));
        Assert.Null(connection.BuildPlaybackLink(null, "abc"));
    }

    // The token goes back out in a URL, so it must be the plain token ytdl-material issues.
    [Theory]
    [InlineData("%2F%2Faaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("aaaaaaaaaaaaaaaaaaaa%0D%0AX-Injected")]
    [InlineData("aaaaaaaaaaaaaaaaaaaa%0A")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void BuildPlaybackLink_RefusesATokenThatIsNotAPlainToken(string token)
    {
        Assert.Null(Connections.Default().BuildPlaybackLink("/api/stream?uid=abc&playback_token=" + token, "abc"));
    }
}

public class YtdlSecretSourceTests
{
    [Fact]
    public void EnvironmentWinsOverTheStoredKey()
    {
        var source = new YtdlSecretSource(name => name == YtdlSecretSource.ApiKeyVariable ? " from-env " : null, _ => throw new IOException());
        var configuration = new PluginConfiguration { AdminApiKey = "stored" };

        Assert.Equal("from-env", source.ResolveApiKey(configuration));
    }

    [Fact]
    public void TheFileFormWinsOverTheValueForm()
    {
        var variables = new Dictionary<string, string?>
        {
            [YtdlSecretSource.ApiKeyFileVariable] = "/run/secrets/ytdl",
            [YtdlSecretSource.ApiKeyVariable] = "from-value"
        };
        var source = new YtdlSecretSource(name => variables.GetValueOrDefault(name), path => path == "/run/secrets/ytdl" ? "from-file\n" : throw new FileNotFoundException());

        Assert.Equal("from-file", source.GetEnvironmentApiKey());
    }

    [Fact]
    public void AnUnreadableFileSuppliesNothing()
    {
        var source = new YtdlSecretSource(name => name == YtdlSecretSource.ApiKeyFileVariable ? "/missing" : null, _ => throw new FileNotFoundException());

        Assert.Null(source.GetEnvironmentApiKey());
        Assert.Equal("stored", source.ResolveApiKey(new PluginConfiguration { AdminApiKey = " stored " }));
        Assert.Null(source.ResolveApiKey(new PluginConfiguration()));
    }

    // The settings page makes the key's field inert when the environment supplies the key.
    [Fact]
    public void TheConfiguration_SaysWhetherTheEnvironmentSuppliesTheKey()
    {
        string[] variables = [YtdlSecretSource.ApiKeyVariable, YtdlSecretSource.ApiKeyFileVariable];
        var previous = variables.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        var configuration = new PluginConfiguration { AdminApiKey = "stored" };
        try
        {
            foreach (var name in variables)
            {
                Environment.SetEnvironmentVariable(name, null);
            }

            Assert.False(configuration.AdminApiKeyFromEnvironment);

            Environment.SetEnvironmentVariable(YtdlSecretSource.ApiKeyVariable, "from-env");

            Assert.True(configuration.AdminApiKeyFromEnvironment);
        }
        finally
        {
            foreach (var (name, value) in previous)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    [Fact]
    public void TheVariablesAreNotPrefixedJellyfin()
    {
        // Jellyfin logs every JELLYFIN_ variable with its value at startup.
        Assert.False(YtdlSecretSource.ApiKeyVariable.StartsWith("JELLYFIN_", StringComparison.Ordinal));
        Assert.False(YtdlSecretSource.ApiKeyFileVariable.StartsWith("JELLYFIN_", StringComparison.Ordinal));
    }
}
