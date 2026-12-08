using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests;

/// <summary>
/// The tests that make a <see cref="Plugin"/> run alone, beside no other test. Each new plugin becomes the static
/// <see cref="Plugin.Instance"/>, and Jellyfin's <c>BasePlugin</c> loads its settings on first read without holding off a
/// save: a test class running alongside that read <c>Plugin.Instance.Configuration</c> (the settings provider, the scan's
/// default triggers) could load the file over settings the plugin's test had just saved, and the key read back empty.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PluginInstanceCollection
{
    /// <summary>The collection's name.</summary>
    public const string Name = "Plugin.Instance";
}
