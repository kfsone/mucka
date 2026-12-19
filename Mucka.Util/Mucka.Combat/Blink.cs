namespace Mucka.Combat;

/// <summary>
/// Pulse and blink periods. The pulse period is read by <c>Mucka.Rendering.PulseLayer</c>; the blink
/// period is <see cref="CombatTiming.TickMilliseconds"/>.
///
/// <list type="bullet">
/// <item><b>Pulse</b>: opacity ramp on a Composition layer behind the Skia canvas
/// (<c>Mucka.Rendering.PulseLayer</c>); whole-element alarms (panel glow, flee pill).</item>
/// <item><b>Blink</b>: two-state alternation drawn by the canvas, for a few characters of text inside
/// the canvas.</item>
/// </list>
///
/// <para>Blink is the escalation at the top of a readout's tone scale, not a further colour. A
/// blinking element inverts (foreground and ground swap) rather than changing hue.</para>
///
/// <para>The blink phase is a pure function of the wall clock sampled at paint time, so it adds no
/// timer (Invariant #1). The repaint comes from SidePanelViewModel's 1 Hz flush
/// (<c>TickCombatDisplay</c>).</para>
/// </summary>
public static class Blink
{
    /// <summary>Pulse period in milliseconds, shared by every pulsing element.</summary>
    public const double PulsePeriodMilliseconds = 1200.0;

    /// <summary>Blink period in milliseconds: one combat tick.</summary>
    public const double BlinkPeriodMilliseconds = CombatTiming.TickMilliseconds;

    /// <summary>
    /// True during the "on" half of the blink cycle that <paramref name="nowUtc"/> falls in. The phase
    /// derives from the wall clock, so every blinking element agrees without coordination.
    /// </summary>
    /// <param name="inverted">Blink in antiphase, for a second alarm beside a first.</param>
    public static bool PhaseOn(DateTime nowUtc, bool inverted = false)
    {
        var period = (long)BlinkPeriodMilliseconds;
        // Unix ms: the phase is stable across a process restart.
        var ms = new DateTimeOffset(nowUtc.ToUniversalTime()).ToUnixTimeMilliseconds();
        var on = ((ms / (period / 2)) & 1L) == 0L;
        return inverted ? !on : on;
    }
}
