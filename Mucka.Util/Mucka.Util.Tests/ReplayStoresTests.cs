using Mucka.Store;

namespace Mucka.Util.Tests;

/// <summary>
/// The sweep of replay stores left behind: a store goes once the newest of its .db, -wal and -shm is
/// older than <see cref="ReplayStores.StaleAge"/>, and nothing else in the directory is touched.
/// </summary>
public sealed class ReplayStoresTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "mucka-replay-store-tests", Guid.NewGuid().ToString("N"));

    public ReplayStoresTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private readonly List<string> _errors = [];

    private void Sweep() => ReplayStores.SweepStale(_directory, Now, (context, _) => _errors.Add(context));

    /// <summary>Writes a file last touched <paramref name="age"/> before <see cref="Now"/>.</summary>
    private static string Touch(string path, TimeSpan age)
    {
        File.WriteAllBytes(path, [0]);
        File.SetLastWriteTimeUtc(path, Now - age);
        return path;
    }

    private static readonly TimeSpan Stale = ReplayStores.StaleAge + TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);

    [Fact]
    public void AStaleStoreIsDeletedWithItsSidecars()
    {
        var db = Touch(ReplayStores.NewPath(_directory), Stale);
        Touch(db + "-wal", Stale);
        Touch(db + "-shm", Stale);

        Sweep();

        Assert.Empty(Directory.EnumerateFiles(_directory));
        Assert.Empty(_errors);
    }

    [Fact]
    public void AnOldDbWithAFreshWalIsKept()
    {
        var db = Touch(ReplayStores.NewPath(_directory), Stale);
        var wal = Touch(db + "-wal", Fresh);

        Sweep();

        Assert.True(File.Exists(db));
        Assert.True(File.Exists(wal));
    }

    [Fact]
    public void AnOldDbWithAFreshShmIsKept()
    {
        var db = Touch(ReplayStores.NewPath(_directory), Stale);
        Touch(db + "-shm", Fresh);

        Sweep();

        Assert.True(File.Exists(db));
    }

    [Fact]
    public void AFreshStoreIsKept()
    {
        var db = Touch(ReplayStores.NewPath(_directory), Fresh);

        Sweep();

        Assert.True(File.Exists(db));
    }

    [Fact]
    public void AStoreExactlyTheStaleAgeOldIsKept()
    {
        var db = Touch(ReplayStores.NewPath(_directory), ReplayStores.StaleAge);

        Sweep();

        Assert.True(File.Exists(db));
    }

    [Fact]
    public void AnOldFileThatIsNoReplayStoreIsLeftAlone()
    {
        var player = Touch(Path.Combine(_directory, MuckaDb.DefaultFileName), Stale);
        var other = Touch(Path.Combine(_directory, "mucka-replay-notes.txt"), Stale);

        Sweep();

        Assert.True(File.Exists(player));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void AMissingDirectoryIsReported()
    {
        ReplayStores.SweepStale(Path.Combine(_directory, "absent"), Now, (context, _) => _errors.Add(context));

        Assert.Equal(["SweepStaleReplayStores"], _errors);
    }
}
