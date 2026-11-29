using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.Kit.Users;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jellyfin.Plugin.Kit.Tests.Users;

/// <summary>
/// The helpers every JSON-store <see cref="IUserDataOwner"/> shares: the pre-operation snapshot's name (the store's
/// own), and <see cref="JsonUserDataOwnerExtensions"/>' refresh of the users' last seen names that writes only on a
/// change and second write that takes a deleted user's records out of the store's <c>.bak</c>.
/// </summary>
public sealed class JsonUserDataOwnerExtensionsTests : IDisposable
{
    private static readonly Guid Alex = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Viewer = Guid.Parse("22222222-2222-4222-8222-222222222222");

    private readonly TempDirectory _directory = new();
    private readonly ListLogger _logger = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string StoreFile => _directory.Combine("fx", "owned.json");

    public void Dispose() => _directory.Dispose();

    [Fact]
    public async Task PreOpSnapshotName_IsTheFileNameOfASnapshotInTheStoresOwnFolder()
    {
        using var store = CreateStore();
        await store.UpdateAsync(d => d with { Owners = [Alex] }, Ct);

        var name = await store.PreOpSnapshotNameAsync(SnapshotOperations.UserDeleted, Ct);

        Assert.StartsWith("owned-user-deleted-", name, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(store.SnapshotDirectory, SnapshotOperations.Folder, name!)));
    }

    [Fact]
    public async Task PreOpSnapshotName_IsNullForAReadOnlyStore()
    {
        WriteNewerFile();
        using var store = CreateStore();

        Assert.Null(await store.PreOpSnapshotNameAsync(SnapshotOperations.Remap, Ct));
        Assert.False(Directory.Exists(store.SnapshotDirectory));
    }

    [Fact]
    public async Task RefreshKnownUsers_TakesTheServersNamesOfTheStoredIds_AndWritesOnlyWhenOneChanged()
    {
        using var store = CreateStore();
        await store.UpdateAsync(d => d with { Owners = [Alex, Viewer] }, Ct);
        var names = new Dictionary<Guid, string> { [Alex] = "alex", [Guid.NewGuid()] = "someone without records" };

        var first = await RefreshAsync(store, names);
        var afterFirst = store.Current;
        var second = await RefreshAsync(store, names);
        var renamed = await RefreshAsync(store, new Dictionary<Guid, string> { [Alex] = "alexandra" });

        Assert.True(first);
        Assert.Equal("alex", afterFirst.KnownUsers!.NameOf(Alex));
        Assert.Null(afterFirst.KnownUsers.NameOf(Viewer));
        Assert.False(second);
        Assert.True(renamed);
        Assert.Equal("alexandra", store.Current.KnownUsers!.NameOf(Alex));
    }

    [Fact]
    public async Task RefreshKnownUsers_ThatChangesNothing_LeavesTheSameDocumentAndTheFileAlone()
    {
        using var store = CreateStore();
        await store.UpdateAsync(d => d with { Owners = [Alex] }, Ct);
        var names = new Dictionary<Guid, string> { [Alex] = "alex" };
        await RefreshAsync(store, names);
        var document = store.Current;
        var bytes = await File.ReadAllBytesAsync(StoreFile, Ct);
        var written = File.GetLastWriteTimeUtc(StoreFile);

        Assert.False(await RefreshAsync(store, names));

        Assert.Same(document, store.Current);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(StoreFile, Ct));
        Assert.Equal(written, File.GetLastWriteTimeUtc(StoreFile));
        Assert.Same(document, JsonUserDataOwnerExtensions.RefreshKnownUsers(document, d => d.Owners, d => d.KnownUsers, (d, known) => d with { KnownUsers = known }, names));
    }

    [Fact]
    public async Task RefreshKnownUsers_DoesNothingWhileTheStoreIsReadOnly()
    {
        WriteNewerFile();
        using var store = CreateStore();
        var bytes = await File.ReadAllBytesAsync(StoreFile, Ct);

        Assert.False(await RefreshAsync(store, new Dictionary<Guid, string> { [Alex] = "alex" }));

        Assert.Equal(bytes, await File.ReadAllBytesAsync(StoreFile, Ct));
    }

    [Fact]
    public async Task ForgetInBackup_TakesADeletedUsersRecordsOutOfTheBak()
    {
        using var store = CreateStore();
        await store.UpdateAsync(d => d with { Owners = [Alex] }, Ct);
        await store.UpdateAsync(d => d with { Owners = [Alex, Viewer] }, Ct);

        // The removing write keeps the document from before, with the viewer's record, as the .bak.
        await store.UpdateAsync(d => d with { Owners = [Alex] }, Ct);
        Assert.Contains(Viewer.ToString("D"), await File.ReadAllTextAsync(StoreFile + ".bak", Ct), StringComparison.OrdinalIgnoreCase);

        Assert.True(await store.ForgetInBackupAsync(Viewer, _logger, Ct));

        Assert.DoesNotContain(Viewer.ToString("D"), await File.ReadAllTextAsync(StoreFile + ".bak", Ct), StringComparison.OrdinalIgnoreCase);
        Assert.Equal([Alex], store.Current.Owners);
        Assert.Empty(_logger.At(LogLevel.Warning));
    }

    [Fact]
    public async Task ForgetInBackup_ThatCantRefreshTheBackup_SaysSoInAWarning_WithTheUsersId()
    {
        WriteNewerFile();
        using var store = CreateStore();
        var before = _logger.At(LogLevel.Warning).Count();

        Assert.False(await store.ForgetInBackupAsync(Viewer, _logger, Ct));

        var warning = _logger.At(LogLevel.Warning).Skip(before).Single();
        Assert.Contains("couldn't be refreshed", warning.Message, StringComparison.Ordinal);
        Assert.Contains(Viewer.ToString(), warning.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ForgetInBackup_WhoseWriteFails_SaysSoInAWarning_AndDoesNotThrow()
    {
        using var store = CreateStore();
        await store.UpdateAsync(d => d with { Owners = [Alex, Viewer] }, Ct);
        await store.UpdateAsync(d => d with { Owners = [Alex] }, Ct);

        // A folder where the store writes its temporary file makes the refresh's write fail, on every platform.
        Directory.CreateDirectory(StoreFile + ".tmp");

        Assert.False(await store.ForgetInBackupAsync(Viewer, _logger, Ct));

        var warning = Assert.Single(_logger.At(LogLevel.Warning), e => e.Message.Contains("couldn't be refreshed", StringComparison.Ordinal));
        Assert.Contains(Viewer.ToString(), warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("owned.json", warning.Message, StringComparison.Ordinal);
        Assert.Equal([Alex], store.Current.Owners);
    }

    [Fact]
    public async Task ForgetInBackup_StillRefreshesTheBackup_WhenTheCallersTokenIsCancelled()
    {
        using var store = CreateStore();
        await store.UpdateAsync(d => d with { Owners = [Alex, Viewer] }, Ct);
        await store.UpdateAsync(d => d with { Owners = [Alex] }, Ct);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        // The records are already gone from the file, so the refresh that takes them out of the .bak isn't abandoned.
        Assert.True(await store.ForgetInBackupAsync(Viewer, _logger, cancelled.Token));

        Assert.DoesNotContain(Viewer.ToString("D"), await File.ReadAllTextAsync(StoreFile + ".bak", Ct), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_logger.At(LogLevel.Warning));
    }

    private static Task<bool> RefreshAsync(JsonDocumentStore<FxOwnedDocument> store, IReadOnlyDictionary<Guid, string> names)
        => store.RefreshKnownUsersAsync(d => d.Owners, d => d.KnownUsers, (d, known) => d with { KnownUsers = known }, names, Ct);

    private JsonDocumentStore<FxOwnedDocument> CreateStore()
        => new(StoreFile, FxOwnedDocument.CurrentVersion, () => new FxOwnedDocument(), [], _logger);

    // A file of a newer schema version: the store serves it read-only and never writes.
    private void WriteNewerFile()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StoreFile)!);
        File.WriteAllText(StoreFile, """{ "Version": 2, "Owners": [] }""");
    }

    /// <summary>A document that holds user ids and their last seen names, as a plugin's store does.</summary>
    internal sealed record FxOwnedDocument : IVersionedDocument
    {
        public const int CurrentVersion = 1;

        public int Version { get; init; } = CurrentVersion;

        public IReadOnlyList<Guid> Owners { get; init; } = [];

        public KnownUsers? KnownUsers { get; init; }
    }
}
