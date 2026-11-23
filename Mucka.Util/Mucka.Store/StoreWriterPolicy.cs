namespace Mucka.Store;

/// <summary>
/// How <see cref="MuckaStore"/>'s writer waits on a database another connection has locked. A batch
/// that finds it locked after <see cref="BusyTimeoutMs"/> is rolled back and written again after
/// <see cref="RetryBackoff"/>, doubled for each further attempt, up to <see cref="MaxAttempts"/>
/// attempts in all; the store faults only when the last one fails.
/// </summary>
/// <param name="BusyTimeoutMs">The writer connection's <c>busy_timeout</c>.</param>
/// <param name="RetryBackoff">The wait before the second attempt.</param>
/// <param name="MaxAttempts">How many times one batch is tried, the first included.</param>
public sealed record StoreWriterPolicy(int BusyTimeoutMs, TimeSpan RetryBackoff, int MaxAttempts)
{
    /// <summary>What every store but a test's uses: <see cref="MuckaDb.BusyTimeoutMs"/>, a quarter
    /// second of backoff and five attempts.</summary>
    public static readonly StoreWriterPolicy Default = new(MuckaDb.BusyTimeoutMs, TimeSpan.FromMilliseconds(250), 5);
}
