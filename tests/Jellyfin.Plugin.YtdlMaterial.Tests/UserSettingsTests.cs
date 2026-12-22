using System.Text;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.YtdlMaterial.Api;
using Jellyfin.Plugin.YtdlMaterial.Configuration;
using Jellyfin.Plugin.YtdlMaterial.Library;
using Jellyfin.Plugin.YtdlMaterial.Models;
using Jellyfin.Plugin.YtdlMaterial.Sync;
using Jellyfin.Plugin.YtdlMaterial.Web;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Jellyfin.Plugin.YtdlMaterial.Tests;

public sealed class UserChoiceStoreTests : IDisposable
{
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    private UserChoiceStore Store() => new(new PluginPaths(_directory.Path), new ListLogger<UserChoiceStore>());

    [Fact]
    public void AChoice_IsKept_AndOnlyAChangeCounts()
    {
        var carol = Guid.NewGuid();

        Assert.True(Store().SetShowAllLibraries(carol, true));

        var reopened = Store();
        Assert.True(reopened.ShowsAllLibraries(carol));
        Assert.False(reopened.SetShowAllLibraries(carol, true));
        Assert.True(reopened.SetShowAllLibraries(carol, false));
        Assert.False(Store().ShowsAllLibraries(carol));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void Choices_CountOnlyWhileUsersMayUnfilterFilteredContent(bool filtering, bool allowed, bool counts)
    {
        var carol = Guid.NewGuid();
        var store = Store();
        store.SetShowAllLibraries(carol, true);

        var showing = store.ShowingAllLibraries(new PluginConfiguration { FilterContentByUser = filtering, AllowUserUnfilter = allowed });

        Assert.Equal(counts, showing.Contains(carol));
    }

    [Fact]
    public void AnUnreadableFile_FiltersEveryone()
    {
        File.WriteAllText(new PluginPaths(_directory.Path).UserChoicesFile, "{ not json");

        Assert.Empty(Store().ShowingAllLibraries(new PluginConfiguration { AllowUserUnfilter = true }));
    }
}

[Collection("PluginInstance")]
public sealed class UserSettingsControllerTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly List<LocalPlugin> _plugins = [];
    private readonly IAuthorizationContext _authorization = Substitute.For<IAuthorizationContext>();
    private readonly IUserManager _userManager = Substitute.For<IUserManager>();
    private readonly ITaskManager _taskManager = Substitute.For<ITaskManager>();
    private readonly SyncStateStore _store;
    private readonly UserChoiceStore _choices;
    private readonly LibraryFolderManager _folders;
    private readonly Guid _libraryId = Guid.NewGuid();
    private readonly User _carol = new("carol", "Default", "Default") { Id = Guid.NewGuid() };

    public UserSettingsControllerTests()
    {
        var paths = new PluginPaths(_directory.Path);
        _store = new SyncStateStore(paths, new ListLogger<SyncStateStore>());
        _choices = new UserChoiceStore(paths, new ListLogger<UserChoiceStore>());
        _folders = Substitute.For<LibraryFolderManager>(Substitute.For<ILibraryManager>(), paths, Substitute.For<LibraryRenamer>(Substitute.For<IServiceProvider>(), new ListLogger<LibraryRenamer>()), new ListLogger<LibraryFolderManager>());
        _folders.FindLibrary().Returns(new VirtualFolderInfo { Name = "YouTube", ItemId = _libraryId.ToString("N") });
        _plugins.Add(new LocalPlugin("/plugins/ytdl-material", true, new PluginManifest { Id = Plugin.PluginId, Status = PluginStatus.Active, Name = "ytdl-material" }));
        _authorization.GetAuthorizationInfo(Arg.Any<HttpContext>()).Returns(_ => Task.FromResult(new AuthorizationInfo { User = _carol }));

        var state = _store.Load();
        state.MultiUser = true;
        state.Accounts = [new AccountRecord { Uid = "alice", Name = "alice" }, new AccountRecord { Uid = "bob", Name = "bob", LibraryShared = true }];
        state.Items["a1"] = new ItemRecord { ItemId = Guid.NewGuid(), Owner = "alice" };
        _store.Save(state);
        Allow(true);
    }

    public void Dispose() => _directory.Dispose();

    private static void Allow(bool allowed) => PluginTestHost.WithConfiguration(new PluginConfiguration { AllowUserUnfilter = allowed });

    private UserSettingsController Controller()
    {
        var pluginManager = Substitute.For<IPluginManager>();
        pluginManager.Plugins.Returns(_plugins);
        return new UserSettingsController(pluginManager, _authorization, _choices, _store, _folders, new AccessWriter(_userManager, _choices, new ListLogger<AccessWriter>()), _taskManager)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    [Fact]
    public async Task Get_OffersTheChoice_InTheLibrarysSection_WhenAllowed()
    {
        var settings = (await Controller().GetUserSettings()).Value!;

        Assert.True(settings.Available);
        Assert.False(settings.ShowAllLibraries);
        Assert.Equal(_libraryId.ToString("N"), settings.LibraryId);
    }

    [Fact]
    public async Task Get_OffersNothing_UntilTheAdministratorAllowsIt()
    {
        _choices.SetShowAllLibraries(_carol.Id, true);
        Allow(false);

        var settings = (await Controller().GetUserSettings()).Value!;

        Assert.False(settings.Available);
        Assert.False(settings.ShowAllLibraries);
        Assert.Null(settings.LibraryId);
    }

    [Fact]
    public async Task Get_OffersNothing_InSingleUserMode()
    {
        var state = _store.Load();
        state.MultiUser = false;
        _store.Save(state);

        Assert.False((await Controller().GetUserSettings()).Value!.Available);
    }

    [Fact]
    public async Task Post_ShowsEverythingAtOnce_AndQueuesASynchronizationForPlaylists()
    {
        _carol.SetPreference(PreferenceKind.BlockedTags, ["Horror", "ytdl-material:alice", "ytdl-material:bob"]);

        var settings = (await Controller().SetUserSettings(new UserSettingsRequest { ShowAllLibraries = true })).Value!;

        Assert.True(settings.ShowAllLibraries);
        Assert.True(_choices.ShowsAllLibraries(_carol.Id));
        Assert.Equal(["Horror"], _carol.GetPreference(PreferenceKind.BlockedTags));
        await _userManager.Received(1).UpdateUserAsync(_carol);
        _taskManager.Received(1).QueueScheduledTask<SynchronizeTask>();
    }

    [Fact]
    public async Task Post_TakingItBack_FiltersAgain()
    {
        await Controller().SetUserSettings(new UserSettingsRequest { ShowAllLibraries = true });

        var settings = (await Controller().SetUserSettings(new UserSettingsRequest { ShowAllLibraries = false })).Value!;

        Assert.False(settings.ShowAllLibraries);
        Assert.Equal(["ytdl-material:alice", "ytdl-material:bob"], _carol.GetPreference(PreferenceKind.BlockedTags));
        _taskManager.Received(2).QueueScheduledTask<SynchronizeTask>();
    }

    [Fact]
    public async Task Post_TheSameChoiceAgain_ChangesNothing()
    {
        await Controller().SetUserSettings(new UserSettingsRequest { ShowAllLibraries = true });

        await Controller().SetUserSettings(new UserSettingsRequest { ShowAllLibraries = true });

        _taskManager.Received(1).QueueScheduledTask<SynchronizeTask>();
    }

    [Fact]
    public async Task Post_IsRefused_UntilTheAdministratorAllowsIt()
    {
        Allow(false);

        var result = await Controller().SetUserSettings(new UserSettingsRequest { ShowAllLibraries = true });

        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(result.Result).StatusCode);
        Assert.False(_choices.ShowsAllLibraries(_carol.Id));
        _taskManager.DidNotReceive().QueueScheduledTask<SynchronizeTask>();
    }

    [Fact]
    public async Task Post_WithoutABody_IsRefused_AndChangesNothing()
    {
        var result = await Controller().SetUserSettings(null);

        Assert.IsType<BadRequestResult>(result.Result);
        Assert.False(_choices.ShowsAllLibraries(_carol.Id));
        _taskManager.DidNotReceive().QueueScheduledTask<SynchronizeTask>();
    }

    [Fact]
    public async Task Post_WithoutAUser_IsRefused()
    {
        _authorization.GetAuthorizationInfo(Arg.Any<HttpContext>()).Returns(Task.FromResult(new AuthorizationInfo()));

        var result = await Controller().SetUserSettings(new UserSettingsRequest { ShowAllLibraries = true });

        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(result.Result).StatusCode);
    }

    [Fact]
    public async Task AnInactivePlugin_AnswersNothing()
    {
        _plugins[0] = new LocalPlugin("/plugins/ytdl-material", true, new PluginManifest { Id = Plugin.PluginId, Status = PluginStatus.Disabled, Name = "ytdl-material" });
        var controller = Controller();

        Assert.IsType<NotFoundResult>((await controller.GetUserSettings()).Result);
        Assert.IsType<NotFoundResult>((await controller.SetUserSettings(new UserSettingsRequest { ShowAllLibraries = true })).Result);
        Assert.IsType<NotFoundResult>(controller.GetClientScript());
        Assert.False(_choices.ShowsAllLibraries(_carol.Id));
    }

    [Fact]
    public void TheScript_IsServed_Uncached()
    {
        var controller = Controller();

        var result = Assert.IsType<FileStreamResult>(controller.GetClientScript());

        Assert.StartsWith("text/javascript", result.ContentType, StringComparison.Ordinal);
        Assert.Equal("no-cache", controller.Response.Headers.CacheControl.ToString());
        result.FileStream.Dispose();
    }
}

[Collection("PluginInstance")]
public sealed class ClientScriptMiddlewareTests : IDisposable
{
    private const string Page = "<!doctype html><html><head><title>Jellyfin</title></head><body></body></html>";

    private readonly TempDirectory _directory = new();
    private readonly List<LocalPlugin> _plugins = [new("/plugins/ytdl-material", true, new PluginManifest { Id = Plugin.PluginId, Status = PluginStatus.Active, Name = "ytdl-material" })];

    public ClientScriptMiddlewareTests()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration { AllowUserUnfilter = true });
    }

    public void Dispose() => _directory.Dispose();

    private ClientScriptMiddleware Middleware(RequestDelegate next, string? baseUrl = "")
    {
        var pluginManager = Substitute.For<IPluginManager>();
        pluginManager.Plugins.Returns(_plugins);
        return new ClientScriptMiddleware(next, pluginManager, baseUrl);
    }

    private static DefaultHttpContext Request(string path, string method = "GET")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Headers.AcceptEncoding = "gzip, br";
        context.Request.Headers.IfNoneMatch = "\"abc\"";
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static string Body(HttpContext context)
        => Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());

    // Jellyfin's static files arrive through SendFileAsync, past a replaced Response.Body.
    private RequestDelegate ServesThePage(int status = StatusCodes.Status200OK)
        => async context =>
        {
            var file = Path.Combine(_directory.Path, "index.html");
            await File.WriteAllTextAsync(file, Page);
            context.Response.StatusCode = status;
            context.Response.ContentType = "text/html";
            context.Response.Headers.ETag = "\"abc\"";
            context.Response.ContentLength = new FileInfo(file).Length;
            await context.Response.SendFileAsync(file);
        };

    [Theory]
    [InlineData("/web/", "")]
    [InlineData("/web/index.html", "")]
    [InlineData("/jellyfin/web/", "/jellyfin")]
    [InlineData("/JellyFin/Web/Index.html", "/jellyfin/")]
    public async Task JellyfinWebsPage_GetsTheScript_Uncompressed_AndWhole(string path, string baseUrl)
    {
        var context = Request(path);
        HttpRequest? seen = null;
        RequestDelegate page = ServesThePage();

        await Middleware(
            async inner =>
            {
                seen = inner.Request;
                await page(inner);
            },
            baseUrl).InvokeAsync(context);

        var body = Body(context);
        Assert.Contains(ClientScriptMiddleware.ScriptTag + "</head>", body, StringComparison.Ordinal);
        Assert.Equal(Encoding.UTF8.GetByteCount(body), context.Response.ContentLength);
        Assert.False(context.Response.Headers.ContainsKey("ETag"));
        Assert.False(seen!.Headers.ContainsKey("Accept-Encoding"));
        Assert.False(seen.Headers.ContainsKey("If-None-Match"));
    }

    [Theory]
    [InlineData("/web/main.jellyfin.bundle.js", "GET")]
    [InlineData("/web/", "HEAD")]
    [InlineData("/Items", "GET")]
    [InlineData("/web/", "GET")]
    public async Task EverythingElse_PassesStraightThrough(string path, string method)
    {
        var context = Request(path, method);
        RequestDelegate page = ServesThePage();

        // The last case: the page, but under another base URL than Jellyfin's.
        await Middleware(page, path == "/web/" && method == "GET" ? "/jellyfin" : string.Empty).InvokeAsync(context);

        Assert.Equal(Page, Body(context));
        Assert.Equal("gzip, br", context.Request.Headers.AcceptEncoding.ToString());
    }

    [Fact]
    public async Task WhileUsersMayNotUnfilter_JellyfinWebIsUntouched()
    {
        PluginTestHost.WithConfiguration(new PluginConfiguration { AllowUserUnfilter = false });
        var context = Request("/web/");

        await Middleware(ServesThePage()).InvokeAsync(context);

        Assert.Equal(Page, Body(context));
        Assert.Equal("gzip, br", context.Request.Headers.AcceptEncoding.ToString());
    }

    [Fact]
    public async Task AnInactivePlugin_LeavesJellyfinWebUntouched()
    {
        _plugins[0] = new LocalPlugin("/plugins/ytdl-material", true, new PluginManifest { Id = Plugin.PluginId, Status = PluginStatus.Disabled, Name = "ytdl-material" });
        var context = Request("/web/");

        await Middleware(ServesThePage()).InvokeAsync(context);

        Assert.Equal(Page, Body(context));
    }

    [Fact]
    public async Task AnythingButThePage_IsPassedOnAsItCame()
    {
        var context = Request("/web/");

        await Middleware(ServesThePage(StatusCodes.Status404NotFound)).InvokeAsync(context);

        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
        Assert.Equal(Page, Body(context));
        Assert.Equal("\"abc\"", context.Response.Headers.ETag.ToString());
    }

    [Theory]
    [InlineData("<html><body>no head</body></html>")]
    [InlineData("<html><head>" + ClientScriptMiddleware.ScriptTag + "</head></html>")]
    public void TheScript_IsAddedOnlyToAHead_AndOnlyOnce(string page)
    {
        var bytes = Encoding.UTF8.GetBytes(page);

        Assert.False(ClientScriptMiddleware.TryAddScript(bytes, out var result));
        Assert.Same(bytes, result);
    }
}

public class ClientScriptStartupTests
{
    // The filter puts the script middleware in front of Jellyfin's own pipeline, built from
    // Jellyfin's services, and hands every request on.
    [Fact]
    public async Task TheStartupFilter_InstallsTheMiddlewareAheadOfThePipeline()
    {
        var configuration = Substitute.For<IConfigurationManager>();
        configuration.GetConfiguration("network").Returns(new NetworkConfiguration());
        var plugins = Substitute.For<IPluginManager>();
        plugins.Plugins.Returns([]);
        var services = new ServiceCollection()
            .AddSingleton(configuration)
            .AddSingleton(plugins)
            .BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        var reached = false;

        new ClientScriptStartupFilter().Configure(rest => rest.Run(_ =>
        {
            reached = true;
            return Task.CompletedTask;
        }))(app);
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = "/System/Info";
        await app.Build()(context);

        Assert.True(reached);
    }
}
