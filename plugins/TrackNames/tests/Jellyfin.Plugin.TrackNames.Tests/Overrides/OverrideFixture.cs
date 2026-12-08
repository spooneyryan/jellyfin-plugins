using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.Kit.TestSupport.Time;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.History;
using Jellyfin.Plugin.TrackNames.Overrides;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using Moq;

namespace Jellyfin.Plugin.TrackNames.Tests.Overrides;

/// <summary>
/// Kept names against a stream repository that keeps rows as Jellyfin's does (each save replaces an item's rows, each
/// read gives copies), a library of movies whose files are real files in a temp folder (their size and last-write time
/// are what the applier looks at), and the store in that folder.
/// </summary>
internal sealed class OverrideFixture : IDisposable
{
    /// <summary>A file's last-write time in these tests.</summary>
    public static readonly DateTime Written = new(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly TempDirectory _temp = new();
    private readonly Dictionary<Guid, BaseItem> _items = [];

    public OverrideFixture(bool decorator = true)
    {
        Time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        Repository = new RowRepository();
        Library = new Mock<ILibraryManager>();
        Library.Setup(l => l.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => LibraryItem(id));
        Store = new OverrideStore(_temp.Combine("data", OverrideStore.FileName), StoreLogger, Time);
        Locks = new ItemLocks();
        Status = decorator ? DecoratorStatus.Active() : DecoratorStatus.NotRegistered("test");
        var configuration = new Mock<IPluginConfigurationProvider>();
        configuration.Setup(c => c.GetConfiguration()).Returns(new PluginConfiguration());
        Configuration = configuration.Object;
        History = new AuditLog(_temp.Combine("data", AuditLog.FileName), StoreLogger, Time);
        Applier = new OverrideApplier(Store, new StreamRows(Repository), Locks, Status, Configuration, () => Library.Object, Logger, History);
        Decorator = new MediaStreamRepositoryDecorator(Repository, Status, () => Applier);
    }

    public ManualTimeProvider Time { get; }

    public IPluginConfigurationProvider Configuration { get; }

    public RowRepository Repository { get; }

    public Mock<ILibraryManager> Library { get; }

    public OverrideStore Store { get; }

    public AuditLog History { get; }

    public ItemLocks Locks { get; }

    public DecoratorStatus Status { get; }

    public OverrideApplier Applier { get; }

    public MediaStreamRepositoryDecorator Decorator { get; }

    public ListLogger<OverrideApplier> Logger { get; } = new();

    public ListLogger StoreLogger { get; } = new();

    public string Folder => _temp.Path;

    /// <summary>Gets or sets an exception the library throws on every lookup.</summary>
    public Exception? LibraryFails { get; set; }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    /// <summary>
    /// Gets the classic file's streams: a 7.1 TrueHD main track, two stereo AC-3 tracks named "ENG - DOLBY" alike in
    /// everything but their place, and a subtitle.
    /// </summary>
    public static MediaStream[] Gladiator(string? second = "ENG - DOLBY", string? third = "ENG - DOLBY") =>
    [
        Streams.Video(0),
        Streams.Audio(1, null, "truehd", 8, "eng", 4_000_000, isDefault: true),
        Streams.Audio(2, second, "ac3", 2, "eng", 192_000),
        Streams.Audio(3, third, "ac3", 2, "eng", 192_000),
        Streams.Subtitle(4),
    ];

    /// <summary>
    /// Makes a movie whose file exists, with the given size and last-write time, and rows in the repository.
    /// </summary>
    public Movie AddMovie(string name, MediaStream[]? rows = null, long size = 4096, DateTime? written = null, string? path = null, Guid? id = null)
    {
        path ??= _temp.Combine("media", name, name + ".mkv");
        WriteFile(path, size, written ?? Written);
        var movie = new Movie
        {
            Id = id ?? Guid.NewGuid(),
            Name = name,
            Path = path,
            Size = size,
            DateModified = written ?? Written,
            RunTimeTicks = 93_000_000_000,
            Container = "mkv"
        };
        _items[movie.Id] = movie;
        Repository.Set(movie.Id, rows ?? Gladiator());
        return movie;
    }

    /// <summary>
    /// Writes (or rewrites) a file of a size, with a last-write time: zeros, or for another <paramref name="content"/> a
    /// pattern of it (a remux of the same size has other bytes).
    /// </summary>
    public static void WriteFile(string path, long size, DateTime written, byte content = 0)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write))
        {
            if (content == 0)
            {
                stream.SetLength(size);
            }
            else
            {
                var bytes = new byte[size];
                for (var i = 0; i < bytes.Length; i++)
                {
                    bytes[i] = (byte)(content + (i % 7));
                }

                stream.Write(bytes);
            }
        }

        File.SetLastWriteTimeUtc(path, written);
    }

    public void Remove(Guid id) => _items.Remove(id);

    public void Put(BaseItem item) => _items[item.Id] = item;

    /// <summary>Renames tracks through the applier.</summary>
    public Task RenameAsync(Movie movie, params (int Position, string Name)[] names)
        => Applier.RenameAsync(movie, names.Select(n => new TrackNameChange(n.Position, n.Name, "commentary")).ToList(), Guid.Empty, Ct);

    /// <summary>
    /// Jellyfin's probe read the file again: the file's streams saved through the decorator (or, without it, straight
    /// to the repository), as <c>FFProbeVideoInfo</c> does.
    /// </summary>
    public void Probe(Movie movie, MediaStream[] fileStreams, bool throughDecorator = true)
    {
        var copies = fileStreams.Select(RowRepository.Copy).ToList();
        if (throughDecorator)
        {
            Decorator.SaveMediaStreams(movie.Id, copies, CancellationToken.None);
        }
        else
        {
            Repository.SaveMediaStreams(movie.Id, copies, CancellationToken.None);
        }
    }

    /// <summary>Gets the titles of an item's own audio rows, by position.</summary>
    public string?[] Titles(Guid itemId)
        => Repository.GetMediaStreams(new MediaStreamQuery { ItemId = itemId })
            .Where(s => s.Type == MediaStreamType.Audio && !s.IsExternal)
            .OrderBy(s => s.Index)
            .Select(s => s.Title)
            .ToArray();

    /// <summary>Gets the history's entries, oldest first, once every change queued so far is written.</summary>
    public async Task<IReadOnlyList<HistoryEntry>> EntriesAsync()
    {
        await Store.FlushAsync();
        await History.FlushAsync();
        return History.Current().Entries;
    }

    public async Task<OverrideItemRecord?> RecordAsync(Guid itemId)
    {
        await Store.FlushAsync();
        return Store.Find(itemId);
    }

    public void Dispose() => _temp.Dispose();

    private BaseItem? LibraryItem(Guid id)
    {
        if (LibraryFails is { } fails)
        {
            throw fails;
        }

        return _items.TryGetValue(id, out var item) ? item : null;
    }

    /// <summary>A stream repository that keeps rows as Jellyfin's does: a save replaces an item's rows, a read copies.</summary>
    internal sealed class RowRepository : IMediaStreamRepository
    {
        private readonly ConcurrentDictionary<Guid, MediaStream[]> _rows = new();

        public int Saves { get; private set; }

        public List<(Guid ItemId, string?[] Titles)> Saved { get; } = [];

        public Action<Guid>? OnSave { get; set; }

        public Action<Guid>? OnRead { get; set; }

        public static MediaStream Copy(MediaStream s) => new()
        {
            Type = s.Type,
            Index = s.Index,
            Title = s.Title,
            Codec = s.Codec,
            Profile = s.Profile,
            Channels = s.Channels,
            ChannelLayout = s.ChannelLayout,
            Language = s.Language,
            BitRate = s.BitRate,
            SampleRate = s.SampleRate,
            IsDefault = s.IsDefault,
            IsExternal = s.IsExternal,
            Path = s.Path,
            Width = s.Width,
            Height = s.Height
        };

        public void Set(Guid itemId, MediaStream[] rows) => _rows[itemId] = rows.Select(Copy).ToArray();

        public IReadOnlyList<MediaStream> GetMediaStreams(MediaStreamQuery filter)
        {
            OnRead?.Invoke(filter.ItemId);
            return (_rows.TryGetValue(filter.ItemId, out var rows) ? rows : [])
                .Where(s => filter.Type is null || s.Type == filter.Type)
                .Where(s => filter.Index is null || s.Index == filter.Index)
                .OrderBy(s => s.Index)
                .Select(Copy)
                .ToArray();
        }

        public IReadOnlyList<string> GetMediaStreamLanguages(MediaStreamType mediaStreamType) => [];

        public void SaveMediaStreams(Guid id, IReadOnlyList<MediaStream> streams, CancellationToken cancellationToken)
        {
            OnSave?.Invoke(id);
            _rows[id] = streams.Select(Copy).ToArray();
            lock (Saved)
            {
                Saves++;
                Saved.Add((id, streams.Where(s => s.Type == MediaStreamType.Audio && !s.IsExternal).OrderBy(s => s.Index).Select(s => s.Title).ToArray()));
            }
        }
    }
}
