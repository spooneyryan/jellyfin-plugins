using System;
using Jellyfin.Plugin.TagCloud.Api.Models;
using Jellyfin.Plugin.TagCloud.Index;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.TagCloud.Services;

/// <summary>
/// The admin's view of the index over <see cref="TagCloudIndex"/>.
/// </summary>
internal sealed class TagCloudAdminService : ITagCloudAdmin
{
    private readonly TagCloudIndex _index;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="TagCloudAdminService"/> class.
    /// </summary>
    /// <param name="index">The index.</param>
    /// <param name="logger">The logger.</param>
    public TagCloudAdminService(TagCloudIndex index, ILogger? logger = null)
    {
        _index = index;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <inheritdoc />
    public TagCloudStatusDto GetStatus() => _index.Describe();

    /// <inheritdoc />
    public TagCloudStatusDto RequestRebuild(Guid? adminId)
    {
        if (adminId is { } id)
        {
            _logger.LogInformation("Admin {UserId} asked for a full rebuild of the Tag Cloud index", id);
        }
        else
        {
            _logger.LogInformation("An API key asked for a full rebuild of the Tag Cloud index");
        }

        // Read before the request: a build that starts after it has a higher number than this one's BuildsStarted, even
        // when it starts before this returns.
        var status = _index.Describe();
        _index.RequestRebuild(IndexBuildReason.Admin);
        return status;
    }
}
