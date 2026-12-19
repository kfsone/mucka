namespace Mucka.Combat;

/// <summary>
/// What a damage float reports. The kind sets the colour and what the motion budget sheds by (see
/// <see cref="RailFloatBudget"/>).
/// </summary>
public enum RailFloatKind
{
    /// <summary>A blow the player landed. Its text is the game's bracket ("5-9") or the single
    /// figure MUD2 sometimes prints; no midpoint. See <see cref="RailFloatText.Outgoing"/>.</summary>
    OutgoingHit,
    /// <summary>"You miss the X."</summary>
    OutgoingMiss,
    /// <summary>A blow the player took. Exact: MUD2 prints absolute stamina on the hit line, so the
    /// delta against the previous reading is a measurement.</summary>
    IncomingHit,
    /// <summary>"The X misses you."</summary>
    IncomingMiss,
    /// <summary>Stamina observed going up. MUD2 has no line for it, so this is the sum of everything
    /// (regen, food, a spell) since the previous reading, reported when observed. See
    /// <see cref="RailFloatText"/>.</summary>
    StaminaGain,
}

/// <summary>
/// One float to draw: what it says, and which pane it belongs over.
/// </summary>
/// <param name="RosterIndex">Index into the roster the rail last published, or
/// <see cref="PlayerAnchor"/> for the player's stamina seal. Resolved when the event lands, because
/// the roster reorders as a pack fight resolves.</param>
/// <param name="LiveCount">Live opponents the roster covered (RosterPlan.LiveCount: includes those
/// past the row cap, one slot per opponent an unseen badge stands for). The rail gives one slot to
/// the overflow row once the opposition outgrows the visible capacity, so whether an index has its
/// own pane depends on the total.</param>
/// <param name="Magnitude">Size of the reported thing, for <see cref="RailFloatEmphasis"/>. For an
/// outgoing hit, the low bound of the printed bracket; incoming damage and stamina gains are exact.
/// Zero where there is no number.</param>
public sealed record RailFloat(
    RailFloatKind Kind,
    string Text,
    int RosterIndex,
    int LiveCount,
    DateTime AtUtc,
    int Magnitude = 0)
{
    /// <summary>The roster index that means "the player's own stamina seal, not an opponent".</summary>
    public const int PlayerAnchor = -1;

    public bool IsPlayerAnchored => RosterIndex == PlayerAnchor;
}

/// <summary>
/// The words and numbers a float carries.
///
/// <para>Outgoing damage is a bucket (MUD2 prints "You hit the rat (5-9).") and prints as the game's
/// bracket, unsigned. Incoming damage is exact (the wire carries absolute stamina, "The rat hits
/// you (58/62).") and prints signed, "-5": a signed number is a measurement, an unsigned range is a
/// range. This governs the float, which echoes the line the game just printed; see
/// <see cref="MudSharp.Combat.ExchangeLine"/> for what the rail derives elsewhere.</para>
/// </summary>
public static class RailFloatText
{
    /// <summary>Miss text for both directions; which side missed is shown by where the float
    /// appears.</summary>
    public const string Miss = "Miss";

    /// <summary>
    /// The player's own blow from the parsed range: equal bounds print as one figure, otherwise the
    /// bracket. Null when the line carried no numbers, which no observed wording does; no float is
    /// drawn.
    ///
    /// <para>EVIDENCE: MUD2 usually brackets a blow ("You hit the rat (5-9).") and occasionally prints
    /// one figure ("You hit the banshee (6)."); what selects between them is unknown
    /// (<c>CombatTracker.YouHitExact</c> holds the evidence). The corpus has roughly 6 single figures
    /// against 820 brackets. The tracker emits the single-figure form as a range of width zero.</para>
    /// </summary>
    public static string? Outgoing(int? rangeLow, int? rangeHigh)
    {
        if (rangeLow is not int low)
            return null;
        if (rangeHigh is not int high || high == low)
            return low.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return string.Concat(
            low.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-",
            high.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>Stamina lost to one blow, signed.</summary>
    public static string Incoming(int damage)
        => "-" + damage.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Stamina observed going up, signed. Not split into per-tick increments or aligned to
    /// the combat tick: nothing on the wire says when within the gap it happened.</summary>
    public static string Gain(int amount)
        => "+" + amount.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// Size and weight of a float by magnitude: bigger numbers are drawn bigger, and the biggest also
/// heavier. The ladder is cumulative, in whole points; colour carries direction (see
/// <see cref="RailFloatKind"/>).
/// </summary>
public static class RailFloatEmphasis
{
    /// <summary>The size of a float with no emphasis.</summary>
    public const double BaseFontSize = 11.0;

    /// <summary>Magnitude at and above which a float is also drawn heavier than the bold every float
    /// carries. The top step, and the only one that changes weight.</summary>
    public const int HeavyThreshold = 30;

    /// <summary>Points added to <see cref="BaseFontSize"/>, 0-4. Cumulative: each threshold passed
    /// adds one, so a 30 carries all four.</summary>
    public static int StepsFor(int magnitude)
        => (magnitude > 5 ? 1 : 0)
         + (magnitude >= 10 ? 1 : 0)
         + (magnitude >= 20 ? 1 : 0)
         + (magnitude >= HeavyThreshold ? 1 : 0);

    /// <summary>The point size to draw a float of this magnitude at.</summary>
    public static double FontSizeFor(int magnitude) => BaseFontSize + StepsFor(magnitude);

    /// <summary>Whether this magnitude earns the heavier weight as well as the fourth point.</summary>
    public static bool IsHeavy(int magnitude) => magnitude >= HeavyThreshold;
}

/// <summary>The pool slot a float was granted, its lane, and the token that identifies this use of
/// the slot.</summary>
/// <param name="Cluster">Which member of the current exchange this is at its anchor: 0 for the
/// first, 1 and 2 for further blows in the same tick; the host zig-zags by it (see
/// <see cref="RailFloatBudget.SameExchangeWindow"/>). 0 for a float that opens a new exchange.</param>
/// <param name="Token">Increments on every grant. A completion carrying a stale token belongs to a
/// float that was shed and its slot re-let. TickSweep's generation counter has the same guard.</param>
public readonly record struct RailFloatGrant(int PoolSlot, int Cluster, int Token);

/// <summary>
/// Motion budget for the Combat Rail: how many floats may be in the air at once, and what is shed
/// when more arrive. Floats are the rail's one motion; the cap keeps a float meaning "something
/// just happened". The oldest miss is shed first; a landed blow is evicted only when there is no miss
/// to take, and never for an arriving miss, which is dropped instead.
///
/// <para>Pure and MAUI-free (RailFloatBudgetTests); the host owns the elements and animations and
/// asks only which slot to use.</para>
/// </summary>
public sealed class RailFloatBudget
{
    /// <summary>Floats in the air at once, and the number of pooled elements the host creates; a
    /// float that cannot be granted a slot is not drawn.</summary>
    public const int MaxInFlight = 4;

    /// <summary>
    /// Blows from one tick that may share an anchor. The rail conveys that several landed; the
    /// encounter table is the legible readout.
    /// </summary>
    public const int MaxPerAnchor = 3;

    /// <summary>
    /// Two floats at one anchor closer than this belong to the same exchange. Two blows in one tick
    /// are one event and cluster (see <see cref="RailFloatGrant.Cluster"/>). Operator rule: a blow a
    /// tick later is a new event and takes the place of the last one, not a stacked position.
    ///
    /// <para>EVIDENCE: in the recorded sessions, the blows within one tick arrive in one socket read
    /// under one wire timestamp; the 1-30 ms spread between them is the client's parse clock. The
    /// window sits well inside one <see cref="CombatTiming.TickMilliseconds"/> tick.</para>
    /// </summary>
    public static readonly TimeSpan SameExchangeWindow = TimeSpan.FromMilliseconds(500);

    /// <summary>How long one float lives. <c>RailFloatLayer</c> owns the fade's shape
    /// (<c>FadeStartMs</c>).
    ///
    /// <para>Also the expiry this class falls back on when the host's animation-completion callback
    /// never arrives.</para></summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMilliseconds(3000);

    /// <summary>
    /// Fixed box width of each pooled float element, in dp, so the element is arranged once and a
    /// float's position is a translation off that rectangle (no layout per combat event). Holds the
    /// widest string a float carries, a five-character bracket. The box's left edge is at the
    /// origin <c>CombatRailView.FloatOriginDp</c> returns, moved sideways by
    /// <c>RailFloatPlacement.For</c>. No test checks that this width, from that origin, stays inside
    /// the panel.
    /// </summary>
    public const double BoxWidthDp = 92.0;

    private readonly bool[] _busy = new bool[MaxInFlight];
    private readonly int[] _anchor = new int[MaxInFlight];
    private readonly int[] _cluster = new int[MaxInFlight];
    private readonly bool[] _sheddable = new bool[MaxInFlight];
    private readonly DateTime[] _startedUtc = new DateTime[MaxInFlight];
    private readonly int[] _token = new int[MaxInFlight];
    private int _nextToken;

    /// <summary>Floats currently in the air, after expiring anything past its lifetime as of
    /// <paramref name="nowUtc"/>. For tests and diagnostics.</summary>
    public int InFlight(DateTime nowUtc)
    {
        Expire(nowUtc);
        var count = 0;
        for (var i = 0; i < MaxInFlight; i++)
            if (_busy[i]) count++;
        return count;
    }

    /// <summary>Only a miss is shed in preference to a landed blow.</summary>
    private static bool IsSheddable(RailFloatKind kind)
        => kind is RailFloatKind.OutgoingMiss or RailFloatKind.IncomingMiss;

    /// <summary>
    /// Asks for a pool slot. Null means the budget refused and the float is not drawn; refused floats
    /// are not queued.
    /// </summary>
    public RailFloatGrant? Admit(RailFloatKind kind, int anchor, DateTime nowUtc)
    {
        Expire(nowUtc);

        var arrivingIsSheddable = IsSheddable(kind);

        // Everything at this anchor older than the window belongs to a previous exchange; a new
        // exchange replaces all of it. A freed slot keeps its token, so a late completion for a
        // float that was not re-let retires an already-free slot and one for a re-let float finds
        // its token stale. The base-position slot (reuse) is remembered so the new exchange's first
        // blow lands where the old figure stood.
        var inExchange = 0;
        var highestCluster = -1;
        var reuse = -1;
        for (var i = 0; i < MaxInFlight; i++)
        {
            if (!_busy[i] || _anchor[i] != anchor) continue;
            if (nowUtc - _startedUtc[i] > SameExchangeWindow)
            {
                _busy[i] = false;
                if (_cluster[i] == 0 || reuse < 0) reuse = i;
                continue;
            }
            inExchange++;
            if (_cluster[i] > highestCluster) highestCluster = _cluster[i];
        }

        int slot;
        int cluster;
        if (inExchange >= MaxPerAnchor)
        {
            var victim = PickVictim(arrivingIsSheddable, anchor);
            if (victim < 0)
                return null;
            slot = victim;
            cluster = _cluster[victim];
        }
        else
        {
            slot = reuse >= 0 ? reuse : FreeSlot();
            if (slot < 0)
            {
                // Out of elements. The victim may belong to another anchor, so this float opens its
                // own position rather than inheriting the victim's.
                var victim = PickVictim(arrivingIsSheddable, anchor: null);
                if (victim < 0)
                    return null;
                slot = victim;
            }
            cluster = highestCluster + 1;
        }

        _busy[slot] = true;
        _anchor[slot] = anchor;
        _cluster[slot] = cluster;
        _sheddable[slot] = arrivingIsSheddable;
        _startedUtc[slot] = nowUtc;
        _token[slot] = ++_nextToken;
        return new RailFloatGrant(slot, cluster, _token[slot]);
    }

    /// <summary>Frees a slot once its animation has finished. Ignored when the token is stale (the
    /// slot was re-let).</summary>
    public void Retire(int poolSlot, int token)
    {
        if ((uint)poolSlot >= MaxInFlight || _token[poolSlot] != token)
            return;
        _busy[poolSlot] = false;
    }

    /// <summary>Drops everything. The host calls this when the panel is resized or hidden.</summary>
    public void Clear()
    {
        for (var i = 0; i < MaxInFlight; i++)
            _busy[i] = false;
    }

    /// <summary>
    /// Drops only the floats pinned to an opponent slot; the player's own stay. Called when the roster
    /// reorders, since a slot then holds a different creature.
    /// </summary>
    /// <returns>Bitmask of the pool slots freed; the host resets exactly those elements.</returns>
    public int ClearOpponentAnchored()
    {
        var freed = 0;
        for (var i = 0; i < MaxInFlight; i++)
        {
            if (!_busy[i] || _anchor[i] == RailFloat.PlayerAnchor)
                continue;
            _busy[i] = false;
            freed |= 1 << i;
        }
        return freed;
    }

    private void Expire(DateTime nowUtc)
    {
        for (var i = 0; i < MaxInFlight; i++)
            if (_busy[i] && nowUtc - _startedUtc[i] >= Lifetime)
                _busy[i] = false;
    }

    private int FreeSlot()
    {
        for (var i = 0; i < MaxInFlight; i++)
            if (!_busy[i]) return i;
        return -1;
    }

    /// <summary>
    /// Which float to shed, or -1 to drop the arriving one instead. The oldest miss goes first; a hit
    /// is evicted only when there is no miss to take, and never for an arriving miss.
    /// </summary>
    private int PickVictim(bool arrivingIsSheddable, int? anchor)
    {
        var best = -1;
        for (var i = 0; i < MaxInFlight; i++)
        {
            if (!_busy[i] || !_sheddable[i]) continue;
            if (anchor is int a && _anchor[i] != a) continue;
            if (best < 0 || _startedUtc[i] < _startedUtc[best]) best = i;
        }
        if (best >= 0)
            return best;

        // Everything in range is a landed blow; a miss does not displace one.
        if (arrivingIsSheddable)
            return -1;

        for (var i = 0; i < MaxInFlight; i++)
        {
            if (!_busy[i]) continue;
            if (anchor is int a && _anchor[i] != a) continue;
            if (best < 0 || _startedUtc[i] < _startedUtc[best]) best = i;
        }
        return best;
    }
}

/// <summary>
/// Where a granted float is drawn, from the cluster <see cref="RailFloatBudget"/> granted and the
/// origin the canvas measured. Pure arithmetic.
/// </summary>
public static class RailFloatPlacement
{
    /// <summary>Height of the box every float is drawn in, sized for the largest emphasis step
    /// (<see cref="RailFloatEmphasis.BaseFontSize"/> plus the largest
    /// <see cref="RailFloatEmphasis.StepsFor"/> value).
    /// The native box does not grow with the text.</summary>
    public const double CombatFloatHeightDp = 24.0;

    /// <summary>Sideways step of a clustered float, alternating each way.</summary>
    public const double CombatFloatZigDp = 11.0;

    /// <summary>Upward step of each further blow of the same tick; less than
    /// <see cref="CombatFloatHeightDp"/>, so a cluster overlaps. See <see cref="For"/>.</summary>
    public const double CombatFloatClusterStepDp = 13.0;

    /// <summary>
    /// The float's top-left, in the same dp space <paramref name="origin"/> is measured in.
    ///
    /// <para>Cluster 0 (a new exchange) starts beside its name. Further blows from the same tick
    /// zig-zag off it, stepping up by less than a box height, so they overlap.</para>
    ///
    /// <para>Operator decision: one column for every float, whatever its direction or pane;
    /// <c>CombatRailView.FloatOriginDp</c> returns the same x for an opponent row and the player's
    /// own. Splitting the directions to opposite edges is rejected.</para>
    /// </summary>
    public static (double X, double Y) For(int cluster, RailRect origin)
    {
        var zig = cluster == 0 ? 0.0
            : (cluster % 2 == 1 ? CombatFloatZigDp : -CombatFloatZigDp);
        return (origin.Left + zig, origin.Top - (cluster * CombatFloatClusterStepDp));
    }
}
