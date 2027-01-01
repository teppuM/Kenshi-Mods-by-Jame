using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    #region Town sparring constants and pure rules

    /// <summary>
    /// Fiefdom's claimed job row for autonomous town sparring (Sparring partner, Combat Instructor, Guard Trainee). Permanent: never renumber.
    /// </summary>
    public const int SparRow = 7332;

    const int SparTicksPerSecond = 30;
    const int SparReorderTicks = 30;
    const int SparNoContactTicks = 60 * SparTicksPerSecond;
    const int SparPeaceTicks = 3 * SparTicksPerSecond;
    const int SparCareTicks = 10 * 60 * SparTicksPerSecond;
    const float SparClosingDelta = 5f;
    const float SparRingSameFloor = 15f;
    const float SparRingLevel = 4f;
    const float SparRingThrownOut = 30f;
    const float SparRingEdgeEpsilon = 0.02f;
    const float SparMeetRadius = 35f;

    /// <summary>Light drill damage cap per landed blow (pre-armor packet sum) so elite instructors safely drill rookies with real gear.</summary>
    internal const float LightDrillMaxBlowDamage = 6f;

    /// <summary>Light drill damage percentage ceiling (even if global SparDamagePercent is higher).</summary>
    internal const int LightDrillMaxDamagePercent = 25;

    /// <summary>Light drill ends as soon as any hitable body part drops at or below this share of MaxHp.</summary>
    internal const float LightDrillStopHealthFraction = 0.55f;

    /// <summary>Light drill blows are held back from taking any hitable body part below this share of MaxHp.</summary>
    internal const float LightDrillBlowFloorFraction = 0.50f;

    /// <summary>Full spar ends as soon as any hitable body part drops at or below -FullSparStopFloor * MaxHp.</summary>
    internal const float FullSparStopFloor = 0.75f;

    /// <summary>Full spar blows are held back from taking any hitable body part past -FullSparBlowFloor * MaxHp.</summary>
    internal const float FullSparBlowFloor = 0.90f;

    /// <summary>Blood share below zero at which post-spar care heals a knocked-out fighter so nobody bleeds to death from a spar.</summary>
    internal const float SparDyingBloodFraction = -0.50f;

    /// <summary>Minimum health share on every hitable body part required before starting a new spar.</summary>
    internal const float SparReadyHealthFraction = 0.80f;

    /// <summary>Maximum active fighting duration in game seconds for Light drill and Full spar.</summary>
    internal const int LightDrillMaxSeconds = 50;
    internal const int FullSparMaxSeconds = 120;

    /// <summary>Game-hour breather a fighter takes after finishing a spar before pairing again.</summary>
    internal const double SparCooldownGameHours = 1.5;

    /// <summary>Short game-hour breather (12 in-game minutes) a healthy Combat Instructor takes between trainee drills so one instructor can rotate through a whole class.</summary>
    internal const double InstructorCooldownGameHours = 0.2;

    /// <summary>Selectable graduation skill thresholds (0 = Off).</summary>
    internal static readonly int[] GraduationSkillSteps = [0, 20, 25, 30, 35, 40, 50];

    /// <summary>Selectable arena win targets for gladiator slave freedom (0 = Off).</summary>
    internal static readonly int[] ArenaFreedomWinSteps = [0, 3, 5, 10];

    /// <summary>Game hours after an arena bout during which the town's active arena keeps boosting visitor draw.</summary>
    internal const double ArenaActiveDrawHours = 24.0;

    /// <summary>Visitor draw bonus added when a public outpost has an active gladiator arena.</summary>
    internal const double ArenaVisitorDrawBonus = 1.0;

    /// <summary>Maximum idle visitors and off-shift townspeople pulled to watch one active arena bout.</summary>
    const int ArenaMaxSpectators = 8;

    /// <summary>Maximum active fighting duration in game seconds for gladiator arena bouts.</summary>
    internal const int ArenaBoutMaxSeconds = 300;

    internal static string ArenaLethalityLabel(ArenaLethality lethality) => lethality switch
    {
        ArenaLethality.BrutalKnockout => "Brutal knockout",
        ArenaLethality.ToTheDeath => "To the death",
        _ => "Safe knockout",
    };

    internal static string ArenaFreedomRewardLabel(ArenaFreedomReward reward) => reward switch
    {
        ArenaFreedomReward.RecruitIntoTown => "Recruit into town",
        _ => "Set free",
    };

    /// <summary>World-unit radius for each selectable sparring ring size (10 world units = 1 metre).</summary>
    internal static float RingRadiusUnits(SparRingSize size) => size switch
    {
        SparRingSize.Small => 40f,
        SparRingSize.Large => 110f,
        _ => 70f,
    };

    internal static string RingSizeLabel(SparRingSize size) => size switch
    {
        SparRingSize.Small => "Small (4m)",
        SparRingSize.Large => "Large (11m)",
        _ => "Medium (7m)",
    };

    internal static string GraduationTargetLabel(GraduationTarget target) => target switch
    {
        GraduationTarget.PatrolGuard => "Patrol Guards",
        GraduationTarget.GateGuard => "Gate Guards",
        _ => "Any open guard",
    };

    /// <summary>
    /// Conservative upper bound on the post-packet damage multiplier from low victim Toughness (up to 1.65x at Toughness 0) and
    /// <see cref="BodyOptions.GlobalDamageMultiplier"/>, so pre-toughness blow capping in <see cref="HitLanding"/> never lets a blow cross the
    /// limb-loss or vital-death threshold even on a Toughness-0 trainee under high difficulty multipliers.
    /// </summary>
    internal static float WorstCaseDamageMultiplier(float toughness, float globalDamageMultiplier)
    {
        float t = Math.Clamp(toughness, 0f, 100f);
        float toughMult = t < 50f ? 1f + (50f - t) / 50f * 0.65f : 1f;
        return MathF.Max(1f, toughMult * MathF.Max(1f, globalDamageMultiplier));
    }

    /// <summary>
    /// Computes the damage packet multiplier for a landed sparring blow. In Light drill, scales by at most
    /// <see cref="LightDrillMaxDamagePercent"/>, caps the resulting blow sum at <see cref="LightDrillMaxBlowDamage"/>, and holds blows above
    /// <see cref="LightDrillBlowFloorFraction"/> of each part's maximum health. In Full spar, scales by <paramref name="damagePercent"/> and holds
    /// blows above <c>-FullSparBlowFloor * MaxHp</c> so nobody dies or loses a limb.
    /// </summary>
    internal static float ComputeSparHitScale(float blowSum, int damagePercent, SparIntensity mode, float roomToFloor, float damageMultiplier = 1f)
    {
        if (blowSum <= 0f) return 1f;
        int pct = Math.Clamp(damagePercent, 10, 100);
        if (mode == SparIntensity.LightDrill) pct = Math.Min(pct, LightDrillMaxDamagePercent);
        float scale = pct / 100f;
        float landing = blowSum * scale;
        if (mode == SparIntensity.LightDrill && landing > LightDrillMaxBlowDamage)
        {
            landing = LightDrillMaxBlowDamage;
            scale = landing / blowSum;
        }
        float safeRoom = MathF.Max(0f, roomToFloor) / MathF.Max(1f, damageMultiplier);
        if (landing > safeRoom)
            scale = safeRoom / blowSum;
        return MathF.Max(0f, scale);
    }

    /// <summary>
    /// Remaining health headroom on one body part before hitting the sparring blow floor.
    /// </summary>
    internal static float SparPartRoom(float flesh, float stun, float rig, float maxHp, SparIntensity mode)
    {
        if (maxHp <= 0f) return float.MaxValue;
        float cur = flesh - stun + rig;
        float floor = mode == SparIntensity.LightDrill
            ? maxHp * LightDrillBlowFloorFraction
            : -maxHp * FullSparBlowFloor;
        return MathF.Max(0f, cur - floor);
    }

    /// <summary>
    /// Whether one body part has reached the stop threshold for <paramref name="mode"/>.
    /// </summary>
    internal static bool SparPartTooHurt(float flesh, float stun, float rig, float maxHp, SparIntensity mode)
    {
        if (maxHp <= 0f) return false;
        float cur = flesh - stun + rig;
        float stop = mode == SparIntensity.LightDrill
            ? maxHp * LightDrillStopHealthFraction
            : -maxHp * FullSparStopFloor;
        return cur <= stop;
    }

    /// <summary>
    /// Whether one body part is healthy enough to begin a new sparring bout.
    /// </summary>
    internal static bool SparPartReady(float flesh, float stun, float rig, float maxHp) =>
        maxHp <= 0f || (flesh - stun + rig) >= maxHp * SparReadyHealthFraction;

    /// <summary>
    /// Average of Melee Attack and Melee Defense used for Guard Trainee auto-graduation.
    /// </summary>
    internal static float CombatSkillAverage(float meleeAttack, float meleeDefence) =>
        (meleeAttack + meleeDefence) * 0.5f;

    /// <summary>
    /// Whether a Guard Trainee with average combat skill <paramref name="combatSkillAvg"/> qualifies to graduate at <paramref name="targetSkill"/>.
    /// </summary>
    internal static bool ShouldGraduateTrainee(float combatSkillAvg, int targetSkill) =>
        targetSkill > 0 && combatSkillAvg >= targetSkill;

    /// <summary>
    /// Pairing rule for two sparring duties. Returns false for incompatible pairs (for example two Combat Instructors).
    /// Lower <paramref name="priority"/> values are preferred: 1 = Instructor + Trainee, 2 = Trainee + Trainee, 3 = Spar + Spar or Spar + Trainee.
    /// </summary>
    internal static bool TryMatchSparRoles(CustomDutyKind roleA, CustomDutyKind roleB, out int priority)
    {
        if ((roleA == CustomDutyKind.CombatInstructor && roleB == CustomDutyKind.GuardTrainee)
            || (roleA == CustomDutyKind.GuardTrainee && roleB == CustomDutyKind.CombatInstructor))
        {
            priority = 1;
            return true;
        }
        if (roleA == CustomDutyKind.GuardTrainee && roleB == CustomDutyKind.GuardTrainee)
        {
            priority = 2;
            return true;
        }
        if ((roleA == CustomDutyKind.Spar && roleB is CustomDutyKind.Spar or CustomDutyKind.GuardTrainee)
            || (roleB == CustomDutyKind.Spar && roleA is CustomDutyKind.Spar or CustomDutyKind.GuardTrainee))
        {
            priority = 3;
            return true;
        }
        priority = int.MaxValue;
        return false;
    }

    /// <summary>
    /// Game-hour cooldown applied to a fighter after a bout ends. Healthy Combat Instructors take a short breather so one instructor can rotate
    /// through an entire class of trainees (falling back to the normal cooldown on injury or a failed no-contact walk).
    /// </summary>
    internal static double ComputeSparCooldownHours(CustomDutyKind role, bool stillHealthy, string reason = "") =>
        role == CustomDutyKind.CombatInstructor && stillHealthy && !string.Equals(reason, "no contact", StringComparison.Ordinal)
            ? InstructorCooldownGameHours
            : SparCooldownGameHours;

    /// <summary>
    /// Whether a Combat Instructor's remaining cooldown is just the short between-trainee breather rather than a full 1.5-hour cooldown
    /// (from injury or a failed no-contact walk), during which trainees should fall back to sparring each other.
    /// </summary>
    internal static bool IsInstructorCooldownShort(double remainingHours) =>
        remainingHours <= InstructorCooldownGameHours + 0.05;

    /// <summary>
    /// Whether a Combat Instructor's current arbiter priority band counts them as actively on duty for holding trainees: ready to start
    /// assigned duty, or briefly bandaging (without carrying anyone) or eating (without bed-healing). Player orders, carrying, exclusive
    /// duties, combat, and bed-healing all return false so trainees never stall waiting for an unavailable instructor.
    /// </summary>
    internal static bool IsInstructorPriorityBandAvailable(
        ResidentPriorityBand band, bool carryingAnyone, bool inBedHealing) =>
        BandCanStart(band, ResidentPriorityBand.AssignedDuty)
        || (band == ResidentPriorityBand.MedicalAndRescue && !carryingAnyone)
        || (band == ResidentPriorityBand.SurvivalAndRecovery && !inBedHealing);

    /// <summary>
    /// Whether two custom jobs' optional sparring rings are compatible for pairing (either may be empty, or both name the same site).
    /// </summary>
    internal static bool SparRingsCompatible(string ringA, string ringB) =>
        ringA.Length == 0 || ringB.Length == 0 || string.Equals(ringA, ringB, StringComparison.Ordinal);

    /// <summary>
    /// Whether a non-instructor pair should be held back because at least one fighter is a Guard Trainee whose sparring ring is covered by an
    /// active on-duty Combat Instructor in the same town. Regular Sparring Partner pairs are never held back, and trainees still fall back to
    /// sparring each other whenever no compatible Combat Instructor is currently on duty and healthy.
    /// </summary>
    internal static bool ShouldHoldTraineeForInstructor(
        CustomDutyKind roleA, string ringA, CustomDutyKind roleB, string ringB, IReadOnlyList<string>? activeInstructorRings)
    {
        if (activeInstructorRings is null || activeInstructorRings.Count == 0) return false;
        if (roleA == CustomDutyKind.CombatInstructor || roleB == CustomDutyKind.CombatInstructor) return false;
        if (roleA != CustomDutyKind.GuardTrainee && roleB != CustomDutyKind.GuardTrainee) return false;
        for (int i = 0; i < activeInstructorRings.Count; i++)
        {
            string instRing = activeInstructorRings[i];
            if ((roleA == CustomDutyKind.GuardTrainee && SparRingsCompatible(instRing, ringA))
                || (roleB == CustomDutyKind.GuardTrainee && SparRingsCompatible(instRing, ringB)))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Compares a candidate sparring pair against the current best match. Priority 1 (Combat Instructor + Guard Trainee) rotates round-robin by
    /// preferring trainees who have never drilled with an instructor yet, then those who went longest since their last instructor drill, breaking
    /// ties by widest skill gap. Lower-priority pairs break ties by closest distance.
    /// </summary>
    internal static bool IsBetterSparPair(
        int prio, bool hasLastDrill, double lastDrillHours, float tie,
        int bestPrio, bool bestHasLastDrill, double bestLastDrillHours, float bestTie)
    {
        if (prio != bestPrio) return prio < bestPrio;
        if (prio == 1)
        {
            if (hasLastDrill != bestHasLastDrill) return !hasLastDrill;
            if (hasLastDrill && Math.Abs(lastDrillHours - bestLastDrillHours) > 1e-6)
                return lastDrillHours < bestLastDrillHours;
        }
        return tie < bestTie;
    }

    /// <summary>
    /// Whether two arena gladiator candidates may be paired. Supports all three matchups: slave vs slave, free townsperson vs slave, and free
    /// townsperson vs free townsperson.
    /// </summary>
    internal static bool CanMatchGladiators(bool aIsSlave, bool bIsSlave) => true;

    /// <summary>
    /// Whether an arena bout at <paramref name="lethality"/> holds blows back from causing limb loss or death.
    /// </summary>
    internal static bool ArenaHoldsBackBlows(ArenaLethality lethality) => lethality == ArenaLethality.SafeKnockout;

    /// <summary>
    /// Whether a gladiator slave with <paramref name="wins"/> arena victories has earned freedom under <paramref name="targetWins"/>.
    /// </summary>
    internal static bool ShouldAwardArenaFreedom(int wins, int targetWins) => targetWins > 0 && wins >= targetWins;

    internal static float SparFlatDist(float ax, float az, float bx, float bz) =>
        MathF.Sqrt((bx - ax) * (bx - ax) + (bz - az) * (bz - az));

    internal static bool SparPullIn(float x, float z, float cx, float cz, float radius, out float edgeX, out float edgeZ)
    {
        (edgeX, edgeZ) = (x, z);
        float d = SparFlatDist(cx, cz, x, z);
        if (!(d > radius + SparRingEdgeEpsilon) || d > radius + SparRingThrownOut) return false;
        edgeX = cx + (x - cx) * (radius / d);
        edgeZ = cz + (z - cz) * (radius / d);
        return true;
    }

    #endregion

    #region Sparring runtime state

    sealed class SparFighter
    {
        public required ulong LastingId;
        public required CharacterId Id;
        public required CustomDutyKind Role;
        public bool IsSlave;
        public CharacterOrders Cleared;
        public Vector3? Hold;
        public bool Inside;
        public int Hits;
        public float Damage;
        public bool Dead;
    }

    sealed class SparBout
    {
        public required string TownKey;
        public required int OwnerFaction;
        public required SparIntensity Mode;
        public bool IsArena;
        public ArenaLethality Lethality;
        public required SparFighter A;
        public required SparFighter B;
        public string RingSite = "";
        public string? RingInterior;
        public Vector3 RingCentre;
        public float RingRadius;
        public bool FightingStarted;
        public bool Interrupted;
        public bool Finishing;
        public bool FinishWinnerIsA;
        public long FinishChopStart;
        public int FinishBlows;
        public Vector3 FinishStand;
        public long StartedTick;
        public long FightStartedTick;
        public long NextOrderTick;
        public long LastContactTick;
        public float NearestDist = float.MaxValue;
        public int ExperiencePercent = 100;

        public SparFighter? Of(CharacterId id) => id == A.Id ? A : id == B.Id ? B : null;
        public SparFighter? OfLasting(ulong lid) => lid == A.LastingId ? A : lid == B.LastingId ? B : null;
        public SparFighter Other(SparFighter f) => ReferenceEquals(f, A) ? B : A;
    }

    sealed record SparCare(ulong LastingId, CharacterId Who, long UntilTick);
    readonly record struct SparLive(CharacterId Opponent, int OwnerFaction, float ExperienceScale);
    readonly record struct SparRing(CharacterId Who, Vector3 Centre, float Radius);
    readonly record struct SparPeace(CharacterId A, CharacterId B, long UntilTick);
    readonly record struct ArenaSpectator(CharacterId Who, string TownKey, Vector3 Spot, Vector3 FaceAt, long UntilTick);

    readonly List<SparBout> _sparBouts = [];
    readonly Dictionary<ulong, SparBout> _sparByResident = [];
    readonly SortedDictionary<ulong, double> _sparCooldownUntil = [];
    readonly SortedDictionary<ulong, double> _lastInstructorDrillHours = [];
    readonly List<SparCare> _sparCare = [];
    readonly List<SparPeace> _sparPeace = [];
    readonly Dictionary<ulong, ArenaSpectator> _arenaSpectators = [];

    Dictionary<CharacterId, SparLive>? _sparLiveSnapshot;
    Dictionary<CharacterId, int>? _protectedGladiatorSlaves;
    HashSet<CharacterId>? _spectatorSnapshot;
    volatile SparRing[] _sparRings = [];
    volatile SparPeace[] _sparPeaceSnapshot = [];

    long _sameFactionSparCacheTick = -1;
    readonly HashSet<int> _sameFactionIncomingSlots = [];
    readonly HashSet<int> _outsideIncomingSlots = [];

    /// <summary>Cached sparring ring options per town key, rebuilt with view.</summary>
    static bool IsSparDuty(CustomDutyKind kind) =>
        kind is CustomDutyKind.Spar or CustomDutyKind.CombatInstructor or CustomDutyKind.GuardTrainee;

    internal bool IsInActiveSpar(CharacterId c) =>
        !c.IsNone && Volatile.Read(ref _sparLiveSnapshot) is { } snap && snap.ContainsKey(c);

    internal bool IsInActiveSparById(ulong lid) => lid != 0 && _sparByResident.ContainsKey(lid);

    internal bool IsActiveSparHit(CharacterId attacker, CharacterId victim) =>
        !attacker.IsNone && !victim.IsNone
        && Volatile.Read(ref _sparLiveSnapshot) is { } snap
        && snap.TryGetValue(attacker, out var live)
        && live.Opponent == victim;

    internal CharacterId SparOpponentOf(CharacterId who) =>
        !who.IsNone && Volatile.Read(ref _sparLiveSnapshot) is { } snap && snap.TryGetValue(who, out var live)
            ? live.Opponent
            : CharacterId.None;

    void PublishSparSnapshots(World? world = null)
    {
        if (_sparBouts.Count == 0)
        {
            if (Volatile.Read(ref _sparLiveSnapshot) is not null)
                Volatile.Write(ref _sparLiveSnapshot, null);
            if (_sparRings.Length > 0)
                _sparRings = [];
        }
        else
        {
            var live = new Dictionary<CharacterId, SparLive>(_sparBouts.Count * 2);
            var rings = new List<SparRing>(_sparBouts.Count * 2);
            foreach (var b in _sparBouts)
            {
                float xp = b.IsArena && !ArenaHoldsBackBlows(b.Lethality)
                    ? 1f
                    : Math.Clamp(b.ExperiencePercent, 0, 100) / 100f;
                live[b.A.Id] = new SparLive(b.B.Id, b.OwnerFaction, xp);
                live[b.B.Id] = new SparLive(b.A.Id, b.OwnerFaction, xp);
                if (b.RingRadius > 0f)
                {
                    if (b.A.Inside) rings.Add(new SparRing(b.A.Id, b.RingCentre, b.RingRadius));
                    if (b.B.Inside) rings.Add(new SparRing(b.B.Id, b.RingCentre, b.RingRadius));
                }
            }
            Volatile.Write(ref _sparLiveSnapshot, live);
            _sparRings = rings.Count == 0 ? [] : [.. rings];
        }

        _sparPeaceSnapshot = _sparPeace.Count == 0 ? [] : [.. _sparPeace];

        if (_arenaSpectators.Count == 0)
        {
            if (Volatile.Read(ref _spectatorSnapshot) is not null)
                Volatile.Write(ref _spectatorSnapshot, null);
        }
        else
        {
            var specs = new HashSet<CharacterId>(_arenaSpectators.Count);
            foreach (var sp in _arenaSpectators.Values) specs.Add(sp.Who);
            Volatile.Write(ref _spectatorSnapshot, specs);
        }

        if (world is not null) RefreshProtectedGladiatorSnapshot(world);
    }

    void RefreshProtectedGladiatorSnapshot(World world)
    {
        if (_slaves.Count == 0)
        {
            if (Volatile.Read(ref _protectedGladiatorSlaves) is not null)
                Volatile.Write(ref _protectedGladiatorSlaves, null);
            return;
        }
        Dictionary<CharacterId, int>? map = null;
        var table = world.Characters;
        foreach (var (sid, rec) in _slaves)
        {
            if (!rec.Gladiator || IsCaptiveInTransit(sid)) continue;
            var c = world.LastingIds.Find(new LastingId(sid));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { Medical.Dead: false, IsImprisoned: false, SlaveState: 1 } cold) continue;
            int owner = TownOwnerIndex(world, rec.Town);
            if (owner < 0 || cold.SlaveOwner != owner) continue;
            (map ??= [])[c] = owner;
        }
        Volatile.Write(ref _protectedGladiatorSlaves, map);
    }

    void ClearSparringState()
    {
        _sparBouts.Clear();
        _sparByResident.Clear();
        _sparCooldownUntil.Clear();
        _lastInstructorDrillHours.Clear();
        _sparCare.Clear();
        _sparPeace.Clear();
        _arenaSpectators.Clear();
        Volatile.Write(ref _sparLiveSnapshot, null);
        Volatile.Write(ref _protectedGladiatorSlaves, null);
        Volatile.Write(ref _spectatorSnapshot, null);
        _sparRings = [];
        _sparPeaceSnapshot = [];
        _sameFactionSparCacheTick = -1;
        _sameFactionIncomingSlots.Clear();
        _outsideIncomingSlots.Clear();
    }

    #endregion

    #region Engine combat, experience, and ring hooks

    /// <summary>
    /// Called from <see cref="Allows"/> (<see cref="ICombatEngageFilter"/>) on any thread using only immutable snapshots.
    /// Keeps active sparring fighters focused on their partner, keeps same-faction bystanders and turrets out of spars, and enforces a brief
    /// post-spar disengage window so autonomous fighters drop combat cleanly on the next tick.
    /// </summary>
    bool SparAllowsEngage(World world, in EngageAsk ask)
    {
        var peace = _sparPeaceSnapshot;
        if (peace.Length > 0 && !ask.Picked)
        {
            for (int i = 0; i < peace.Length; i++)
            {
                var p = peace[i];
                if ((ask.Attacker == p.A && ask.Target == p.B) || (ask.Attacker == p.B && ask.Target == p.A))
                    return false;
            }
        }

        var snap = Volatile.Read(ref _sparLiveSnapshot);
        if (snap is not null && snap.Count > 0)
        {
            if (snap.TryGetValue(ask.Attacker, out var aLive))
            {
                if (ask.Target == aLive.Opponent) return true;
                if (!ask.Picked && !ask.Defensive) return false;
                return true;
            }

            if (snap.TryGetValue(ask.Target, out var tLive))
            {
                if (ask.Picked) return true;
                var table = world.Characters;
                if (table.TryResolveNext(ask.Attacker, out int aSlot)
                    && table.Cold(aSlot) is { } aCold
                    && aCold.Faction == tLive.OwnerFaction)
                {
                    return false;
                }
            }
        }

        // Keep unshackled gladiator slaves safe from town guards, turrets, and player squads while walking to/from cages or recovering,
        // and prevent off-bout gladiator slaves from swinging at passing townspeople.
        var prot = Volatile.Read(ref _protectedGladiatorSlaves);
        if (prot is not null && prot.Count > 0 && !ask.Picked)
        {
            if (prot.TryGetValue(ask.Target, out int targetOwner))
            {
                var table = world.Characters;
                if (table.TryResolveNext(ask.Attacker, out int aSlot)
                    && table.Cold(aSlot) is { } aCold
                    && aCold.Faction == targetOwner)
                {
                    return false;
                }
            }
            if (prot.TryGetValue(ask.Attacker, out int attackerOwner))
            {
                var table = world.Characters;
                if (table.TryResolveNext(ask.Target, out int tSlot)
                    && table.Cold(tSlot) is { } tCold
                    && (tCold.Faction == attackerOwner || (prot.TryGetValue(ask.Target, out int otherOwner) && otherOwner == attackerOwner)))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <inheritdoc/>
    public void HitLanding(World world, ref PendingHit hit)
    {
        var prot = Volatile.Read(ref _protectedGladiatorSlaves);
        if (_sparBouts.Count == 0 && (prot is null || prot.Count == 0)) return;

        var bout = FindSparBoutByChar(hit.Attacker);
        if (bout is null)
        {
            // Prevent accidental same-faction bystander sweeps or friendly turret bolts from hitting active bout fighters or protected gladiator slaves.
            if (FindSparBoutByChar(hit.Victim) is { } targetBout
                && (!hit.Intended || hit.Source == CombatHitSource.Projectile)
                && world.Characters.TryResolveNext(hit.Attacker, out int aSlot)
                && world.Characters.Cold(aSlot)?.Faction == targetBout.OwnerFaction)
            {
                hit.Cancelled = true;
                return;
            }
            if (prot is not null && prot.TryGetValue(hit.Victim, out int ownerFaction)
                && (!hit.Intended || hit.Source == CombatHitSource.Projectile)
                && world.Characters.TryResolveNext(hit.Attacker, out int paSlot)
                && world.Characters.Cold(paSlot)?.Faction == ownerFaction)
            {
                hit.Cancelled = true;
            }
            return;
        }

        if (bout.Of(hit.Victim) is null)
        {
            if (!hit.Intended)
            {
                bool bystanderOwner = world.Characters.TryResolveNext(hit.Victim, out int vSlot)
                    && world.Characters.Cold(vSlot)?.Faction == bout.OwnerFaction;
                bool bystanderProtected = prot is not null && prot.ContainsKey(hit.Victim);
                bool bystanderSpectator = Volatile.Read(ref _spectatorSnapshot) is { } specs && specs.Contains(hit.Victim);
                if (bystanderOwner || bystanderProtected || bystanderSpectator)
                    hit.Cancelled = true;
            }
            return;
        }

        // Brutal knockout and To-the-death arena bouts deal full unheld combat damage (real armor, toughness, limb-loss, and bleeding risk).
        if (bout.IsArena && !ArenaHoldsBackBlows(bout.Lethality))
            return;

        var table = world.Characters;
        float room = float.MaxValue;
        float dmgMult = 1f;
        var effectiveMode = bout.IsArena ? SparIntensity.FullSpar : bout.Mode;
        if (table.TryResolveNext(hit.Victim, out int victimSlot) && table.Cold(victimSlot) is { Medical: { } medical } victimCold)
        {
            float toughness = victimCold.Stats?.ScaledToughness ?? 0f;
            float globalMult = world.SystemOf<BodySystem>()?.Options.GlobalDamageMultiplier ?? 1f;
            dmgMult = WorstCaseDamageMultiplier(toughness, globalMult);
            foreach (var part in medical.Parts)
            {
                if (CanSparHitPart(part))
                    room = MathF.Min(room, SparPartRoom(part.Flesh, part.Stun, part.Rig, part.MaxHp, effectiveMode));
            }
        }

        int dmgPct = bout.IsArena ? 100 : FiefdomSettings.Current.SparDamagePercent;
        float scale = ComputeSparHitScale(hit.Packet.Sum, dmgPct, effectiveMode, room, dmgMult);
        if (scale < 1f)
        {
            hit.Packet = hit.Packet with
            {
                Cut = hit.Packet.Cut * scale,
                Blunt = hit.Packet.Blunt * scale,
                Pierce = hit.Packet.Pierce * scale,
                Stun = hit.Packet.Stun * scale,
            };
        }
    }

    /// <inheritdoc/>
    public void HitResolved(World world, in CombatHit hit)
    {
        if (_sparBouts.Count == 0) return;

        var bout = FindSparBoutByChar(hit.Victim);
        if (bout is null) return;

        if (bout.Of(hit.Attacker) is { } striker && striker.Id != hit.Victim)
        {
            striker.Hits++;
            striker.Damage += hit.Damage.Cut + hit.Damage.Pierce + hit.Damage.Blunt + hit.Damage.ExtraStun;
            bout.LastContactTick = world.Tick;
            if (!bout.FightingStarted)
            {
                bout.FightingStarted = true;
                bout.FightStartedTick = world.Tick;
            }
        }
        else if (hit.Attacker != hit.Victim)
        {
            bout.Interrupted = true;
        }
    }

    /// <inheritdoc/>
    public float Gain(World world, in ExperienceGain gain)
    {
        if (gain.Source is not (ExperienceSource.Combat or ExperienceSource.Injury)) return gain.Amount;
        var snap = Volatile.Read(ref _sparLiveSnapshot);
        if (snap is null || !snap.TryGetValue(gain.Character, out var live)) return gain.Amount;
        return gain.Amount * live.ExperienceScale;
    }

    /// <inheritdoc/>
    public void Move(World world, Partition partition) => HoldInSparRings(world, partition);

    /// <inheritdoc/>
    public void Act(World world, Partition partition, EffectBuffer effects) => HoldInSparRings(world, partition);

    void HoldInSparRings(World world, Partition partition)
    {
        var rings = _sparRings;
        if (rings.Length == 0) return;
        for (int i = 0; i < rings.Length; i++)
        {
            var ring = rings[i];
            if (ring.Who.Slot >= partition.Start && ring.Who.Slot < partition.End)
                HoldInSparRing(world, ring);
        }
    }

    static void HoldInSparRing(World world, in SparRing ring)
    {
        var table = world.Characters;
        int slot = ring.Who.Slot;
        ref var next = ref table.Next[slot];
        if (!next.Alive || next.Generation != ring.Who.Generation || table.Cold(slot) is not { } cold || !SparOnFeet(cold))
            return;

        var at = next.Position;
        var c = ring.Centre;
        if (!SparPullIn(at.X, at.Z, c.X, c.Z, ring.Radius, out float ex, out float ez)) return;

        float body = CombatSteering.Radius(cold);
        var step = world.Walkability.Slide(at, new Vector2(ex - at.X, ez - at.Z), body);
        float nx = at.X + step.X, nz = at.Z + step.Y;
        if (SparFlatDist(nx, nz, c.X, c.Z) < SparFlatDist(at.X, at.Z, c.X, c.Z)
            && world.Walkability.TryStand(nx, nz, at.Y, out float ny)
            && MathF.Abs(ny - at.Y) <= SparRingSameFloor
            && at.Y - ny <= SparRingLevel + step.Length())
        {
            next.Position = new Vector3(nx, ny, nz);
            return;
        }

        ref readonly var prev = ref table.Previous[slot];
        if (prev.Alive && prev.Generation == next.Generation
            && SparFlatDist(prev.Position.X, prev.Position.Z, c.X, c.Z) < SparFlatDist(at.X, at.Z, c.X, c.Z))
        {
            next.Position = prev.Position;
        }
    }

    bool NotifySparDeath(World world, CharacterId victim)
    {
        if (FindSparBoutByChar(victim) is not { } bout) return false;
        bool wasArena = bout.IsArena;
        SparFighter? loser = bout.Of(victim);
        if (loser is not null) loser.Dead = true;
        SparFighter? winner = loser is not null ? bout.Other(loser) : null;
        if (winner is not null && winner.Dead) winner = null;
        EndSparBout(world, bout, "died", winner, loser);
        return wasArena;
    }

    #endregion

    #region Bout supervision and pairing

    static bool CanSparHitPart(HealthPart part) =>
        part.Flesh > -part.MaxHp && part.Limb is not (LimbState.Stump or LimbState.Crushed);

    static bool SparOnFeet(CharacterCold cold) =>
        !CharacterFacts.Down(cold) && cold.InSomething == HeldState.None && cold.ModHold is null;

    static bool IsTooHurtForSpar(MedicalState medical, SparIntensity mode)
    {
        foreach (var part in medical.Parts)
            if (CanSparHitPart(part) && SparPartTooHurt(part.Flesh, part.Stun, part.Rig, part.MaxHp, mode))
                return true;
        return false;
    }

    static bool IsHealthyEnoughToSpar(MedicalState medical)
    {
        if (medical.Dead || medical.Incapacitated || medical.Crawling) return false;
        foreach (var part in medical.Parts)
            if (CanSparHitPart(part) && !SparPartReady(part.Flesh, part.Stun, part.Rig, part.MaxHp))
                return false;
        return true;
    }

    SparBout? FindSparBoutByChar(CharacterId id)
    {
        if (id.IsNone) return null;
        for (int i = 0; i < _sparBouts.Count; i++)
            if (_sparBouts[i].Of(id) is not null) return _sparBouts[i];
        return null;
    }

    internal void CancelTownSpars(World world, string townKey, string reason)
    {
        for (int i = _sparBouts.Count - 1; i >= 0; i--)
        {
            if (_sparBouts[i].TownKey == townKey)
                EndSparBout(world, _sparBouts[i], reason);
        }
        ReleaseArenaSpectatorsForTown(world, townKey);
    }

    internal void CancelTownArenaBouts(World world, string townKey, string reason)
    {
        for (int i = _sparBouts.Count - 1; i >= 0; i--)
        {
            if (_sparBouts[i].TownKey == townKey && _sparBouts[i].IsArena)
                EndSparBout(world, _sparBouts[i], reason);
        }
        ReleaseArenaSpectatorsForTown(world, townKey);
    }

    internal void CancelSparForResident(World world, ulong lid, string reason)
    {
        if (_sparByResident.TryGetValue(lid, out var bout))
            EndSparBout(world, bout, reason);
    }

    void StepSparringEveryTick(World world)
    {
        bool changed = false;
        if (_sparPeace.Count > 0)
        {
            for (int i = _sparPeace.Count - 1; i >= 0; i--)
            {
                if (world.Tick > _sparPeace[i].UntilTick)
                {
                    _sparPeace.RemoveAt(i);
                    changed = true;
                }
            }
        }

        if (_sparCare.Count > 0) StepSparCare(world);

        if (_sparBouts.Count > 0)
        {
            for (int i = _sparBouts.Count - 1; i >= 0; i--)
                WatchSparBout(world, _sparBouts[i]);
            changed = true;
        }

        if (world.Tick % 90 == 0 && (_sparBouts.Count > 0 || _arenaSpectators.Count > 0))
            if (StepArenaSpectators(world)) changed = true;

        if (changed)
            PublishSparSnapshots(world);
        else if (world.Tick % 30 == 0 && (_slaves.Count > 0 || Volatile.Read(ref _protectedGladiatorSlaves) is not null))
            RefreshProtectedGladiatorSnapshot(world);
    }

    void WatchSparBout(World world, SparBout bout)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(bout.A.Id, out int sa) || !table.TryResolveNext(bout.B.Id, out int sb)
            || !table.Next[sa].Alive || !table.Next[sb].Alive
            || table.Cold(sa) is not { Medical: { } ma } ca
            || table.Cold(sb) is not { Medical: { } mb } cb)
        {
            EndSparBout(world, bout, "gone");
            return;
        }

        if (ma.Dead || mb.Dead)
        {
            SparFighter? winner = ma.Dead && !mb.Dead ? bout.B : mb.Dead && !ma.Dead ? bout.A : null;
            SparFighter? loser = winner is not null ? bout.Other(winner) : null;
            EndSparBout(world, bout, "died", winner, loser);
            return;
        }

        if (ca.IsImprisoned || cb.IsImprisoned || !ca.CarriedBy.IsNone || !cb.CarriedBy.IsNone) { EndSparBout(world, bout, "interrupted"); return; }
        if (bout.Interrupted) { EndSparBout(world, bout, "attacked"); return; }

        if (_mustered.ContainsKey(bout.TownKey))
        {
            EndSparBout(world, bout, "raid");
            return;
        }

        bool aDown = ma.Unconscious || ma.Incapacitated;
        bool bDown = mb.Unconscious || mb.Incapacitated;
        if (aDown || bDown)
        {
            // To-the-death arena bout: a knockout does not end the match; the standing winner walks over and delivers the finishing blow.
            if (bout.IsArena && bout.Lethality == ArenaLethality.ToTheDeath && aDown != bDown)
            {
                DriveArenaFinishingBlow(world, table, bout, aDown ? sb : sa, aDown ? cb : ca, aDown ? sa : sb, aDown ? ca : cb, winnerIsA: !aDown);
                return;
            }
            SparFighter? winner = aDown && !bDown ? bout.B : bDown && !aDown ? bout.A : null;
            SparFighter? loser = winner is not null ? bout.Other(winner) : null;
            EndSparBout(world, bout, "knockout", winner, loser);
            return;
        }

        // If a downed To-the-death loser woke up before the finishing blow landed, resume normal combat cleanly.
        if (bout.Finishing)
        {
            if (ca.ActionClip == ChopClip) ca.ActionClip = null;
            if (cb.ActionClip == ChopClip) cb.ActionClip = null;
            bout.Finishing = false;
            bout.FinishBlows = 0;
            bout.LastContactTick = world.Tick;
            IssueSparAttack(world, bout.A.Id, bout.B.Id);
            IssueSparAttack(world, bout.B.Id, bout.A.Id);
        }

        if (!bout.IsArena || ArenaHoldsBackBlows(bout.Lethality))
        {
            var checkMode = bout.IsArena ? SparIntensity.FullSpar : bout.Mode;
            bool aHurt = IsTooHurtForSpar(ma, checkMode);
            bool bHurt = IsTooHurtForSpar(mb, checkMode);
            if (aHurt || bHurt)
            {
                SparFighter? winner = aHurt && !bHurt ? bout.B : bHurt && !aHurt ? bout.A : null;
                SparFighter? loser = winner is not null ? bout.Other(winner) : null;
                EndSparBout(world, bout, !bout.IsArena && bout.Mode == SparIntensity.LightDrill ? "light drill done" : "too hurt", winner, loser);
                return;
            }
        }

        // Stop cleanly if either fighter left their custom job, lost gladiator status, went unpaid, or went off shift.
        if (!StillEligibleForSpar(world, bout.A, bout.TownKey, ca)
            || !StillEligibleForSpar(world, bout.B, bout.TownKey, cb))
        {
            EndSparBout(world, bout, "off duty");
            return;
        }

        long now = world.Tick;
        int maxSec = bout.IsArena ? ArenaBoutMaxSeconds : (bout.Mode == SparIntensity.LightDrill ? LightDrillMaxSeconds : FullSparMaxSeconds);
        if (bout.FightingStarted && now - bout.FightStartedTick >= (long)maxSec * SparTicksPerSecond)
        {
            EndSparBout(world, bout, "time up");
            return;
        }

        var atA = table.Next[sa].Position;
        var atB = table.Next[sb].Position;
        if (bout.RingRadius > 0f)
        {
            bool aSameSpace = SameRingSpace(world.Walkability, atA, bout.RingCentre, bout.RingInterior);
            bool bSameSpace = SameRingSpace(world.Walkability, atB, bout.RingCentre, bout.RingInterior);
            bout.A.Inside = bout.FightingStarted && SparOnFeet(ca) && aSameSpace
                && SparFlatDist(atA.X, atA.Z, bout.RingCentre.X, bout.RingCentre.Z)
                    <= (bout.A.Inside ? bout.RingRadius + SparRingThrownOut : bout.RingRadius);
            bout.B.Inside = bout.FightingStarted && SparOnFeet(cb) && bSameSpace
                && SparFlatDist(atB.X, atB.Z, bout.RingCentre.X, bout.RingCentre.Z)
                    <= (bout.B.Inside ? bout.RingRadius + SparRingThrownOut : bout.RingRadius);

            if (!bout.FightingStarted)
            {
                bool aNear = aSameSpace
                    && SparFlatDist(atA.X, atA.Z, bout.RingCentre.X, bout.RingCentre.Z) <= MathF.Max(bout.RingRadius, SparMeetRadius);
                bool bNear = bSameSpace
                    && SparFlatDist(atB.X, atB.Z, bout.RingCentre.X, bout.RingCentre.Z) <= MathF.Max(bout.RingRadius, SparMeetRadius);
                if (aNear && bNear)
                {
                    bout.FightingStarted = true;
                    bout.FightStartedTick = now;
                    bout.LastContactTick = now;
                    bout.NearestDist = float.MaxValue;
                    IssueSparAttack(world, bout.A.Id, bout.B.Id);
                    IssueSparAttack(world, bout.B.Id, bout.A.Id);
                    bout.NextOrderTick = now + SparReorderTicks;
                    return;
                }

                float sumDist = Vector3.Distance(atA, bout.RingCentre) + Vector3.Distance(atB, bout.RingCentre);
                if (sumDist < bout.NearestDist - SparClosingDelta)
                {
                    bout.NearestDist = sumDist;
                    bout.LastContactTick = now;
                }
                if (now - bout.LastContactTick > SparNoContactTicks)
                {
                    EndSparBout(world, bout, "no contact");
                    return;
                }
                if (now >= bout.NextOrderTick)
                {
                    bout.NextOrderTick = now + SparReorderTicks;
                    if (!aNear && ca.OrderQueue.Front is not { IsMove: true })
                        world.GiveOrder(bout.A.Id, TaskType.MoveCusOrdered, point: RingCorner(world, bout.RingCentre, bout.RingRadius, new Vector2(1f, 0f), ca, bout.RingInterior));
                    if (!bNear && cb.OrderQueue.Front is not { IsMove: true })
                        world.GiveOrder(bout.B.Id, TaskType.MoveCusOrdered, point: RingCorner(world, bout.RingCentre, bout.RingRadius, new Vector2(-1f, 0f), cb, bout.RingInterior));
                }
                return;
            }
        }
        else if (!bout.FightingStarted && ca.InCombat && cb.InCombat)
        {
            bout.FightingStarted = true;
            bout.FightStartedTick = now;
        }

        float dist = Vector3.Distance(atA, atB);
        if (dist < bout.NearestDist - SparClosingDelta)
        {
            bout.NearestDist = dist;
            bout.LastContactTick = now;
        }
        if (ca.InCombat && cb.InCombat)
            bout.LastContactTick = now;

        if (now - bout.LastContactTick > SparNoContactTicks)
        {
            EndSparBout(world, bout, "no contact");
            return;
        }

        if (now < bout.NextOrderTick) return;
        bout.NextOrderTick = now + SparReorderTicks;
        if (!IsFightingTarget(table, sa, ca, bout.B.Id)) IssueSparAttack(world, bout.A.Id, bout.B.Id);
        if (!IsFightingTarget(table, sb, cb, bout.A.Id)) IssueSparAttack(world, bout.B.Id, bout.A.Id);
    }

    void DriveArenaFinishingBlow(World world, CharacterTable table, SparBout bout,
        int winSlot, CharacterCold winCold, int loseSlot, CharacterCold loseCold, bool winnerIsA)
    {
        var winner = winnerIsA ? bout.A : bout.B;
        var loser = winnerIsA ? bout.B : bout.A;
        var here = table.Next[winSlot].Position;
        var there = table.Next[loseSlot].Position;
        bool near = Vector2.DistanceSquared(new(here.X, here.Z), new(there.X, there.Z)) <= ExecuteReach * ExecuteReach;

        if (!bout.Finishing || bout.FinishWinnerIsA != winnerIsA)
        {
            bout.Finishing = true;
            bout.FinishWinnerIsA = winnerIsA;
            bout.FinishBlows = 0;
            bout.FinishChopStart = 0;
            bout.LastContactTick = world.Tick;
            winCold.OrderQueue.Clear();
            winCold.SavedOrders = null;
        }

        if (!near)
        {
            if (winCold.ActionClip == ChopClip) winCold.ActionClip = null;
            bout.FinishChopStart = 0;
            if (world.Tick - bout.LastContactTick > SparNoContactTicks)
            {
                EndSparBout(world, bout, "knockout", winner, loser);
                return;
            }
            if (world.Tick >= bout.NextOrderTick || winCold.OrderQueue.Front is not { IsMove: true })
            {
                bout.NextOrderTick = world.Tick + SparReorderTicks;
                world.GiveOrder(winner.Id, TaskType.MoveCusOrdered, point: there);
            }
            return;
        }

        if (bout.FinishChopStart == 0)
        {
            bout.FinishChopStart = world.Tick - bout.FinishBlows * ChopTicks;
            bout.FinishStand = here;
            winCold.OrderQueue.Clear();
            TaskStart.End(world, winSlot, TaskEnd.Stopped);
            MovementSystem.Stop(table, winSlot);
            winCold.ActionClip = ChopClip;
        }

        ref var n = ref table.Next[winSlot];
        n.Position = bout.FinishStand;
        var to = there - here;
        if (to.X * to.X + to.Z * to.Z > 1e-4f) n.Yaw = MathF.Atan2(to.X, to.Z);
        if (winCold.ActionClip != ChopClip) winCold.ActionClip = ChopClip;
        bout.LastContactTick = world.Tick;

        if (world.Tick - bout.FinishChopStart < (long)((bout.FinishBlows + ChopBlowAt) * ChopTicks)) return;
        bout.FinishBlows++;
        bool died = _combat is not null && _combat.Execute(world, winSlot, loseSlot, bout.FinishBlows);
        if (died || loseCold.Medical is { Dead: true } || bout.FinishBlows >= MaxExecutionBlows)
        {
            if (winCold.ActionClip == ChopClip) winCold.ActionClip = null;
            loser.Dead = died || loseCold.Medical is { Dead: true };
            // _combat.Execute synchronously notifies DeathObservers -> NotifySparDeath -> EndSparBout; only end here if still open.
            if (_sparBouts.Contains(bout))
                EndSparBout(world, bout, loser.Dead ? "to the death" : "knockout", winner, loser);
        }
    }

    static bool IsFightingTarget(CharacterTable table, int slot, CharacterCold cold, CharacterId target) =>
        cold.SavedOrders is not null
        || (cold.OrderQueue.Front is { Row: TaskType.FocusedMeleeAttack or TaskType.UnprovokedFocusedMeleeAttack } f && f.Target == target)
        || (table.Next[slot].Task == (byte)CharacterTask.Attack && cold.Running?.Target == target);

    static void IssueSparAttack(World world, CharacterId actor, CharacterId target) =>
        world.GiveOrder(actor, TaskType.FocusedMeleeAttack, target);

    /// <summary>
    /// Cleans up any sparring rows or saved same-faction focused melee attack orders left behind when a save was taken mid-bout,
    /// so reloading never resumes an unprotected same-faction fight with full lethal damage.
    /// </summary>
    void ClearSparringOnLoad(World world)
    {
        var table = world.Characters;
        long peaceUntil = world.Tick + SparPeaceTicks;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { } cold) continue;
            bool isMember = IsHumanMember(world, cold);
            bool isGladSlave = !cold.LastingId.IsNone && _slaves.TryGetValue(cold.LastingId.Value, out var srec) && srec.Gladiator;
            if (!isMember && !isGladSlave) continue;
            if (cold.ActionClip == ChopClip && (cold.LastingId.IsNone || !_executions.ContainsKey(cold.LastingId.Value)))
                cold.ActionClip = null;
            bool hadSparRow = HasRow(cold, SparRow);
            bool savedSparAttack = false;
            CharacterId sparTarget = CharacterId.None;
            if (cold.OrderQueue.Front is { Row: TaskType.FocusedMeleeAttack or TaskType.UnprovokedFocusedMeleeAttack } front
                && !front.Target.IsNone
                && table.TryResolveNext(front.Target, out int ts)
                && table.Cold(ts) is { } tcold)
            {
                bool targetIsGladSlave = !tcold.LastingId.IsNone && _slaves.TryGetValue(tcold.LastingId.Value, out var trec) && trec.Gladiator;
                bool sameFaction = tcold.Faction == cold.Faction;
                bool selfSparJob = !cold.LastingId.IsNone && CustomJobOf(cold.LastingId.Value) is { HasAnyBoutDuty: true };
                bool targetSparJob = !tcold.LastingId.IsNone && CustomJobOf(tcold.LastingId.Value) is { HasAnyBoutDuty: true };
                if (hadSparRow || HasRow(tcold, SparRow) || isGladSlave || targetIsGladSlave || (sameFaction && selfSparJob && targetSparJob))
                {
                    savedSparAttack = true;
                    sparTarget = front.Target;
                }
            }
            if (!hadSparRow && !savedSparAttack) continue;

            if (hadSparRow) DropRow(world, s, cold, SparRow);
            if (savedSparAttack || cold.Running is { Row: (TaskType)SparRow })
            {
                cold.OrderQueue.Clear();
                cold.SavedOrders = null;
                if (cold.Medical is { Dead: false })
                {
                    TaskStart.End(world, s, TaskEnd.Stopped);
                    if (!CharacterFacts.Down(cold) && cold.InSomething == HeldState.None)
                        TaskStart.Stand(table, s);
                }
                if (!sparTarget.IsNone)
                {
                    _sparPeace.Add(new SparPeace(table.IdOf(s), sparTarget, peaceUntil));
                }
            }
            Log($"{cold.Name}: cleaned up saved mid-bout sparring state on load");
        }
        PublishSparSnapshots(world);
    }

    bool StillEligibleForSpar(World world, SparFighter fighter, string townKey, CharacterCold cold)
    {
        if (FindTown(world, townKey) is not { } town) return false;
        if (fighter.IsSlave)
        {
            if (!_slaves.TryGetValue(fighter.LastingId, out var srec) || srec.Town != townKey || !srec.Gladiator) return false;
            if (IsCaptiveInTransit(fighter.LastingId)) return false;
            return cold.SlaveState == 1 && cold.SlaveOwner == town.Owner;
        }
        if (!_residents.TryGetValue(fighter.LastingId, out var res) || res.Town != townKey) return false;
        if (CustomJobOf(fighter.LastingId) is not { } def || !HasCustomDuty(fighter.LastingId, fighter.Role)) return false;
        if (StoppedUnpaid(fighter.LastingId, PayOf(fighter.LastingId).Unpaid)) return false;
        return OnShiftFor(world, fighter.LastingId, CustomJobShiftOf(def, fighter.LastingId), world.GameHours, healthyAndFed: true);
    }

    void EndSparBout(World world, SparBout bout, string reason, SparFighter? winner = null, SparFighter? loser = null)
    {
        if (!_sparBouts.Remove(bout)) return;
        _sparByResident.Remove(bout.A.LastingId);
        _sparByResident.Remove(bout.B.LastingId);

        long now = world.Tick;
        bool aHealthy = world.Characters.TryResolveNext(bout.A.Id, out int sa)
            && world.Characters.Cold(sa) is { Medical: { } ma } && IsHealthyEnoughToSpar(ma);
        bool bHealthy = world.Characters.TryResolveNext(bout.B.Id, out int sb)
            && world.Characters.Cold(sb) is { Medical: { } mb } && IsHealthyEnoughToSpar(mb);
        _sparCooldownUntil[bout.A.LastingId] = world.GameHours + ComputeSparCooldownHours(bout.A.Role, aHealthy, reason);
        _sparCooldownUntil[bout.B.LastingId] = world.GameHours + ComputeSparCooldownHours(bout.B.Role, bHealthy, reason);

        // Brief post-spar peace window so CombatSystem drops the partner target on the next tick without lingering blows.
        _sparPeace.Add(new SparPeace(bout.A.Id, bout.B.Id, now + SparPeaceTicks));

        bool allowCare = !bout.IsArena || ArenaHoldsBackBlows(bout.Lethality);
        ReleaseSparFighter(world, bout.A, bout.OwnerFaction, now, allowCare);
        ReleaseSparFighter(world, bout.B, bout.OwnerFaction, now, allowCare);

        string nameA = FighterDisplayName(world, bout.A);
        string nameB = FighterDisplayName(world, bout.B);
        string townName = FindTown(world, bout.TownKey)?.Name ?? bout.TownKey;
        string kindWord = bout.IsArena ? "arena bout" : "spar";
        Log($"{townName}: {kindWord} ended ({reason}) between {nameA} ({bout.A.Hits} hits, {bout.A.Damage:0.#} dmg) and {nameB} ({bout.B.Hits} hits, {bout.B.Damage:0.#} dmg)");

        if (bout.IsArena && FindTown(world, bout.TownKey) is { } arenaTown)
        {
            var state = TownOf(bout.TownKey);
            state.LastArenaBoutHours = world.GameHours;
            if (winner is not null && loser is not null && !winner.Dead)
                AwardArenaVictory(world, arenaTown, state, winner, loser, reason);
            if (!_sparBouts.Any(b => b.IsArena && b.TownKey == bout.TownKey))
                ReleaseArenaSpectatorsForTown(world, bout.TownKey);
        }

        PublishSparSnapshots(world);
    }

    string FighterDisplayName(World world, SparFighter f)
    {
        if (world.Characters.TryResolveNext(f.Id, out int slot) && world.Characters.Cold(slot) is { } cold)
            return cold.Name;
        if (f.IsSlave && _slaves.TryGetValue(f.LastingId, out var sr)) return sr.Name;
        if (_residents.TryGetValue(f.LastingId, out var rr)) return rr.Name;
        return f.LastingId.ToString();
    }

    void AwardArenaVictory(World world, PlayerTown town, TownState state, SparFighter winner, SparFighter loser, string reason)
    {
        string winName = FighterDisplayName(world, winner);
        string loseName = FighterDisplayName(world, loser);
        if (winner.IsSlave && _slaves.TryGetValue(winner.LastingId, out var wrec))
        {
            wrec.ArenaWins++;
            _dirty = true;
            string winWord = wrec.ArenaWins == 1 ? "win" : "wins";
            state.Tell(world.GameHours, $"{winName} defeated {loseName} in the arena ({wrec.ArenaWins} {winWord})");
            Log($"{town.Name}: gladiator slave {winName} won arena bout vs {loseName} (total wins: {wrec.ArenaWins})");

            if (ShouldAwardArenaFreedom(wrec.ArenaWins, state.ArenaFreedomWins))
            {
                if (state.ArenaFreedomReward == ArenaFreedomReward.RecruitIntoTown)
                    TryRecruitGladiatorSlave(world, town, state, winner.LastingId, winner.Id, wrec.ArenaWins);
                else
                {
                    ApplyFreeSlave(world, new FreeTownSlave(town.Number, winner.Id) { Tick = world.Tick }, grantExitAmnesty: true);
                    state.Tell(world.GameHours, $"{winName} earned freedom after {wrec.ArenaWins} arena wins");
                    Log($"{town.Name}: gladiator slave {winName} earned freedom after {wrec.ArenaWins} wins (set free)");
                }
            }
        }
        else
        {
            state.Tell(world.GameHours, $"{winName} defeated {loseName} in the arena");
            _dirty = true;
        }
    }

    bool TryRecruitGladiatorSlave(World world, PlayerTown town, TownState state, ulong lid, CharacterId cid, int wins)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(cid, out int slot) || !table.Next[slot].Alive
            || table.Cold(slot) is not { Medical.Dead: false } cold)
            return false;

        bool isRobot = IsRobot(cold);
        bool canAdmit = ResidentsOf(state.Key) < state.Cap && PersonAllowed(world, cold) && !SquadRegistry.IsAnimal(cold);
        Home? targetHome = isRobot ? null : Homes(world, town).FirstOrDefault(h => h.Free > 0);
        Squad? homeSquad = null;
        if (canAdmit && (isRobot || targetHome is not null))
        {
            homeSquad = isRobot ? RobotHomeSquad(world, town, state.Key) : HomeSquad(world, town, targetHome!);
            if (homeSquad is not { Dead: false, PlatoonId: < 0 }
                || homeSquad.Members.Count >= MpBridge.MaxSquadSize(world, _data)
                || (!homeSquad.Uncounted && MpBridge.CappedHeads(world, homeSquad.Faction) >= MpBridge.MaxFactionSize(world, homeSquad.Faction, _data)))
            {
                homeSquad = null;
            }
        }

        if (homeSquad is null)
        {
            ApplyFreeSlave(world, new FreeTownSlave(town.Number, cid) { Tick = world.Tick }, grantExitAmnesty: true);
            state.Tell(world.GameHours, $"{cold.Name} earned freedom after {wins} arena wins (set free: no free town bed or resident space)");
            Log($"{town.Name}: gladiator slave {cold.Name} earned freedom after {wins} wins; fell back to SetFree (no resident space)");
            return false;
        }

        int oldSquadId = cold.SquadId;
        ClearSlaveJobs(world, slot, cold);
        if (cold.IsImprisoned && cold.InWhat is { } cageId
            && CageBuildingOf(world, cageId) is { } cageSite && cageSite.Owner == town.Owner)
            world.Fixtures.Release(world, cid, town.Owner, jailer: true);
        if (cold.SlaveState != 0)
            FixtureRegistry.FreeSlave(world, slot, cold);
        RemoveAllSlaveShackles(cold);

        StopWalk(world, slot);
        if (!MpBridge.JoinPlayerSquad(world, _population!, _data, cid, homeSquad))
        {
            ApplyFreeSlave(world, new FreeTownSlave(town.Number, cid) { Tick = world.Tick }, grantExitAmnesty: true);
            state.Tell(world.GameHours, $"{cold.Name} earned freedom after {wins} arena wins");
            return false;
        }

        if (world.Squads.Find(oldSquadId) is { Members.Count: 0, PlatoonId: >= 0 } oldSq
            && world.Platoons.Find(oldSq.PlatoonId) is { } oldPlatoon)
        {
            if (oldPlatoon.Campaign is { } campaign)
            {
                campaign.Platoons.Remove(oldPlatoon.Id);
                if (campaign.Leader == oldPlatoon.Id)
                    campaign.Leader = campaign.Platoons.Count > 0 ? campaign.Platoons[0] : -1;
                oldPlatoon.Campaign = null;
            }
            oldPlatoon.CampaignGoal = null;
            oldPlatoon.SeparatedFrom = -1;
            oldPlatoon.SeparatedFromSquad = -1;
        }

        cold.SlaveState = 0;
        cold.SlaveOwner = -1;
        cold.SlaveMaster = -1;
        cold.PaceCap = null;
        cold.Ai = null;
        cold.OrderQueue.Clear();
        StopWalk(world, slot);

        _slaves.Remove(lid);
        _slaveUnwatchedSince.Remove(lid);
        _sentences.Remove(lid);
        _policySentences.Remove(lid);
        _recruitTries.Remove(lid);
        _prisonerTransfers.Remove(lid);
        ClampRecruitedPrisonerStats(world, cid, cold);
        _residents[lid] = new Resident(state.Key, isRobot ? "" : targetHome!.Site.Id, world.GameHours, cold.Name);
        RebuildBedFilter();
        RebuildTitles(world);
        EmitTownEvent(world, FiefdomTownEventKind.SettlerAdmitted, state.Key, town.Name, actorLastingId: lid, detail: cold.Name);

        // If an open Patrol Guard or Gate Guard slot exists, promote the champion gladiator straight into the town guard.
        bool promotedGuard = false;
        string patrolLine = PatrolGuardLine + state.Key;
        if (HasOpenPatrolGuardSlot(state.Key) && EligibleForLine(world, state.Key, patrolLine, lid))
            promotedGuard = EnlistGuard(world, town, state.Key, lid, gateId: null, automatic: true, silentNews: true);
        if (!promotedGuard)
        {
            var bucket = GetWorldIndex(world).ForTown(town.Number);
            foreach (var gate in bucket.CompleteGates)
            {
                string gline = GateGuardLine + gate.Id;
                if (state.HiddenLines.Contains(gline)) continue;
                int cap = EffectiveGatePlaces(state.Key, gate.Id) * (HoursOf(state.Key, gline) == Hours.TwoShifts ? 2 : 1);
                if (CountGateGuardsAt(gate.Id) >= cap || !EligibleForLine(world, state.Key, gline, lid)) continue;
                if (EnlistGuard(world, town, state.Key, lid, gateId: gate.Id, automatic: true, silentNews: true))
                {
                    promotedGuard = true;
                    break;
                }
            }
        }

        state.Tell(world.GameHours, promotedGuard
            ? $"{cold.Name} won {wins} arena bouts and joined the town guard"
            : $"{cold.Name} won {wins} arena bouts and joined the town as a free resident");
        Log($"{town.Name}: gladiator slave {cold.Name} recruited after {wins} wins (guard={promotedGuard})");
        _dirty = true;
        return true;
    }

    void ReleaseSparFighter(World world, SparFighter f, int ownerFaction, long now, bool allowCare)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(f.Id, out int slot) || table.Cold(slot) is not { } cold) return;

        if (cold.ActionClip == ChopClip) cold.ActionClip = null;
        if (!f.IsSlave && cold.Faction == ownerFaction)
        {
            cold.Orders |= f.Cleared & ~CharacterOrders.Jobs;
            if ((f.Cleared & CharacterOrders.Hold) != 0) cold.HoldPoint ??= f.Hold;
        }
        cold.OrderQueue.Clear();
        cold.SavedOrders = null;
        if (cold.Medical is { Dead: false })
        {
            TaskStart.End(world, slot, TaskEnd.Stopped);
            if (!CharacterFacts.Down(cold) && cold.InSomething == HeldState.None)
                TaskStart.Stand(table, slot);
        }
        DropRow(world, slot, cold, SparRow);
        if (allowCare && cold.Medical is { Dead: false } med && NeedsPostSparCareWatch(med))
            _sparCare.Add(new SparCare(f.LastingId, f.Id, now + SparCareTicks));
    }

    static bool NeedsPostSparCareWatch(MedicalState med)
    {
        if (med.Unconscious || med.Bleeding > 0f) return true;
        foreach (var part in med.Parts)
        {
            if (!CanSparHitPart(part) || part.MaxHp <= 0f) continue;
            if ((part.Flesh - part.Stun) <= -part.MaxHp * 0.65f) return true;
            if (part.Flesh < 0f && part.Flesh + part.Bandage < 0f) return true;
        }
        return false;
    }

    void StepSparCare(World world)
    {
        var table = world.Characters;
        var bodySys = world.SystemOf<BodySystem>();
        if (bodySys is null) { _sparCare.Clear(); return; }
        for (int i = _sparCare.Count - 1; i >= 0; i--)
        {
            var care = _sparCare[i];
            if (world.Tick > care.UntilTick
                || !table.TryResolveNext(care.Who, out int slot)
                || table.Cold(slot) is not { Medical: { Dead: false } med, Race: { } race } cold)
            {
                _sparCare.RemoveAt(i);
                continue;
            }
            if (!NeedsPostSparCareWatch(med))
            {
                _sparCare.RemoveAt(i);
                continue;
            }
            var ctx = new MedicalContext(bodySys.Constants, bodySys.Options, race)
            {
                Toughness = cold.Stats?.ScaledToughness ?? 0,
                Strength = cold.Stats?.Strength ?? 50,
                HasStats = cold.Stats is not null,
                Seed = world.Seed,
                CharacterKey = Rng.Key(care.Who),
            };
            float cap = med.Capacity(ctx);
            bool bloodCritical = cap > 0f && med.Blood <= cap * SparDyingBloodFraction;
            bool partCritical = false;
            foreach (var part in med.Parts)
            {
                if (CanSparHitPart(part) && part.MaxHp > 0f && (part.Flesh - part.Stun) <= -part.MaxHp * FullSparBlowFloor)
                {
                    partCritical = true;
                    break;
                }
            }
            if (bloodCritical || partCritical)
            {
                med.Heal(ctx);
                _sparCare.RemoveAt(i);
                Log($"spar care: stabilized {cold.Name} to prevent bleed-out or wound loss after sparring");
            }
        }
    }

    readonly record struct SparCandidate(
        ulong LastingId,
        CharacterId CharId,
        int Slot,
        CustomJobDef Def,
        CustomDutyKind Role,
        int DutyRank,
        float CombatAvg);

    void StepSparringPairing(World world)
    {
        // 1. Check Guard Trainee auto-graduation first so qualified trainees move into open guard slots promptly.
        if (_customJobHolders.Count > 0)
            StepTraineeGraduation(world);

        // 2. Prune expired cooldown and stale instructor-rotation entries (residents and gladiator slaves alike).
        if (_sparCooldownUntil.Count > 0)
        {
            double nowHours = world.GameHours;
            _customStaleScratch.Clear();
            foreach (var (rid, until) in _sparCooldownUntil)
                if (nowHours >= until || (!_residents.ContainsKey(rid) && !_slaves.ContainsKey(rid)))
                    _customStaleScratch.Add(rid);
            foreach (ulong rid in _customStaleScratch) _sparCooldownUntil.Remove(rid);
        }
        if (_lastInstructorDrillHours.Count > 0)
        {
            _customStaleScratch.Clear();
            foreach (ulong rid in _lastInstructorDrillHours.Keys)
                if (!_residents.ContainsKey(rid))
                    _customStaleScratch.Add(rid);
            foreach (ulong rid in _customStaleScratch) _lastInstructorDrillHours.Remove(rid);
        }

        // 3. Pair gladiator arena bouts (slave vs slave, free vs slave, free vs free) inside towns with a configured arena ring.
        StepArenaPairing(world);

        if (_customJobHolders.Count == 0) return;

        // 4. Collect ready practice-sparring candidates and active on-duty Combat Instructors per town.
        var table = world.Characters;
        Dictionary<string, List<SparCandidate>>? byTown = null;
        Dictionary<string, List<string>>? activeInstructorsByTown = null;
        foreach (var (rid, jobId) in _customJobHolders)
        {
            if (!_customJobs.TryGetValue(jobId, out var def) || !def.HasSparDuty) continue;
            if (!_residents.TryGetValue(rid, out var res)) continue;
            if (_mustered.ContainsKey(res.Town)) continue;
            if (StoppedUnpaid(rid, PayOf(rid).Unpaid)) continue;
            if (!OnShiftFor(world, rid, CustomJobShiftOf(def, rid), world.GameHours, healthyAndFed: true)) continue;

            // Pick the highest-priority sparring duty on this custom job.
            CustomDutyKind sparRole = default;
            int sparRank = -1;
            for (int i = 0; i < def.Duties.Count; i++)
            {
                if (IsSparDuty(def.Duties[i].Kind))
                {
                    sparRole = def.Duties[i].Kind;
                    sparRank = i;
                    break;
                }
            }
            if (sparRank < 0) continue;

            var c = world.LastingIds.Find(new LastingId(rid));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { Medical: { } med, Fighter: { IsAnimal: false } } cold) continue;
            if (InLentSquad(cold) || FindTown(world, res.Town) is not { } resTown || cold.Faction != resTown.Owner) continue;
            if (!InTown(world, table.Next[slot].Position, resTown)) continue;
            if (TooHungry(cold, PayOf(rid), res.Name)) continue;

            // Track healthy on-duty Combat Instructors (including those currently drilling a trainee, on their short breather, or briefly bandaging)
            // using the unified priority arbiter so manual orders, carrying, exclusive duties, or long 1.5h cooldowns never stall trainees.
            bool hasCooldown = _sparCooldownUntil.TryGetValue(rid, out double until) && world.GameHours < until;
            bool onAttackOrder = cold.OrderQueue.Front is { Row: TaskType.FocusedMeleeAttack or TaskType.UnprovokedFocusedMeleeAttack };
            bool healthyToSpar = IsHealthyEnoughToSpar(med);

            if (sparRole == CustomDutyKind.CombatInstructor)
            {
                bool inInstructorDrill = _sparByResident.TryGetValue(rid, out var activeBout)
                    && activeBout.OfLasting(rid)?.Role == CustomDutyKind.CombatInstructor;
                bool instructorAvailable = inInstructorDrill;
                if (!instructorAvailable
                    && !_sparByResident.ContainsKey(rid)
                    && !_hauls.ContainsKey(rid)
                    && healthyToSpar
                    && !cold.InCombat && !cold.Fleeing && !onAttackOrder
                    && (!hasCooldown || IsInstructorCooldownShort(until - world.GameHours))
                    && (sparRank == 0 || !HasHigherRankedCustomDutyActive(def, sparRank, rid, cold, ignoreMedical: true)))
                {
                    var instBand = CurrentPriorityBand(world, res.Town, rid, c, slot, cold,
                        allowYieldRoutineForCleanup: false, allowWakeFromBedOrder: true,
                        exclusiveDutyRoundsOnly: true, requestingCustomDuty: sparRole);
                    instructorAvailable = IsInstructorPriorityBandAvailable(
                        instBand, carryingAnyone: !cold.Carrying.IsNone, inBedHealing: _bedHealing.ContainsKey(rid));
                }
                if (instructorAvailable)
                {
                    activeInstructorsByTown ??= new Dictionary<string, List<string>>(StringComparer.Ordinal);
                    if (!activeInstructorsByTown.TryGetValue(res.Town, out var instList))
                        activeInstructorsByTown[res.Town] = instList = [];
                    instList.Add(def.SparRingSite);
                }
            }

            if (_sparByResident.ContainsKey(rid)) continue;
            if (_hauls.ContainsKey(rid)) continue;
            if (hasCooldown) continue;
            if (!healthyToSpar) continue;
            if (cold.InCombat || cold.Fleeing || onAttackOrder) continue;
            if (sparRank > 0 && HasHigherRankedCustomDutyActive(def, sparRank, rid, cold)) continue;

            if (!CanStartAssignedDuty(world, res.Town, rid, c, slot, cold,
                allowWakeFromBedOrder: true, requestingCustomDuty: sparRole))
                continue;

            float combatAvg = cold.Stats is { } st
                ? CombatSkillAverage(st[StatsEnumerated.MeleeAttack], st[StatsEnumerated.MeleeDefence])
                : 0f;
            byTown ??= new Dictionary<string, List<SparCandidate>>(StringComparer.Ordinal);
            if (!byTown.TryGetValue(res.Town, out var list)) byTown[res.Town] = list = [];
            list.Add(new SparCandidate(rid, c, slot, def, sparRole, sparRank, combatAvg));
        }

        if (byTown is null) return;

        foreach (var (townKey, candidates) in byTown)
        {
            if (candidates.Count < 2) continue;
            if (FindTown(world, townKey) is not { } town) continue;
            if (TownInActiveFight(world, town, TownOf(townKey))) continue;
            List<string>? activeInstructors = null;
            activeInstructorsByTown?.TryGetValue(townKey, out activeInstructors);

            // Deterministic ordering by LastingId before greedy best-match selection.
            candidates.Sort(static (x, y) => x.LastingId.CompareTo(y.LastingId));

            var used = new HashSet<ulong>();
            while (true)
            {
                int bestI = -1, bestJ = -1;
                int bestScore = int.MaxValue;
                bool bestHasLastDrill = true;
                double bestLastDrill = double.MaxValue;
                float bestTie = float.MaxValue;

                for (int i = 0; i < candidates.Count; i++)
                {
                    var a = candidates[i];
                    if (used.Contains(a.LastingId)) continue;
                    for (int j = i + 1; j < candidates.Count; j++)
                    {
                        var b = candidates[j];
                        if (used.Contains(b.LastingId)) continue;
                        if (!TryMatchSparRoles(a.Role, b.Role, out int prio)) continue;
                        if (!SparRingsCompatible(a.Def.SparRingSite, b.Def.SparRingSite)) continue;
                        if (ShouldHoldTraineeForInstructor(a.Role, a.Def.SparRingSite, b.Role, b.Def.SparRingSite, activeInstructors))
                            continue;

                        bool hasLastDrill = false;
                        double lastDrill = 0.0;
                        float tie;
                        if (prio == 1)
                        {
                            ulong traineeId = a.Role == CustomDutyKind.GuardTrainee ? a.LastingId : b.LastingId;
                            hasLastDrill = _lastInstructorDrillHours.TryGetValue(traineeId, out lastDrill);
                            tie = -MathF.Abs(a.CombatAvg - b.CombatAvg);
                        }
                        else
                        {
                            tie = Vector3.DistanceSquared(table.Next[a.Slot].Position, table.Next[b.Slot].Position);
                        }

                        if (IsBetterSparPair(prio, hasLastDrill, lastDrill, tie, bestScore, bestHasLastDrill, bestLastDrill, bestTie))
                        {
                            bestScore = prio;
                            bestHasLastDrill = hasLastDrill;
                            bestLastDrill = lastDrill;
                            bestTie = tie;
                            bestI = i;
                            bestJ = j;
                        }
                    }
                }

                if (bestI < 0) break;
                var first = candidates[bestI];
                var second = candidates[bestJ];
                used.Add(first.LastingId);
                used.Add(second.LastingId);
                StartSparBout(world, town, townKey, first, second);
            }
        }
    }

    void StartSparBout(World world, PlayerTown town, string townKey, SparCandidate a, SparCandidate b)
    {
        var table = world.Characters;
        var ca = table.Cold(a.Slot);
        var cb = table.Cold(b.Slot);
        if (ca is null || cb is null) return;

        // If either job uses LightDrill, prefer LightDrill so a Light-drill trainee is never accidentally put into a knockout spar.
        var mode = a.Def.SparMode == SparIntensity.FullSpar && b.Def.SparMode == SparIntensity.FullSpar
            ? SparIntensity.FullSpar
            : SparIntensity.LightDrill;

        // Resolve optional designated ring site (either job may specify it; if both specify, they already matched).
        string ringSite = a.Def.SparRingSite.Length > 0 ? a.Def.SparRingSite : b.Def.SparRingSite;
        SparRingSize ringSize = a.Def.SparRingSite.Length > 0 ? a.Def.SparRingSize : b.Def.SparRingSize;
        Vector3 ringCentre = default;
        float ringRadius = 0f;
        if (ringSite.Length > 0 && TryResolveSparRingCentre(world, ringSite, out var resolvedCentre))
        {
            ringCentre = resolvedCentre;
            ringRadius = RingRadiusUnits(ringSize);
        }

        // Cancel any lower-ranked custom duty rounds and wake from off-shift beds cleanly.
        PrepareForSpar(world, a.LastingId, a.CharId, a.Slot, ca, out var clearedA, out var holdA);
        PrepareForSpar(world, b.LastingId, b.CharId, b.Slot, cb, out var clearedB, out var holdB);

        long now = world.Tick;
        string? ringInterior = ringRadius > 0f ? world.Walkability.InteriorNear(ringCentre, 4f) : null;
        var bout = new SparBout
        {
            TownKey = townKey,
            OwnerFaction = town.Owner,
            Mode = mode,
            A = new SparFighter { LastingId = a.LastingId, Id = a.CharId, Role = a.Role, Cleared = clearedA, Hold = holdA },
            B = new SparFighter { LastingId = b.LastingId, Id = b.CharId, Role = b.Role, Cleared = clearedB, Hold = holdB },
            RingSite = ringSite,
            RingInterior = ringInterior,
            RingCentre = ringCentre,
            RingRadius = ringRadius,
            FightingStarted = false,
            StartedTick = now,
            FightStartedTick = now,
            LastContactTick = now,
            NextOrderTick = now + SparReorderTicks,
            ExperiencePercent = Math.Clamp(FiefdomSettings.Current.SparExperiencePercent, 0, 100),
        };

        _sparBouts.Add(bout);
        _sparByResident[a.LastingId] = bout;
        _sparByResident[b.LastingId] = bout;
        if (a.Role == CustomDutyKind.CombatInstructor && b.Role == CustomDutyKind.GuardTrainee)
            _lastInstructorDrillHours[b.LastingId] = world.GameHours;
        else if (b.Role == CustomDutyKind.CombatInstructor && a.Role == CustomDutyKind.GuardTrainee)
            _lastInstructorDrillHours[a.LastingId] = world.GameHours;
        PublishSparSnapshots(world);

        if (ringRadius > 0f)
        {
            world.GiveOrder(a.CharId, TaskType.MoveCusOrdered, point: RingCorner(world, ringCentre, ringRadius, new Vector2(1f, 0f), ca, ringInterior));
            world.GiveOrder(b.CharId, TaskType.MoveCusOrdered, point: RingCorner(world, ringCentre, ringRadius, new Vector2(-1f, 0f), cb, ringInterior));
        }
        else
        {
            IssueSparAttack(world, a.CharId, b.CharId);
            IssueSparAttack(world, b.CharId, a.CharId);
        }

        string modeText = mode == SparIntensity.LightDrill ? "light drill" : "full spar";
        string ringText = ringRadius > 0f ? $" at ring ({ringRadius / 10f:0.#}m)" : " (free brawl)";
        Log($"{town.Name}: started {modeText}{ringText}: {ca.Name} ({a.Role}) vs {cb.Name} ({b.Role})");
    }

    readonly record struct ArenaCandidate(
        ulong LastingId,
        CharacterId CharId,
        int Slot,
        bool IsSlave,
        float CombatAvg,
        int WatchSquad);

    void StepArenaPairing(World world)
    {
        if (_slaves.Count == 0 && _customJobHolders.Count == 0) return;

        var table = world.Characters;
        foreach (var (town, state) in LiveTowns(world))
        {
            if (IsCityProperty(town) || state.ArenaRingSite.Length == 0) continue;
            if (_mustered.ContainsKey(state.Key) || TownInActiveFight(world, town, state)) continue;
            if (!TryResolveSparRingCentre(world, state.ArenaRingSite, out var ringCentre)) continue;

            // Keep one arena bout active per town ring at a time so the pit stays readable and spectators gather cleanly.
            if (_sparBouts.Any(b => b.IsArena && b.TownKey == state.Key)) continue;

            List<ArenaCandidate>? pool = null;

            // 1. Collect ready opted-in slave gladiators (requires a conscious jailor or home guard watch so slaves are not released unguarded).
            int watchSquad = ActiveJailorSquad(world, state.Key);
            if (watchSquad < 0) watchSquad = TownFallbackSlaveWatchSquad(world, town, state.Key, wantWork: true);
            if (watchSquad >= 0)
            {
                foreach (var (sid, rec) in _slaves)
                {
                    if (rec.Town != state.Key || !rec.Gladiator || _sparByResident.ContainsKey(sid) || IsCaptiveInTransit(sid)) continue;
                    if (_sparCooldownUntil.TryGetValue(sid, out double until) && world.GameHours < until) continue;
                    var sc = world.LastingIds.Find(new LastingId(sid));
                    if (sc.IsNone || !table.TryResolveNext(sc, out int sslot) || !table.Next[sslot].Alive) continue;
                    if (table.Cold(sslot) is not { Medical: { } smed, Fighter: { IsAnimal: false } } scold) continue;
                    if (scold.SlaveState != 1 || scold.SlaveOwner != town.Owner || !scold.CarriedBy.IsNone) continue;
                    if (!IsRobot(scold) && smed.Hunger < Hungry) continue;
                    if (!IsHealthyEnoughToSpar(smed) || scold.InCombat || scold.Fleeing) continue;
                    if (scold.IsImprisoned)
                    {
                        if (scold.InWhat is not { } cageId || !CageAllowed(world, cageId)
                            || CageBuildingOf(world, cageId) is not { Complete: true, Destroyed: false } csite
                            || csite.Owner != town.Owner || TownOf(world, csite) != town.Number)
                            continue;
                    }
                    else if (!InTown(world, table.Next[sslot].Position, town))
                    {
                        continue;
                    }
                    if (IsClaimedByOtherJailor(sc)) continue;

                    float avg = scold.Stats is { } st
                        ? CombatSkillAverage(st[StatsEnumerated.MeleeAttack], st[StatsEnumerated.MeleeDefence])
                        : 0f;
                    (pool ??= []).Add(new ArenaCandidate(sid, sc, sslot, IsSlave: true, avg, watchSquad));
                }
            }

            // 2. Collect ready free townsperson Gladiators (custom job holding CustomDutyKind.Gladiator).
            foreach (var (rid, jobId) in _customJobHolders)
            {
                if (_sparByResident.ContainsKey(rid) || _hauls.ContainsKey(rid)) continue;
                if (!_customJobs.TryGetValue(jobId, out var def) || !def.HasGladiatorDuty) continue;
                if (!_residents.TryGetValue(rid, out var res) || res.Town != state.Key) continue;
                if (_sparCooldownUntil.TryGetValue(rid, out double until) && world.GameHours < until) continue;
                if (StoppedUnpaid(rid, PayOf(rid).Unpaid)) continue;
                if (!OnShiftFor(world, rid, CustomJobShiftOf(def, rid), world.GameHours, healthyAndFed: true)) continue;

                var c = world.LastingIds.Find(new LastingId(rid));
                if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { Medical: { } med, Fighter: { IsAnimal: false } } cold) continue;
                if (InLentSquad(cold) || cold.Faction != town.Owner) continue;
                if (!InTown(world, table.Next[slot].Position, town)) continue;
                if (TooHungry(cold, PayOf(rid), res.Name) || !IsHealthyEnoughToSpar(med)) continue;
                if (cold.InCombat || cold.Fleeing || cold.OrderQueue.Front is { Row: TaskType.FocusedMeleeAttack or TaskType.UnprovokedFocusedMeleeAttack }) continue;

                int gladRank = -1;
                for (int i = 0; i < def.Duties.Count; i++)
                    if (def.Duties[i].Kind == CustomDutyKind.Gladiator) { gladRank = i; break; }
                if (gladRank < 0) continue;
                if (gladRank > 0 && HasHigherRankedCustomDutyActive(def, gladRank, rid, cold)) continue;

                if (!CanStartAssignedDuty(world, state.Key, rid, c, slot, cold,
                    allowWakeFromBedOrder: true, requestingCustomDuty: CustomDutyKind.Gladiator))
                    continue;

                float avg = cold.Stats is { } st
                    ? CombatSkillAverage(st[StatsEnumerated.MeleeAttack], st[StatsEnumerated.MeleeDefence])
                    : 0f;
                (pool ??= []).Add(new ArenaCandidate(rid, c, slot, IsSlave: false, avg, -1));
            }

            if (pool is null || pool.Count < 2) continue;

            // Deterministic ordering by LastingId, then pick the closest-matched pair across all three matchups (slave vs slave, free vs slave, free vs free).
            pool.Sort(static (x, y) => x.LastingId.CompareTo(y.LastingId));
            int bestI = -1, bestJ = -1;
            float bestGap = float.MaxValue;
            for (int i = 0; i < pool.Count; i++)
            {
                for (int j = i + 1; j < pool.Count; j++)
                {
                    if (!CanMatchGladiators(pool[i].IsSlave, pool[j].IsSlave)) continue;
                    float gap = MathF.Abs(pool[i].CombatAvg - pool[j].CombatAvg);
                    if (gap < bestGap)
                    {
                        bestGap = gap;
                        bestI = i;
                        bestJ = j;
                    }
                }
            }

            if (bestI >= 0)
                StartArenaBout(world, town, state, pool[bestI], pool[bestJ], ringCentre);
        }
    }

    void StartArenaBout(World world, PlayerTown town, TownState state, ArenaCandidate a, ArenaCandidate b, Vector3 ringCentre)
    {
        var table = world.Characters;
        var ca = table.Cold(a.Slot);
        var cb = table.Cold(b.Slot);
        if (ca is null || cb is null) return;

        // Release any caged gladiator slave into the bout (verify release succeeds before committing; publish snapshot if A already exited).
        bool releasedA = false;
        if (a.IsSlave && ca.IsImprisoned)
        {
            if (!world.Fixtures.Release(world, a.CharId, town.Owner, jailer: true)) return;
            releasedA = true;
            if (a.WatchSquad >= 0) ca.SlaveMaster = a.WatchSquad;
            RemoveAllSlaveShackles(ca);
        }
        if (b.IsSlave && cb.IsImprisoned)
        {
            if (!world.Fixtures.Release(world, b.CharId, town.Owner, jailer: true))
            {
                if (releasedA) PublishSparSnapshots(world);
                return;
            }
            if (b.WatchSquad >= 0) cb.SlaveMaster = b.WatchSquad;
            RemoveAllSlaveShackles(cb);
        }

        CharacterOrders clearedA = default, clearedB = default;
        Vector3? holdA = null, holdB = null;
        if (a.IsSlave) PrepareSlaveForArena(world, a.Slot, ca);
        else PrepareForSpar(world, a.LastingId, a.CharId, a.Slot, ca, out clearedA, out holdA);

        if (b.IsSlave) PrepareSlaveForArena(world, b.Slot, cb);
        else PrepareForSpar(world, b.LastingId, b.CharId, b.Slot, cb, out clearedB, out holdB);

        float ringRadius = RingRadiusUnits(state.ArenaRingSize);
        long now = world.Tick;
        var bout = new SparBout
        {
            TownKey = state.Key,
            OwnerFaction = town.Owner,
            Mode = SparIntensity.FullSpar,
            IsArena = true,
            Lethality = state.ArenaLethality,
            A = new SparFighter { LastingId = a.LastingId, Id = a.CharId, Role = CustomDutyKind.Gladiator, IsSlave = a.IsSlave, Cleared = clearedA, Hold = holdA },
            B = new SparFighter { LastingId = b.LastingId, Id = b.CharId, Role = CustomDutyKind.Gladiator, IsSlave = b.IsSlave, Cleared = clearedB, Hold = holdB },
            RingSite = state.ArenaRingSite,
            RingInterior = world.Walkability.InteriorNear(ringCentre, 4f),
            RingCentre = ringCentre,
            RingRadius = ringRadius,
            FightingStarted = false,
            StartedTick = now,
            FightStartedTick = now,
            LastContactTick = now,
            NextOrderTick = now + SparReorderTicks,
            ExperiencePercent = Math.Clamp(FiefdomSettings.Current.SparExperiencePercent, 0, 100),
        };

        _sparBouts.Add(bout);
        _sparByResident[a.LastingId] = bout;
        _sparByResident[b.LastingId] = bout;
        state.LastArenaBoutHours = world.GameHours;
        PublishSparSnapshots(world);

        world.GiveOrder(a.CharId, TaskType.MoveCusOrdered, point: RingCorner(world, ringCentre, ringRadius, new Vector2(1f, 0f), ca, bout.RingInterior));
        world.GiveOrder(b.CharId, TaskType.MoveCusOrdered, point: RingCorner(world, ringCentre, ringRadius, new Vector2(-1f, 0f), cb, bout.RingInterior));

        string matchKind = (a.IsSlave, b.IsSlave) switch
        {
            (true, true) => "slave vs slave",
            (false, false) => "free vs free",
            _ => "free vs slave",
        };
        Log($"{town.Name}: started arena bout ({state.ArenaLethality}, {matchKind}, ring {ringRadius / 10f:0.#}m): {ca.Name} vs {cb.Name}");
    }

    static void PrepareSlaveForArena(World world, int slot, CharacterCold cold)
    {
        ClearSlaveJobs(world, slot, cold);
        cold.Orders &= ~SparClearedOrders;
        cold.HoldPoint = null;
        cold.OrderQueue.Clear();
    }

    /// <summary>
    /// Whether <paramref name="town"/> currently operates an active public gladiator arena (a valid accessible arena ring plus either a recent
    /// arena bout within <see cref="ArenaActiveDrawHours"/> or at least two opted-in gladiator fighters), boosting passing visitor draw.
    /// </summary>
    internal bool HasActivePublicArena(World world, PlayerTown town, TownState state)
    {
        if (IsCityProperty(town) || !town.Public || state.ArenaRingSite.Length == 0) return false;
        if (FindSiteOrShell(world, state.ArenaRingSite) is not { Complete: true, Destroyed: false, Ruined: false } ringSite) return false;
        if (TownOf(world, ringSite) != town.Number) return false;
        if (ringSite.Parent is not null)
        {
            if (FindParentSiteOrShell(world, ringSite) is not { } parent || !IsBuildingAccessibleToVisitors(world, parent))
                return false;
        }
        else if (RuleRecords.Contains(ringSite.Record) && !IsBuildingAccessibleToVisitors(world, ringSite))
        {
            return false;
        }

        if (!double.IsNaN(state.LastArenaBoutHours) && world.GameHours - state.LastArenaBoutHours <= ArenaActiveDrawHours)
            return true;

        int fighters = 0;
        foreach (var rec in _slaves.Values)
            if (rec.Town == state.Key && rec.Gladiator && ++fighters >= 2) return true;
        foreach (var (rid, jobId) in _customJobHolders)
            if (_residents.TryGetValue(rid, out var r) && r.Town == state.Key
                && _customJobs.TryGetValue(jobId, out var def) && def.HasGladiatorDuty
                && ++fighters >= 2)
                return true;
        return false;
    }

    void ReleaseArenaSpectatorsForTown(World world, string townKey)
    {
        if (_arenaSpectators.Count == 0) return;
        var table = world.Characters;
        List<ulong>? drop = null;
        foreach (var (lid, spec) in _arenaSpectators)
        {
            if (spec.TownKey != townKey) continue;
            (drop ??= []).Add(lid);
            if (table.TryResolveNext(spec.Who, out int slot) && table.Cold(slot) is { } cold && cold.OrderQueue.Front is { IsMove: true })
                cold.OrderQueue.Clear();
        }
        if (drop is not null)
            foreach (ulong lid in drop) _arenaSpectators.Remove(lid);
    }

    bool StepArenaSpectators(World world)
    {
        var table = world.Characters;
        bool snapshotChanged = false;

        // 1. Prune expired, busy, shifted-on, or ended-bout spectators, clearing any leftover spectator move order, and turn arrived spectators toward the ring.
        if (_arenaSpectators.Count > 0)
        {
            List<ulong>? drop = null;
            foreach (var (lid, spec) in _arenaSpectators)
            {
                bool boutActive = _sparBouts.Any(b => b.IsArena && b.TownKey == spec.TownKey && b.RingRadius > 0f);
                bool alive = table.TryResolveNext(spec.Who, out int slot) && table.Next[slot].Alive
                    && table.Cold(slot) is { Medical: { Dead: false, Incapacitated: false }, InCombat: false, IsImprisoned: false, CarriedBy.IsNone: true } cold;
                bool residentBusy = false;
                if (alive && _residents.ContainsKey(lid))
                {
                    var band = CurrentPriorityBand(world, spec.TownKey, lid, spec.Who, slot, table.Cold(slot)!,
                        allowYieldRoutineForCleanup: false, allowWakeFromBedOrder: false);
                    residentBusy = band is not (ResidentPriorityBand.None or ResidentPriorityBand.IdleRest)
                        || InLentSquad(table.Cold(slot)!)
                        || OnErrand(lid);
                }
                if (!boutActive || _mustered.ContainsKey(spec.TownKey) || world.Tick > spec.UntilTick
                    || !alive || residentBusy || _sparByResident.ContainsKey(lid))
                {
                    (drop ??= []).Add(lid);
                    if (table.TryResolveNext(spec.Who, out int dslot) && table.Cold(dslot) is { } dcold
                        && dcold.OrderQueue.Front is { IsMove: true })
                        dcold.OrderQueue.Clear();
                    continue;
                }
                var at = table.Next[slot].Position;
                if (SparFlatDist(at.X, at.Z, spec.Spot.X, spec.Spot.Z) <= 18f)
                {
                    var to = spec.FaceAt - at;
                    if (to.X * to.X + to.Z * to.Z > 1f)
                        table.Next[slot].Yaw = MathF.Atan2(to.X, to.Z);
                }
            }
            if (drop is not null)
            {
                foreach (ulong lid in drop) _arenaSpectators.Remove(lid);
                snapshotChanged = true;
            }
        }

        // 2. Pull up to ArenaMaxSpectators nearby idle visitors and off-shift townspeople around each active arena ring.
        foreach (var bout in _sparBouts)
        {
            if (!bout.IsArena || bout.RingRadius <= 0f || _mustered.ContainsKey(bout.TownKey)) continue;
            if (FindTown(world, bout.TownKey) is not { } town) continue;

            int current = 0;
            foreach (var spec in _arenaSpectators.Values)
                if (spec.TownKey == bout.TownKey) current++;
            if (current >= ArenaMaxSpectators) continue;

            const float WatchPullRangeSq = 350f * 350f;
            float ringDist = bout.RingRadius + 30f;

            void TryInviteSpectator(CharacterId cid, int slot, CharacterCold cold, ulong lid)
            {
                if (current >= ArenaMaxSpectators || lid == 0 || _arenaSpectators.ContainsKey(lid) || _sparByResident.ContainsKey(lid)) return;
                if (cold.Medical is not { Dead: false, Incapacitated: false } || cold.InCombat || cold.Fleeing || cold.IsImprisoned || !cold.CarriedBy.IsNone) return;
                if (cold.InSomething == HeldState.Bed || table.Next[slot].Task == (byte)CharacterTask.Sleep) return;
                var at = table.Next[slot].Position;
                if (Vector3.DistanceSquared(at, bout.RingCentre) > WatchPullRangeSq) return;

                Vector3? chosenSpot = null;
                if (bout.RingInterior is not null)
                {
                    ReadOnlySpan<float> indoorRadii = [MathF.Min(bout.RingRadius + 10f, 55f), MathF.Max(bout.RingRadius * 0.7f, 28f), 20f];
                    float baseAng = (current * (2f * MathF.PI / ArenaMaxSpectators)) + 0.3f;
                    for (int ri = 0; ri < indoorRadii.Length && chosenSpot is null; ri++)
                    {
                        float r = indoorRadii[ri];
                        for (int a = 0; a < 8; a++)
                        {
                            float ang = baseAng + a * (MathF.PI / 4f);
                            float sx = bout.RingCentre.X + MathF.Cos(ang) * r;
                            float sz = bout.RingCentre.Z + MathF.Sin(ang) * r;
                            if (!world.Walkability.TryStand(sx, sz, bout.RingCentre.Y, out float sy)
                                || MathF.Abs(sy - bout.RingCentre.Y) > SparRingSameFloor)
                                continue;
                            var cand = new Vector3(sx, sy, sz);
                            if (!InteriorMatchesBuilding(world.Walkability.InteriorNear(cand, 4f), bout.RingInterior))
                                continue;
                            chosenSpot = cand;
                            break;
                        }
                    }
                }
                else
                {
                    float ang = (current * (2f * MathF.PI / ArenaMaxSpectators)) + 0.3f;
                    float sx = bout.RingCentre.X + MathF.Cos(ang) * ringDist;
                    float sz = bout.RingCentre.Z + MathF.Sin(ang) * ringDist;
                    if (world.Walkability.TryStand(sx, sz, bout.RingCentre.Y, out float sy)
                        && MathF.Abs(sy - bout.RingCentre.Y) <= SparRingSameFloor)
                        chosenSpot = new Vector3(sx, sy, sz);
                }
                if (chosenSpot is not { } spot) return;
                if (world.GiveOrder(cid, TaskType.MoveCusOrdered, point: spot).Verdict == OrderVerdict.Run)
                {
                    _arenaSpectators[lid] = new ArenaSpectator(cid, bout.TownKey, spot, bout.RingCentre, world.Tick + 3600);
                    current++;
                    snapshotChanged = true;
                }
            }

            // Idle visitors in this town (who are not actively walking a shopping plan).
            foreach (var grp in _groups.Values)
            {
                if (current >= ArenaMaxSpectators) break;
                if (!grp.Visiting || grp.Trading || grp.Town != bout.TownKey || grp.Stage != GroupStage.Waiting) continue;
                if (_visitorShopPlans.ContainsKey(grp.Serial)) continue;
                if (PlatoonOf(world, grp) is not { State: PlatoonState.Loaded } p || world.Squads.Find(p.SquadId) is not { } sq) continue;
                foreach (var m in sq.Members)
                {
                    if (current >= ArenaMaxSpectators) break;
                    if (!table.TryResolveNext(m, out int ms) || !table.Next[ms].Alive || table.Cold(ms) is not { } mc) continue;
                    if (mc.OrderQueue.Count > 0) continue;
                    ulong mlid = world.LastingIds.GetOrGive(m).Value;
                    TryInviteSpectator(m, ms, mc, mlid);
                }
            }

            // Off-shift or idle townspeople in this town (strictly gated through the unified priority arbiter).
            foreach (var (rid, res) in _residents)
            {
                if (current >= ArenaMaxSpectators) break;
                if (res.Town != bout.TownKey || _arenaSpectators.ContainsKey(rid) || _sparByResident.ContainsKey(rid))
                    continue;
                var c = world.LastingIds.Find(new LastingId(rid));
                if (c.IsNone || !table.TryResolveNext(c, out int rslot) || !table.Next[rslot].Alive || table.Cold(rslot) is not { } rc) continue;
                if (rc.Faction != town.Owner || InLentSquad(rc) || Orders.Holding(rc) || OnErrand(rid)
                    || TooHungry(rc, PayOf(rid), res.Name) || rc.OrderQueue.Count > 0)
                    continue;
                var band = CurrentPriorityBand(world, bout.TownKey, rid, c, rslot, rc,
                    allowYieldRoutineForCleanup: false, allowWakeFromBedOrder: false);
                if (band is not (ResidentPriorityBand.None or ResidentPriorityBand.IdleRest))
                    continue;
                TryInviteSpectator(c, rslot, rc, rid);
            }
        }

        return snapshotChanged;
    }

    internal static bool RunningRowMatchesCustomDuty(CustomDuty duty, TaskType row, string? runSite)
    {
        if (DutyRowOf(duty.Kind) is int dRow and not 0)
            return row == (TaskType)dRow;
        return duty.Kind switch
        {
            CustomDutyKind.FirstAid => row == TaskType.JobMedic,
            CustomDutyKind.Robotics => row == TaskType.JobRepairRobot,
            CustomDutyKind.Rescue => row is TaskType.FindAndRescueIfTheresBeds or TaskType.FindBedAndPutIn,
            CustomDutyKind.Engineer => row == TaskType.JobBuilder,
            CustomDutyKind.ManTurret => row is TaskType.ManATurretPlayerJob or TaskType.UseTurret
                && (duty.Site.Length == 0 || string.Equals(runSite, duty.Site, StringComparison.Ordinal)),
            CustomDutyKind.Bodyguard => row is TaskType.Bodyguard or TaskType.StayCloseToTarget,
            CustomDutyKind.OperateMachine => row is TaskType.OperateMachinery or TaskType.OperateStorage or TaskType.OperateAutomaticMachinery
                && (duty.Site.Length == 0 || string.Equals(runSite, duty.Site, StringComparison.Ordinal)),
            CustomDutyKind.TownMining or CustomDutyKind.TownFarming => row is TaskType.OperateMachinery or TaskType.OperateStorage,
            CustomDutyKind.TownResearch => row == TaskType.OperateMachinery,
            CustomDutyKind.HaulStorage => row is TaskType.OperateStorage or TaskType.OperateAutomaticMachinery
                && (duty.Site.Length == 0 || string.Equals(runSite, duty.Site, StringComparison.Ordinal)),
            CustomDutyKind.HaulAllStorage or CustomDutyKind.FillWorkstations => row is TaskType.OperateStorage or TaskType.OperateAutomaticMachinery,
            CustomDutyKind.ModOffer => duty.Offer != 0 && row == (TaskType)duty.Offer
                && (duty.Site.Length == 0 || string.Equals(runSite, duty.Site, StringComparison.Ordinal)),
            CustomDutyKind.StandPost => row == (TaskType)StandPostRow
                && (duty.Site.Length == 0 || string.Equals(runSite, duty.Site, StringComparison.Ordinal)),
            CustomDutyKind.Rest => row == (TaskType)RestRow,
            CustomDutyKind.TownPatrol => row == TaskType.PatrolTown,
            _ => false,
        };
    }

    bool HasHigherRankedCustomDutyActive(CustomJobDef def, int sparRank, ulong rid, CharacterCold cold, bool ignoreMedical = false)
    {
        for (int i = 0; i < sparRank; i++)
        {
            var kind = def.Duties[i].Kind;
            if (kind == CustomDutyKind.TownPatrol && _patrolWalks.ContainsKey(rid)) return true;
            if (kind == CustomDutyKind.GuardGate && _gatePostActive.ContainsKey(rid)) return true;
        }
        if (cold.Running is not { } run) return false;
        var row = run.Row;
        if (row is (TaskType)SparRow or (TaskType)IdleRestRow or (TaskType)UnloadRow) return false;
        for (int i = 0; i < sparRank; i++)
        {
            var kind = def.Duties[i].Kind;
            if (ignoreMedical && kind is CustomDutyKind.FirstAid or CustomDutyKind.Robotics or CustomDutyKind.Rescue)
                continue;
            if (RunningRowMatchesCustomDuty(def.Duties[i], row, run.Site))
                return true;
        }
        return false;
    }

    const CharacterOrders SparClearedOrders = CharacterOrders.Block | CharacterOrders.Passive | CharacterOrders.Hold | CharacterOrders.Ranged;

    void PrepareForSpar(World world, ulong lid, CharacterId cid, int slot, CharacterCold cold, out CharacterOrders cleared, out Vector3? hold)
    {
        WakeForDuty(world, cid, slot, cold, lid, clearPatrolWalk: true);
        _patrolWalks.Remove(lid);
        _rounds.Remove(lid);
        if (_butcherRounds.ContainsKey(lid)) CancelButcherRound(world, lid, slot, cold, dropRow: false);
        if (_incinerateRounds.ContainsKey(lid)) CancelIncinerateRound(world, lid, slot, cold, dropRow: false);
        if (_handlerRounds.ContainsKey(lid)) EndHandlerRound(world, lid, slot, cold);
        if (_jailorRounds.TryGetValue(lid, out var jr))
        {
            DropJailorCaptiveIfCarried(world, cid, slot, cold, jr);
            _jailorRounds.Remove(lid);
        }
        _cosmeticWalking.Remove(lid);
        _arenaSpectators.Remove(lid);
        if (_unloadRounds.Remove(lid)) DropRow(world, slot, cold, UnloadRow);

        cleared = cold.Orders & SparClearedOrders;
        hold = cold.HoldPoint;
        cold.Orders &= ~SparClearedOrders;
        cold.HoldPoint = null;
        cold.OrderQueue.Clear();
        SyncDutyRow(world, slot, cold, SparRow, active: true);
    }

    /// <summary>
    /// Whether player-faction character <paramref name="cold"/> is currently fighting a fellow member of the same faction (either in a Fiefdom town
    /// spar or in a practice spar run by another mod such as SparringMeitou) with no outside-faction attacker targeting them, rather than fighting an
    /// actual town threat.
    /// </summary>
    bool IsInSameFactionSpar(World world, CharacterId id, int slot, CharacterCold cold)
    {
        if (IsInActiveSpar(id)) return true;
        if (!cold.InCombat || cold.SlaveState != 0) return false;
        if (_sameFactionSparCacheTick != world.Tick)
        {
            _sameFactionSparCacheTick = world.Tick;
            BuildSameFactionIncomingSets(world.Characters, _combat, _sameFactionIncomingSlots, _outsideIncomingSlots);
        }
        return IsSameFactionSparFromCache(world.Characters, slot, id, cold, _combat, _sameFactionIncomingSlots, _outsideIncomingSlots);
    }

    internal static void BuildSameFactionIncomingSets(
        CharacterTable table, CombatSystem? combat, HashSet<int> sameFactionIncoming, HashSet<int> outsideIncoming)
    {
        sameFactionIncoming.Clear();
        outsideIncoming.Clear();
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { InCombat: true } other) continue;
            int targetSlot = ResolveCombatTargetSlot(table, table.IdOf(s), other, combat);
            if (targetSlot < 0 || targetSlot == s || targetSlot >= table.HighWater) continue;
            if (!table.Next[targetSlot].Alive || table.Cold(targetSlot) is not { } targetCold) continue;
            if (other.Faction == targetCold.Faction && other.SlaveState == 0)
                sameFactionIncoming.Add(targetSlot);
            else
                outsideIncoming.Add(targetSlot);
        }
    }

    internal static bool IsSameFactionSparFromCache(
        CharacterTable table, int slot, CharacterId id, CharacterCold cold, CombatSystem? combat,
        HashSet<int> sameFactionIncoming, HashSet<int> outsideIncoming)
    {
        if (!cold.InCombat || cold.SlaveState != 0) return false;
        if (outsideIncoming.Contains(slot)) return false;

        int targetSlot = ResolveCombatTargetSlot(table, id, cold, combat);
        if (targetSlot >= 0)
        {
            return targetSlot != slot && targetSlot < table.HighWater
                && table.Next[targetSlot].Alive
                && table.Cold(targetSlot) is { SlaveState: 0 } target
                && target.Faction == cold.Faction;
        }
        return sameFactionIncoming.Contains(slot);
    }

    internal static bool IsSameFactionSparCore(CharacterTable table, int slot, CharacterId id, CharacterCold cold, CombatSystem? combat)
    {
        var sameIn = new HashSet<int>();
        var outIn = new HashSet<int>();
        BuildSameFactionIncomingSets(table, combat, sameIn, outIn);
        return IsSameFactionSparFromCache(table, slot, id, cold, combat, sameIn, outIn);
    }

    static bool IsSparCombatTaskRow(TaskType row) => row is
        TaskType.FocusedMeleeAttack or TaskType.UnprovokedFocusedMeleeAttack
        or TaskType.MeleeAttack or TaskType.RangedAttack or TaskType.AttackEnemies;

    internal static int ResolveCombatTargetSlot(CharacterTable table, CharacterId id, CharacterCold cold, CombatSystem? combat)
    {
        if (combat?.StateOf(id) is { } cs)
        {
            if (cs.TargetSlot >= 0 && table.TryResolveNext(new CharacterId(cs.TargetSlot, cs.TargetGeneration), out int ts))
                return ts;
            if (cs.TaskSlot >= 0 && table.TryResolveNext(new CharacterId(cs.TaskSlot, cs.TaskGeneration), out int taskSlot))
                return taskSlot;
        }
        if (cold.OrderQueue.Front is { } front && IsSparCombatTaskRow(front.Row)
            && !front.Target.IsNone && table.TryResolveNext(front.Target, out int os))
            return os;
        if (cold.Running is { } run && IsSparCombatTaskRow(run.Row)
            && !run.Target.IsNone && table.TryResolveNext(run.Target, out int rs))
            return rs;
        return -1;
    }

    internal static bool InteriorMatchesBuilding(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        if (string.Equals(a, b, StringComparison.Ordinal)) return true;
        return (b.Length > a.Length + 1 && b[b.Length - a.Length - 1] == ':' && b.EndsWith(a, StringComparison.Ordinal))
            || (a.Length > b.Length + 1 && a[a.Length - b.Length - 1] == ':' && a.EndsWith(b, StringComparison.Ordinal));
    }

    static bool SameRingSpace(IWalkability walk, Vector3 at, Vector3 centre, string? ringInterior) =>
        MathF.Abs(at.Y - centre.Y) <= SparRingSameFloor
        && (ringInterior is null || InteriorMatchesBuilding(walk.InteriorNear(at, 4f), ringInterior));

    bool TryResolveSparRingCentre(World world, string siteId, out Vector3 centre)
    {
        centre = default;
        if (FindSiteOrShell(world, siteId) is not { Complete: true, Destroyed: false, Ruined: false } site)
            return false;
        var pos = site.Position;
        var walk = world.Walkability;
        bool isBuildingShell = RuleRecords.Contains(site.Record);

        if (!isBuildingShell)
        {
            const float MaxFloorLift = 25f;
            if (walk.TryStand(pos.X, pos.Z, pos.Y, out float y) && MathF.Abs(y - pos.Y) <= MaxFloorLift)
            {
                centre = new Vector3(pos.X, y, pos.Z);
                return true;
            }
            // Try offsets around furniture footprint (e.g. training dummy, torch base, campfire, rug).
            ReadOnlySpan<float> propRadii = [14f, 28f, 45f];
            foreach (float r in propRadii)
            {
                for (int k = 0; k < 8; k++)
                {
                    float ang = k * (MathF.PI / 4f);
                    float tx = pos.X + MathF.Cos(ang) * r;
                    float tz = pos.Z + MathF.Sin(ang) * r;
                    if (walk.TryStand(tx, tz, pos.Y, out float oy) && MathF.Abs(oy - pos.Y) <= MaxFloorLift)
                    {
                        centre = new Vector3(tx, oy, tz);
                        return true;
                    }
                }
            }
            return false;
        }

        var childFloors = new List<float>();
        foreach (var child in GetWorldIndex(world).ChildrenOf(site.Id))
        {
            if (child.Complete && !child.Destroyed && !child.Ruined)
                childFloors.Add(child.Position.Y);
        }
        return TryResolveBuildingRingCentre(walk, site.Id, pos, childFloors, out centre);
    }

    internal static bool TryResolveBuildingRingCentre(
        IWalkability walk, string siteId, Vector3 pos, IReadOnlyList<float> childFloorYs, out Vector3 centre)
    {
        // Building shell (outpost building or bought City Property): site.Position is the building's placement/foundation origin, which on raised
        // or sloped buildings (such as Desert Stationhouses, Storm Houses, Watchtowers, and stilt buildings) can sit below or above the interior
        // ground floor and may sit directly under a pillar or stairwell. Probe sorted ascending floor heights from lowest to highest across the
        // footprint so the ground-floor interior is always preferred over upper floors or roof terraces, while rejecting neighboring buildings.
        centre = default;
        const float MinBuildingDrop = 15f;
        const float MaxBuildingLift = 85f;
        var rawY = new List<float>(childFloorYs.Count + 7);
        for (int i = 0; i < childFloorYs.Count; i++)
        {
            float py = childFloorYs[i];
            if (py >= pos.Y - MinBuildingDrop && py <= pos.Y + MaxBuildingLift)
                rawY.Add(py);
        }
        ReadOnlySpan<float> lifts = [-12f, 0f, 12f, 24f, 36f, 48f, 64f];
        for (int i = 0; i < lifts.Length; i++)
            rawY.Add(pos.Y + lifts[i]);
        rawY.Sort();

        var yProbes = new List<float>(rawY.Count);
        for (int i = 0; i < rawY.Count; i++)
            if (yProbes.Count == 0 || rawY[i] - yProbes[^1] >= 3f)
                yProbes.Add(rawY[i]);

        ReadOnlySpan<float> buildingRadii = [0f, 14f, 28f, 45f, 68f, 95f, 125f];
        Vector3? fallback = null;

        for (int yi = 0; yi < yProbes.Count; yi++)
        {
            float probeY = yProbes[yi];
            Vector3? bandBest = null;

            void Check(float tx, float tz)
            {
                if (!walk.TryStand(tx, tz, probeY, out float oy)) return;
                if (oy < pos.Y - MinBuildingDrop || oy > pos.Y + MaxBuildingLift) return;
                var cand = new Vector3(tx, oy, tz);
                string? interior = walk.InteriorNear(cand, 4f);
                if (interior is not null)
                {
                    if (!InteriorMatchesBuilding(interior, siteId)) return;
                    if (bandBest is null || oy < bandBest.Value.Y - 4f)
                        bandBest = cand;
                    return;
                }
                fallback ??= cand;
            }

            foreach (float r in buildingRadii)
            {
                if (r == 0f)
                {
                    Check(pos.X, pos.Z);
                    if (bandBest is { } fast && fast.Y <= probeY + 4f) { centre = fast; return true; }
                    continue;
                }
                for (int k = 0; k < 8; k++)
                {
                    float ang = k * (MathF.PI / 4f);
                    Check(pos.X + MathF.Cos(ang) * r, pos.Z + MathF.Sin(ang) * r);
                    if (bandBest is { } fast && fast.Y <= probeY + 4f) { centre = fast; return true; }
                }
            }

            if (bandBest is { } found)
            {
                centre = found;
                return true;
            }
        }

        if (fallback is { } near) { centre = near; return true; }
        return false;
    }

    static Vector3 RingCorner(World world, Vector3 centre, float radius, Vector2 towards, CharacterCold cold, string? ringInterior = null) =>
        RingCornerCore(world.Walkability, centre, radius, towards, CombatSteering.Radius(cold), ringInterior);

    internal static Vector3 RingCornerCore(
        IWalkability walk, Vector3 centre, float radius, Vector2 towards, float body, string? ringInterior = null)
    {
        float fullReach = radius * 0.55f;
        float tightReach = MathF.Min(fullReach * 0.45f, 22f);
        var first = towards.LengthSquared() > 1e-4f ? Vector2.Normalize(towards) : Vector2.UnitX;
        for (int pass = 0; pass < 2; pass++)
        {
            float reach = pass == 0 ? fullReach : tightReach;
            if (pass == 1 && reach >= fullReach - 1f) break;
            for (int k = 0; k < 16; k++)
            {
                float turn = (k % 8 + 1) / 2 * (k % 2 == 0 ? -1 : 1) * (MathF.PI / 4f);
                var way = Vector2.Transform(first, Matrix3x2.CreateRotation(turn)) * reach;
                var made = walk.Slide(centre, way, body);
                if ((made - way).Length() > 1f) continue;
                if (walk.TryStand(centre.X + way.X, centre.Z + way.Y, centre.Y, out float y)
                    && MathF.Abs(y - centre.Y) <= (k < 8 ? SparRingLevel : SparRingSameFloor))
                {
                    var cand = new Vector3(centre.X + way.X, y, centre.Z + way.Y);
                    if (ringInterior is null || InteriorMatchesBuilding(walk.InteriorNear(cand, 4f), ringInterior))
                        return cand;
                }
            }
        }
        return centre;
    }

    #endregion

    #region Guard Trainee auto-graduation

    void StepTraineeGraduation(World world)
    {
        if (_customJobHolders.Count == 0) return;

        var table = world.Characters;
        List<(ulong ResidentId, CustomJobDef Def, PlayerTown Town, int SkillAvg)>? ready = null;

        foreach (var (rid, jobId) in _customJobHolders)
        {
            if (!_customJobs.TryGetValue(jobId, out var def)) continue;
            if (def.GraduateSkill <= 0 || !def.HasTraineeDuty) continue;
            if (!_residents.TryGetValue(rid, out var res) || res.Town != def.Town) continue;
            if (IsResidentAwayCaptured(world, rid, res.Town)) continue;
            if (FindTown(world, res.Town) is not { } town || IsCityProperty(town)) continue;

            var c = world.LastingIds.Find(new LastingId(rid));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false }, IsImprisoned: false, CarriedBy.IsNone: true, Stats: { } st } cold) continue;
            if (cold.Faction != town.Owner || InLentSquad(cold) || !CanLeaveOrEvict(world, rid)) continue;
            if (cold.InCombat && !IsInActiveSpar(c)) continue;

            float avg = CombatSkillAverage(st[StatsEnumerated.MeleeAttack], st[StatsEnumerated.MeleeDefence]);
            if (!ShouldGraduateTrainee(avg, def.GraduateSkill)) continue;

            ready ??= [];
            ready.Add((rid, def, town, (int)MathF.Floor(avg)));
        }

        if (ready is null) return;

        foreach (var (rid, def, town, avgInt) in ready)
        {
            if (TryGraduateTraineeIntoGuard(world, town, def, rid, avgInt))
                _dirty = true;
        }
    }

    bool TryGraduateTraineeIntoGuard(World world, PlayerTown town, CustomJobDef def, ulong rid, int avgSkill)
    {
        string key = def.Town;
        bool wantPatrol = def.GraduateTarget is GraduationTarget.Either or GraduationTarget.PatrolGuard;
        bool wantGate = def.GraduateTarget is GraduationTarget.Either or GraduationTarget.GateGuard;

        // 1. Try Patrol Guards if allowed and an open slot exists.
        string patrolLine = PatrolGuardLine + key;
        if (wantPatrol && HasOpenPatrolGuardSlot(key) && EligibleForLine(world, key, patrolLine, rid))
        {
            if (GraduateToPatrolGuard(world, town, key, rid, avgSkill))
                return true;
        }

        // 2. Try any open Gate Guard post if allowed.
        if (wantGate)
        {
            var bucket = GetWorldIndex(world).ForTown(town.Number);
            foreach (var gate in bucket.CompleteGates)
            {
                string gline = GateGuardLine + gate.Id;
                if (TownOf(key).HiddenLines.Contains(gline)) continue;
                int cap = EffectiveGatePlaces(key, gate.Id) * (HoursOf(key, gline) == Hours.TwoShifts ? 2 : 1);
                int cur = CountGateGuardsAt(gate.Id);
                if (cur >= cap) continue;
                if (!EligibleForLine(world, key, gline, rid)) continue;
                if (GraduateToGateGuard(world, town, key, gate.Id, rid, avgSkill))
                    return true;
            }
        }

        return false;
    }

    bool HasOpenPatrolGuardSlot(string townKey)
    {
        string patrolLine = PatrolGuardLine + townKey;
        if (TownOf(townKey).HiddenLines.Contains(patrolLine)) return false;
        int cap = EffectivePatrolGuardPlaces(townKey);
        if (cap <= 0) return false;
        int cur = 0;
        foreach (var t in _patrolGuards.Values)
            if (t == townKey) cur++;
        return cur < cap;
    }

    int CountGateGuardsAt(string gateId)
    {
        int n = 0;
        foreach (var gg in _gateGuards.Values)
            if (gg.Gate == gateId) n++;
        return n;
    }

    bool GraduateToPatrolGuard(World world, PlayerTown town, string key, ulong rid, int avgSkill)
    {
        if (!_residents.TryGetValue(rid, out var res)) return false;
        CancelSparForResident(world, rid, "graduated");
        if (!EnlistGuard(world, town, key, rid, gateId: null, automatic: true, silentNews: true))
            return false;
        TownOf(key).Tell(world.GameHours, $"{res.Name} finished combat training (skill {avgSkill}) and joined Town guards");
        Log($"{town.Name}: trainee {res.Name} graduated at skill {avgSkill} -> Town guards");
        return true;
    }

    bool GraduateToGateGuard(World world, PlayerTown town, string key, string gateId, ulong rid, int avgSkill)
    {
        if (!_residents.TryGetValue(rid, out var res)) return false;
        CancelSparForResident(world, rid, "graduated");
        if (!EnlistGuard(world, town, key, rid, gateId: gateId, automatic: true, silentNews: true))
            return false;
        string gateName = world.Buildings.Find(gateId) is { } gs ? EngineHooks.SiteDisplayName(gs) : "gate";
        TownOf(key).Tell(world.GameHours, $"{res.Name} finished combat training (skill {avgSkill}) and joined Gate guards ({gateName})");
        Log($"{town.Name}: trainee {res.Name} graduated at skill {avgSkill} -> Gate guards ({gateName})");
        return true;
    }

    #endregion

    #region Sparring ring options, commands, persistence, and hash

    List<SparRingOption> BuildSparRingOptions(World world, PlayerTown town)
    {
        var list = new List<SparRingOption>();
        var bucket = GetWorldIndex(world).ForTown(town.Number);
        foreach (var site in bucket.CompleteSites)
        {
            if (site.Ruined || site.Dismantling) continue;
            bool isBuilding = RuleRecords.Contains(site.Record);
            bool isTraining = world.Machines.Find(site.Id) is { Data.Function: Meitou.Data.Gameplay.Construction.MachineData.TrainingFunction };
            bool isCosmetic = _cosmeticPosts.Contains(site.Id) || CanBeCosmeticPost(world, site);
            if (!isBuilding && !isTraining && !isCosmetic) continue;

            string baseName = EngineHooks.SiteDisplayName(site);
            string kindTag = isTraining ? "training" : isBuilding ? "building" : "post";
            string where = !string.IsNullOrEmpty(site.Parent) && FindSiteOrShell(world, site.Parent) is { } p
                ? $" in {EngineHooks.SiteDisplayName(p)}"
                : "";
            list.Add(new SparRingOption(site.Id, $"{baseName} ({kindTag}{where})"));
        }
        list.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Label, b.Label));
        return list;
    }

    void ApplySetCustomJobSparOptions(World world, SetCustomJobSparOptions cmd)
    {
        if (!_customJobs.TryGetValue(cmd.JobId, out var def)) return;
        string site = cmd.RingSite ?? "";
        if (site.Length > 0)
        {
            if (FindSiteOrShell(world, site) is not { Complete: true, Destroyed: false, Ruined: false } bsite) return;
            var town = FindTown(world, def.Town);
            if (town is null || TownOf(world, bsite) != town.Number) return;
        }
        def.SparMode = Enum.IsDefined(cmd.Mode) ? cmd.Mode : SparIntensity.LightDrill;
        def.SparRingSite = site;
        def.SparRingSize = Enum.IsDefined(cmd.RingSize) ? cmd.RingSize : SparRingSize.Medium;
        _dirty = true;
        Log($"custom job {def.Id} ({def.Name}): sparring mode={def.SparMode}, ring='{(site.Length > 0 ? site : "free")}', size={def.SparRingSize}");
    }

    void ApplySetCustomJobGraduation(World world, SetCustomJobGraduation cmd)
    {
        if (!_customJobs.TryGetValue(cmd.JobId, out var def)) return;
        if (FindTown(world, def.Town) is { } town && IsCityProperty(town)) return;
        int skill = cmd.Skill <= 0 ? 0 : Math.Clamp(cmd.Skill, 5, 100);
        def.GraduateSkill = skill;
        def.GraduateTarget = Enum.IsDefined(cmd.Target) ? cmd.Target : GraduationTarget.Either;
        _dirty = true;
        Log($"custom job {def.Id} ({def.Name}): graduate skill={(skill == 0 ? "Off" : skill)}, target={def.GraduateTarget}");
    }

    void WriteSparring(BinaryWriter w)
    {
        // Per-custom-job sparring and graduation settings (kept outside CustomJobDef.Write for format 32..50 backward compatibility).
        w.Write(_customJobs.Count);
        foreach (var def in _customJobs.Values)
        {
            w.Write(def.Id);
            w.Write((byte)def.SparMode);
            w.Write(def.SparRingSite);
            w.Write((byte)def.SparRingSize);
            w.Write(def.GraduateSkill);
            w.Write((byte)def.GraduateTarget);
        }

        // Cooldowns so reloads preserve spacing between bouts.
        w.Write(_sparCooldownUntil.Count);
        foreach (var (rid, until) in _sparCooldownUntil)
        {
            w.Write(rid);
            w.Write(until);
        }

        // Per-town gladiator arena rules (Stage 2, format 51).
        w.Write(_towns.Count);
        foreach (var (key, st) in _towns)
        {
            w.Write(key);
            w.Write(st.ArenaRingSite);
            w.Write((byte)st.ArenaRingSize);
            w.Write((byte)st.ArenaLethality);
            w.Write(st.ArenaFreedomWins);
            w.Write((byte)st.ArenaFreedomReward);
            w.Write(st.LastArenaBoutHours);
        }

        // Per-slave opt-in gladiator flag and win counts (Stage 2, format 51).
        w.Write(_slaves.Count);
        foreach (var (sid, rec) in _slaves)
        {
            w.Write(sid);
            w.Write(rec.Gladiator);
            w.Write(rec.ArenaWins);
        }
    }

    void ReadSparring(BinaryReader r)
    {
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            string id = r.ReadString();
            var mode = (SparIntensity)r.ReadByte();
            string ringSite = r.ReadString();
            var ringSize = (SparRingSize)r.ReadByte();
            int gradSkill = r.ReadInt32();
            var gradTarget = (GraduationTarget)r.ReadByte();
            if (_customJobs.TryGetValue(id, out var def))
            {
                def.SparMode = Enum.IsDefined(mode) ? mode : SparIntensity.LightDrill;
                def.SparRingSite = ringSite;
                def.SparRingSize = Enum.IsDefined(ringSize) ? ringSize : SparRingSize.Medium;
                def.GraduateSkill = Math.Clamp(gradSkill, 0, 100);
                def.GraduateTarget = Enum.IsDefined(gradTarget) ? gradTarget : GraduationTarget.Either;
            }
        }

        _sparCooldownUntil.Clear();
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            ulong rid = r.ReadUInt64();
            double until = r.ReadDouble();
            if (rid != 0 && double.IsFinite(until)) _sparCooldownUntil[rid] = until;
        }

        // Guard EOF so any local dev Stage-1-only format-51 save still loads cleanly.
        if (r.BaseStream.Position < r.BaseStream.Length)
        {
            for (int n = r.ReadInt32(); n > 0; n--)
            {
                string key = r.ReadString();
                string ringSite = r.ReadString();
                var ringSize = (SparRingSize)r.ReadByte();
                var lethality = (ArenaLethality)r.ReadByte();
                int freedomWins = r.ReadInt32();
                var reward = (ArenaFreedomReward)r.ReadByte();
                double lastHours = r.ReadDouble();
                if (_towns.TryGetValue(key, out var st))
                {
                    st.ArenaRingSite = ringSite;
                    st.ArenaRingSize = Enum.IsDefined(ringSize) ? ringSize : SparRingSize.Medium;
                    st.ArenaLethality = Enum.IsDefined(lethality) ? lethality : ArenaLethality.SafeKnockout;
                    st.ArenaFreedomWins = freedomWins is 3 or 5 or 10 ? freedomWins : 0;
                    st.ArenaFreedomReward = Enum.IsDefined(reward) ? reward : ArenaFreedomReward.SetFree;
                    st.LastArenaBoutHours = double.IsFinite(lastHours) ? lastHours : double.NaN;
                }
            }
        }

        if (r.BaseStream.Position < r.BaseStream.Length)
        {
            for (int n = r.ReadInt32(); n > 0; n--)
            {
                ulong sid = r.ReadUInt64();
                bool glad = r.ReadBoolean();
                int wins = r.ReadInt32();
                if (_slaves.TryGetValue(sid, out var rec))
                {
                    rec.Gladiator = glad;
                    rec.ArenaWins = Math.Max(0, wins);
                }
            }
        }
    }

    void WriteInstructorRotation(BinaryWriter w)
    {
        w.Write(_lastInstructorDrillHours.Count);
        foreach (var (rid, hours) in _lastInstructorDrillHours)
        {
            w.Write(rid);
            w.Write(hours);
        }
    }

    void ReadInstructorRotation(BinaryReader r)
    {
        _lastInstructorDrillHours.Clear();
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            ulong rid = r.ReadUInt64();
            double hours = r.ReadDouble();
            if (rid != 0 && double.IsFinite(hours)) _lastInstructorDrillHours[rid] = hours;
        }
    }

    void HashSparring(ref StateHasher h)
    {
        h.Add(_sparBouts.Count + 5100);
        foreach (var b in _sparBouts)
        {
            h.Add(b.A.LastingId);
            h.Add(b.B.LastingId);
            h.Add((int)b.Mode + 5101);
            h.Add(b.IsArena ? 5102 : 5103);
            h.Add((int)b.Lethality + 5104);
            h.Add(b.A.Hits);
            h.Add(b.B.Hits);
            h.Add(b.FightingStarted);
            h.Add(b.Finishing);
            h.Add(b.FinishBlows);
            h.Add(b.StartedTick);
            h.Add(b.LastContactTick);
        }
        h.Add(_sparCooldownUntil.Count + 5110);
        foreach (var (rid, until) in _sparCooldownUntil)
        {
            h.Add(rid);
            h.Add((long)(until * 100));
        }
        h.Add(_lastInstructorDrillHours.Count + 5150);
        foreach (var (rid, hours) in _lastInstructorDrillHours)
        {
            h.Add(rid);
            h.Add((long)(hours * 100));
        }
        h.Add(_sparCare.Count + 5120);
        h.Add(_sparPeace.Count + 5130);
        h.Add(_slaves.Count + 5140);
        foreach (var (sid, rec) in _slaves)
        {
            if (!rec.Gladiator && rec.ArenaWins == 0) continue;
            h.Add(sid);
            h.Add(rec.Gladiator ? 5141 : 5142);
            h.Add(rec.ArenaWins + 5145);
        }
    }

    #endregion
}
