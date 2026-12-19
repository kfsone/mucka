using MudSharp.Combat;
using MudSharp.Models;

namespace Mucka.Combat;

/// <summary>
/// Watches the live combat stream on the session Feed thread and appends one <see cref="FightRecord"/>
/// to the history index per completed per-NPC fight.
///
/// <para>Runs its own <see cref="FightAccumulator"/> set on the Feed thread; SidePanelViewModel's
/// aggregator lives on the UI thread, and sharing one instance would need locking on the typing path
/// (Invariant #1). Both consume the same event stream through the same FightAccumulator type.</para>
///
/// <para><see cref="Dispose"/> flushes whatever is still open at shutdown. The normal path is
/// MudSession.Dispose calling CombatTracker.ForceEnd, whose InCombatChanged cascade reaches
/// <see cref="OnInCombatChanged"/>. FlushLocked is a no-op with nothing open.</para>
/// </summary>
public sealed class FightHistoryRecorder : IDisposable
{
    private readonly FightHistoryStore _store;
    private readonly object _lock = new();
    private readonly Dictionary<string, FightAccumulator> _fights = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FightAccumulator> _fightOrder = [];

    // When the last engagement against each instance name ended, unix ms. Survives FlushLocked, so
    // it spans encounters. Session-scoped, like _characterName. See FightRecord.PrevSameNameEndedMs.
    private readonly Dictionary<string, long> _lastEngagementEndedMs = new(StringComparer.OrdinalIgnoreCase);
    // Per-accumulator, because one name can hold several engagements inside one encounter and _fights
    // only ever keeps the newest. Reference-keyed; emptied with _fightOrder at every flush.
    private readonly Dictionary<FightAccumulator, long> _prevEndedForFight = [];
    // The swing-less rows EndingFightForLocked writes for one concluded unseen participant. Their
    // blows are the group's row's, so a zero swing count says nothing about fightbrief.
    // Reference-keyed; emptied with _fightOrder at every flush.
    private readonly HashSet<FightAccumulator> _conclusionRows = [];

    private string? _currentWeapon;
    // When _currentWeapon was last confirmed, so an equip seen just before the client noticed the
    // fight can be carried into it while a stale one is discarded. See the use in OnInCombatChanged.
    private DateTime _currentWeaponUtc;
    private static readonly TimeSpan PendingWeaponWindow = CombatTiming.PendingWeaponWindow;
    private readonly StaminaDeltaRelay _staminaRelay = new();
    // Last score total seen on a score-save line (OnScoreSave).
    private int? _lastKnownScore;

    // The login these fights belong to - persona_sessions.id. Threaded through so every alt's fights
    // stop pooling into one undifferentiated history (see FightRecord.PersonaSessionId). Login-scoped,
    // not encounter-scoped: it does not reset on BeginEncounter/FlushLocked.
    private long? _personaSessionId;

    // Unix-ms of the instant THIS encounter began (CombatTracker.InCombatChanged -> true), shared by
    // every fight opened within it so per-fight rows can be regrouped back into their encounter. Set
    // in OnInCombatChanged(true); cleared to null once flushed so a stray late-arriving fight after
    // FlushLocked (should not happen, but see BuildRecord's own defensiveness elsewhere) cannot be
    // mis-stamped with the PREVIOUS encounter's id.
    private string? _encounterUid;

    // Context captured at encounter start and stamped onto every fight in it; a joiner inherits it
    // (see FightRecord's remarks).
    private GameStatsSnapshot _encounterStats = GameStatsSnapshot.Empty;
    private StatusEffectState _encounterEffects = StatusEffectState.Empty;
    private string? _encounterRoom;

    private GameStatsSnapshot _lastStats = GameStatsSnapshot.Empty;
    private StatusEffectState _lastEffects = StatusEffectState.Empty;
    private string? _lastRoom;

    public FightHistoryRecorder(FightHistoryStore store) => _store = store;

    public void OnStatsUpdated(GameStatsSnapshot stats)
    {
        lock (_lock)
        {
            _lastStats = stats;
            ObserveStaminaLocked(stats.Stamina);
            // Stamina is player-scoped, so every open fight takes the reading. A resolved fight is
            // skipped, which freezes its StaminaAtEnd/MinStamina at the last value seen while open.
            //
            // Score is not read here: the FES heartbeat samples the total, while MUD2 announces each
            // change on its own line (OnScoreSave).
            foreach (var fight in _fightOrder)
            {
                if (fight.IsResolved)
                    continue;
                fight.NoteStamina(stats.Stamina);
            }
        }
    }

    public void OnStatusEffectsChanged(StatusEffectState effects) => _lastEffects = effects;
    public void OnRoomShortReady(string room) => _lastRoom = room;

    /// <summary>A persona session opened or closed - one login. Stamped onto every fight row from
    /// here on; null at the shell, so a fight resolving there is unattributed rather than credited to
    /// the character who just left.</summary>
    public void OnPersonaSessionChanged(long? personaSessionId)
    {
        lock (_lock)
            _personaSessionId = personaSessionId;
    }

    /// <param name="encounterUid">Encounter id stamped by MuckaConnection; the swings table joins on
    /// the same value.</param>
    public void OnInCombatChanged(bool inCombat, string? encounterUid = null)
    {
        lock (_lock)
        {
            if (inCombat)
            {
                // Freeze the pre-fight context now, before any combat line can move the stats.
                _encounterStats = _lastStats;
                _encounterEffects = _lastEffects;
                _encounterRoom = _lastRoom;
                // The encounter uid (see FightRecord.EncounterUid) comes from the caller; one is
                // minted here when none is supplied.
                _encounterUid = encounterUid ?? Guid.NewGuid().ToString("N");
                _fights.Clear();
                _fightOrder.Clear();
                // Keeps a weapon equipped within CombatTiming.PendingWeaponWindow before the client
                // noticed the fight.
                var now = DateTime.UtcNow;
                _currentWeapon = _currentWeapon is not null && now - _currentWeaponUtc <= PendingWeaponWindow
                    ? _currentWeapon
                    : null;
                return;
            }

            FlushLocked();
        }
    }

    /// <summary>
    /// MUD2 announcing a score change: <c>(Persona saved on +38 = 19,214).</c> The total is
    /// authoritative and is the only score this class records.
    ///
    /// <para>The award for a kill arrives on the line after the kill line, which closes the fight, so a
    /// kill's own award is not in its <c>score_at_end</c>. The award is its own row in
    /// <c>score_events</c> (see SwingLedger.OnScoreSave).</para>
    /// </summary>
    public void OnScoreSave(ScoreSave save)
    {
        lock (_lock)
        {
            _lastKnownScore = save.Total;
            foreach (var fight in _fightOrder)
            {
                if (!fight.IsResolved)
                    fight.NoteScore(save.Total);
            }
        }
    }

    public void OnCombatEvent(CombatEvent combatEvent)
    {
        lock (_lock)
        {
            switch (combatEvent.Kind)
            {
                case CombatEventKind.FightStart:
                    if (!string.IsNullOrWhiteSpace(combatEvent.Weapon))
                    {
                        _currentWeapon = combatEvent.Weapon;
                        _currentWeaponUtc = combatEvent.TimestampUtc;
                    }
                    EngagedFightForLocked(combatEvent)?.NoteWeapon(_currentWeapon);
                    break;

                case CombatEventKind.WeaponEquip:
                    if (!string.IsNullOrWhiteSpace(combatEvent.Weapon))
                    {
                        _currentWeapon = combatEvent.Weapon;
                        _currentWeaponUtc = combatEvent.TimestampUtc;
                    }
                    foreach (var fight in _fightOrder)
                    {
                        if (!fight.IsResolved)
                            fight.NoteWeapon(_currentWeapon);
                    }
                    break;

                // WeaponUnusable shares this - see the matching case in CombatStatsAggregator for
                // why. The two aggregators consume the same event stream and must not disagree.
                case CombatEventKind.WeaponBroke:
                case CombatEventKind.WeaponUnusable:
                    _currentWeapon = null;
                    foreach (var fight in _fightOrder)
                    {
                        if (!fight.IsResolved)
                            fight.NoteDisarmed();
                    }
                    break;

                case CombatEventKind.ItemDropped:
                    // Fleeing auto-drops the weapon, in the same tick and just before the flee line.
                    // Unlike the break/refusal cases above this one names an item, so it only counts
                    // when the item IS the weapon in use - otherwise a second fight opening later in
                    // the same encounter would inherit a weapon lying on the floor.
                    if (!string.IsNullOrWhiteSpace(combatEvent.Weapon)
                        && string.Equals(combatEvent.Weapon, _currentWeapon, StringComparison.OrdinalIgnoreCase))
                    {
                        _currentWeapon = null;
                        foreach (var fight in _fightOrder)
                        {
                            if (!fight.IsResolved)
                                fight.NoteDisarmed();
                        }
                    }
                    break;

                case CombatEventKind.Hit:
                    EngagedFightForLocked(combatEvent)?.AddYouHit(combatEvent.RangeLow, combatEvent.RangeHigh);
                    break;

                case CombatEventKind.Miss:
                    EngagedFightForLocked(combatEvent)?.AddYouMiss();
                    break;

                case CombatEventKind.HitByNpc:
                    EngagedFightForLocked(combatEvent)?.AddTheyHit(ResolveDamageTakenLocked(combatEvent.RangeLow));
                    break;

                case CombatEventKind.MissByNpc:
                    EngagedFightForLocked(combatEvent)?.AddTheyMiss();
                    break;

                case CombatEventKind.NpcWeaponEquip:
                    FightForLocked(combatEvent);
                    break;

                case CombatEventKind.Kill:
                    EndingFightForLocked(combatEvent)?.Resolve(FightOutcome.Kill, combatEvent.TimestampUtc);
                    break;

                case CombatEventKind.NpcDied:
                    // The creature died without the player's blow finishing it (poison is the observed
                    // cause). Recorded as NoMore, not Kill; see FightOutcome.NoMore.
                    EndingFightForLocked(combatEvent)?.Resolve(FightOutcome.NoMore, combatEvent.TimestampUtc);
                    break;

                case CombatEventKind.FightEndOther:
                    // Only the forms that name their creature reach a fight here; FightForLocked
                    // returns null for the pronoun forms, which persist as Unresolved. See
                    // FightOutcome.EndOther.
                    EndingFightForLocked(combatEvent)?.Resolve(FightOutcome.EndOther, combatEvent.TimestampUtc);
                    break;

                case CombatEventKind.UnseenRowEnded:
                    // No-op: no line stated this Creature's ending, so its fight stays Unresolved. The
                    // live side resolves it. Its blows while parked are in the unseen group's row.
                    break;

                case CombatEventKind.EncounterForceEnded:
                    // No-op: the client force-ended the encounter (reset, logout, room change, app
                    // exit) and these fights are written as Unresolved, since no terminator was
                    // observed. The reason is in the encounter's clog (EncounterForceEnded event,
                    // "(forced end: <reason>)"). CombatStatsAggregator resolves the same fights to
                    // FightOutcome.Interrupted.
                    break;

                case CombatEventKind.Withdrawn:
                    EndingFightForLocked(combatEvent)?.Resolve(FightOutcome.Withdraw, combatEvent.TimestampUtc);
                    break;

                case CombatEventKind.NpcFled:
                    EndingFightForLocked(combatEvent)?.Resolve(FightOutcome.CFled, combatEvent.TimestampUtc);
                    break;

                case CombatEventKind.NpcFleeFailed:
                    // The creature stayed in the room but the fight ended - see FightOutcome.CFledFail.
                    // Resolving this explicitly is what lets the history distinguish "the client lost
                    // track of this fight" (Unresolved) from "this creature broke off" (CFledFail),
                    // which are very different evidence.
                    EndingFightForLocked(combatEvent)?.Resolve(FightOutcome.CFledFail, combatEvent.TimestampUtc);
                    break;

                case CombatEventKind.KilledByNpc:
                    // Player death ends the whole encounter; CombatTracker names only the killer and
                    // then closes the rest silently. Only the killer's row is Died - the named
                    // Creature, or the unseen group's row for "Someone has killed you." Every other
                    // fight was never seen to end and is written Unresolved, as the force-end's are.
                    FightForLocked(combatEvent)?.Resolve(FightOutcome.Died, combatEvent.TimestampUtc);
                    break;

                case CombatEventKind.YouFled:
                    foreach (var fight in _fightOrder)
                        fight.Resolve(FightOutcome.UFled, combatEvent.TimestampUtc);
                    break;

                case CombatEventKind.YouFleeFailed:
                    // Same reach as YouFled - MUD2 zeroes the fight count whether the flee worked or
                    // not - but recorded under its own outcome so the corpus never counts a failed
                    // attempt as an escape.
                    foreach (var fight in _fightOrder)
                        fight.Resolve(FightOutcome.UFledFail, combatEvent.TimestampUtc);
                    break;
            }
        }
    }

    /// <summary>Flushes any encounter still open (see the class remarks) - safe to call even when
    /// nothing is open, and safe to call more than once. Does NOT dispose <see cref="_store"/>:
    /// MuckaConnection owns that lifetime separately, since the store outlives any one recorder in
    /// principle and is what actually needs to drain its own background writer on shutdown.</summary>
    public void Dispose()
    {
        lock (_lock)
            FlushLocked();
    }

    /// <summary>Writes out every fight of the encounter that just closed. Unresolved fights are
    /// still written, flagged <see cref="FightOutcome.Unresolved"/>: an encounter that ended by
    /// reset/disconnect is real evidence about duration and damage even though the outcome is
    /// unknown, and silently dropping those would bias the record toward decisive fights.</summary>
    private void FlushLocked()
    {
        if (_fightOrder.Count == 0)
            return;

        var endedUtc = DateTime.UtcNow;
        foreach (var fight in _fightOrder)
        {
            var record = BuildRecord(fight, endedUtc);
            // Records when this engagement ended, for the next one against the same instance name.
            // Set after the row is built, so a fight cannot point at itself; survives the clear below.
            _lastEngagementEndedMs[fight.NpcName] = record.EndedAtMs;
            _store.Append(record);
        }

        _fights.Clear();
        _fightOrder.Clear();
        _prevEndedForFight.Clear();
        _conclusionRows.Clear();
        _currentWeapon = null;
        // Clear the encounter key too: FightForLocked must never stamp a stray late fight (should
        // not happen post-clear, but leaving a stale value around risks a silent mis-attribution to
        // the encounter that just closed if it ever did) with the PREVIOUS encounter's id.
        _encounterUid = null;
    }

    private FightRecord BuildRecord(FightAccumulator fight, DateTime encounterEndUtc)
    {
        var endedUtc = fight.EndedUtc ?? encounterEndUtc;
        var duration = endedUtc - fight.StartedUtc;
        if (duration < TimeSpan.Zero)
            duration = TimeSpan.Zero;

        var swings = fight.YouHits + fight.YouMisses + fight.TheyHits + fight.TheyMisses;

        return new FightRecord
        {
            PersonaSessionId = _personaSessionId,
            EncounterUid = _encounterUid,
            StartedAtMs = new DateTimeOffset(fight.StartedUtc, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            EndedAtMs = new DateTimeOffset(endedUtc, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            DurationMs = (long)duration.TotalMilliseconds,
            MinStamina = fight.MinStamina,
            StaminaAtEnd = fight.StaminaAtEnd,
            ScoreAtStart = fight.ScoreAtStart,
            ScoreAtEnd = fight.ScoreAtEnd,
            NpcName = fight.NpcName,
            NpcGroup = fight.NpcGroup,
            WeaponUsed = fight.WeaponUsed,
            Outcome = fight.Outcome.ToString(),
            YouHits = fight.YouHits,
            YouMisses = fight.YouMisses,
            TheyHits = fight.TheyHits,
            TheyMisses = fight.TheyMisses,
            ApproxDamageDone = fight.ApproxDamageDone,
            ApproxDamageTaken = fight.ApproxDamageTaken,
            // A resolved fight with no parsed swing is flagged NarrativeMode, so aggregates can
            // exclude it. An unresolved fight and an unseen conclusion row (its blows are the
            // group's) are not flagged.
            NarrativeMode = swings == 0 && fight.IsResolved && !_conclusionRows.Contains(fight),
            Room = _encounterRoom,
            Weather = _encounterStats.Weather.ToString(),
            Strength = _encounterStats.Strength,
            RawStrength = _encounterStats.RawStrength,
            Dexterity = _encounterStats.Dexterity,
            RawDexterity = _encounterStats.RawDexterity,
            StaminaAtStart = _encounterStats.Stamina,
            MaxStamina = _encounterStats.MaxStamina,
            ObjectsCarried = _encounterStats.ObjectsCarried,
            IsBlind = _encounterStats.IsBlind,
            IsDeaf = _encounterStats.IsDeaf,
            IsCrippled = _encounterStats.IsCrippled,
            IsDumb = _encounterStats.IsDumb,
            Effects = DescribeEffects(_encounterEffects),
            PrevSameNameEndedMs = _prevEndedForFight.TryGetValue(fight, out var prevEnded) ? prevEnded : null,
        };
    }

    private static string[] DescribeEffects(StatusEffectState effects)
    {
        if (!effects.AnyActive)
            return [];

        var active = new List<string>(7);
        if (effects.StrengthBuff) active.Add(nameof(effects.StrengthBuff));
        if (effects.StrengthDebuff) active.Add(nameof(effects.StrengthDebuff));
        if (effects.DexterityBuff) active.Add(nameof(effects.DexterityBuff));
        if (effects.DexterityDebuff) active.Add(nameof(effects.DexterityDebuff));
        if (effects.StaminaBuff) active.Add(nameof(effects.StaminaBuff));
        if (effects.StaminaDebuff) active.Add(nameof(effects.StaminaDebuff));
        if (effects.Glow) active.Add(nameof(effects.Glow));
        return active.ToArray();
    }

    /// <summary>
    /// The LIVE fight bucket for an event's NPC: the open one if this name has an open one, otherwise a
    /// fresh engagement.
    ///
    /// <para>For anything meaning "a fight is happening right now". A name outlives its fight.</para>
    ///
    /// <para><b>The mechanic.</b> A creature that attempts to flee leaves combat whether or not it
    /// gets away. It may still be standing in the room, but it is not fighting the player, and the
    /// player must attack again to re-engage. Corroborated in the clog corpus: across 128
    /// NpcFleeFailed events in 1,195 clogs, the next event naming that creature was a fresh FightStart
    /// 100 times and nothing at all 28 times - never a swing in either direction.</para>
    ///
    /// <para>So a swing arriving after "the rat17 attempts to flee, but fails" belongs to a NEW
    /// engagement - the first one really is over. Feeding it to the closed bucket would corrupt that
    /// row's damage totals and, because <c>FightAccumulator.Resolve</c> keeps the first outcome, lose
    /// the second engagement's ending: a creature that broke off and was then killed would be written
    /// to history as "broke off" with the kill's blows folded into it.</para>
    ///
    /// <para>The aggregator's copy of this drives the live panel; these rows ARE the corpus, so a
    /// merged bucket here would corrupt every constraint the stamina-pool estimator later derives.</para>
    /// </summary>
    private FightAccumulator? EngagedFightForLocked(CombatEvent combatEvent)
    {
        var npcName = combatEvent.NpcName;
        if (string.IsNullOrWhiteSpace(npcName))
            return null;

        if (_fights.TryGetValue(npcName, out var live) && !live.IsResolved)
            return live;

        return StartFightLocked(npcName, combatEvent);
    }

    /// <summary>
    /// The fight bucket for an event's NPC whatever state it is in, creating one only if this name has
    /// never been seen this encounter.
    ///
    /// <para>For CLOSING a fight. Deliberately NOT re-minting on a resolved bucket the way
    /// <see cref="EngagedFightForLocked"/> does: a trailing end line for an already-closed fight would
    /// otherwise persist a second, zero-swing row against a creature already recorded properly.</para>
    /// </summary>
    private FightAccumulator? FightForLocked(CombatEvent combatEvent)
    {
        var npcName = combatEvent.NpcName;
        if (string.IsNullOrWhiteSpace(npcName))
            return null;

        if (_fights.TryGetValue(npcName, out var existing))
            return existing;

        return StartFightLocked(npcName, combatEvent);
    }

    /// <summary>
    /// The fight an ending event closes. For a Creature, <see cref="FightForLocked"/>. For the unseen
    /// group it is a row of its own: an ending naming the group concluded ONE unseen participant, so
    /// it is written as a separate, swing-less fight row with that ending's outcome - under the
    /// Creature's name when a named line concluded the slot (<see cref="CombatEvent.ConcludedName"/>),
    /// else under <see cref="AnonymousOpponent.Group"/> - and the group's row, every anonymous blow
    /// of the encounter, stays open, to be written at the flush with whatever ended the whole
    /// encounter, or Unresolved. The named row carries no swings, so no species index learns the
    /// group's blows under the name.
    /// </summary>
    private FightAccumulator? EndingFightForLocked(CombatEvent combatEvent)
    {
        if (!AnonymousOpponent.IsGroup(combatEvent.NpcName))
            return FightForLocked(combatEvent);
        if (_encounterUid is null)
            return null;
        var conclusion = new FightAccumulator(
            combatEvent.ConcludedName ?? AnonymousOpponent.Group, combatEvent.TimestampUtc, _currentWeapon, _staminaRelay.LastKnown, _lastKnownScore);
        _fightOrder.Add(conclusion);
        _conclusionRows.Add(conclusion);
        return conclusion;
    }

    private FightAccumulator? StartFightLocked(string npcName, CombatEvent combatEvent)
    {
        // A fight starts only inside an open encounter (_encounterUid is null when none is open). A
        // named event arriving after the flush is a trailing end message; it must not create a
        // second, zero-swing row. CombatTracker fires InCombatChanged(true) from Begin() before the
        // event that opens the fight and emits a closing event before End(), so every fight event
        // arrives with its encounter open. The weapon tracking in the FightStart case sits outside
        // this guard (see OnInCombatChanged).
        if (_encounterUid is null)
            return null;

        // What this engagement continues, if anything. Two routes, because a creature that keeps
        // failing to flee re-engages inside one encounter while a creature that gets away is chased
        // into the next: the resolved accumulator still sitting under this name, or the last
        // engagement flushed under it. See FightRecord.PrevSameNameEndedMs.
        long? previousEnded = null;
        if (_fights.TryGetValue(npcName, out var previous) && previous.EndedUtc is DateTime priorEnd)
            previousEnded = new DateTimeOffset(priorEnd, TimeSpan.Zero).ToUnixTimeMilliseconds();
        else if (_lastEngagementEndedMs.TryGetValue(npcName, out var flushedEnded))
            previousEnded = flushedEnded;

        // Seeds the min/end trackers from what is known when this NPC joins (see FightAccumulator's
        // constructor remarks).
        var fight = new FightAccumulator(
            npcName, combatEvent.TimestampUtc, _currentWeapon, _staminaRelay.LastKnown, _lastKnownScore);
        _fights[npcName] = fight;
        _fightOrder.Add(fight);
        if (previousEnded is long ended)
            _prevEndedForFight[fight] = ended;
        return fight;
    }

    // An NPC hit line's embedded "(cur/max)" is parsed twice for the same line (generic stats scan
    // first, combat event second), so the pre-line value has to be stashed before it is overwritten
    // or every delta computes to zero. See MudSharp.Combat.StaminaDeltaRelay's own remarks.
    private void ObserveStaminaLocked(int? currentStamina) => _staminaRelay.Observe(currentStamina);

    private double? ResolveDamageTakenLocked(int? currentStamina)
        => _staminaRelay.ResolveDelta(currentStamina).Delta;
}
