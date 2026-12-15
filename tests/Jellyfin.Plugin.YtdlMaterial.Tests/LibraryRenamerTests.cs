using Jellyfin.Plugin.YtdlMaterial.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.YtdlMaterial.Tests;

/// <summary>
/// The rename runs Jellyfin's own dashboard action, found by name and built from Jellyfin's
/// services. These drive that reflection against a stand-in with the same shape, so what is
/// checked is how the action is found, built, called and read.
/// </summary>
public class LibraryRenamerTests
{
    private static (LibraryRenamer Renamer, RenameScript Script) Create(Func<string?, string?, Task<ActionResult>> answer)
    {
        var script = new RenameScript(answer);
        var services = new ServiceCollection().AddSingleton(script).BuildServiceProvider();
        var renamer = new LibraryRenamer(services, new ListLogger<LibraryRenamer>(), () => typeof(LibraryStructureController));
        return (renamer, script);
    }

    // No background rescan: the synchronization validates the library folders itself, straight
    // away, so the renamed library is in place before any item is written to it.
    [Fact]
    public async Task ARenameJellyfinAccepts_IsDone_WithoutARescan()
    {
        var (renamer, script) = Create((_, _) => Task.FromResult<ActionResult>(new NoContentResult()));

        Assert.Null(await renamer.RenameAsync("YouTube", "Clips"));
        Assert.Equal(("YouTube", "Clips", false), Assert.Single(script.Calls));
    }

    [Fact]
    public async Task ANameAnotherLibraryHas_IsReportedAsTaken()
    {
        var (renamer, _) = Create((_, _) => Task.FromResult<ActionResult>(new ConflictObjectResult("exists")));

        Assert.Equal("Another library is already named Clips.", await renamer.RenameAsync("YouTube", "Clips"));
    }

    [Fact]
    public async Task AnyOtherAnswer_IsReportedAsRefused()
    {
        var (renamer, _) = Create((_, _) => Task.FromResult<ActionResult>(new BadRequestResult()));

        Assert.Equal("Jellyfin refused to rename the library to Clips.", await renamer.RenameAsync("YouTube", "Clips"));
    }

    // Moving the library's folder can fail on disk; the library keeps its name and the status
    // page says to rename it from the dashboard instead.
    [Fact]
    public async Task AFailingRename_IsReportedNotThrown()
    {
        var (renamer, _) = Create((_, _) => throw new IOException("folder in use"));

        Assert.Equal("Renaming the library failed. Rename it under Dashboard, Libraries.", await renamer.RenameAsync("YouTube", "Clips"));
    }

    public sealed class RenameScript(Func<string?, string?, Task<ActionResult>> answer)
    {
        public List<(string? Name, string? NewName, bool Refresh)> Calls { get; } = new();

        public Task<ActionResult> Answer(string? name, string? newName, bool refresh)
        {
            Calls.Add((name, newName, refresh));
            return answer(name, newName);
        }
    }

    /// <summary>The shape of Jellyfin.Api's LibraryStructureController.RenameVirtualFolder.</summary>
    public sealed class LibraryStructureController(RenameScript script)
    {
        public Task<ActionResult> RenameVirtualFolder(string? name, string? newName, bool refreshLibrary)
            => script.Answer(name, newName, refreshLibrary);
    }
}
