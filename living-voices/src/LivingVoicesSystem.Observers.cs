using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;
using Meitou.Simulation.Trading;

namespace LivingVoices;

public sealed partial class LivingVoicesSystem
{
    const long MoodDurationTicks = 3600; // 2 real minutes / ~1 game hour
    const long HealCreditCooldown = 300; // avoid crediting every individual bandage tick
    const long SparWindowTicks = 300; // 10 game seconds
    const long SparCreditCooldownTicks = 3600; // 2 real minutes per sparring pair
    const double HarmGratitudeBlockHours = 12.0; // recent enemy/attacker hits block first-aid gratitude
    const double CarryGratitudeBlockHours = 6.0; // carrying a non-ally captive blocks first-aid gratitude
    const long BountyHandoverMaxTicks = 3600; // max walk window for police-desk hand-over to cage
    const double BountyHandoverFallbackHours = 0.5; // save/load fallback dedup window for bounty hand-over cages

    /// <summary>
    /// Tracks sparring (intentional same-faction melee hits), friendly fire (stray bolts or accidental sweeps),
    /// and shared combat (fighting the same enemy faction builds comradeship).
    /// </summary>
    public void HitResolved(World world, in CombatHit hit)
    {
        var table = world.Characters;
        if (hit.Attacker.IsNone || hit.Victim.IsNone || hit.Attacker == hit.Victim) return;
        if (!table.TryResolveNext(hit.Attacker, out int aSlot) || !table.TryResolveNext(hit.Victim, out int vSlot)) return;
        if (table.Cold(aSlot) is not { } attacker || table.Cold(vSlot) is not { } victim) return;
        if (SquadRegistry.IsAnimal(victim)) return;

        // Cross-faction combat hit (including player-owned animals downing a named NPC): record recent harm so defeating
        // someone and patching them up as a captive or bounty never earns gratitude.
        if (attacker.Faction != victim.Faction
            && (IsPlayed(world, attacker.Faction) || IsPlayed(world, victim.Faction))
            && (IsPlayed(world, victim.Faction) || CanHoldBonds(victim)))
        {
            ulong vLidHarm = world.LastingIds.GetOrGive(hit.Victim).Value;
            _recentHarmByFaction[(vLidHarm, attacker.Faction)] = world.GameHours;
            if (!SquadRegistry.IsAnimal(attacker) && (IsPlayed(world, attacker.Faction) || CanHoldBonds(attacker)))
            {
                ulong aLidHarm = world.LastingIds.GetOrGive(hit.Attacker).Value;
                _recentHarmByCharacter[(vLidHarm, aLidHarm)] = world.GameHours;
            }
        }
        if (SquadRegistry.IsAnimal(attacker)) return;

        if (attacker.Faction == victim.Faction && IsPlayed(world, attacker.Faction))
        {
            ulong aLid = world.LastingIds.GetOrGive(hit.Attacker).Value;
            ulong vLid = world.LastingIds.GetOrGive(hit.Victim).Value;

            // Sparring hits: melee strikes confirmed by SparringMeitou.SparringApi (covers BeatTheCount & SavageBulldog, including team-spar sweeps)
            // or intentional same-faction melee strikes (covers dxseba's Sparring port and other sparring mods; vanilla never targets allies in melee).
            bool recentRealFight = (_recentFight.TryGetValue(aLid, out var arf) && world.Tick - arf.Tick <= SparWindowTicks)
                || (_recentFight.TryGetValue(vLid, out var vrf) && world.Tick - vrf.Tick <= SparWindowTicks);
            bool apiActive = SparringBridge.IsActive;
            bool apiSparHit = hit.Source == CombatHitSource.Melee && apiActive && SparringBridge.IsSparHit(hit.Attacker, hit.Victim);
            bool isSparring = hit.Source == CombatHitSource.Melee
                && (apiSparHit
                    || hit.Intended
                    || (!apiActive && !recentRealFight
                        && ((_recentSpar.TryGetValue(aLid, out var prevA) && prevA.PartnerLid == vLid && world.Tick - prevA.Tick <= SparWindowTicks)
                            || (_recentSpar.TryGetValue(vLid, out var prevV) && prevV.PartnerLid == aLid && world.Tick - prevV.Tick <= SparWindowTicks))));
            if (isSparring)
            {
                HandleSparringHit(world, aLid, attacker, vLid, victim);
                return;
            }

            // Friendly fire (stray bolt or splash sweep).
            _recentSpar.Remove(vLid);
            _recentFriendlyFire[vLid] = world.Tick;
            EnsureProfile(world, aLid, attacker);
            var vProf = EnsureProfile(world, vLid, victim);
            vProf.NoteProvocation(aLid, 45, world.GameHours);

            if (TryGetOrCreateBond(world, vLid, aLid) is { } bond)
            {
                bond.ApplySignal(SignalClass.Costly, dWarmth: -4, dTrust: -6, dRespect: -3, world.GameHours, signalTag: 10, mods: ModsFor(world, vLid, aLid));
                bond.AddMemory(MemoryKind.FriendlyFire, world.GameHours, "", strength: 4);
                if (bond.Trust <= -30)
                    vProf.AcquireScar(FormativeScarKind.BetrayalHardened, CanonicalName(attacker, aLid), world.GameHours);
            }
            if (ChronicleBridge.IsActive && !IsOpenedUnnamed(aLid, attacker) && !IsOpenedUnnamed(vLid, victim))
                ChronicleBridge.RecordNotableEvent(
                    world, _data, "lv_friendly_fire", table.Next[vSlot].Position, victim.StatusTown,
                    attacker.Faction, victim.Faction, importance: 1,
                    $"{DialogueName(attacker, aLid)} hit {DialogueName(victim, vLid)} with friendly fire.",
                    $"ff:{world.Tick}:{aLid}:{vLid}");
            TriggerProtectiveBacklash(world, vLid, aLid, "friendly fire");
            _dirty = true;
            return;
        }

        // Enemy striking a played-faction character: clear any recent sparring state so ambush knockouts or sweeps are never misclassified.
        if (attacker.Faction != victim.Faction && IsPlayed(world, victim.Faction))
        {
            ulong vLid = world.LastingIds.GetOrGive(hit.Victim).Value;
            _recentSpar.Remove(vLid);
            _recentFight[vLid] = (attacker.Faction, world.Tick);
        }

        // Heavy hit on a hostile enemy: personality-gated combat taunt bark (pass victim.Faction directly so opening strikes and faction switches match).
        float totalDamage = hit.Damage.Cut + hit.Damage.Blunt + hit.Damage.Pierce;
        if (totalDamage >= 25f && attacker.Faction != victim.Faction && _data.Relations.IsHostile(attacker.Faction, victim.Faction)
            && (attacker.IsPlayer || victim.IsPlayer))
        {
            TryCombatBark(world, hit.Attacker, aSlot, attacker, DialogueTopic.CombatTaunt,
                enemyName: SquadRegistry.IsAnimal(victim) ? "" : FactionName(victim.Faction),
                subjectIsRobot: victim.Race?.IsRobot ?? false,
                subjectIsFemale: victim.Appearance?.Female == true,
                enemyFaction: SquadRegistry.IsAnimal(victim) ? -1 : victim.Faction,
                targetCold: victim);
        }

        // Player-faction character striking an enemy: credit shared battle with nearby player-faction allies who also fought this enemy faction.
        if (victim.Faction != attacker.Faction && IsPlayed(world, attacker.Faction))
        {
            ulong aLid = world.LastingIds.GetOrGive(hit.Attacker).Value;
            EnsureProfile(world, aLid, attacker);
            _recentFight[aLid] = (victim.Faction, world.Tick);
            if (!SquadRegistry.IsAnimal(victim)) _lastPersonEnemy[aLid] = victim.Faction;
            else _lastPersonEnemy.Remove(aLid);

            var pos = table.Next[aSlot].Position;
            for (int i = 0; i < table.Next.Length; i++)
            {
                if (i == aSlot || !table.Next[i].Alive || table.Cold(i) is not { IsPlayer: true } ally || SquadRegistry.IsAnimal(ally)) continue;
                if (ally.Faction != attacker.Faction) continue;
                if (Vector3.DistanceSquared(pos, table.Next[i].Position) > 200f * 200f) continue;
                ulong allyLid = world.LastingIds.GetOrGive(table.IdOf(i)).Value;
                if (!_recentFight.TryGetValue(allyLid, out var rf) || rf.EnemyFaction != victim.Faction || world.Tick - rf.Tick > 300)
                    continue;
                var pairKey = aLid < allyLid ? (aLid, allyLid) : (allyLid, aLid);
                if (_recentFightCredit.TryGetValue(pairKey, out long prevTick) && world.Tick - prevTick < 3600)
                    continue;
                _recentFightCredit[pairKey] = world.Tick;

                EnsureProfile(world, allyLid, ally);
                if (TryGetOrCreateBond(world, aLid, allyLid) is { } fb1)
                {
                    var mods1 = ModsFor(world, aLid, allyLid);
                    int w1 = (mods1.ObserverCold || mods1.ClashScore >= 2) ? 0 : 1;
                    fb1.ApplySignal(SignalClass.Costly, w1, 1, 2, world.GameHours, graceTrust: 3, signalTag: 11, mods: mods1);
                    fb1.AddMemory(MemoryKind.FoughtTogether, world.GameHours, "", strength: 3);
                }
                if (TryGetOrCreateBond(world, allyLid, aLid) is { } fb2)
                {
                    var mods2 = ModsFor(world, allyLid, aLid);
                    int w2 = (mods2.ObserverCold || mods2.ClashScore >= 2) ? 0 : 1;
                    fb2.ApplySignal(SignalClass.Costly, w2, 1, 2, world.GameHours, graceTrust: 3, signalTag: 11, mods: mods2);
                    fb2.AddMemory(MemoryKind.FoughtTogether, world.GameHours, "", strength: 3);
                }
                _dirty = true;
            }
        }
    }

    /// <summary>
    /// Tracks first-aid healing for named characters (player faction, allies, and neutral named individuals):
    /// finds the nearby treating medic, blocks gratitude when the medic is hostile, recently attacked the patient,
    /// or holds them captive, and otherwise credits Warmth, Trust, Respect, and a SavedMyLife memory.
    /// </summary>
    public void HealthChanged(World world, in HealthChange change)
    {
        if (change.Kind != HealthChangeKind.FirstAid || change.Delta <= 0f) return;
        var table = world.Characters;
        if (!table.TryResolveNext(change.Character, out int pSlot) || table.Cold(pSlot) is not { } patient) return;
        if (SquadRegistry.IsAnimal(patient) || !CanHoldBonds(patient)) return;

        // Find the nearest living non-animal named character explicitly treating this patient nearby.
        bool patientPlayed = IsPlayed(world, patient.Faction);
        var pPos = table.Next[pSlot].Position;
        int medicSlot = -1;
        float bestD2 = 60f * 60f;
        int highWater = table.HighWater;
        for (int i = 0; i < highWater; i++)
        {
            if (i == pSlot || !table.Next[i].Alive) continue;
            if (table.Next[i].Task != (byte)CharacterTask.Treat) continue;
            if (table.Cold(i) is not { } cand || SquadRegistry.IsAnimal(cand)) continue;
            if (!patientPlayed && !IsPlayed(world, cand.Faction)) continue;
            if (cand.TreatTarget != change.Character) continue;
            if (!CanHoldBonds(cand)) continue;
            float d2 = Vector3.DistanceSquared(pPos, table.Next[i].Position);
            if (d2 < bestD2)
            {
                bestD2 = d2;
                medicSlot = i;
            }
        }
        if (medicSlot < 0 || table.Cold(medicSlot) is not { } medic) return;

        ulong pLid = world.LastingIds.GetOrGive(change.Character).Value;
        var medicCid = table.IdOf(medicSlot);
        ulong mLid = world.LastingIds.GetOrGive(medicCid).Value;

        if (ShouldBlockHealGratitude(world, pLid, change.Character, patient, mLid, medicCid, medic)) return;

        if (_recentHealCredit.TryGetValue(pLid, out long last) && world.Tick - last < HealCreditCooldown) return;
        _recentHealCredit[pLid] = world.Tick;

        RememberCharacterIdentity(world, pLid, patient);
        RememberCharacterIdentity(world, mLid, medic);
        var pProf = EnsureProfile(world, pLid, patient);
        var mProf = EnsureProfile(world, mLid, medic);

        if (TryGetOrCreateBond(world, pLid, mLid) is { } bond)
        {
            bond.Acquainted = true;
            if (TryGetOrCreateBond(world, mLid, pLid) is { } medicBond)
                medicBond.Acquainted = true;
            bond.ApplySignal(SignalClass.Costly, dWarmth: 6, dTrust: 8, dRespect: 4, world.GameHours,
                graceWarmth: 12, graceTrust: 14, graceRespect: 6, signalTag: 12, mods: ModsFor(world, pLid, mLid));
            bond.AddMemory(MemoryKind.SavedMyLife, world.GameHours, "", strength: 6);
            // Counter-experience: being patched up by a trusted ally weathers BetrayalHardened rather than deleting it.
            if (bond.EffectiveTrust >= 25)
                pProf.WeatherScar(FormativeScarKind.BetrayalHardened);
            else if (bond.Warmth <= -15)
                pProf.AcquireScar(FormativeScarKind.MercyTouched, CanonicalName(medic, mLid), world.GameHours);
            if (ChronicleBridge.IsActive && !IsOpenedUnnamed(mLid, medic) && !IsOpenedUnnamed(pLid, patient))
                ChronicleBridge.RecordNotableEvent(
                    world, _data, "lv_saved_life", pPos, patient.StatusTown,
                    medic.Faction, patient.Faction, importance: 2,
                    $"{DialogueName(medic, mLid)} patched up {DialogueName(patient, pLid)}.",
                    $"heal:{world.Tick}:{mLid}:{pLid}");
        }
        // Kindness from a warm squadmate thaws the patient a little.
        if (patient.IsPlayer && medic.IsPlayer && mProf.Warmth >= 25) Grow(world, pLid, pSlot, PersonalityGrowth.Axis.Warmth, 25);
        if (mProf.HasTrait(TraitCatalog.SoftHearted)) NoteTraitActed(mLid, TraitCatalog.SoftHearted, steps: 1);
        if (pProf.HasTrait(TraitCatalog.SoftHearted)) NoteTraitActed(pLid, TraitCatalog.SoftHearted, steps: 1);
        if (pProf.HasTrait(TraitCatalog.Deferential)) NoteTraitActed(pLid, TraitCatalog.Deferential, steps: 1);
        _dirty = true;

        // If both patient and medic are awake, out of combat, not playing dead, and speaking, trigger a PatchingUp exchange.
        if (!patient.InCombat && !medic.InCombat
            && patient.Medical is { Dead: false, Incapacitated: false, PlayingDead: false }
            && medic.Medical is { Dead: false, Incapacitated: false, PlayingDead: false }
            && !IsSilentSpeaker(world, patient) && !IsSilentSpeaker(world, medic)
            && (patient.IsPlayer || medic.IsPlayer))
            StartGroupExchange(world, change.Character, pSlot, patient, DialogueTopic.PatchingUp, force: false, primaryListener: medicCid);
    }

    bool ShouldBlockHealGratitude(World world, ulong pLid, CharacterId patientCid, CharacterCold patient, ulong mLid, CharacterId medicCid, CharacterCold medic)
    {
        bool sameFaction = patient.Faction == medic.Faction;
        bool hostile = !sameFaction && (_data.Relations.IsHostile(patient.Faction, medic.Faction) || _data.Relations.IsHostile(medic.Faction, patient.Faction));
        if (hostile) return true;

        bool recentHarm = !sameFaction
            && (HasRecentHarm(pLid, mLid, medic.Faction, world.GameHours)
                || HasRecentHarm(mLid, pLid, patient.Faction, world.GameHours));
        if (recentHarm) return true;

        // Persisted base-game squad grudge memory (Aggressor, TempEnemy, Captor, DefeatedMySquad, KilledMyFriend) survives save/load.
        bool engineGrudge = !sameFaction && HasEngineGrudgeEitherWay(world, patientCid, patient, medicCid, medic, includeCrimeTags: true);
        if (engineGrudge) return true;

        bool allied = !sameFaction && _data.Relations.IsAlly(patient.Faction, medic.Faction);

        bool imprisoned = patient.InSomething == HeldState.Imprisoned || patient.IsImprisoned;
        int cageOwner = imprisoned && !string.IsNullOrEmpty(patient.InWhat)
            ? (world.Fixtures.Find(patient.InWhat)?.Owner ?? -1)
            : -1;
        bool imprisonedByNonAlly = imprisoned && !sameFaction
            && (cageOwner == medic.Faction || patient.SlaveOwner == medic.Faction || !allied);
        if (imprisonedByNonAlly) return true;

        bool enslavedToMedicFaction = !sameFaction
            && ((patient.SlaveState is 1 or 2 && patient.SlaveOwner == medic.Faction)
                || (patient.SlaveState == 1 && patient.SlaveOwner < 0));
        if (enslavedToMedicFaction) return true;

        bool carriedByNonAlly = false;
        if (!sameFaction && !allied)
        {
            if (!patient.CarriedBy.IsNone
                && world.Characters.TryResolveNext(patient.CarriedBy, out int carSlot)
                && world.Characters.Cold(carSlot) is { } curCarrier
                && curCarrier.Faction == medic.Faction)
            {
                carriedByNonAlly = true;
            }
            else if (_activeCarrier.TryGetValue(pLid, out var ac)
                && ((ac.CarrierLid != 0 && ac.CarrierLid == mLid) || ac.CarrierFaction == medic.Faction))
            {
                carriedByNonAlly = true;
            }
            else if (_recentAnyCarrier.TryGetValue(pLid, out var rc)
                && ((rc.CarrierLid != 0 && rc.CarrierLid == mLid) || rc.CarrierFaction == medic.Faction)
                && world.GameHours - rc.GameHours <= CarryGratitudeBlockHours)
            {
                carriedByNonAlly = true;
            }
        }
        if (carriedByNonAlly) return true;

        bool hasCaptivityGrudge = HasCaptivityGrudgeToward(world, pLid, mLid, medic.Faction, sameFaction);

        return ShouldBlockHealGratitudeCore(
            hostile, recentHarm, engineGrudge, imprisonedByNonAlly, enslavedToMedicFaction, carriedByNonAlly, hasCaptivityGrudge);
    }

    /// <summary>
    /// Pure testable decision core for blocking first-aid gratitude when the medic is hostile, recently attacked the
    /// patient, has a persisted engine squad grudge, holds/carries them as a non-ally captive, owns them as a slave
    /// (current or escaped), or has previously caged/turned them in.
    /// </summary>
    internal static bool ShouldBlockHealGratitudeCore(
        bool hostile,
        bool recentHarm,
        bool engineGrudge,
        bool imprisonedByNonAlly,
        bool enslavedToMedicFaction,
        bool carriedByNonAlly,
        bool hasCaptivityGrudge)
        => hostile || recentHarm || engineGrudge || imprisonedByNonAlly || enslavedToMedicFaction || carriedByNonAlly || hasCaptivityGrudge;

    bool HasRecentHarm(ulong victimLid, ulong attackerLid, int attackerFaction, double nowHours)
    {
        if (_recentHarmByCharacter.TryGetValue((victimLid, attackerLid), out double charHour)
            && nowHours - charHour <= HarmGratitudeBlockHours)
            return true;
        if (attackerFaction >= 0
            && _recentHarmByFaction.TryGetValue((victimLid, attackerFaction), out double facHour)
            && nowHours - facHour <= HarmGratitudeBlockHours)
            return true;
        return false;
    }

    bool HasCaptivityGrudgeToward(World world, ulong victimLid, ulong medicLid, int medicFaction, bool sameFaction)
    {
        if (_bonds.TryGetValue((victimLid, medicLid), out var direct)
            && (direct.HasMemory(MemoryKind.CagedMe) || direct.HasMemory(MemoryKind.TurnedInBounty)))
            return true;
        if (sameFaction || medicFaction < 0) return false;
        foreach (var ((obs, tgt), bond) in _bonds)
        {
            if (obs != victimLid) continue;
            if (!bond.HasMemory(MemoryKind.CagedMe) && !bond.HasMemory(MemoryKind.TurnedInBounty)) continue;
            if (CurrentOrKnownFactionOf(world, tgt) == medicFaction) return true;
        }
        return false;
    }

    int CurrentOrKnownFactionOf(World world, ulong lastingId)
    {
        var cid = world.LastingIds.Find(new LastingId(lastingId));
        if (!cid.IsNone && world.Characters.TryResolveNext(cid, out int slot) && world.Characters.Cold(slot) is { } cold)
            return EffectiveFactionOf(world, cold);
        return _knownFaction.TryGetValue(lastingId, out int kf) ? kf : -1;
    }

    void RememberCharacterIdentity(World world, ulong lid, CharacterCold cold)
    {
        if (!string.IsNullOrWhiteSpace(cold.Name))
            _knownNames[lid] = cold.Name;
        int fac = EffectiveFactionOf(world, cold);
        if (fac >= 0) _knownFaction[lid] = fac;
        _knownSex[lid] = ResolveKinSexOf(cold);
        _speciesCache[lid] = ResolveSpeciesOf(cold);
    }

    /// <summary>
    /// Revokes any prior SavedMyLife gratitude <paramref name="victimLid"/> held toward <paramref name="captorLid"/>
    /// (and toward any other member of <paramref name="captorFaction"/> when cross-faction).
    /// </summary>
    internal int RevokeHealGratitudeFromFaction(World world, ulong victimLid, int captorFaction, int victimFaction, ulong captorLid)
    {
        if (victimLid == 0) return 0;
        bool crossFaction = captorFaction >= 0 && captorFaction != victimFaction;
        int revoked = 0;
        _profiles.TryGetValue(victimLid, out var victimProf);

        foreach (var ((obs, tgt), bond) in _bonds)
        {
            if (obs != victimLid) continue;
            bool match = (captorLid != 0 && tgt == captorLid)
                || (crossFaction && CurrentOrKnownFactionOf(world, tgt) == captorFaction);
            if (!match) continue;
            if (!bond.RevokeHealGratitude()) continue;

            revoked++;
            if (victimProf is not null && _knownNames.TryGetValue(tgt, out var tgtName) && !string.IsNullOrWhiteSpace(tgtName))
                victimProf.RemoveScar(FormativeScarKind.MercyTouched, tgtName);
        }

        if (revoked > 0) _dirty = true;
        return revoked;
    }

    void PruneTransientTrackers(World world)
    {
        double nowHours = world.GameHours;
        long nowTick = world.Tick;

        if (_recentHarmByCharacter.Count > 0)
        {
            var drop = new List<(ulong, ulong)>();
            foreach (var (k, h) in _recentHarmByCharacter)
                if (nowHours - h > HarmGratitudeBlockHours) drop.Add(k);
            for (int i = 0; i < drop.Count; i++) _recentHarmByCharacter.Remove(drop[i]);
        }
        if (_recentHarmByFaction.Count > 0)
        {
            var drop = new List<(ulong, int)>();
            foreach (var (k, h) in _recentHarmByFaction)
                if (nowHours - h > HarmGratitudeBlockHours) drop.Add(k);
            for (int i = 0; i < drop.Count; i++) _recentHarmByFaction.Remove(drop[i]);
        }
        if (_recentAnyCarrier.Count > 0)
        {
            var drop = new List<ulong>();
            foreach (var (k, v) in _recentAnyCarrier)
                if (nowHours - v.GameHours > CarryGratitudeBlockHours) drop.Add(k);
            for (int i = 0; i < drop.Count; i++) _recentAnyCarrier.Remove(drop[i]);
        }
        if (_recentBountyTurnIn.Count > 0)
        {
            var drop = new List<ulong>();
            foreach (var (k, v) in _recentBountyTurnIn)
                if (nowTick - v.Tick > BountyHandoverMaxTicks) drop.Add(k);
            for (int i = 0; i < drop.Count; i++) _recentBountyTurnIn.Remove(drop[i]);
        }
    }

    void SeedActiveCarriers(World world)
    {
        var table = world.Characters;
        int highWater = table.HighWater;
        for (int i = 0; i < highWater; i++)
        {
            if (!table.Next[i].Alive || table.Cold(i) is not { Carrying.IsNone: false } carrier || SquadRegistry.IsAnimal(carrier))
                continue;
            if (!table.TryResolveNext(carrier.Carrying, out int vSlot) || table.Cold(vSlot) is not { } carried || SquadRegistry.IsAnimal(carried))
                continue;
            bool relevant = IsPlayed(world, carrier.Faction) || IsPlayed(world, carried.Faction);
            if (!relevant || (!IsPlayed(world, carried.Faction) && !CanHoldBonds(carried))) continue;

            ulong vLid = carried.LastingId.IsNone ? world.LastingIds.GetOrGive(carrier.Carrying).Value : carried.LastingId.Value;
            ulong cLid = (IsPlayed(world, carrier.Faction) || CanHoldBonds(carrier))
                ? (carrier.LastingId.IsNone ? world.LastingIds.GetOrGive(table.IdOf(i)).Value : carrier.LastingId.Value)
                : (carrier.LastingId.IsNone ? 0UL : carrier.LastingId.Value);
            _activeCarrier[vLid] = (cLid, carrier.Faction);
        }
    }

    /// <summary>
    /// Tracks carrying: maintains _activeCarrier and _recentAnyCarrier on pick-up and drop without minting LastingIds for
    /// irrelevant unnamed NPCs, and credits CarriedMeOut when carrying a living same-faction ally out of danger.
    /// </summary>
    public void CarryChanged(World world, in CarryChange change)
    {
        if (change.Carrier.IsNone || change.Carried.IsNone) return;
        var table = world.Characters;
        if (!table.TryResolveNext(change.Carrier, out int cSlot) || !table.TryResolveNext(change.Carried, out int vSlot)) return;
        if (table.Cold(cSlot) is not { } carrier || table.Cold(vSlot) is not { } carried) return;
        if (SquadRegistry.IsAnimal(carrier) || SquadRegistry.IsAnimal(carried)) return;

        bool playedInvolved = IsPlayed(world, carrier.Faction) || IsPlayed(world, carried.Faction);
        ulong existingCarriedLid = carried.LastingId.IsNone ? 0UL : carried.LastingId.Value;
        bool trackedCarried = existingCarriedLid != 0
            && (_activeCarrier.ContainsKey(existingCarriedLid)
                || _recentAnyCarrier.ContainsKey(existingCarriedLid)
                || _recentBountyTurnIn.ContainsKey(existingCarriedLid));
        if (!playedInvolved && !trackedCarried) return;

        bool carriedTrackable = IsPlayed(world, carried.Faction) || CanHoldBonds(carried);
        if (!carriedTrackable && !trackedCarried) return;

        ulong vLid = existingCarriedLid != 0 ? existingCarriedLid : world.LastingIds.GetOrGive(change.Carried).Value;
        ulong cLid = (IsPlayed(world, carrier.Faction) || CanHoldBonds(carrier))
            ? (carrier.LastingId.IsNone ? world.LastingIds.GetOrGive(change.Carrier).Value : carrier.LastingId.Value)
            : (carrier.LastingId.IsNone ? 0UL : carrier.LastingId.Value);

        if (change.PickedUp)
        {
            _activeCarrier[vLid] = (cLid, carrier.Faction);
            _recentAnyCarrier[vLid] = (cLid, carrier.Faction, world.Tick, world.GameHours);
        }
        else
        {
            if (_activeCarrier.TryGetValue(vLid, out var cur) && cur.CarrierFaction == carrier.Faction && (cur.CarrierLid == cLid || cLid == 0))
                _activeCarrier.Remove(vLid);
            _recentAnyCarrier[vLid] = (cLid, carrier.Faction, world.Tick, world.GameHours);
        }

        if (!change.PickedUp) return;
        if (carrier.Faction != carried.Faction || !IsPlayed(world, carrier.Faction)) return;
        if (carried.Medical is not { Dead: false }) return;

        var cProf = EnsureProfile(world, cLid, carrier);
        EnsureProfile(world, vLid, carried);
        _recentCarrier[vLid] = (cLid, world.Tick);
        if (carried.IsPlayer && cProf.Warmth >= 25) Grow(world, vLid, vSlot, PersonalityGrowth.Axis.Warmth, 25);

        if (TryGetOrCreateBond(world, vLid, cLid) is { } bond)
        {
            bond.ApplySignal(SignalClass.Costly, dWarmth: 8, dTrust: 10, dRespect: 6, world.GameHours,
                graceWarmth: 14, graceTrust: 16, graceRespect: 8, signalTag: 13, mods: ModsFor(world, vLid, cLid));
            bond.AddMemory(MemoryKind.CarriedMeOut, world.GameHours, "", strength: 7);
        }
        if (ChronicleBridge.IsActive && !IsOpenedUnnamed(cLid, carrier) && !IsOpenedUnnamed(vLid, carried))
            ChronicleBridge.RecordNotableEvent(
                world, _data, "lv_carried_out", table.Next[vSlot].Position, carried.StatusTown,
                carrier.Faction, carried.Faction, importance: 2,
                $"{DialogueName(carrier, cLid)} carried {DialogueName(carried, vLid)} out of danger.",
                $"carry:{world.Tick}:{cLid}:{vLid}");
        _dirty = true;
    }

    /// <summary>
    /// Tracks knockouts: rattles the victim and nearby allies who saw them go down.
    /// </summary>
    public void KnockoutChanged(World world, in KnockoutChange change)
    {
        if (!change.Unconscious) return;
        var table = world.Characters;
        if (!table.TryResolveNext(change.Character, out int slot) || table.Cold(slot) is not { IsPlayer: true } victim) return;
        if (SquadRegistry.IsAnimal(victim)) return;

        ulong vLid = world.LastingIds.GetOrGive(change.Character).Value;
        var vProf = EnsureProfile(world, vLid, victim);
        bool recentRealFight = (_recentFight.TryGetValue(vLid, out var rf) && world.Tick - rf.Tick <= SparWindowTicks)
            || (_recentFriendlyFire.TryGetValue(vLid, out long ffTick) && world.Tick - ffTick <= SparWindowTicks);
        ulong sparPartnerLid = 0;
        if (!recentRealFight)
        {
            if (_recentSpar.TryGetValue(vLid, out var spar) && world.Tick - spar.Tick <= SparWindowTicks)
                sparPartnerLid = spar.PartnerLid;
            else if (SparringBridge.OpponentOf(change.Character) is { IsNone: false } opp
                && table.TryResolveNext(opp, out int oSlot) && table.Cold(oSlot) is { } oppCold
                && oppCold.Faction == victim.Faction)
                sparPartnerLid = world.LastingIds.GetOrGive(opp).Value;
        }
        if (sparPartnerLid != 0)
        {
            HandleSparringKnockout(world, vLid, vProf, victim, sparPartnerLid);
            return;
        }
        if (victim.InCombat) Grow(world, vLid, slot, PersonalityGrowth.Axis.Pride, -40);
        if (!vProf.HasTrait(TraitCatalog.Stalwart))
        {
            long dur = vProf.HasTrait(TraitCatalog.Cautious) ? MoodDurationTicks * 2 : MoodDurationTicks;
            SetTransientMood(vLid, MoodKind.Rattled, world.Tick + dur);
        }
        else
        {
            NoteTraitActed(vLid, TraitCatalog.Stalwart, steps: 1);
        }

        var pos = table.Next[slot].Position;
        int closestAllySlot = -1;
        float closestD2 = 120f * 120f;
        bool closestIsKin = false;
        for (int i = 0; i < table.Next.Length; i++)
        {
            if (i == slot || !table.Next[i].Alive || table.Cold(i) is not { IsPlayer: true } ally || SquadRegistry.IsAnimal(ally)) continue;
            if (ally.Faction != victim.Faction) continue;
            float d2 = Vector3.DistanceSquared(pos, table.Next[i].Position);
            if (d2 > 220f * 220f) continue;
            ulong aLid = world.LastingIds.GetOrGive(table.IdOf(i)).Value;
            EnsureProfile(world, aLid, ally);
            TryGetOrCreateBond(world, aLid, vLid)?.AddMemory(MemoryKind.SawMeFall, world.GameHours, "", strength: 3);
            _dirty = true;

            if (ally.Medical is { Dead: false, Incapacitated: false } && d2 <= 150f * 150f)
            {
                bool isKin = _kinship.Resolve(aLid, vLid).IsCloseKin
                    || _kinship.GetRomanceStage(aLid, vLid) is RomanceStage.Courting or RomanceStage.Partners or RomanceStage.Spouses;
                if ((isKin && !closestIsKin) || (isKin == closestIsKin && d2 < closestD2))
                {
                    closestIsKin = isKin;
                    closestD2 = d2;
                    closestAllySlot = i;
                }
            }
        }

        if (closestAllySlot >= 0 && table.Cold(closestAllySlot) is { } caller)
        {
            TryCombatBark(
                world,
                table.IdOf(closestAllySlot),
                closestAllySlot,
                caller,
                DialogueTopic.AllyDown,
                subjectName: DialogueName(victim, vLid), subjectIsFemale: victim.Appearance?.Female == true,
                lostLimb: false,
                subjectRank: EffectiveRank(world, victim, vProf),
                subjectLid: vLid,
                subjectIsRobot: victim.Race?.IsRobot ?? false);
        }
    }

    /// <summary>
    /// Tracks limb loss: triggers strong Grim/Rattled mood on the victim and nearby allies.
    /// </summary>
    public void LimbChanged(World world, in LimbChange change)
    {
        if (!change.Lost) return;
        var table = world.Characters;
        if (!table.TryResolveNext(change.Character, out int slot) || table.Cold(slot) is not { IsPlayer: true } victim) return;
        if (SquadRegistry.IsAnimal(victim)) return;

        ulong vLid = world.LastingIds.GetOrGive(change.Character).Value;
        var vProf = EnsureProfile(world, vLid, victim);
        SetTransientMood(vLid, MoodKind.Grim, world.Tick + MoodDurationTicks * 2);
        vProf.AcquireScar(FormativeScarKind.LimbLost, string.IsNullOrWhiteSpace(change.PartName) ? "limb" : change.PartName, world.GameHours);
        if (victim.InCombat) Grow(world, vLid, slot, PersonalityGrowth.Axis.Pride, -40);
        if (_recentFight.TryGetValue(vLid, out var limbEnemy) && world.Tick - limbEnemy.Tick <= 1800 && limbEnemy.EnemyFaction >= 0)
            RecordKinVendettaIfHarmByEnemy(world, vLid, CanonicalName(victim, vLid), limbEnemy.EnemyFaction, VendettaCause.Maimed);

        var pos = table.Next[slot].Position;
        if (ChronicleBridge.IsActive)
        {
            string limbLabel = string.IsNullOrWhiteSpace(change.PartName) ? "limb" : change.PartName;
            ChronicleBridge.RecordNotableEvent(
                world, _data, "lv_lost_limb", pos, victim.StatusTown,
                victim.Faction, victim.Faction, importance: 2,
                $"{DialogueName(victim, vLid)} lost a {limbLabel}.",
                $"limb:{world.Tick}:{vLid}");
        }
        int closestAllySlot = -1;
        float closestD2 = 140f * 140f;
        bool closestIsKin = false;
        for (int i = 0; i < table.Next.Length; i++)
        {
            if (i == slot || !table.Next[i].Alive || table.Cold(i) is not { IsPlayer: true } ally || SquadRegistry.IsAnimal(ally)) continue;
            if (ally.Faction != victim.Faction) continue;
            float d2 = Vector3.DistanceSquared(pos, table.Next[i].Position);
            if (d2 > 220f * 220f) continue;
            ulong aLid = world.LastingIds.GetOrGive(table.IdOf(i)).Value;
            var aProf = EnsureProfile(world, aLid, ally);
            if (!aProf.HasTrait(TraitCatalog.Stalwart))
            {
                long dur = aProf.HasTrait(TraitCatalog.Cautious) ? MoodDurationTicks * 2 : MoodDurationTicks;
                SetTransientMood(aLid, MoodKind.Rattled, world.Tick + dur);
            }
            TryGetOrCreateBond(world, aLid, vLid)?.AddMemory(MemoryKind.SawMeFall, world.GameHours, change.PartName, strength: 6);
            _dirty = true;

            if (ally.Medical is { Dead: false, Incapacitated: false } && d2 <= 150f * 150f)
            {
                bool isKin = _kinship.Resolve(aLid, vLid).IsCloseKin
                    || _kinship.GetRomanceStage(aLid, vLid) is RomanceStage.Courting or RomanceStage.Partners or RomanceStage.Spouses;
                if ((isKin && !closestIsKin) || (isKin == closestIsKin && d2 < closestD2))
                {
                    closestIsKin = isKin;
                    closestD2 = d2;
                    closestAllySlot = i;
                }
            }
        }

        if (closestAllySlot >= 0 && table.Cold(closestAllySlot) is { } caller)
        {
            TryCombatBark(
                world,
                table.IdOf(closestAllySlot),
                closestAllySlot,
                caller,
                DialogueTopic.AllyDown,
                subjectName: DialogueName(victim, vLid), subjectIsFemale: victim.Appearance?.Female == true,
                lostLimb: true,
                subjectRank: EffectiveRank(world, victim, vProf),
                subjectLid: vLid,
                subjectIsRobot: victim.Race?.IsRobot ?? false);
        }
    }

    /// <summary>
    /// Tracks deaths: allies who had warm regard for the deceased feel grief and share a LostMutualFriend memory.
    /// </summary>
    bool AnyBondToward(ulong lid)
    {
        foreach (var (key, _) in _bonds)
            if (key.Target == lid) return true;
        return false;
    }

    public void Died(World world, in CharacterDeath death)
    {
        if (death.Victim.IsNone) return;
        var table = world.Characters;
        if (!table.TryResolveNext(death.Victim, out int slot) || table.Cold(slot) is not { LastingId.IsNone: false } deadCold) return;

        ulong deadLid = deadCold.LastingId.Value;
        string canonicalDeadName = CanonicalName(deadCold, deadLid);
        string spokenDeadName = DialogueName(deadCold, deadLid);
        if (!string.IsNullOrWhiteSpace(deadCold.Name))
            _knownNames[deadLid] = deadCold.Name;
        // Held as fallen: anyone with family or a partner, and anyone somebody holds a bond toward (the window can hide them).
        bool openedUnnamed = IsOpenedUnnamed(deadLid, deadCold);
        if (_kinship.HasAnyKinOrPartnerLink(deadLid) || AnyBondToward(deadLid) || openedUnnamed)
            _kinship.MarkDeceased(deadLid);
        if (!openedUnnamed && _recentFight.TryGetValue(deadLid, out var deathEnemy) && world.Tick - deathEnemy.Tick <= 1800 && deathEnemy.EnemyFaction >= 0)
            RecordKinVendettaIfHarmByEnemy(world, deadLid, canonicalDeadName, deathEnemy.EnemyFaction, VendettaCause.Killed);

        var mourners = new List<(ulong Lid, CharacterId Id, int Slot, CharacterCold Cold)>();
        var mournerSet = new HashSet<ulong>();
        var bereavedKinSet = new HashSet<ulong>();

        // Put surviving close kin and romantic partners first in the mourning queue so they lead the grief exchange.
        var kinRels = _kinship.AllRelativesOf(deadLid);
        for (int ki = 0; ki < kinRels.Count; ki++)
        {
            ulong kLid = kinRels[ki].TargetId;
            var kc = world.LastingIds.Find(new LastingId(kLid));
            if (kc.IsNone || !table.TryResolveNext(kc, out int ks) || !table.Next[ks].Alive || table.Cold(ks) is not { } kcold) continue;
            if (!mournerSet.Add(kLid)) continue;
            bereavedKinSet.Add(kLid);
            SetTransientMood(kLid, MoodKind.Grim, world.Tick + MoodDurationTicks * 5);
            mourners.Add((kLid, kc, ks, kcold));
        }
        foreach (ulong pLid in new[] { _kinship.GetActivePartnerOrSpouse(deadLid), _kinship.GetCourtingTarget(deadLid) })
        {
            if (pLid != 0 && mournerSet.Add(pLid))
            {
                var pc = world.LastingIds.Find(new LastingId(pLid));
                if (!pc.IsNone && table.TryResolveNext(pc, out int ps) && table.Next[ps].Alive && table.Cold(ps) is { } pcold)
                {
                    bereavedKinSet.Add(pLid);
                    SetTransientMood(pLid, MoodKind.Grim, world.Tick + MoodDurationTicks * 5);
                    mourners.Add((pLid, pc, ps, pcold));
                }
            }
        }

        foreach (var ((obs, tgt), bond) in _bonds)
        {
            if (tgt != deadLid || (bond.Warmth < 10 && bond.Trust < 15 && bond.Respect < 20)) continue;
            if (!mournerSet.Add(obs)) continue;
            var oc = world.LastingIds.Find(new LastingId(obs));
            if (oc.IsNone || !table.TryResolveNext(oc, out int os) || !table.Next[os].Alive || table.Cold(os) is not { } ocold) continue;
            SetTransientMood(obs, MoodKind.Grim, world.Tick + MoodDurationTicks * 3);
            mourners.Add((obs, oc, os, ocold));
        }

        // The player's mourners harden (after the walk over the bonds: growth can add bonds of its own).
        foreach (var m in mourners)
            if (m.Cold.IsPlayer) Grow(world, m.Lid, m.Slot, PersonalityGrowth.Axis.Warmth, -50);

        // An unnamed one another mod opened for bonds is missed in silence: no line or memory speaks of them by a generic title.
        if (openedUnnamed)
        {
            _dirty = true;
            return;
        }

        for (int i = 0; i < mourners.Count; i++)
            for (int j = i + 1; j < mourners.Count; j++)
            {
                var memI = bereavedKinSet.Contains(mourners[i].Lid) ? MemoryKind.FallenKin : MemoryKind.LostMutualFriend;
                var memJ = bereavedKinSet.Contains(mourners[j].Lid) ? MemoryKind.FallenKin : MemoryKind.LostMutualFriend;
                TryGetOrCreateBond(world, mourners[i].Lid, mourners[j].Lid)?.AddMemory(memI, world.GameHours, canonicalDeadName, strength: memI == MemoryKind.FallenKin ? 9 : 7);
                TryGetOrCreateBond(world, mourners[j].Lid, mourners[i].Lid)?.AddMemory(memJ, world.GameHours, canonicalDeadName, strength: memJ == MemoryKind.FallenKin ? 9 : 7);
            }

        if (mourners.Count > 0)
        {
            if (ChronicleBridge.IsActive)
            {
                string allyWord = mourners.Count == 1 ? "ally" : "allies";
                ChronicleBridge.RecordNotableEvent(
                    world, _data, "lv_mourning", table.Next[slot].Position, deadCold.StatusTown,
                    deadCold.Faction, deadCold.Faction, importance: 2,
                    $"{spokenDeadName} died, mourned by {mourners.Count} {allyWord}.",
                    $"death:{world.Tick}:{deadLid}");
            }
            StartGroupExchange(world, mourners[0].Id, mourners[0].Slot, mourners[0].Cold, DialogueTopic.Grief, force: false, deadName: spokenDeadName,
                deadIsFemale: deadCold.Appearance?.Female == true);
        }
        _dirty = true;
    }

    /// <summary>
    /// Tracks native bounty payments (both direct cage turn-ins and police-desk hand-overs): revokes prior heal gratitude
    /// toward the claimant's faction, records a TurnedInBounty grudge toward the claimant, and marks the captive so the
    /// immediate or follow-up cage entry is never double-counted as CagedMe.
    /// </summary>
    public void BountyPaid(World world, in BountyPayment payment)
    {
        if (payment.Claimant.IsNone || payment.Target.IsNone || payment.Claimant == payment.Target) return;
        var table = world.Characters;
        if (!table.TryResolveNext(payment.Claimant, out int cSlot) || !table.TryResolveNext(payment.Target, out int tSlot)) return;
        if (table.Cold(cSlot) is not { } claimant || table.Cold(tSlot) is not { } target) return;
        if (SquadRegistry.IsAnimal(claimant) || SquadRegistry.IsAnimal(target)) return;
        if (target.Medical is { Dead: true }) return;
        if (!CanHoldBonds(target)) return;

        ulong tLid = world.LastingIds.GetOrGive(payment.Target).Value;
        ulong cLid = (IsPlayed(world, claimant.Faction) || CanHoldBonds(claimant))
            ? world.LastingIds.GetOrGive(payment.Claimant).Value
            : 0UL;
        _recentBountyTurnIn[tLid] = (cLid, claimant.Faction, payment.PayingFaction, world.Tick);

        RememberCharacterIdentity(world, tLid, target);
        RevokeHealGratitudeFromFaction(world, tLid, claimant.Faction, target.Faction, cLid);

        if (cLid == 0 || !CanHoldBonds(claimant)) return;
        RememberCharacterIdentity(world, cLid, claimant);
        EnsureProfile(world, cLid, claimant);
        var tProf = EnsureProfile(world, tLid, target);
        string payingName = payment.PayingFaction >= 0 ? FactionName(payment.PayingFaction) : "";

        if (TryGetOrCreateBond(world, tLid, cLid) is { } bond)
        {
            bond.Acquainted = true;
            if (TryGetOrCreateBond(world, cLid, tLid) is { } claimBond)
                claimBond.Acquainted = true;
            bond.ApplySignal(SignalClass.Costly, dWarmth: -20, dTrust: -25, dRespect: -8, world.GameHours,
                signalTag: 24, mods: ModsFor(world, tLid, cLid));
            bond.AddMemory(MemoryKind.TurnedInBounty, world.GameHours, payingName, strength: 9);
            if (bond.Trust <= -30)
                tProf.AcquireScar(FormativeScarKind.BetrayalHardened, CanonicalName(claimant, cLid), world.GameHours);
        }
        TriggerProtectiveBacklash(world, tLid, cLid, "turned in for a bounty");
        if (ChronicleBridge.IsActive && !IsOpenedUnnamed(cLid, claimant) && !IsOpenedUnnamed(tLid, target))
            ChronicleBridge.RecordNotableEvent(
                world, _data, "lv_bounty_turned_in", table.Next[tSlot].Position, target.StatusTown,
                claimant.Faction, target.Faction, importance: 2,
                $"{DialogueName(claimant, cLid)} turned {DialogueName(target, tLid)} in for a bounty.",
                $"bounty:{world.Tick}:{cLid}:{tLid}");
        _dirty = true;
    }

    /// <summary>
    /// Pure testable decision helper determining whether a cage entry is the direct or police-desk follow-up to a
    /// bounty turn-in (so direct cage turn-ins and police-chief hand-overs are recorded strictly as TurnedInBounty).
    /// </summary>
    internal static bool IsBountyTurnInFollowUpCageCore(
        bool hasRecentBounty,
        long currentTick,
        long bountyTick,
        int bountyPayingFaction,
        int cageOwner,
        bool hasCarrier,
        int carrierFaction,
        bool hasSavedFallbackMatch)
    {
        if (hasRecentBounty)
        {
            if (currentTick == bountyTick) return true;
            if (currentTick - bountyTick <= BountyHandoverMaxTicks
                && ((cageOwner >= 0 && cageOwner == bountyPayingFaction)
                    || (hasCarrier && carrierFaction == bountyPayingFaction)))
                return true;
        }
        return hasSavedFallbackMatch;
    }

    bool HasRecentTurnedInMemoryForFaction(ulong victimLid, string factionName, double nowHours)
    {
        if (string.IsNullOrEmpty(factionName)) return false;
        foreach (var ((obs, _), bond) in _bonds)
        {
            if (obs != victimLid) continue;
            for (int i = 0; i < bond.Memories.Count; i++)
            {
                var m = bond.Memories[i];
                if (m.Kind == MemoryKind.TurnedInBounty
                    && nowHours - m.GameHours <= BountyHandoverFallbackHours
                    && string.Equals(m.Detail, factionName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Pure testable carrier-resolution order for cage entries:
    /// 1. Engine Imprisonment record (CagingsOf) when present (exact carrier for ArrestSystem / TownDutySystem).
    /// 2. Active carrier (_activeCarrier) when captive.Slot &lt; carrier.Slot fires HeldStateChanged before CarryChanged(drop).
    /// 3. Same-tick dropped carrier (_recentAnyCarrier with Tick == currentTick) when carrier.Slot &lt; captive.Slot;
    ///    never matches earlier drops so self-climbs (FixtureRegistry.GetIn) are never misattributed.
    /// </summary>
    internal static (bool HasCarrier, ulong CarrierLid, int CarrierFaction) ResolveCageCarrierCore(
        ulong captiveLid,
        bool hasEngineImprisonment,
        ulong engineCarrierLid,
        int engineCarrierFaction,
        bool hasActiveCarrier,
        ulong activeCarrierLid,
        int activeCarrierFaction,
        bool hasRecentCarrier,
        ulong recentCarrierLid,
        int recentCarrierFaction,
        long recentCarrierTick,
        long currentTick)
    {
        if (hasEngineImprisonment && engineCarrierLid != captiveLid)
            return (true, engineCarrierLid, engineCarrierFaction);
        if (hasActiveCarrier && activeCarrierLid != captiveLid)
            return (true, activeCarrierLid, activeCarrierFaction);
        if (hasRecentCarrier && recentCarrierLid != captiveLid && recentCarrierTick == currentTick)
            return (true, recentCarrierLid, recentCarrierFaction);
        return (false, 0UL, -1);
    }

    /// <summary>
    /// Tracks entering a bed (PutMeToBed), leaving a cage (FreedFromCage), and entering a cage (CagedMe, with
    /// heal-gratitude revocation and bounty turn-in deduplication).
    /// </summary>
    public void HeldStateChanged(World world, in HeldStateChange change)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(change.Character, out int slot) || table.Cold(slot) is not { } target) return;
        if (SquadRegistry.IsAnimal(target)) return;

        if (change.After == HeldState.Bed && change.Before != HeldState.Bed)
        {
            if (!target.IsPlayer) return;
            ulong tLid = world.LastingIds.GetOrGive(change.Character).Value;
            ulong helperLid = 0;
            if (change.Cause == HeldCause.LaidIn && !change.By.IsNone && change.By != change.Character
                && table.TryResolveNext(change.By, out int bySlot) && table.Cold(bySlot) is { } byCold
                && byCold.Faction == target.Faction && !SquadRegistry.IsAnimal(byCold))
            {
                helperLid = world.LastingIds.GetOrGive(change.By).Value;
                _recentCarrier.Remove(tLid);
            }
            else if (_recentCarrier.TryGetValue(tLid, out var rc) && rc.CarrierLid != tLid && world.Tick - rc.Tick <= 360)
            {
                helperLid = rc.CarrierLid;
                _recentCarrier.Remove(tLid);
            }
            if (helperLid != 0)
            {
                EnsureProfile(world, tLid, target);
                if (TryGetOrCreateBond(world, tLid, helperLid) is { } bond)
                {
                    bond.ApplySignal(SignalClass.Costly, dWarmth: 5, dTrust: 6, dRespect: 3, world.GameHours,
                        graceWarmth: 8, graceTrust: 10, graceRespect: 4, signalTag: 19, mods: ModsFor(world, tLid, helperLid));
                    bond.AddMemory(MemoryKind.PutMeToBed, world.GameHours, "", strength: 5);
                }
                _dirty = true;
            }
            return;
        }

        if (change.Before == HeldState.Imprisoned && change.After == HeldState.None)
        {
            if (!target.LastingId.IsNone) _recentBountyTurnIn.Remove(target.LastingId.Value);
            if (!target.IsPlayer) return;
            ulong tLid = world.LastingIds.GetOrGive(change.Character).Value;
            var pos = table.Next[slot].Position;

            int helperSlot = -1;
            if (change.Cause is HeldCause.Released or HeldCause.Lifted or HeldCause.Bought && !change.By.IsNone && change.By != change.Character
                && table.TryResolveNext(change.By, out int bySlot) && table.Next[bySlot].Alive
                && table.Cold(bySlot) is { IsPlayer: true } byHelper && !SquadRegistry.IsAnimal(byHelper)
                && byHelper.Faction == target.Faction)
            {
                helperSlot = bySlot;
            }
            else if (change.Cause == HeldCause.Other && change.By.IsNone)
            {
                int highWater = table.HighWater;
                for (int i = 0; i < highWater; i++)
                {
                    if (i == slot || !table.Next[i].Alive || table.Cold(i) is not { IsPlayer: true } cand || SquadRegistry.IsAnimal(cand)) continue;
                    if (cand.Faction != target.Faction) continue;
                    if (Vector3.DistanceSquared(pos, table.Next[i].Position) > 70f * 70f) continue;
                    helperSlot = i;
                    break;
                }
            }

            if (helperSlot >= 0 && table.Cold(helperSlot) is { } helper)
            {
                ulong hLid = world.LastingIds.GetOrGive(table.IdOf(helperSlot)).Value;
                EnsureProfile(world, tLid, target);
                EnsureProfile(world, hLid, helper);
                if (TryGetOrCreateBond(world, tLid, hLid) is { } bond)
                {
                    bond.ApplySignal(SignalClass.Costly, dWarmth: 10, dTrust: 12, dRespect: 8, world.GameHours,
                        graceWarmth: 18, graceTrust: 20, graceRespect: 10, signalTag: 14, mods: ModsFor(world, tLid, hLid));
                    bond.AddMemory(MemoryKind.FreedFromCage, world.GameHours, "", strength: 8);
                }
                if (ChronicleBridge.IsActive)
                    ChronicleBridge.RecordNotableEvent(
                        world, _data, "lv_freed_cage", pos, target.StatusTown,
                        helper.Faction, target.Faction, importance: 2,
                        $"{DialogueName(helper, hLid)} freed {DialogueName(target, tLid)} from a cage.",
                        $"cage:{world.Tick}:{hLid}:{tLid}");
                _dirty = true;
            }
            return;
        }

        if (change.After == HeldState.Imprisoned && change.Before != HeldState.Imprisoned)
        {
            if (target.Medical is { Dead: true }) return;
            if (!CanHoldBonds(target)) return;

            ulong tLid = target.LastingId.IsNone ? 0UL : target.LastingId.Value;
            int cageOwner = !string.IsNullOrEmpty(change.Fixture)
                ? (world.Fixtures.Find(change.Fixture)?.Owner ?? -1)
                : -1;

            bool hasEngineImp = false;
            ulong engineCarrierLid = 0;
            int engineCarrierFaction = -1;
            CharacterId engineCarrierCid = CharacterId.None;
            var cagings = world.Fixtures.CagingsOf(world.Tick);
            for (int i = 0; i < cagings.Count; i++)
            {
                var imp = cagings[i];
                if (imp.Captive != change.Character || imp.Carrier.IsNone) continue;
                if (table.TryResolveNext(imp.Carrier, out int ecSlot) && table.Cold(ecSlot) is { } ecCold && !SquadRegistry.IsAnimal(ecCold))
                {
                    hasEngineImp = true;
                    engineCarrierCid = imp.Carrier;
                    engineCarrierFaction = ecCold.Faction;
                    engineCarrierLid = (IsPlayed(world, ecCold.Faction) || CanHoldBonds(ecCold))
                        ? (ecCold.LastingId.IsNone ? world.LastingIds.GetOrGive(imp.Carrier).Value : ecCold.LastingId.Value)
                        : (ecCold.LastingId.IsNone ? 0UL : ecCold.LastingId.Value);
                }
                break;
            }

            (ulong CarrierLid, int CarrierFaction) activeInfo = default;
            bool hasActive = tLid != 0 && _activeCarrier.TryGetValue(tLid, out activeInfo);
            (ulong CarrierLid, int CarrierFaction, long Tick, double GameHours) recentInfo = default;
            bool hasRecent = tLid != 0 && _recentAnyCarrier.TryGetValue(tLid, out recentInfo);
            var (hasCarrier, carrierLid, carrierFaction) = ResolveCageCarrierCore(
                tLid,
                hasEngineImp, engineCarrierLid, engineCarrierFaction,
                hasActive, activeInfo.CarrierLid, activeInfo.CarrierFaction,
                hasRecent, recentInfo.CarrierLid, recentInfo.CarrierFaction, recentInfo.Tick,
                world.Tick);

            if (hasActive && target.CarriedBy.IsNone)
                _activeCarrier.Remove(tLid);

            (ulong ClaimantLid, int ClaimantFaction, int PayingFaction, long Tick) rb = default;
            bool hasRecentBounty = tLid != 0 && _recentBountyTurnIn.TryGetValue(tLid, out rb);
            bool savedFallback = tLid != 0 && cageOwner >= 0 && !IsPlayed(world, cageOwner)
                && HasRecentTurnedInMemoryForFaction(tLid, FactionName(cageOwner), world.GameHours);
            if (IsBountyTurnInFollowUpCageCore(
                hasRecentBounty, world.Tick, rb.Tick, rb.PayingFaction,
                cageOwner, hasCarrier, carrierFaction, savedFallback))
            {
                if (tLid != 0) _recentBountyTurnIn.Remove(tLid);
                return;
            }

            if (!hasCarrier) return;
            if (!IsPlayed(world, target.Faction) && !IsPlayed(world, carrierFaction)) return;

            if (tLid == 0) tLid = world.LastingIds.GetOrGive(change.Character).Value;
            RememberCharacterIdentity(world, tLid, target);
            RevokeHealGratitudeFromFaction(world, tLid, carrierFaction, target.Faction, carrierLid);

            CharacterId captorCid = !engineCarrierCid.IsNone
                ? engineCarrierCid
                : (carrierLid != 0 ? world.LastingIds.Find(new LastingId(carrierLid)) : CharacterId.None);
            if (captorCid.IsNone || !table.TryResolveNext(captorCid, out int capSlot) || table.Cold(capSlot) is not { } captor)
                return;
            if (SquadRegistry.IsAnimal(captor) || !CanHoldBonds(captor)) return;

            if (carrierLid == 0) carrierLid = world.LastingIds.GetOrGive(captorCid).Value;
            RememberCharacterIdentity(world, carrierLid, captor);
            EnsureProfile(world, carrierLid, captor);
            var tProf = EnsureProfile(world, tLid, target);
            if (TryGetOrCreateBond(world, tLid, carrierLid) is { } bond)
            {
                bond.Acquainted = true;
                if (TryGetOrCreateBond(world, carrierLid, tLid) is { } capBond)
                    capBond.Acquainted = true;
                bond.ApplySignal(SignalClass.Costly, dWarmth: -18, dTrust: -22, dRespect: -6, world.GameHours,
                    signalTag: 25, mods: ModsFor(world, tLid, carrierLid));
                bond.AddMemory(MemoryKind.CagedMe, world.GameHours, "", strength: 8);
                if (bond.Trust <= -30)
                    tProf.AcquireScar(FormativeScarKind.BetrayalHardened, CanonicalName(captor, carrierLid), world.GameHours);
            }
            TriggerProtectiveBacklash(world, tLid, carrierLid, "locked in a cage");
            if (ChronicleBridge.IsActive && !IsOpenedUnnamed(carrierLid, captor) && !IsOpenedUnnamed(tLid, target))
                ChronicleBridge.RecordNotableEvent(
                    world, _data, "lv_caged", table.Next[slot].Position, target.StatusTown,
                    captor.Faction, target.Faction, importance: 2,
                    $"{DialogueName(captor, carrierLid)} locked {DialogueName(target, tLid)} in a cage.",
                    $"caged:{world.Tick}:{carrierLid}:{tLid}");
            _dirty = true;
        }
    }

    /// <summary>
    /// Pure testable decision gate for whether a witnessed crime should trigger a civilized <see cref="DialogueTopic.CrimeReaction"/>
    /// spoken exchange (never mid-combat, never with downed/playing-dead or silent/feral characters, never with enemies,
    /// bandits, or lawless NPCs, and never for wilderness violence outside settled towns).
    /// </summary>
    internal static bool ShouldAllowCrimeReactionCore(
        bool eitherPlayed,
        bool witnessInCombat,
        bool culpritInCombat,
        bool witnessDownOrPlayingDead,
        bool culpritDownOrPlayingDead,
        bool witnessSilent,
        bool culpritSilent,
        bool hostileOrEnemy,
        bool witnessIsBanditOrLawlessNpc,
        bool culpritIsBanditOrLawlessNpc,
        bool isViolentCrime,
        bool inSettledTown)
    {
        if (!eitherPlayed) return false;
        if (witnessInCombat || culpritInCombat) return false;
        if (witnessDownOrPlayingDead || culpritDownOrPlayingDead) return false;
        if (witnessSilent || culpritSilent) return false;
        if (hostileOrEnemy) return false;
        if (witnessIsBanditOrLawlessNpc || culpritIsBanditOrLawlessNpc) return false;
        if (isViolentCrime && !inSettledTown) return false;
        return true;
    }

    /// <summary>
    /// Tracks witnessed crimes: witnesses lose Trust and Respect toward the culprit and may voice a CrimeReaction.
    /// </summary>
    public void CrimeNoted(World world, in CrimeEvent crime)
    {
        if (crime.Kind != CrimeEventKind.Witnessed || crime.Witness.IsNone || crime.Culprit.IsNone || crime.Witness == crime.Culprit)
            return;
        var table = world.Characters;
        if (!table.TryResolveNext(crime.Witness, out int wSlot) || !table.TryResolveNext(crime.Culprit, out int cSlot)) return;
        if (table.Cold(wSlot) is not { } witness || table.Cold(cSlot) is not { } culprit) return;
        if (SquadRegistry.IsAnimal(witness) || SquadRegistry.IsAnimal(culprit)) return;

        bool eitherPlayed = IsPlayed(world, witness.Faction) || IsPlayed(world, culprit.Faction);
        if (!eitherPlayed) return;

        ulong existingWLid = witness.LastingId.IsNone ? 0UL : witness.LastingId.Value;
        ulong existingCLid = culprit.LastingId.IsNone ? 0UL : culprit.LastingId.Value;
        bool witnessSilent = IsSilentSpeaker(world, witness);
        bool culpritSilent = IsSilentSpeaker(world, culprit);
        bool witnessBandit = IsBanditNpc(world, witness);
        bool culpritBandit = IsBanditNpc(world, culprit);
        bool hostileOrEnemy = AreEnemiesOrHostile(world, crime.Witness, witness, existingWLid, crime.Culprit, culprit, existingCLid);

        if (hostileOrEnemy || witnessBandit || culpritBandit || witnessSilent || culpritSilent)
            return;

        bool witnessDown = witness.Medical is not { Dead: false, Incapacitated: false, PlayingDead: false };
        bool culpritDown = culprit.Medical is not { Dead: false, Incapacitated: false, PlayingDead: false };
        var spokenCrime = DialogueTokens.KindOf(crime.Code);
        bool isViolent = spokenCrime is SpokenCrime.Assault or SpokenCrime.Murder or SpokenCrime.AttackingNoble;
        bool inSettledTown = IsInSettledTown(world, wSlot, witness) || IsInSettledTown(world, cSlot, culprit);
        bool allowSpeech = ShouldAllowCrimeReactionCore(
            eitherPlayed,
            witness.InCombat,
            culprit.InCombat,
            witnessDown,
            culpritDown,
            witnessSilent,
            culpritSilent,
            hostileOrEnemy,
            witnessBandit,
            culpritBandit,
            isViolent,
            inSettledTown);

        bool bothNamed = IsNamedIndividual(witness) && IsNamedIndividual(culprit);
        if (!(CanHoldBonds(witness) && CanHoldBonds(culprit)) && !allowSpeech) return;

        ulong wLid = world.LastingIds.GetOrGive(crime.Witness).Value;
        ulong cLid = world.LastingIds.GetOrGive(crime.Culprit).Value;
        var wProf = EnsureProfile(world, wLid, witness);
        EnsureProfile(world, cLid, culprit);

        int dw = -8, dt = -15, dr = -10;
        if (wProf.HasTrait(TraitCatalog.Corrupt))
        {
            dw = -2; dt = -4; dr = 0; // Corrupt characters shrug off minor crimes without Respect loss.
        }
        else if (wProf.HasTrait(TraitCatalog.Upright) || wProf.HasTrait(TraitCatalog.Snitch))
        {
            dw = -12; dt = -20; dr = -14;
            if (wProf.HasTrait(TraitCatalog.Upright)) NoteTraitActed(wLid, TraitCatalog.Upright, steps: 1);
            if (wProf.HasTrait(TraitCatalog.Snitch)) NoteTraitActed(wLid, TraitCatalog.Snitch, steps: 1);
        }

        if (TryGetOrCreateBond(world, wLid, cLid) is { } bond)
        {
            bond.ApplySignal(SignalClass.Costly, dWarmth: dw, dTrust: dt, dRespect: dr, world.GameHours, signalTag: 15, mods: ModsFor(world, wLid, cLid));
            bond.AddMemory(MemoryKind.WitnessedCrime, world.GameHours, crime.Code.ToString(), strength: 6);
        }
        if (ChronicleBridge.IsActive && bothNamed)
            ChronicleBridge.RecordNotableEvent(
                world, _data, "lv_witnessed_crime", table.Next[wSlot].Position, witness.StatusTown,
                witness.Faction, culprit.Faction, importance: 1,
                $"{DialogueName(witness, wLid)} caught {DialogueName(culprit, cLid)} committing a crime ({crime.Code}).",
                $"crime:{world.Tick}:{wLid}:{cLid}");

        // Gossip witnesses spread a mild distrust ripple to nearby allies in earshot.
        if (wProf.HasTrait(TraitCatalog.Gossip) && CanHoldBonds(culprit))
        {
            NoteTraitActed(wLid, TraitCatalog.Gossip, steps: 1);
            var wPos = table.Next[wSlot].Position;
            for (int i = 0; i < table.Next.Length; i++)
            {
                if (i == wSlot || i == cSlot || !table.Next[i].Alive || table.Cold(i) is not { IsPlayer: true } listener || SquadRegistry.IsAnimal(listener))
                    continue;
                if (Vector3.DistanceSquared(wPos, table.Next[i].Position) > 140f * 140f) continue;
                ulong lLid = world.LastingIds.GetOrGive(table.IdOf(i)).Value;
                if (lLid == wLid || lLid == cLid) continue;
                EnsureProfile(world, lLid, listener);
                TryGetOrCreateBond(world, lLid, cLid)?.ApplySignal(SignalClass.Cheap, dWarmth: -2, dTrust: -3, dRespect: -1, world.GameHours, signalTag: 18, mods: ModsFor(world, lLid, cLid));
            }
        }
        _dirty = true;

        if (allowSpeech)
        {
            StartGroupExchange(world, crime.Witness, wSlot, witness, DialogueTopic.CrimeReaction, force: false, primaryListener: crime.Culprit,
                crime: spokenCrime);
        }
    }

    /// <summary>
    /// Tracks trades between characters: nudges Warmth/Trust slightly and records TradedTogether.
    /// </summary>
    public void Traded(World world, in TradeSale sale)
    {
        if (sale.Buyback || sale.Buyer.Character.IsNone || sale.Seller.Character.IsNone || sale.Buyer.Character == sale.Seller.Character)
            return;
        var table = world.Characters;
        if (!table.TryResolveNext(sale.Buyer.Character, out int bSlot) || !table.TryResolveNext(sale.Seller.Character, out int sSlot)) return;
        if (table.Cold(bSlot) is not { } buyer || table.Cold(sSlot) is not { } seller) return;
        if (SquadRegistry.IsAnimal(buyer) || SquadRegistry.IsAnimal(seller)) return;

        ulong bLid = world.LastingIds.GetOrGive(sale.Buyer.Character).Value;
        ulong sLid = world.LastingIds.GetOrGive(sale.Seller.Character).Value;
        if (TryGetOrCreateBond(world, bLid, sLid) is not { } tb1 || TryGetOrCreateBond(world, sLid, bLid) is not { } tb2)
            return;
        EnsureProfile(world, bLid, buyer);
        EnsureProfile(world, sLid, seller);

        tb1.ApplySignal(SignalClass.Cheap, 1, 1, 0, world.GameHours, signalTag: 1, mods: ModsFor(world, bLid, sLid));
        tb1.AddMemory(MemoryKind.TradedTogether, world.GameHours, "", strength: 1);
        tb2.ApplySignal(SignalClass.Cheap, 1, 1, 0, world.GameHours, signalTag: 1, mods: ModsFor(world, sLid, bLid));
        tb2.AddMemory(MemoryKind.TradedTogether, world.GameHours, "", strength: 1);
        _dirty = true;
    }

    /// <summary>
    /// Tracks new recruits joining the player's faction: profiles them and seeds initial RecruitedTogether memories with nearby squadmates.
    /// </summary>
    public void RecruitChanged(World world, in RecruitChange change)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(change.Character, out int slot) || table.Cold(slot) is not { } recruit || SquadRegistry.IsAnimal(recruit))
            return;

        if (!change.Joined)
        {
            if (recruit.Medical is { Dead: true }) return;
            ulong depLid = world.LastingIds.GetOrGive(change.Character).Value;
            string depName = CanonicalName(recruit, depLid);
            if (!string.IsNullOrWhiteSpace(recruit.Name))
            {
                _knownNames[depLid] = depName;
                _knownSex[depLid] = ResolveKinSexOf(recruit);
                RecordPersonDeparted(world, depLid, depName, departedFaction: recruit.Faction);
            }
            return;
        }

        ulong rLid = world.LastingIds.GetOrGive(change.Character).Value;
        if (_openedForBonds.Remove(rLid)) _dirty = true;
        EnsureProfile(world, rLid, recruit);
        SetTransientMood(rLid, MoodKind.Buoyant, world.Tick + MoodDurationTicks);

        var pos = table.Next[slot].Position;
        for (int i = 0; i < table.Next.Length; i++)
        {
            if (i == slot || !table.Next[i].Alive || table.Cold(i) is not { IsPlayer: true } mate || SquadRegistry.IsAnimal(mate)) continue;
            if (mate.Faction != recruit.Faction) continue;
            if (Vector3.DistanceSquared(pos, table.Next[i].Position) > 150f * 150f) continue;
            ulong mLid = world.LastingIds.GetOrGive(table.IdOf(i)).Value;
            var mProf = EnsureProfile(world, mLid, mate);
            int welcomeBonus = (mProf.HasTrait(TraitCatalog.Recruiter) || mProf.HasTrait(TraitCatalog.FastFriend)) ? 3 : 0;
            if (mProf.HasTrait(TraitCatalog.Recruiter)) NoteTraitActed(mLid, TraitCatalog.Recruiter, steps: 1);
            if (mProf.HasTrait(TraitCatalog.FastFriend)) NoteTraitActed(mLid, TraitCatalog.FastFriend, steps: 1);

            if (TryGetOrCreateBond(world, rLid, mLid) is { } rb1)
            {
                var mods1 = ModsFor(world, rLid, mLid);
                int rw1 = mods1.ClashScore >= 2 ? -2 : (mods1.ObserverCold || mods1.Loner || mods1.Paranoid || mods1.Cynical ? 0 : 2 + welcomeBonus);
                int rt1 = mods1.ClashScore >= 2 ? -1 : 1;
                rb1.ApplySignal(SignalClass.Costly, rw1, rt1, mods1.ClashScore >= 2 ? 0 : 1, world.GameHours, graceWarmth: rw1 > 0 ? 4 : 0, signalTag: 16, mods: mods1);
                rb1.AddMemory(MemoryKind.RecruitedTogether, world.GameHours, "", strength: 3);
            }
            if (TryGetOrCreateBond(world, mLid, rLid) is { } rb2)
            {
                var mods2 = ModsFor(world, mLid, rLid);
                int rw2 = mods2.ClashScore >= 2 ? -2 : (mods2.ObserverCold || mods2.Loner || mods2.Paranoid || mods2.Cynical ? 0 : 2 + welcomeBonus);
                int rt2 = mods2.ClashScore >= 2 ? -1 : 1;
                rb2.ApplySignal(SignalClass.Costly, rw2, rt2, mods2.ClashScore >= 2 ? 0 : 1, world.GameHours, graceWarmth: rw2 > 0 ? 4 : 0, signalTag: 16, mods: mods2);
                rb2.AddMemory(MemoryKind.RecruitedTogether, world.GameHours, "", strength: 3);
            }
        }
        _dirty = true;
    }

    /// <summary>
    /// Handles an intentional same-faction melee strike from a sparring mod: skips friendly-fire penalties and applies a
    /// personality-driven respect and warmth signal on a pair cooldown.
    /// </summary>
    void HandleSparringHit(World world, ulong aLid, CharacterCold attacker, ulong vLid, CharacterCold victim)
    {
        _recentSpar[aLid] = (vLid, world.Tick);
        _recentSpar[vLid] = (aLid, world.Tick);

        var pairKey = aLid < vLid ? (aLid, vLid) : (vLid, aLid);
        if (_recentSparCredit.TryGetValue(pairKey, out long prevTick) && world.Tick - prevTick < SparCreditCooldownTicks)
            return;
        _recentSparCredit[pairKey] = world.Tick;

        var aProf = EnsureProfile(world, aLid, attacker);
        var vProf = EnsureProfile(world, vLid, victim);

        if (TryGetOrCreateBond(world, vLid, aLid) is { } vBond)
        {
            var vMods = ModsFor(world, vLid, aLid);
            var (dw, dr, gw, gr) = SparringSignalFor(vProf, victim.Personality, in vMods, wasVictim: true);
            if (dw != 0 || dr != 0 || gw != 0 || gr != 0)
                vBond.ApplySignal(SignalClass.Costly, dWarmth: dw, dTrust: 0, dRespect: dr, world.GameHours,
                    graceWarmth: gw, graceRespect: gr, signalTag: 22, mods: vMods);
        }

        if (TryGetOrCreateBond(world, aLid, vLid) is { } aBond)
        {
            var aMods = ModsFor(world, aLid, vLid);
            var (dw, dr, gw, gr) = SparringSignalFor(aProf, attacker.Personality, in aMods, wasVictim: false);
            if (dw != 0 || dr != 0 || gw != 0 || gr != 0)
                aBond.ApplySignal(SignalClass.Costly, dWarmth: dw, dTrust: 0, dRespect: dr, world.GameHours,
                    graceWarmth: gw, graceRespect: gr, signalTag: 22, mods: aMods);
        }

        if (aProf.HasTrait(TraitCatalog.Stalwart)) NoteTraitActed(aLid, TraitCatalog.Stalwart, steps: 1);
        if (vProf.HasTrait(TraitCatalog.Stalwart)) NoteTraitActed(vLid, TraitCatalog.Stalwart, steps: 1);
        if (aProf.HasTrait(TraitCatalog.Hardy)) NoteTraitActed(aLid, TraitCatalog.Hardy, steps: 1);
        if (vProf.HasTrait(TraitCatalog.Hardy)) NoteTraitActed(vLid, TraitCatalog.Hardy, steps: 1);
        _dirty = true;
    }

    /// <summary>
    /// Handles a knockout that immediately followed a sparring exchange: avoids battle trauma and Rattled mood,
    /// applying a personality-appropriate sparring reaction toward the sparring partner instead.
    /// </summary>
    void HandleSparringKnockout(World world, ulong vLid, PersonalityProfile vProf, CharacterCold victim, ulong partnerLid)
    {
        if (partnerLid == 0 || partnerLid == vLid) return;
        if (TryGetOrCreateBond(world, vLid, partnerLid) is not { } bond) return;

        var mods = ModsFor(world, vLid, partnerLid);
        var (dw, dr, gw, gr) = SparringKnockoutSignalFor(vProf, victim.Personality, in mods);
        if (dw != 0 || dr != 0 || gw != 0 || gr != 0)
        {
            bond.ApplySignal(SignalClass.Costly, dWarmth: dw, dTrust: 0, dRespect: dr, world.GameHours,
                graceWarmth: gw, graceRespect: gr, signalTag: 23, mods: mods);
            _dirty = true;
        }
    }

    /// <summary>
    /// Computes directional bond adjustments for one participant in a sparring exchange based on stock personality,
    /// traits, temperament axes, and whether they were struck or landed the blow. Never destroys permanent trust.
    /// </summary>
    internal static (int dWarmth, int dRespect, int graceWarmth, int graceRespect) SparringSignalFor(
        PersonalityProfile self, int stockPersonality, in SocialSignalModifiers mods, bool wasVictim)
    {
        bool eager = stockPersonality is StockPersonality.Brave or StockPersonality.Honorable
            || self.HasTrait(TraitCatalog.Stalwart)
            || self.HasTrait(TraitCatalog.Hardy)
            || self.HasTrait(TraitCatalog.Workhorse)
            || self.Boldness >= 20;

        bool reluctant = stockPersonality is StockPersonality.Fearful or StockPersonality.Kind
            || self.HasTrait(TraitCatalog.Cautious)
            || self.HasTrait(TraitCatalog.SoftHearted)
            || self.HasTrait(TraitCatalog.Peacemaker)
            || self.HasTrait(TraitCatalog.Idler)
            || self.Boldness <= -20;

        bool proud = stockPersonality is StockPersonality.Cruel or StockPersonality.Maniacal
            || self.HasTrait(TraitCatalog.GrudgeHolder)
            || self.HasTrait(TraitCatalog.Troublemaker)
            || self.Pride >= 35;

        bool coldOrClash = mods.ObserverCold || mods.ClashScore >= 2;

        if (eager && !reluctant)
        {
            if (proud && wasVictim) return (0, 2, -1, 3);
            return (coldOrClash ? 0 : 1, 2, coldOrClash ? 0 : 2, 3);
        }

        if (reluctant)
        {
            if (self.HasTrait(TraitCatalog.Loyal) || self.HasTrait(TraitCatalog.Deferential))
                return (0, 1, 0, 1);
            return (0, 0, wasVictim ? -2 : -1, 1);
        }

        if (proud)
            return (0, 1, wasVictim ? -2 : (coldOrClash ? 0 : 1), 2);

        return (0, 1, coldOrClash ? 0 : 1, 1);
    }

    /// <summary>
    /// Computes the victim's bond adjustment toward their sparring partner after being knocked out in sparring.
    /// </summary>
    internal static (int dWarmth, int dRespect, int graceWarmth, int graceRespect) SparringKnockoutSignalFor(
        PersonalityProfile self, int stockPersonality, in SocialSignalModifiers mods)
    {
        bool proud = stockPersonality is StockPersonality.Cruel or StockPersonality.Maniacal
            || self.HasTrait(TraitCatalog.GrudgeHolder)
            || self.HasTrait(TraitCatalog.Troublemaker)
            || self.Pride >= 30;

        bool eager = stockPersonality is StockPersonality.Brave or StockPersonality.Honorable
            || self.HasTrait(TraitCatalog.Stalwart)
            || self.HasTrait(TraitCatalog.Hardy)
            || self.Boldness >= 20;

        bool reluctant = stockPersonality is StockPersonality.Fearful or StockPersonality.Kind
            || self.HasTrait(TraitCatalog.Cautious)
            || self.HasTrait(TraitCatalog.SoftHearted)
            || self.HasTrait(TraitCatalog.Peacemaker)
            || self.Boldness <= -20;

        if (proud) return (0, 1, -4, 2);
        if (eager && !reluctant) return (0, 2, mods.ObserverCold || mods.ClashScore >= 2 ? 0 : 1, 3);
        if (reluctant) return (0, 0, -3, 0);
        return (0, 1, -1, 1);
    }
}
