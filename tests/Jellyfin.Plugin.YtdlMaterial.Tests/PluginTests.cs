using Jellyfin.Data.Events.Users;
using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Library;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Events;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Jellyfin.Plugin.YtdlMaterial.Tests;

[Collection("PluginInstance")]
public class PluginTests
{
    [Fact]
    public void PluginId_IsThisPluginsOwnGuid()
    {
        // scripts/verify-plugin-guid.sh enforces this across the repository; this pins the
        // value the assembly itself reports.
        Assert.Equal(Guid.Parse("cc042ae4-6079-43ed-ba0c-5a6a4ac3306d"), Plugin.PluginId);
    }

    [Fact]
    public void Plugin_ExposesItsIdentity()
    {
        var plugin = PluginTestHost.WithConfiguration(new PluginConfiguration());

        Assert.Equal("ytdl-material", plugin.Name);
        Assert.Equal(Plugin.PluginId, plugin.Id);
        Assert.False(string.IsNullOrWhiteSpace(plugin.Description));
        Assert.Same(plugin, Plugin.Instance);
    }

    [Fact]
    public void Plugin_ServesTheEmbeddedConfigurationPage()
    {
        var plugin = PluginTestHost.WithConfiguration(new PluginConfiguration());

        var page = Assert.Single(plugin.GetPages());

        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(page.EmbeddedResourcePath);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        Assert.Contains(Plugin.PluginId.ToString("D"), reader.ReadToEnd(), StringComparison.Ordinal);
    }

    [Fact]
    public void Plugin_EmbedsTheUserSettingsScript()
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(Api.UserSettingsController.ClientScriptResource);

        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        Assert.Contains("Plugins/YtdlMaterial/UserSettings", reader.ReadToEnd(), StringComparison.Ordinal);
    }

    [Fact]
    public void ServiceRegistrator_RegistersTheHostedServiceTheConsumerAndBothFilters()
    {
        var services = new ServiceCollection();

        new PluginServiceRegistrator().RegisterServices(services, Substitute.For<IServerApplicationHost>());

        Assert.Contains(services, service => service.ServiceType == typeof(IHostedService) && service.ImplementationType == typeof(SyncScheduler));
        Assert.Contains(services, service => service.ServiceType == typeof(IEventConsumer<UserCreatedEventArgs>) && service.ImplementationType == typeof(NewUserAccess));
        Assert.Contains(services, service => service.ServiceType == typeof(Microsoft.AspNetCore.Hosting.IStartupFilter) && service.ImplementationType == typeof(Web.ClientScriptStartupFilter));
        Assert.Contains(services, service => service.ServiceType == typeof(UserChoiceStore));

        using var provider = services.BuildServiceProvider();
        var filters = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<MvcOptions>>().Value.Filters.OfType<ServiceFilterAttribute>().Select(filter => filter.ServiceType.Name).ToArray();
        Assert.Equal(["ItemAccessFilter", "PlaybackInfoFilter"], filters);
    }
}

[Collection("PluginInstance")]
public class PluginConfigurationTests
{
    [Fact]
    public void Defaults_MatchTheSpecification()
    {
        var configuration = new PluginConfiguration();

        Assert.True(configuration.Enabled);
        Assert.Equal("YouTube", configuration.LibraryName);
        Assert.Equal(60, configuration.SyncIntervalMinutes);
        Assert.True(configuration.ImportChannels);
        Assert.True(configuration.ImportPlaylists);
        Assert.True(configuration.ImportStandaloneVideos);
        Assert.True(configuration.ImportSubscriptions);
        Assert.False(configuration.ImportAudio);
        Assert.True(configuration.AudioOnlyInPlaylists);
        Assert.True(configuration.ImportShorts);
        Assert.True(configuration.SyncDeletions);
        Assert.True(configuration.AllowYtdlTranscoding);
        Assert.False(configuration.AllowJellyfinTranscoding);
        Assert.Equal(120, configuration.PlaybackPreparationTimeoutSeconds);
        Assert.True(configuration.FilterContentByUser);
        Assert.False(configuration.AllowUserUnfilter);
        Assert.False(configuration.DebugLogging);
    }

    [Theory]
    [InlineData(0, 60)]
    [InlineData(1, 5)]
    [InlineData(90, 90)]
    [InlineData(1_000_000, 10080)]
    public void SyncInterval_IsClamped(int minutes, int expected)
    {
        Assert.Equal(TimeSpan.FromMinutes(expected), new PluginConfiguration { SyncIntervalMinutes = minutes }.GetSyncInterval());
    }

    [Theory]
    [InlineData(0, 120)]
    [InlineData(30, 30)]
    [InlineData(5000, 900)]
    public void PreparationTimeout_IsClamped(int seconds, int expected)
    {
        Assert.Equal(TimeSpan.FromSeconds(expected), new PluginConfiguration { PlaybackPreparationTimeoutSeconds = seconds }.GetPlaybackPreparationTimeout());
    }

    [Theory]
    [InlineData(null, "YouTube")]
    [InlineData("  ", "YouTube")]
    [InlineData("  Clips ", "Clips")]
    public void LibraryName_IsTrimmedWithADefault(string? name, string expected)
    {
        Assert.Equal(expected, new PluginConfiguration { LibraryName = name! }.GetLibraryName());
    }

    [Fact]
    public void LibraryName_IsBounded()
    {
        Assert.Equal(PluginConfiguration.MaximumLibraryNameLength, new PluginConfiguration { LibraryName = new string('x', 500) }.GetLibraryName().Length);
    }
    [Fact]
    public void Paths_KeepEverythingUnderJellyfinsDataFolder()
    {
        var applicationPaths = Substitute.For<IApplicationPaths>();
        applicationPaths.DataPath.Returns("/config/data");

        var paths = new PluginPaths(applicationPaths);

        Assert.Equal(Path.Join("/config/data", "ytdl-material"), paths.Root);
    }

    // Jellyfin stores a task's triggers under its key, so a new key would drop the schedule.
    [Fact]
    public async Task SynchronizeTask_KeepsItsKey_AndRunsWithTheSavedSettings()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration());
        var synchronizer = Substitute.For<Synchronizer>(
            new YtdlSecretSource(_ => null, _ => string.Empty),
            null!, null!, null!, null!, null!, null!, null!, null!, null!, new ListLogger<Synchronizer>());
        var task = new SynchronizeTask(synchronizer);

        await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        await synchronizer.Received(1).RunAsync(Plugin.Instance!.Configuration, Arg.Any<IProgress<double>>(), CancellationToken.None);
        Assert.Equal("YtdlMaterialSynchronize", task.Key);
        Assert.Equal("ytdl-material", task.Category);
        Assert.False(string.IsNullOrWhiteSpace(task.Name));
        Assert.False(string.IsNullOrWhiteSpace(task.Description));
    }
}
