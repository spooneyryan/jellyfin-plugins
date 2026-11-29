using System;
using System.Collections.Generic;
using Jellyfin.Plugin.TagCloud.Index;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TagCloud.Services;

/// <summary>
/// The person a people word names, with their photo's tag, for the picture card: looked up by name
/// (<c>ILibraryManager.GetPerson</c>, which finds and never creates), as the index keeps people. Kept per index generation,
/// at most <see cref="CacheSize"/> names; a name with no person is kept as none.
/// </summary>
internal sealed class PersonPictures
{
    /// <summary>How many people's photos are kept per index generation.</summary>
    public const int CacheSize = 5000;

    private readonly ILibraryManager _library;
    private readonly IImageProcessor? _images;
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private Dictionary<string, Picture> _people = new(StringComparer.Ordinal);
    private long _generation = -1;

    /// <summary>
    /// Initializes a new instance of the <see cref="PersonPictures"/> class.
    /// </summary>
    /// <param name="library">The library manager.</param>
    /// <param name="images">The image processor that gives a photo its tag; null leaves the people without one.</param>
    /// <param name="logger">The logger.</param>
    public PersonPictures(ILibraryManager library, IImageProcessor? images, ILogger logger)
    {
        _library = library;
        _images = images;
        _logger = logger;
    }

    /// <summary>
    /// Gets the person a word names and the tag of their photo.
    /// </summary>
    /// <param name="word">The word of a people source.</param>
    /// <param name="generation">The index generation the word comes from.</param>
    /// <returns>The person's id and photo tag (null without a photo), or null when the library has no such person.</returns>
    public (Guid Id, string? ImageTag)? Of(IndexedWord word, long generation)
    {
        ArgumentNullException.ThrowIfNull(word);
        lock (_lock)
        {
            if (_generation != generation || _people.Count > CacheSize)
            {
                _people = new Dictionary<string, Picture>(StringComparer.Ordinal);
                _generation = generation;
            }

            if (_people.TryGetValue(word.Key, out var known))
            {
                return known.Id is { } id ? (id, known.ImageTag) : null;
            }
        }

        var found = new Picture(null, null);
        try
        {
            if (_library.GetPerson(word.Text) is { } person)
            {
                found = new Picture(person.Id, ImageTag(_images, person));
            }
        }
#pragma warning disable CA1031 // A photo is decoration: no failure to find one may fail the cloud.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _logger.LogDebug(ex, "No photo for {Word}: the person lookup failed", word.Text);
            found = new Picture(null, null);
        }

        lock (_lock)
        {
            if (_generation == generation)
            {
                _people[word.Key] = found;
            }
        }

        return found.Id is { } foundId ? (foundId, found.ImageTag) : null;
    }

    /// <summary>
    /// Gets an item's primary image cache tag, as core's DtoService gives it in <c>ImageTags.Primary</c>.
    /// </summary>
    /// <param name="images">The image processor, or null.</param>
    /// <param name="item">The item, or null.</param>
    /// <returns>The tag, or null without an image, an item or an image processor.</returns>
    public static string? ImageTag(IImageProcessor? images, BaseItem? item)
    {
        var image = item?.GetImageInfo(ImageType.Primary, 0);
        return images is null || item is null || image is null ? null : images.GetImageCacheTag(item, image);
    }

    private sealed record Picture(Guid? Id, string? ImageTag);
}
