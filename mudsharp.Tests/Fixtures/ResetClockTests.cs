using MudSharp.Session;

namespace MudSharp.Tests.Fixtures;

/// <summary>
/// Tests for <see cref="ResetClock"/>: centered-minute interval model with RTT-corrected intersection,
/// the channel-owning edge-search that locks once then stops, asymmetric re-anchoring (upward jump =
/// server reset event; a downward contradiction of a lock is annotated + re-verified, never ignored and
/// never a panic to coarse), the exact C06 C04 finish-up anchor, and the eligibility/coordination
/// gates. Driven with an injected monotonic clock and <see cref="ResetClockOptions.SelfSchedule"/> off.
/// </summary>
public class ResetClockTests
{
    private const long R = 1_000_000;

    private sealed class Harness : IDisposable
    {
        public long NowMs;
        public int Sends;
        public bool CanProbe = true;
        public bool DiscoveryHold;
        public readonly List<string> Notes = new();
        public readonly ResetClock Clock;

        public Harness(ResetClockOptions? o = null)
        {
            Clock = new ResetClock(o ?? Options(), Send, () => CanProbe, SetHold, () => NowMs);
            Clock.DiagnosticNote += Notes.Add;
        }

        private bool Send() { Sends++; return true; }
        private void SetHold(bool h) => DiscoveryHold = h;
        public ResetEstimate Snap => Clock.Snapshot();

        public void Dispose() => Clock.Dispose();
    }

    private static ResetClockOptions Options() => new()
    {
        SelfSchedule     = false,
        ArmUncertaintySec = 4.0,
        SuccessTargetSec = 0.5,
        ApproachSec      = 6.0,
        SampleSpacing    = TimeSpan.FromMilliseconds(501),
        ClearChannelLead = TimeSpan.FromMilliseconds(1000),
        SampleTimeout    = TimeSpan.FromMilliseconds(1200),
        SampleCap        = 16,
        ProbeBudget      = 64,
        MaxReplyAgeToArm = TimeSpan.FromSeconds(15),
        FinishUpDuration = TimeSpan.FromSeconds(120),
    };

    private static int Val(long t) => (int)((R - t + 30_000) / 60_000);

    private static void Routine(Harness h, long t)
    {
        h.NowMs = t;
        h.Clock.Observe(Val(t), fresh: true, t);
    }

    // Drive a discovery pass: honour the 1 s clear-channel lead, then send/reply one-in-flight at 501 ms
    // until the phase leaves Discovering.
    private static void DriveDiscovery(Harness h, long armMs, long rtt)
    {
        long firstSample = armMs + 1000;          // ClearChannelLead
        h.NowMs = firstSample;
        h.Clock.PumpForTest();                    // fires sample #1
        long sendT = firstSample;
        for (int i = 0; i < 60; i++)
        {
            long replyT = sendT + rtt;
            h.NowMs = replyT;
            h.Clock.Observe(Val(replyT), fresh: true, replyT);
            if (h.Snap.Phase != ResetPhase.Discovering) return;
            long nextSend = sendT + 501;
            h.NowMs = nextSend;
            int before = h.Sends;
            h.Clock.PumpForTest();
            if (h.Sends == before) return;
            sendT = nextSend;
        }
    }

    private static Harness CoarseStraddled()
    {
        var h = new Harness();
        h.Clock.OnGameModeEntered();
        Routine(h, 847_500);   // v=3
        Routine(h, 852_500);   // v=2, 5 s later - straddles the centered 3->2 boundary
        return h;
    }

    private static Harness LockedViaDiscovery()
    {
        var h = CoarseStraddled();
        Routine(h, 904_000);                      // ~6 s out -> arms discovery (no sample until +1 s lead)
        DriveDiscovery(h, 904_000, rtt: 50);
        return h;
    }

    [Fact]
    public void FirstSighting_BootstrapsCoarseWindow()
    {
        using var h = new Harness();
        h.Clock.OnGameModeEntered();
        Routine(h, 1_000);
        Assert.Equal(ResetPhase.Coarse, h.Snap.Phase);
        Assert.Equal(30.0, h.Snap.UncertaintySec, 3);
        Assert.Equal(0, h.Sends);
    }

    [Fact]
    public void ExactMinuteReading_CentersTargetWithoutThirtySecondBias()
    {
        using var h = new Harness();
        h.Clock.OnGameModeEntered();
        Routine(h, 40_000);   // exactly 16 minutes remain

        double secsToTarget = (h.Snap.TargetUtc!.Value - DateTime.UtcNow).TotalSeconds;
        double estimatedTargetMs = h.NowMs + secsToTarget * 1000;
        Assert.InRange(estimatedTargetMs, R - 20, R + 20);
    }

    [Fact]
    public void NotInGame_IgnoresReadings()
    {
        using var h = new Harness();
        h.Clock.Observe(5, fresh: true, 1_000);
        Assert.Null(h.Snap.TargetUtc);
    }

    [Fact]
    public void CarriedForwardValue_Ignored()
    {
        using var h = new Harness();
        h.Clock.OnGameModeEntered();
        h.Clock.Observe(5, fresh: false, 1_000);
        Assert.Null(h.Snap.TargetUtc);
    }

    [Fact]
    public void CleanTransition_HalfGapUncertainty_NoProbeYet()
    {
        using var h = CoarseStraddled();
        Assert.Equal(ResetPhase.Coarse, h.Snap.Phase);
        Assert.Equal(2.5, h.Snap.UncertaintySec, 2);
        Assert.Equal(0, h.Sends);
    }

    [Fact]
    public void Discovery_WaitsClearChannelLead_BeforeFirstSample()
    {
        using var h = CoarseStraddled();
        Routine(h, 904_000);
        Assert.Equal(ResetPhase.Discovering, h.Snap.Phase);
        Assert.True(h.DiscoveryHold, "routine heartbeat should be suspended during discovery");
        Assert.Equal(0, h.Sends);                 // nothing sent until the 1 s clear-channel lead elapses

        h.NowMs = 904_500;                         // still inside the lead
        h.Clock.PumpForTest();
        Assert.Equal(0, h.Sends);

        h.NowMs = 905_000;                         // lead elapsed
        h.Clock.PumpForTest();
        Assert.Equal(1, h.Sends);
    }

    [Fact]
    public void SingleDiscovery_LocksWithinTarget_AndReleasesChannel()
    {
        var h = LockedViaDiscovery();
        Assert.Equal(ResetPhase.Locked, h.Snap.Phase);
        Assert.True(h.Snap.UncertaintySec <= 0.5, $"expected a lock within +/-0.5 s, got +/-{h.Snap.UncertaintySec:F2}s");
        Assert.False(h.DiscoveryHold, "routine heartbeat must be resumed after locking");
        double secsToTarget = (h.Snap.TargetUtc!.Value - DateTime.UtcNow).TotalSeconds;
        double estTargetMs = h.NowMs + secsToTarget * 1000;
        Assert.True(Math.Abs(estTargetMs - R) <= 500, $"locked target off by {estTargetMs - R:F0} ms");
    }

    [Fact]
    public void Locked_TrustsConsistent_ReAnchorsOnUpwardJump()
    {
        var h = LockedViaDiscovery();
        int sendsAtLock = h.Sends;

        h.NowMs = 930_000;
        h.Clock.Observe(Val(930_000), fresh: true, 930_000);   // consistent
        Assert.Equal(ResetPhase.Locked, h.Snap.Phase);
        Assert.Equal(sendsAtLock, h.Sends);

        h.NowMs = 935_000;
        h.Clock.Observe(90, fresh: true, 935_000);             // reset fired (time up)
        Assert.Equal(ResetPhase.CoarseOnly, h.Snap.Phase);
    }

    /// <summary>A routine reading is folded at its reply time with no RTT/2 correction, so a reading
    /// stamped just before a minute edge and delayed in transit sits entirely above a tight lock. That
    /// is a late reading and not a reset: the lock is reopened for verification and the phase is not
    /// left on CoarseOnly, from which nothing ever re-locks.</summary>
    [Fact]
    public void ALateReading_JustAboveTheLockedWindow_ContradictsTheLock_AndIsNotAReset()
    {
        var h = LockedViaDiscovery();
        Assert.Equal(ResetPhase.Locked, h.Snap.Phase);

        const long stamped = R - 30_000 - 100;      // 100 ms before the 1 -> 0 edge: still reads 1
        Assert.Equal(1, Val(stamped));
        h.NowMs = stamped + 1_500;                  // delivered 1.5 s late
        h.Clock.Observe(Val(stamped), fresh: true, h.NowMs);

        Assert.Contains(h.Notes, n => n.Contains("late reading"));
        Assert.Equal(ResetPhase.Coarse, h.Snap.Phase);
        Assert.False(h.DiscoveryHold);
    }

    /// <summary>A jump of half a minute or more is the server's reset, and says so in the log.</summary>
    [Fact]
    public void AReadingFarAboveTheLockedWindow_IsAReset_AndAnnotatesIt()
    {
        var h = LockedViaDiscovery();

        h.NowMs = 935_000;
        h.Clock.Observe(90, fresh: true, 935_000);

        Assert.Equal(ResetPhase.CoarseOnly, h.Snap.Phase);
        Assert.Contains(h.Notes, n => n.StartsWith("reset:", StringComparison.Ordinal));
    }

    [Fact]
    public void EarlyDecrement_ContradictsLock_Annotates_AndReopens()
    {
        var h = LockedViaDiscovery();
        Assert.Equal(ResetPhase.Locked, h.Snap.Phase);

        // A reading whose remaining is BELOW the locked window (the reset came sooner - an early
        // decrement like the observed v9->v8): must annotate and reopen, not silently hold a stale lock.
        h.NowMs = 930_000;
        h.Clock.Observe(0, fresh: true, 930_000);
        Assert.Contains(h.Notes, n => n.Contains("contradicted"));
        Assert.NotEqual(ResetPhase.Locked, h.Snap.Phase);      // reopened (eligible to re-verify)
    }

    [Fact]
    public void EarlyDecrement_DuringDiscovery_EndsPassAndReleasesHold()
    {
        // A discovery sample reading BELOW the window (a real early decrement, or a routine
        // reading's reply-time bias inflating lo past the unbiased sample's cHi) takes the
        // early-decrement fold branch. That branch must end an active pass and release the
        // channel hold, the same as the upward-jump branch does.
        using var h = CoarseStraddled();                 // window [997.5k, 1002.5k)
        Routine(h, 904_000);                       // arms discovery
        Assert.True(h.DiscoveryHold);

        h.NowMs = 905_000;
        h.Clock.PumpForTest();                     // clear-channel lead elapsed -> sample #1
        Assert.Equal(1, h.Sends);

        h.NowMs = 905_100;
        h.Clock.Observe(1, fresh: true, 905_100);  // cHi = 995_100 <= lo = 997_500 -> early decrement

        Assert.False(h.DiscoveryHold, "early-decrement fold must end the pass and release the heartbeat hold");
        Assert.False(h.Clock.IsSamplingInFlight);
        Assert.Equal(ResetPhase.Coarse, h.Snap.Phase);
    }

    [Fact]
    public void AutoResetInitiated_AnchorsFinishUpExactly()
    {
        using var h = new Harness();
        h.Clock.OnGameModeEntered();
        Routine(h, 500_000);                        // some coarse window
        h.NowMs = 600_000;
        h.Clock.NoteAutoResetInitiated(600_000);

        var s = h.Snap;
        Assert.Equal(ResetPhase.Locked, s.Phase);
        Assert.True(s.UncertaintySec <= 0.5);
        Assert.False(h.DiscoveryHold);
        double secs = (s.TargetUtc!.Value - DateTime.UtcNow).TotalSeconds;
        Assert.InRange(secs, 119.0, 121.0);         // reset in ~120 s (RTT/2-corrected)
        Assert.Contains(h.Notes, n => n.Contains("auto-reset"));
    }

    [Fact]
    public void OncePerSession_NoResweepAfterLock()
    {
        var h = LockedViaDiscovery();
        int sendsAtLock = h.Sends;
        h.NowMs = 999_000;
        h.Clock.PumpForTest();
        Assert.Equal(sendsAtLock, h.Sends);
        Assert.Equal(ResetPhase.Locked, h.Snap.Phase);
    }

    [Fact]
    public void ResetBeforeLock_StaysEligibleOnNewCycle()
    {
        using var h = CoarseStraddled();
        h.NowMs = 830_000;
        h.Clock.Observe(90, fresh: true, 830_000);   // reset fired before we ever locked
        Assert.Equal(ResetPhase.Coarse, h.Snap.Phase);
    }

    [Fact]
    public void Relog_ReArmsRefinement()
    {
        var h = LockedViaDiscovery();
        Assert.Equal(ResetPhase.Locked, h.Snap.Phase);

        h.Clock.OnGameModeExited();
        Assert.Null(h.Snap.TargetUtc);

        h.Clock.OnGameModeEntered();
        Routine(h, 847_500);
        Routine(h, 852_500);
        Routine(h, 904_000);
        Assert.Equal(ResetPhase.Discovering, h.Snap.Phase);
        Assert.True(h.DiscoveryHold);
    }

    [Fact]
    public void StaleSession_DoesNotArm()
    {
        using var h = CoarseStraddled();
        h.NowMs = 904_000;            // ~51 s since the last routine reading - stale
        h.Clock.PumpForTest();
        Assert.Equal(0, h.Sends);
        Assert.Equal(ResetPhase.Coarse, h.Snap.Phase);
        Assert.False(h.DiscoveryHold);
    }

    [Fact]
    public void ProbesHeld_DoesNotArm_ResumesAfterRelease()
    {
        using var h = CoarseStraddled();
        h.CanProbe = false;
        Routine(h, 904_000);
        Assert.Equal(0, h.Sends);
        Assert.Equal(ResetPhase.Coarse, h.Snap.Phase);

        h.CanProbe = true;
        Routine(h, 905_000);
        Assert.Equal(ResetPhase.Discovering, h.Snap.Phase);
        Assert.True(h.DiscoveryHold);
    }

    // ---- After Dispose ----------------------------------------------------------------------

    /// <summary>A timer that throws, as System.Threading.Timer does, once it has been disposed.</summary>
    private sealed class DisposedThrowsTimer : ISessionTimer
    {
        public bool Disposed;
        public int Changes;
        public void Change(TimeSpan due, TimeSpan period)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            Changes++;
        }
        public void Stop() => ObjectDisposedException.ThrowIf(Disposed, this);
        public void Dispose() => Disposed = true;
    }

    private static (ResetClock clock, DisposedThrowsTimer timer, long[] now) SelfScheduledClock()
    {
        var timer = new DisposedThrowsTimer();
        var now = new long[1];
        var o = Options();
        var clock = new ResetClock(new ResetClockOptions
        {
            SelfSchedule = true,
            ArmUncertaintySec = o.ArmUncertaintySec,
            SuccessTargetSec = o.SuccessTargetSec,
            ApproachSec = o.ApproachSec,
            SampleSpacing = o.SampleSpacing,
            ClearChannelLead = o.ClearChannelLead,
            SampleTimeout = o.SampleTimeout,
            SampleCap = o.SampleCap,
            ProbeBudget = o.ProbeBudget,
            MaxReplyAgeToArm = o.MaxReplyAgeToArm,
            FinishUpDuration = o.FinishUpDuration,
        }, () => true, () => true, _ => { }, () => now[0], timerFactory: _ => timer);
        return (clock, timer, now);
    }

    /// <summary>A reading that races Dispose reaches Observe, PumpLocked and ReArmTimerLocked after
    /// the timer is gone. None may throw: the read loop folds readings on a thread Dispose does not
    /// stop.</summary>
    [Fact]
    public void ObserveAfterDispose_ThatWouldArmDiscovery_DoesNothingAndDoesNotThrow()
    {
        var (clock, timer, now) = SelfScheduledClock();
        clock.OnGameModeEntered();
        now[0] = 847_500; clock.Observe(Val(847_500), fresh: true, 847_500);
        now[0] = 852_500; clock.Observe(Val(852_500), fresh: true, 852_500);
        Assert.Equal(0, timer.Changes);

        clock.Dispose();
        var before = clock.Snapshot();

        now[0] = 904_000;
        clock.Observe(Val(904_000), fresh: true, 904_000);   // would enter discovery and arm the timer

        Assert.Equal(0, timer.Changes);
        Assert.Equal(before, clock.Snapshot());
    }

    [Fact]
    public void LifecycleCallsAfterDispose_DoNotThrow()
    {
        var (clock, _, now) = SelfScheduledClock();
        clock.OnGameModeEntered();
        now[0] = 847_500; clock.Observe(Val(847_500), fresh: true, 847_500);
        clock.Dispose();

        clock.OnGameModeExited();
        clock.OnGameModeEntered();
        clock.NoteAutoResetInitiated(900_000);
        clock.PumpForTest();
        clock.Dispose();
    }

    // ---- The monotonic clock ----------------------------------------------------------------

    /// <summary>Android's Stopwatch runs at 1 GHz, so 200 days of uptime is 1.728e16 ticks - past
    /// the point where ticks * 1000 overflows a long. The clock must still read 200 days.</summary>
    [Fact]
    public void TicksToMilliseconds_DoesNotOverflowOnALongUptime()
    {
        const long Nanosecond = 1_000_000_000L;
        var twoHundredDays = TimeSpan.FromDays(200);
        var ticks = (long)twoHundredDays.TotalSeconds * Nanosecond;

        Assert.Equal((long)twoHundredDays.TotalMilliseconds, ResetClock.TicksToMilliseconds(ticks, Nanosecond));
    }

    /// <summary>Exact to the millisecond for a frequency that is not a multiple of 1000, and for the
    /// sub-second remainder.</summary>
    [Theory]
    [InlineData(0L, 10_000_000L, 0L)]
    [InlineData(12_345_678L, 10_000_000L, 1_234L)]
    [InlineData(3_579_545L * 7 + 1_789_772L, 3_579_545L, 7_499L)]
    public void TicksToMilliseconds_MatchesTheDirectFormulaWhereThatDoesNotOverflow(long ticks, long frequency, long expected)
    {
        Assert.Equal(ticks * 1000L / frequency, ResetClock.TicksToMilliseconds(ticks, frequency));
        Assert.Equal(expected, ResetClock.TicksToMilliseconds(ticks, frequency));
    }
}
