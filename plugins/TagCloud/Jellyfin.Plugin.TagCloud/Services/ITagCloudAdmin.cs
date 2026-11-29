using System;
using Jellyfin.Plugin.TagCloud.Api.Models;

namespace Jellyfin.Plugin.TagCloud.Services;

/// <summary>
/// The admin's view of the index (<c>/TagCloud/Admin</c>).
/// </summary>
public interface ITagCloudAdmin
{
    /// <summary>
    /// Gets the index's state.
    /// </summary>
    /// <returns>The status.</returns>
    TagCloudStatusDto GetStatus();

    /// <summary>
    /// Asks for a full rebuild of the index; it runs in the background.
    /// </summary>
    /// <param name="adminId">The admin who asked, for the log; null for a request made with an API key.</param>
    /// <returns>The status just before the rebuild is asked for.</returns>
    TagCloudStatusDto RequestRebuild(Guid? adminId);
}
