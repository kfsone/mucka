namespace Mucka.Store;

/// <summary>
/// The throwaway stores replay connections write to (docs/replay.md): where one is created, and the
/// sweep that deletes the ones left behind.
/// </summary>
public static class ReplayStores
{
    private const string Prefix = "mucka-replay-";

    /// <summary>How old a replay store must be before another replay deletes it. One outlives its
    /// connection when the process is killed, or when the connect fails and nothing disposes it -
    /// observed on the Android emulator after a replay name that was not found. Old enough that no
    /// replay still playing in another instance is using it.</summary>
    public static readonly TimeSpan StaleAge = TimeSpan.FromDays(1);

    /// <returns>A path for a new replay store in <paramref name="directory"/>.</returns>
    public static string NewPath(string directory)
        => Path.Combine(directory, $"{Prefix}{Guid.NewGuid():N}.db");

    /// <summary>Deletes every replay store in <paramref name="directory"/> whose newest file is older
    /// than <see cref="StaleAge"/> at <paramref name="nowUtc"/>. A failure ends the sweep and is
    /// reported to <paramref name="onError"/>.</summary>
    public static void SweepStale(string directory, DateTime nowUtc, Action<string, Exception> onError)
    {
        try
        {
            // The newest of the three files: in WAL mode the .db itself is not rewritten until a
            // checkpoint, so a replay still holding its screen can have an old one.
            foreach (var file in Directory.EnumerateFiles(directory, Prefix + "*.db"))
            {
                var touched = new[] { file, file + "-wal", file + "-shm" }
                    .Where(File.Exists).Max(File.GetLastWriteTimeUtc);
                if (nowUtc - touched > StaleAge)
                    MuckaDb.Delete(file);
            }
        }
        catch (Exception ex) { onError("SweepStaleReplayStores", ex); }
    }
}
