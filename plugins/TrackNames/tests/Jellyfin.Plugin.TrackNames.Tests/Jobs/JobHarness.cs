using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.Files;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using Jellyfin.Plugin.TrackNames.Files.Mp4;
using Jellyfin.Plugin.TrackNames.Jobs;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Tests.Files;
using Jellyfin.Plugin.TrackNames.Tests.Overrides;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Moq;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// The file jobs over the names fixture: a library folder in a temporary folder, MKVToolNix and ffprobe (the fake by
/// default, the real ones for the integration tests), the library watcher faked, and the real <see cref="ItemUpdater"/>
/// over the fixture's repository and library (counted, and able to fail). <see cref="ReadAgain"/> is Jellyfin reading
/// a file again (a refresh after a change made outside Track Names): rows made from <see cref="Reprobe"/> saved
/// through the decorator.
/// </summary>
internal sealed class JobHarness : IDisposable
{
    private readonly List<FileJobRunner> _runners = [];

    public JobHarness(IProbeRunner? runner = null, string? tools = null, string? ffprobe = null, IProbeRunner? mp4Runner = null, string? ffmpeg = null)
    {
        Fixture = new OverrideFixture();
        Media = Path.Combine(Fixture.Folder, "media");
        Directory.CreateDirectory(Media);
        Fake = runner is null ? new FakeMkvToolNix() : null;
        Runner = runner ?? Fake!;
        Settings = new PluginConfiguration { MkvToolNixFolder = tools ?? FakeVersionRunner.Install(Path.Combine(Fixture.Folder, "tools")) };
        var configuration = new Mock<IPluginConfigurationProvider>();
        configuration.Setup(c => c.GetConfiguration()).Returns(() => Settings);
        Configuration = configuration.Object;
        Fixture.Library.Setup(l => l.GetVirtualFolders()).Returns(() => [new MediaBrowser.Model.Entities.VirtualFolderInfo { Locations = [Media] }]);
        var sessions = new Mock<ISessionManager>();
        sessions.SetupGet(s => s.Sessions).Returns(() => Sessions);
        Locator = new MkvToolNixLocator(Configuration, Runner, new ListLogger(), [Path.Combine(Fixture.Folder, "no-default")], TimeSpan.FromSeconds(30));
        Check = new FileWriteCheck(Locator, () => Fixture.Library.Object, () => sessions.Object, new ListLogger(), _ => DriveType.Fixed, _ => FreeBytes);
        Tools = new MkvTools(Runner, () => ffprobe ?? "ffprobe");
        FakeMp4 = mp4Runner is null ? new FakeFfmpeg() : null;
        Mp4 = new Mp4Tools(mp4Runner ?? FakeMp4!, () => ffmpeg ?? FakeFfmpeg.FfmpegPath, () => ffprobe ?? FakeFfmpeg.FfprobePath);
        Monitor = new Mock<ILibraryMonitor>();
        Watcher = new WatcherScopes(() => Monitor.Object);
        Updater = new CountingUpdater(new ItemUpdater(new StreamRows(Fixture.Repository), Fixture.Locks, () => Fixture.Library.Object));
        Recorder = new FileWriteRecorder(Fixture.Store, new StreamRows(Fixture.Repository), Fixture.Locks, Fixture.History);
        Jobs = new FileJobStore(JobsFolder, new ListLogger());
        JobRunner = NewRunner(Jobs);
        Service = new FileJobsService(JobRunner, Check, Locator, Fixture.Store, new StreamRows(Fixture.Repository), Configuration, () => Fixture.Library.Object, TimeProvider.System);
    }

    public OverrideFixture Fixture { get; }

    public string Media { get; }

    public string JobsFolder => Path.Combine(Fixture.Folder, "data", FileJobStore.FolderName);

    public FakeMkvToolNix? Fake { get; }

    public IProbeRunner Runner { get; }

    public PluginConfiguration Settings { get; }

    public IPluginConfigurationProvider Configuration { get; }

    public List<SessionInfo> Sessions { get; } = [];

    /// <summary>Gets or sets the free space every folder's drive has, for the check (1 TiB by default).</summary>
    public long? FreeBytes { get; set; } = 1L << 40;

    public MkvToolNixLocator Locator { get; }

    public FileWriteCheck Check { get; }

    public MkvTools Tools { get; }

    /// <summary>Gets the faked ffmpeg and ffprobe of the MP4 writer, unless the real ones are used.</summary>
    public FakeFfmpeg? FakeMp4 { get; }

    /// <summary>Gets the MP4 writer's programs.</summary>
    public Mp4Tools Mp4 { get; }

    public Mock<ILibraryMonitor> Monitor { get; }

    public WatcherScopes Watcher { get; }

    public CountingUpdater Updater { get; }

    public FileWriteRecorder Recorder { get; }

    public FileJobStore Jobs { get; }

    public FileJobRunner JobRunner { get; }

    public FileJobsService Service { get; }

    /// <summary>Gets or sets what <see cref="ReadAgain"/> reads from the file; by default the fake's tracks.</summary>
    public Func<Movie, MediaStream[]>? Reprobe { get; set; }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    /// <summary>
    /// Makes a runner over a store (another one, read from the disk: a restart).
    /// </summary>
    /// <param name="jobs">The store; by default a new one over the same folder.</param>
    /// <returns>The runner.</returns>
    public FileJobRunner NewRunner(FileJobStore? jobs = null)
    {
        var runner = new FileJobRunner(
            jobs ?? new FileJobStore(JobsFolder, new ListLogger()),
            Check,
            Locator,
            Tools,
            Watcher,
            Updater,
            Recorder,
            Fixture.Store,
            new StreamRows(Fixture.Repository),
            Fixture.History,
            () => Fixture.Library.Object,
            new ListLogger(),
            TimeProvider.System,
            Mp4) { RestoreDelay = TimeSpan.FromMilliseconds(50), StillWrittenWait = TimeSpan.FromSeconds(1) };
        _runners.Add(runner);
        return runner;
    }

    /// <summary>
    /// Adds a movie whose file is a synthetic MKV (for the fake), or the file given (copied into the library folder).
    /// </summary>
    /// <param name="name">The movie's name.</param>
    /// <param name="source">A file to copy; null writes a synthetic one.</param>
    /// <param name="rows">The stored rows; by default the fake's tracks.</param>
    /// <returns>The movie.</returns>
    public Movie AddMovie(string name = "Gladiator", string? source = null, MediaStream[]? rows = null)
    {
        var path = Path.Combine(Media, name, name + ".mkv");
        var movie = Fixture.AddMovie(name, rows ?? RowsOf(Fake), path: path);
        File.Delete(path);
        if (source is null)
        {
            SyntheticMkv.Write(path);
        }
        else
        {
            File.Copy(source, path);
        }

        UpdateFromDisk(movie);
        return movie;
    }

    /// <summary>
    /// Adds a movie whose file is an MP4: a synthetic one of the model (for the fake), or the file given (copied into
    /// the library folder), with the rows Jellyfin would store for it.
    /// </summary>
    /// <param name="name">The movie's name.</param>
    /// <param name="model">The synthetic file's model; by default <see cref="SyntheticMp4.Gladiator"/>.</param>
    /// <param name="source">A file to copy instead.</param>
    /// <param name="rows">The stored rows; by default from the model.</param>
    /// <param name="extension">The file's extension.</param>
    /// <param name="fastStart">Whether the synthetic file's index comes first.</param>
    /// <returns>The movie.</returns>
    public Movie AddMp4Movie(string name = "Gladiator", System.Text.Json.Nodes.JsonObject? model = null, string? source = null, MediaStream[]? rows = null, string extension = ".mp4", bool fastStart = false)
    {
        var path = Path.Combine(Media, name, name + extension);
        model ??= SyntheticMp4.Gladiator();
        var movie = Fixture.AddMovie(name, rows ?? (source is null ? SyntheticMp4.Rows(model) : null), path: path);
        movie.Container = "mov,mp4,m4a,3gp,3g2,mj2";
        File.Delete(path);
        if (source is null)
        {
            SyntheticMp4.Write(path, model, fastStart: fastStart);
        }
        else
        {
            File.Copy(source, path);
        }

        UpdateFromDisk(movie);
        return movie;
    }

    /// <summary>
    /// Sets the item's size and time from its file, as Jellyfin's refresh does.
    /// </summary>
    /// <param name="movie">The movie.</param>
    public static void UpdateFromDisk(Movie movie)
    {
        var info = new FileInfo(movie.Path);
        movie.Size = info.Length;
        movie.DateModified = info.LastWriteTimeUtc;
    }

    /// <summary>
    /// Gets rows made from the fake's tracks (Gladiator's by default).
    /// </summary>
    /// <param name="fake">The fake; null gives Gladiator's rows.</param>
    /// <returns>The rows.</returns>
    public static MediaStream[] RowsOf(FakeMkvToolNix? fake) => fake is null ? OverrideFixture.Gladiator() : RowsOf(fake.Tracks);

    /// <summary>
    /// Gets rows made from tracks.
    /// </summary>
    /// <param name="tracks">The tracks.</param>
    /// <returns>The rows.</returns>
    public static MediaStream[] RowsOf(IEnumerable<FakeMkvToolNix.FakeTrack> tracks)
    {
        return tracks.Select((t, i) => t.Type switch
        {
            "video" => Streams.Video(i),
            "audio" => Streams.Audio(i, t.TagTitle ?? t.Name, t.FfCodec ?? "ac3", t.Channels ?? 2, t.Language, 192_000, isDefault: i == 1),
            _ => Streams.Subtitle(i)
        }).ToArray();
    }

    /// <summary>
    /// Saves names with the file target through the service, as the API does.
    /// </summary>
    /// <param name="movie">The movie.</param>
    /// <param name="names">The names.</param>
    /// <returns>The job, ended.</returns>
    public async Task<FileJob> WriteAsync(Movie movie, params (int Position, string Name, string? Kind)[] names)
    {
        await Service.CheckStartAsync(movie, Ct);
        var job = Service.StartWrite(movie, names.Select(n => new TrackNameChange(n.Position, n.Name, n.Kind)).ToList(), Guid.Empty);
        return await EndedAsync(job.Id);
    }

    /// <summary>
    /// Waits for a job to end.
    /// </summary>
    /// <param name="jobId">The job.</param>
    /// <param name="runner">The runner; by default the harness's.</param>
    /// <returns>The job.</returns>
    public Task<FileJob> EndedAsync(Guid jobId, FileJobRunner? runner = null)
        => (runner ?? JobRunner).WaitAsync(jobId, j => j.IsFinished, Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);

    public void Dispose()
    {
        foreach (var runner in _runners)
        {
            runner.Dispose();
        }

        Fixture.Dispose();
    }

    /// <summary>
    /// Jellyfin reads a movie's file again, as a refresh does after a change made outside Track Names: the item's size
    /// and time from the disk, and the rows <see cref="Reprobe"/> gives saved through the decorator.
    /// </summary>
    /// <param name="movie">The movie.</param>
    public void ReadAgain(Movie movie)
    {
        UpdateFromDisk(movie);
        Fixture.Probe(movie, Reprobe?.Invoke(movie) ?? RowsOf(Fake));
    }

    /// <summary>
    /// The real updater, counted; <see cref="Fails"/> makes it throw before it changes anything.
    /// </summary>
    internal sealed class CountingUpdater : IItemUpdater
    {
        private readonly ItemUpdater _real;

        public CountingUpdater(ItemUpdater real) => _real = real;

        public int Calls { get; private set; }

        public bool Fails { get; set; }

        public Task ShowAsync(Video item, IReadOnlyDictionary<int, string?> titles, Jellyfin.Plugin.TrackNames.Tracks.FileIdentity? file, CancellationToken cancellationToken)
        {
            Calls++;
            return Fails ? throw new InvalidOperationException("The library is gone.") : _real.ShowAsync(item, titles, file, cancellationToken);
        }
    }
}
