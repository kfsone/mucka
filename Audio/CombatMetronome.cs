
namespace Mucka.Audio;

/// <summary>
/// Two clicks around each combat tick boundary: the pre-tick click's last audible sample lands
/// <see cref="OffsetMilliseconds"/> before it, the after-tick click's first audible sample the same
/// distance after it. Each beat schedules the next from the tick anchor
/// (<see cref="Mucka.Combat.CombatTiming.NextBeat"/>), not from the previous callback. Every beat
/// polls the still-in-combat callback and, when it returns false, stays silent on the lattice until
/// <see cref="Stop"/> arrives. Runs on a thread-pool <see cref="Timer"/>; <c>SoundService.PlayPrepared</c>
/// is callable from any thread. Armed from the same anchor as the visual tick sweep.
/// </summary>
internal sealed class CombatMetronome : IDisposable
{
    /// <summary>
    /// Distance of each click's audible edge from the boundary: the pre-tick's last audible sample at
    /// <c>boundary - N</c>, the after-tick's first at <c>boundary + N</c>. Operator-set.
    /// <see cref="Mucka.Sounds.BracketPlacement"/> subtracts each clip's silence using its span
    /// (<see cref="_preSpan"/>). Under half of <see cref="Mucka.Combat.CombatTiming.TickMilliseconds"/>;
    /// <see cref="Mucka.Combat.CombatTiming.NextBeat"/> throws otherwise.
    /// </summary>
    private const int OffsetMilliseconds = 25;

    /// <summary>Pre-tick click.</summary>
    private const string PreTickClick = "sounds/Perc_Stick_hi.wav";

    /// <summary>
    /// Audible span of each click within its file (<see cref="Mucka.Sounds.WavProbe.SilenceFloorDbfs"/>).
    /// Resolved once on the thread pool in <see cref="SetEnabled"/>; <see cref="Start"/> reads these
    /// under <c>_gate</c> and must not do file I/O.
    /// </summary>
    private volatile object? _preSpan;
    private volatile object? _afterSpan;

    /// <summary>Milliseconds before the boundary at which the pre-tick clip starts.</summary>
    private double PreTickLeadMilliseconds()
        => Mucka.Sounds.BracketPlacement.PreLeadMs(OffsetMilliseconds, _preSpan as Mucka.Sounds.ClipSpan?);

    /// <summary>Milliseconds after the boundary at which the after-tick clip starts; negative when its
    /// leading silence exceeds N.</summary>
    private double AfterTickOffsetMilliseconds()
        => Mucka.Sounds.BracketPlacement.AfterOffsetMs(OffsetMilliseconds, _afterSpan as Mucka.Sounds.ClipSpan?);

    /// <summary>After-tick click.</summary>
    private const string AfterTickClick = "sounds/Perc_Stick_lo.wav";

    /// <summary>How long before a beat's due instant its timer fires; the rest is spun out in
    /// <see cref="Beat"/>. EVIDENCE: a pre-click timer without it fired 12 ms after its target on Windows.
    /// </summary>
    private const double SpinLeadMilliseconds = 20.0;

    private readonly object _gate = new();
    private DateTime _dueUtc;
    private Timer? _timer;
    private DateTime _anchorUtc;
    private bool _disposed;

    /// <summary>
    /// Kind of the next beat, from the same <c>NextBeat</c> call that computed its delay. Not toggled:
    /// after a skipped beat a toggle would be on the wrong sample. A field because
    /// <see cref="Timer.Change(int, int)"/> cannot replace the timer's callback.
    /// </summary>
    private bool _nextIsAfterTick;

    /// <summary>Polled at every beat; supplied by the driver (panel visible, in combat, outside the
    /// post-fight grace window).</summary>
    private Func<bool>? _stillInCombat;

    /// <summary>Bumped by <see cref="Start"/> and <see cref="StopLocked"/>; each scheduled beat captures
    /// it and returns when it is stale. The driver re-anchors with <c>Stop()</c> then <c>Start()</c>, so
    /// a pending beat of the old chain can otherwise find the new timer. <c>TickSweep</c> has the same
    /// guard.</summary>
    private int _generation;

    /// <summary>Whether the player has armed the click; the metronome runs only while this is set and
    /// combat is live.</summary>
    public bool Enabled { get; private set; }

    /// <summary>
    /// Sets <see cref="Enabled"/>. The driver calls this on every combat state refresh, so the
    /// media-open work runs on a transition only (Invariant #1).
    /// </summary>
    public void SetEnabled(bool enabled)
    {
        bool becameEnabled;
        lock (_gate)
        {
            if (Enabled == enabled)
                return;
            Enabled = enabled;
            becameEnabled = enabled;
            if (!enabled)
                StopLocked();
        }

        if (becameEnabled)
        {
            // Opens both clips ahead of the first beat; the first PlayPrepared for an asset pays the
            // WinRT media-open cost.
            SoundService.PrepareSound(PreTickClick);
            SoundService.PrepareSound(AfterTickClick);

            // Audible spans, resolved off the UI thread (see _preSpan).
            if (_preSpan is null || _afterSpan is null)
                Task.Run(() =>
                {
                    _preSpan ??= SoundService.WavClipSpan(PreTickClick);
                    _afterSpan ??= SoundService.WavClipSpan(AfterTickClick);
                });
        }
    }

    /// <summary>
    /// Arms the chain when <see cref="Enabled"/>. A call while already running does nothing.
    /// </summary>
    /// <param name="tickAnchorUtc">A known tick boundary, the instant the visual sweep starts from.
    /// The first beat is the next one on the lattice from now.</param>
    /// <param name="stillInCombat">Polled at every beat; false means stay silent. See
    /// <see cref="_stillInCombat"/>.</param>
    /// <returns>True when a chain is armed; false when the call declined (disposed, not
    /// <see cref="Enabled"/>, or already running).</returns>
    public bool Start(DateTime tickAnchorUtc, Func<bool> stillInCombat)
    {
        lock (_gate)
        {
            if (_disposed || !Enabled || _timer is not null)
                return false;

            _anchorUtc = tickAnchorUtc;
            _stillInCombat = stillInCombat;
            var generation = ++_generation;

            // The first beat is whichever kind comes next on the lattice.
            var (delay, afterTick) = Mucka.Combat.CombatTiming.NextBeat(
                tickAnchorUtc, DateTime.UtcNow, AfterTickOffsetMilliseconds(), PreTickLeadMilliseconds());
            _nextIsAfterTick = afterTick;

            if (Mucka.Core.TickDiag.Enabled)
                Mucka.Core.TickDiag.Log(
                $"anchor   metronome armed on {tickAnchorUtc:HH:mm:ss.fff} (gen {generation}); "
                + $"first beat {(afterTick ? "after" : "pre")}-tick in {delay:F0} ms, N={OffsetMilliseconds}");

            _dueUtc = DateTime.UtcNow.AddMilliseconds(delay);
            _timer = new Timer(_ => Beat(generation), null,
                Math.Max(0, (int)Math.Round(delay - SpinLeadMilliseconds)), Timeout.Infinite);
            return true;
        }
    }

    public void Stop()
    {
        lock (_gate)
            StopLocked();
    }

    private void StopLocked()
    {
        // Bumped before disposing, so a scheduled beat finds itself stale.
        _generation++;
        _timer?.Dispose();
        _timer = null;
        _stillInCombat = null;
    }

    /// <summary>
    /// One beat of the chain: schedule the next, then sound this one if the fight is still on.
    /// </summary>
    /// <remarks>The click kind comes from <see cref="_nextIsAfterTick"/>.</remarks>
    private void Beat(int generation)
    {
        DateTime dueUtc;
        lock (_gate)
        {
            if (_disposed || _timer is null || generation != _generation)
                return;
            dueUtc = _dueUtc;
        }

        // The timer fires SpinLeadMilliseconds early and the remainder is spun out here (thread-pool
        // timers fire late). Off the UI thread.
        var spin = new SpinWait();
        while (DateTime.UtcNow < dueUtc && (dueUtc - DateTime.UtcNow).TotalMilliseconds < SpinLeadMilliseconds * 2)
            spin.SpinOnce(-1);

        Func<bool>? stillInCombat;
        bool afterTick;
        lock (_gate)
        {
            if (_disposed || _timer is null || generation != _generation)
                return;

            stillInCombat = _stillInCombat;
            afterTick = _nextIsAfterTick;

            // Re-arms before sounding, so the sound's duration cannot delay the next beat. The delay
            // is derived from the anchor, so one beat's lateness is absorbed by the next delay.
            var (next, nextAfterTick) = Mucka.Combat.CombatTiming.NextBeat(
                _anchorUtc, DateTime.UtcNow, AfterTickOffsetMilliseconds(), PreTickLeadMilliseconds());
            _nextIsAfterTick = nextAfterTick;
            if (Mucka.Core.TickDiag.Enabled)
                Mucka.Core.TickDiag.Log(
                $"beat {(afterTick ? "after" : "pre  ")}  late={(DateTime.UtcNow - dueUtc).TotalMilliseconds,6:F1} ms   "
                + $"next {(nextAfterTick ? "after" : "pre  ")}-tick in {next,6:F0} ms");
            _dueUtc = DateTime.UtcNow.AddMilliseconds(next);
            _timer.Change(Math.Max(0, (int)Math.Round(next - SpinLeadMilliseconds)), Timeout.Infinite);
        }

        // Checked after re-arming: a false result leaves the chain on the lattice.
        if (stillInCombat is null || !stillInCombat())
        {
            Mucka.Core.TickDiag.Log("beat     silent: no longer in combat");
            return;
        }

        PlayTimed(afterTick ? AfterTickClick : PreTickClick, afterTick ? "after" : "pre");
    }

    /// <summary>Plays a click and, with tick diagnostics on, logs how long the audio call took to
    /// return.</summary>
    private static void PlayTimed(string asset, string label)
    {
        if (!Mucka.Core.TickDiag.Enabled)
        {
            Play(asset);
            return;
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Play(asset);
        Mucka.Core.TickDiag.Log($"beat audio   {label,-5} play call returned in {sw.Elapsed.TotalMilliseconds,6:F1} ms");
    }

    /// <summary>Master mute wins over the toggle. The per-sound catalogue does not gate it: the switch
    /// beside the tick bar is its own enablement.</summary>
    private static void Play(string asset)
    {
        if (SoundService.MasterEnabled)
            SoundService.PlayPrepared(asset);
        else
            Mucka.Core.TickDiag.Log("beat     silent: master sounds off");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            StopLocked();
        }
    }
}
