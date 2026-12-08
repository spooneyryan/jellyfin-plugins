using System;
using System.IO;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Jellyfin.Plugin.TrackNames.Tests;

/// <summary>
/// The server services the registrator's services take, as fakes: a data folder (nothing is written there unless a test
/// writes), a task manager without tasks, and empty library, stream and encoder mocks.
/// </summary>
internal static class ServerFakes
{
    /// <summary>
    /// Adds the fakes.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="dataPath">The data folder; by default a new name under the temp folder, not created.</param>
    /// <returns>The task manager's mock.</returns>
    public static Mock<ITaskManager> Add(IServiceCollection services, string? dataPath = null)
    {
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.DataPath).Returns(dataPath ?? Path.Combine(Path.GetTempPath(), "tracknames-tests-" + Guid.NewGuid().ToString("N")));
        var tasks = new Mock<ITaskManager>();
        tasks.SetupGet(t => t.ScheduledTasks).Returns([]);
        services.AddSingleton(paths.Object);
        services.AddSingleton(tasks.Object);
        services.AddSingleton(Mock.Of<IMediaStreamRepository>());
        services.AddSingleton(Mock.Of<ILibraryManager>());
        services.AddSingleton(Mock.Of<IMediaEncoder>());
        return tasks;
    }
}
