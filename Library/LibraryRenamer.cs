using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YtdlMaterial.Library;

/// <summary>
/// Renames a library the way Jellyfin's dashboard does.
/// </summary>
/// <remarks>
/// <para>
/// Jellyfin keeps no rename on its library manager: the dashboard's
/// <c>POST /Library/VirtualFolders/Name</c> action moves the library's folder and then rewrites
/// every user's library preferences (library access, home screen order, latest-items exclusions)
/// from the old library id to the new one, because a library's id derives from its folder's path.
/// Moving the folder without that rewrite would silently take the library away from users whose
/// access lists it by id.
/// </para>
/// <para>
/// So the plugin runs that same action, built from Jellyfin's own services. It is reached by name,
/// since the API assembly is not a package plugins compile against; if a future Jellyfin moves or
/// changes it, renaming reports itself unavailable and the library keeps its current name, which
/// the dashboard can still change. The library's items are untouched either way: they live in the
/// plugin's own folder, whose path never changes.
/// </para>
/// </remarks>
public class LibraryRenamer
{
    private const string ControllerType = "Jellyfin.Api.Controllers.LibraryStructureController, Jellyfin.Api";

    private readonly IServiceProvider _services;
    private readonly ILogger<LibraryRenamer> _logger;
    private readonly Func<Type?> _locateController;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryRenamer"/> class.
    /// </summary>
    /// <param name="services">Jellyfin's services, to build the action from.</param>
    /// <param name="logger">Logger.</param>
    public LibraryRenamer(IServiceProvider services, ILogger<LibraryRenamer> logger)
        : this(services, logger, () => Type.GetType(ControllerType, throwOnError: false))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryRenamer"/> class.
    /// </summary>
    /// <param name="services">Jellyfin's services, to build the action from.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="locateController">Finds the controller type that holds the rename action.</param>
    internal LibraryRenamer(IServiceProvider services, ILogger<LibraryRenamer> logger, Func<Type?> locateController)
    {
        _services = services;
        _logger = logger;
        _locateController = locateController;
    }

    /// <summary>
    /// Renames a library.
    /// </summary>
    /// <param name="currentName">The library's name now.</param>
    /// <param name="newName">The name to give it.</param>
    /// <returns><c>null</c> when renamed; otherwise why not, for the status page.</returns>
    public virtual async Task<string?> RenameAsync(string currentName, string newName)
    {
        var type = _locateController();
        var method = type?.GetMethod("RenameVirtualFolder", BindingFlags.Public | BindingFlags.Instance, [typeof(string), typeof(string), typeof(bool)]);
        if (type is null || method is null || !typeof(Task<ActionResult>).IsAssignableFrom(method.ReturnType))
        {
            _logger.LogWarning("This Jellyfin version offers no library rename the plugin can use; rename the library under Dashboard, Libraries instead");
            return "This Jellyfin version cannot rename the library from here. Rename it under Dashboard, Libraries.";
        }

        try
        {
            using var scope = _services.CreateScope();
            var controller = ActivatorUtilities.CreateInstance(scope.ServiceProvider, type);
            // No background rescan: the caller validates the library folders itself, straight
            // away, so the renamed library is in place before any item is written to it.
            var result = await ((Task<ActionResult>)method.Invoke(controller, [currentName, newName, false])!).ConfigureAwait(false);
            return result switch
            {
                NoContentResult => null,
                ConflictObjectResult or ConflictResult => "Another library is already named " + newName + ".",
                _ => "Jellyfin refused to rename the library to " + newName + "."
            };
        }
        catch (Exception ex) when (ex is TargetInvocationException or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogWarning(ex, "Renaming the library failed");
            return "Renaming the library failed. Rename it under Dashboard, Libraries.";
        }
    }
}
