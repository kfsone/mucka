namespace Mucka.Combat;

/// <summary>
/// Combat timing constants and tick-lattice arithmetic shared by the combat classes.
/// </summary>
public static class CombatTiming
{
    /// <summary>The one MUD2 combat tick duration, shared by <c>Mucka.Audio.CombatMetronome</c>
    /// (the click) and <c>Mucka.Rendering.TickSweep</c> (the bar - Windows-only, so not a resolvable
    /// cref from a cross-platform doc comment). Measured, not chosen: swing gaps across the whole
    /// capture corpus are exact multiples of this, with 76-94% of a session's swings landing in a
    /// single 20 ms bin.</summary>
    public const double TickMilliseconds = 2000.0;

    /// <summary>How many combat ticks a span covers, as a real number. Wall clock over the measured
    /// tick, NOT a count of swings: roughly half the ticks an engaged creature is present for carry
    /// no swing at all (DamagePrediction's own remarks), so swings would understate the elapsed time
    /// by about half and double every rate built on it.</summary>
    public static double TicksElapsed(TimeSpan duration)
        => duration.TotalMilliseconds / TickMilliseconds;

    /// <summary>
    /// Milliseconds from <paramref name="nowUtc"/> to the next tick boundary on the lattice defined by
    /// <paramref name="anchorUtc"/>.
    ///
    /// <para>The bar (<c>Mucka.Rendering.TickSweep</c>) and the click (<c>Mucka.Audio.CombatMetronome</c>)
    /// locate the rollover through this method. Returns a full tick, not zero, when
    /// <paramref name="nowUtc"/> is on a boundary.</para>
    /// </summary>
    public static double MillisecondsToNextBoundary(DateTime anchorUtc, DateTime nowUtc)
    {
        var intoCycle = (nowUtc - anchorUtc).TotalMilliseconds % TickMilliseconds;
        // Negative when now precedes the anchor: the anchor is a feed-thread timestamp and the caller
        // reads its own clock after a dispatch hop.
        if (intoCycle < 0)
            intoCycle += TickMilliseconds;
        return TickMilliseconds - intoCycle;
    }

    /// <summary>
    /// The next metronome beat on the bracketed lattice: beats sit at <c>boundary - offset</c> and
    /// <c>boundary + offset</c> for every boundary defined by <paramref name="anchorUtc"/>.
    ///
    /// <para>Every delay is derived from the anchor, so one beat's lateness is absorbed by the next
    /// delay. A beat already past is skipped, not fired late. The returned kind (after-tick or
    /// pre-tick) follows from where the next beat falls, so it stays correct after a skip.</para>
    /// </summary>
    /// <param name="afterOffsetMs">Milliseconds after a boundary at which the after-tick beat starts;
    /// negative when its start falls before the boundary.</param>
    /// <param name="preLeadMs">Milliseconds before a boundary at which the pre-tick beat starts; see
    /// CombatMetronome.PreTickLeadMilliseconds.</param>
    /// <param name="minDelayMs">A beat closer than this counts as already gone.</param>
    public static (double Delay, bool AfterTick) NextBeat(
        DateTime anchorUtc, DateTime nowUtc, double afterOffsetMs, double preLeadMs, double minDelayMs = 2.0)
    {
        if (preLeadMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(preLeadMs), preLeadMs,
                "The pre-tick beat must start before the boundary.");
        if (afterOffsetMs <= -preLeadMs)
            throw new ArgumentOutOfRangeException(nameof(afterOffsetMs), afterOffsetMs,
                "The after-tick beat must start after the pre-tick beat.");
        if (afterOffsetMs + preLeadMs >= TickMilliseconds)
            throw new ArgumentOutOfRangeException(nameof(preLeadMs), preLeadMs,
                "The two beats cross: a cycle cannot hold an after-tick and the next pre-tick.");

        // Position within the current cycle; normalised as in MillisecondsToNextBoundary.
        var intoCycle = (nowUtc - anchorUtc).TotalMilliseconds % TickMilliseconds;
        if (intoCycle < 0)
            intoCycle += TickMilliseconds;

        // Two beats per cycle, each a phase within it; the next one after now (and after minDelayMs)
        // wins.
        var afterDelay = DelayToPhase(afterOffsetMs, intoCycle, minDelayMs);
        var preDelay = DelayToPhase(TickMilliseconds - preLeadMs, intoCycle, minDelayMs);
        return afterDelay <= preDelay ? (afterDelay, true) : (preDelay, false);
    }

    private static double DelayToPhase(double phaseMs, double intoCycleMs, double minDelayMs)
    {
        var delay = (phaseMs - intoCycleMs) % TickMilliseconds;
        if (delay < 0)
            delay += TickMilliseconds;
        return delay < minDelayMs ? delay + TickMilliseconds : delay;
    }

    /// <summary>
    /// How long a weapon-equip line seen just before the client noticed a new fight may still be
    /// carried into it; shared by <c>SwingLedger</c>, <c>FightHistoryRecorder</c> and
    /// <c>CombatStatsAggregator</c>.
    ///
    /// <para>Only the tolerance is shared. Each class resolves it at its own point: at encounter-open
    /// against the event's timestamp, at encounter-open against wall-clock time, or lazily against the
    /// first post-open event.</para>
    /// </summary>
    public static readonly TimeSpan PendingWeaponWindow = TimeSpan.FromSeconds(5);
}
