using System.Numerics;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Save;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;

namespace VaeVictis;

/// <summary>
/// Snapshot of one living resident inside an unloaded town platoon, ready for fate classification.
/// </summary>
public sealed record UnloadedMemberInfo(
    int PlatoonId,
    int MemberIndex,
    string Name,
    string RecordId,
    string RaceId,
    string RaceName,
    bool IsNamed,
    bool HasRoboticLimbs,
    bool IsEnemyFighter,
    int MemberFaction,
    bool IsAnimal = false);

/// <summary>
/// Decided fate for one resident of an unloaded platoon during a town changeover.
/// </summary>
public sealed record MemberDecision(
    UnloadedMemberInfo Member,
    ResidentFate Fate,
    int DestinationSite,
    string DestinationName,
    string Reason,
    bool KeepOwnFaction = false);

/// <summary>
/// Implements section 3 steps 3 and 4 of Vae Victis: classifies every resident of a changing town through the API rules and the six-question default
/// ladder, respecting refuge guest caps, slave camps, unloaded destinations, Free Clans isolation, and cage caps (named people first, never killing
/// a named person by default).
/// </summary>
public sealed class FatePlanner
{
    readonly DialogueHatredScanner _scanner;

    public FatePlanner(DialogueHatredScanner scanner) => _scanner = scanner;

    /// <summary>
    /// Inspects every living, non-withheld member of an unloaded town platoon (either <see cref="Platoon.Stored"/> or <see cref="Platoon.Saved"/>).
    /// </summary>
    public List<UnloadedMemberInfo> InspectPlatoon(PopulationData data, Platoon p, int townOldFaction, int newFaction)
    {
        var db = data.Db;
        var list = new List<UnloadedMemberInfo>();
        bool templateIsShop = db.Find(p.TemplateId) is { } tRec && SquadFactory.IsTemplate(tRec)
            && SquadTemplate.From(tRec) is var st && (st.IsTrader || st.HasShop);

        if (p.Stored is { } stored)
        {
            for (int i = 0; i < stored.Members.Count; i++)
            {
                var m = stored.Members[i];
                if (m.WithheldBy is not null || m.Cold.DiedTick >= 0 || m.Cold.Medical is { Dead: true }) continue;

                var c = m.Cold;
                var rec = db.Find(c.RecordId);
                string raceId = c.Race?.StringId ?? RaceIdOf(rec);
                string raceName = c.Race?.Name ?? (raceId.Length > 0 ? db.Find(raceId)?.Name ?? "" : "");
                bool isNamed = !c.FormerUnique && UniqueCharacters.IsUnique(rec);
                bool isAnimal = IsAnimalCharacter(rec, raceId);
                bool hasRobotLimbs = !isAnimal && HasRoboticLimbs(c, raceId);
                bool fighter = !templateIsShop && !isAnimal && IsEnemyFighter(data, rec, c.NpcClass, c.Faction, townOldFaction, newFaction);
                list.Add(new UnloadedMemberInfo(p.Id, i, c.Name, c.RecordId, raceId, raceName, isNamed, hasRobotLimbs, fighter, c.Faction, isAnimal));
            }
        }
        else if (p.Saved is { } saved)
        {
            for (int i = 0; i < saved.Members.Count; i++)
            {
                var m = saved.Members[i];
                if (m.Gone || IsSavedDead(m) || m.WithheldBy is not null) continue;

                if (m.Cold is { } c)
                {
                    var rec = db.Find(c.RecordId);
                    string raceId = c.Race?.StringId ?? RaceIdOf(rec);
                    string raceName = c.Race?.Name ?? (raceId.Length > 0 ? db.Find(raceId)?.Name ?? "" : "");
                    bool isNamed = !c.FormerUnique && !FormerUniqueSave.Marked(m) && UniqueCharacters.IsUnique(rec);
                    bool isAnimal = IsAnimalCharacter(rec, raceId);
                    bool hasRobotLimbs = !isAnimal && HasRoboticLimbs(c, raceId);
                    bool fighter = !templateIsShop && !isAnimal && IsEnemyFighter(data, rec, c.NpcClass, c.Faction, townOldFaction, newFaction);
                    list.Add(new UnloadedMemberInfo(p.Id, i, c.Name, c.RecordId, raceId, raceName, isNamed, hasRobotLimbs, fighter, c.Faction, isAnimal));
                    continue;
                }

                var sc = m.Source;
                var rec2 = db.Find(sc.RecordId);
                string raceId2 = m.Race?.StringId ?? SavedRaceId(sc, rec2);
                string raceName2 = m.Race?.Name ?? (raceId2.Length > 0 ? db.Find(raceId2)?.Name ?? "" : "");
                bool isNamed2 = !FormerUniqueSave.Marked(m) && UniqueCharacters.IsUnique(rec2);
                bool isAnimal2 = IsAnimalCharacter(rec2, raceId2);
                bool hasRobotLimbs2 = !isAnimal2 && HasRoboticLimbsSaved(sc, raceId2);
                int memFac = sc.OwnerFactionId.Length > 0 && data.FactionIndex(sc.OwnerFactionId) is var fi and >= 0 ? fi : p.Faction;
                bool fighter2 = !templateIsShop && !isAnimal2 && IsEnemyFighter(data, rec2, null, memFac, townOldFaction, newFaction);
                string name = sc.Name.Length > 0 ? sc.Name : (rec2?.Name ?? sc.RecordId);
                list.Add(new UnloadedMemberInfo(p.Id, i, name, sc.RecordId, raceId2, raceName2, isNamed2, hasRobotLimbs2, fighter2, memFac, isAnimal2));
            }
        }

        return list;
    }

    /// <summary>
    /// Decides the fate of every resident in <paramref name="members"/> for a takeover of <paramref name="site"/> from
    /// <paramref name="oldFaction"/> to <paramref name="newFaction"/> under <paramref name="targetVersion"/>.
    /// </summary>
    public List<MemberDecision> PlanTakeover(
        World world,
        PopulationData data,
        TownSite site,
        TownData targetVersion,
        int oldFaction,
        int newFaction,
        IReadOnlyList<UnloadedMemberInfo> members,
        VaeVictisSettings settings)
    {
        var pop = world.SystemOf<PopulationSystem>();
        string oldFacId = oldFaction >= 0 && oldFaction < data.Factions.Count ? data.FactionRecord(oldFaction).Id : "";
        string newFacId = newFaction >= 0 && newFaction < data.Factions.Count ? data.FactionRecord(newFaction).Id : "";
        var newProfile = _scanner.Profiles.GetValueOrDefault(newFacId) ?? new FactionProfile { FactionId = newFacId, FactionName = newFacId };
        bool abandoned = newFaction < 0 || targetVersion.Type == TownType.Ruins;

        // Track existing + planned guest squads per destination site so refuge/slave caps hold within one takeover.
        var guestCounts = CountGuestsPerSite(world);
        var countedBuckets = new HashSet<(int PlatoonId, int DestSite)>();
        var slaveCamps = abandoned ? [] : FindSlaveCamps(world, pop, data, site, newFaction);
        var refugesByFaction = new Dictionary<int, List<TownSite>>();
        string? apiRefugeTown = VaeVictisApi.ResolvePreferredRefugeTown(site.Record.Id, site.InstanceId, targetVersion.Id, newFacId);
        int fighterCasualtyPct = VaeVictisApi.ResolveFighterCasualtyPercent(site.Record.Id, site.InstanceId, targetVersion.Id, newFacId)
            ?? settings.FighterCasualtyPercent;
        int maxRefugeCap = VaeVictisApi.ResolveMaxRefugeSquads(site.Record.Id, site.InstanceId, targetVersion.Id, newFacId)
            ?? settings.MaxRefugeSquadsPerTown;

        void CountPlannedGuest(int platoonId, int destSite)
        {
            if (countedBuckets.Add((platoonId, destSite)))
                guestCounts[destSite] = guestCounts.GetValueOrDefault(destSite) + 1;
        }

        var preliminary = new List<MemberDecision>(members.Count);
        var deferredAnimals = new List<UnloadedMemberInfo>();
        foreach (var mem in members)
        {
            var ctx = new FateQueryContext(
                site.Index,
                site.Record.Id,
                targetVersion.Id,
                oldFacId,
                newFacId,
                mem.Name,
                mem.RecordId,
                mem.RaceId,
                mem.IsNamed,
                mem.HasRoboticLimbs,
                mem.IsEnemyFighter);

            // 0. API rule override (highest priority; may explicitly set any fate, including named death or a specific refuge town).
            if (VaeVictisApi.ResolveFateOverride(ctx, mem.RaceName, site.InstanceId) is { Fate: not ResidentFate.Default } api)
            {
                var explicitDec = ResolveExplicit(world, pop, data, site, targetVersion, oldFaction, newFaction, mem, api, slaveCamps,
                    refugesByFaction, guestCounts, maxRefugeCap);
                if (explicitDec.Fate is ResidentFate.Refuge or ResidentFate.Enslave)
                    CountPlannedGuest(mem.PlatoonId, explicitDec.DestinationSite);
                preliminary.Add(explicitDec);
                continue;
            }

            // Defer animals so they follow their humanoid squadmates' fate rather than failing humanoid racial acceptance checks.
            if (mem.IsAnimal)
            {
                deferredAnimals.Add(mem);
                continue;
            }

            // Abandoned/ruined version with no new owner faction: residents flee to refuge (or wander if named/no refuge).
            if (abandoned)
            {
                var refuges = GetRefuges(world, pop, data, site, mem.MemberFaction, refugesByFaction);
                var refuge = PickRefugeWithApi(world, pop, data, site, apiRefugeTown, refuges, guestCounts, maxRefugeCap);
                if (refuge is not null)
                {
                    CountPlannedGuest(mem.PlatoonId, refuge.Index);
                    preliminary.Add(new MemberDecision(mem, ResidentFate.Refuge, refuge.Index, refuge.Town.Name, "town abandoned -> refuge"));
                }
                else
                {
                    preliminary.Add(new MemberDecision(mem, ResidentFate.Wander, site.Index, site.Town.Name, "town abandoned -> wander"));
                }

                continue;
            }

            // Neutral third-party or already-friendly residents (e.g. Shinobi Thieves, Tech Hunters, allies of new owner):
            // keep their own faction unless the new owner kills or captures their race on sight.
            bool thirdPartyNeutral = IsNeutralOrFriendlyThirdParty(data, mem.MemberFaction, oldFaction, newFaction);
            if (thirdPartyNeutral)
            {
                if (!mem.IsNamed && newProfile.KillsOnSight(mem.RaceId, mem.HasRoboticLimbs))
                {
                    preliminary.Add(new MemberDecision(mem, ResidentFate.Kill, site.Index, site.Town.Name, "killed on sight"));
                }
                else if (newProfile.CapturesOnSight(mem.RaceId, mem.HasRoboticLimbs) || (mem.IsNamed && newProfile.KillsOnSight(mem.RaceId, mem.HasRoboticLimbs)))
                {
                    var dec = ResolveRefugeOrCaptive(world, pop, data, site, targetVersion, mem, newProfile, slaveCamps, refugesByFaction, guestCounts,
                        maxRefugeCap, apiRefugeTown, "hostile sight policy");
                    if (dec.Fate is ResidentFate.Refuge or ResidentFate.Enslave)
                        CountPlannedGuest(mem.PlatoonId, dec.DestinationSite);
                    preliminary.Add(dec);
                }
                else
                {
                    preliminary.Add(new MemberDecision(mem, ResidentFate.Stay, site.Index, site.Town.Name, "neutral/allied resident",
                        KeepOwnFaction: true));
                }

                continue;
            }

            // Default 6-question ladder.
            // 1. Named people are never killed by default rules -> skip straight to question 4.
            if (!mem.IsNamed)
            {
                // 2. Would the new owner kill them on sight?
                if (newProfile.KillsOnSight(mem.RaceId, mem.HasRoboticLimbs))
                {
                    preliminary.Add(new MemberDecision(mem, ResidentFate.Kill, site.Index, site.Town.Name, "killed on sight"));
                    continue;
                }

                // 3. Enemy fighter: deterministic casualty roll; survivors skip to question 5.
                if (mem.IsEnemyFighter)
                {
                    ulong rollKey = Rng.Mix(world.Seed ^ ((ulong)site.Index << 32) ^ ((ulong)mem.PlatoonId << 16) ^ (uint)mem.MemberIndex);
                    int roll = Rng.Int(rollKey, 100);
                    if (roll < fighterCasualtyPct)
                    {
                        preliminary.Add(new MemberDecision(mem, ResidentFate.Kill, site.Index, site.Town.Name, "fell defending town"));
                        continue;
                    }

                    var fled = ResolveRefugeOrCaptive(world, pop, data, site, targetVersion, mem, newProfile, slaveCamps, refugesByFaction, guestCounts,
                        maxRefugeCap, apiRefugeTown, "garrison retreated");
                    if (fled.Fate is ResidentFate.Refuge or ResidentFate.Enslave)
                        CountPlannedGuest(mem.PlatoonId, fled.DestinationSite);
                    preliminary.Add(fled);
                    continue;
                }
            }

            // 4. Would the new owner accept them? A takeover that converts a town into a Slave Camp does not recruit the old town's residents
            // into the slaver faction; they flee or are enslaved instead.
            bool turnedIntoSlaveCamp = targetVersion.Type == TownType.SlaveCamp
                && newFaction >= 0
                && mem.MemberFaction != newFaction
                && !data.Relations.IsAlly(mem.MemberFaction, newFaction);
            if (!turnedIntoSlaveCamp && newProfile.AcceptsResident(mem.RaceId, mem.HasRoboticLimbs) && !mem.IsEnemyFighter)
            {
                preliminary.Add(new MemberDecision(mem, ResidentFate.Stay, site.Index, site.Town.Name, "accepted by new owner"));
                continue;
            }

            // 5 & 6. Refuge (unless arrested on sight), else captive (enslaved or caged).
            var disp = ResolveRefugeOrCaptive(world, pop, data, site, targetVersion, mem, newProfile, slaveCamps, refugesByFaction, guestCounts,
                maxRefugeCap, apiRefugeTown, "displaced");
            if (disp.Fate is ResidentFate.Refuge or ResidentFate.Enslave)
                CountPlannedGuest(mem.PlatoonId, disp.DestinationSite);
            preliminary.Add(disp);
        }

        // Resolve deferred animals: follow their platoon's primary humanoid fate (keeping pack animals with shopkeepers and pets with squads).
        if (deferredAnimals.Count > 0)
        {
            var primaryByPlatoon = preliminary
                .GroupBy(d => d.Member.PlatoonId)
                .ToDictionary(
                    g => g.Key,
                    g => g.GroupBy(d => (d.Fate, d.DestinationSite, d.DestinationName, d.KeepOwnFaction))
                        .OrderByDescending(b => b.Key.Fate == ResidentFate.Stay)
                        .ThenByDescending(b => b.Count())
                        .ThenBy(b => (int)b.Key.Fate)
                        .ThenBy(b => b.Key.DestinationSite)
                        .ThenBy(b => b.Key.KeepOwnFaction)
                        .First().Key);

            foreach (var animal in deferredAnimals)
            {
                if (primaryByPlatoon.TryGetValue(animal.PlatoonId, out var lead))
                {
                    var animalFate = lead.Fate is ResidentFate.Capture or ResidentFate.Enslave ? ResidentFate.Wander : lead.Fate;
                    preliminary.Add(new MemberDecision(animal, animalFate, lead.DestinationSite, lead.DestinationName,
                        "followed squad", lead.KeepOwnFaction));
                }
                else if (abandoned)
                {
                    var refuges = GetRefuges(world, pop, data, site, animal.MemberFaction, refugesByFaction);
                    var refuge = PickRefugeWithApi(world, pop, data, site, apiRefugeTown, refuges, guestCounts, maxRefugeCap);
                    if (refuge is not null)
                    {
                        CountPlannedGuest(animal.PlatoonId, refuge.Index);
                        preliminary.Add(new MemberDecision(animal, ResidentFate.Refuge, refuge.Index, refuge.Town.Name, "town abandoned -> refuge"));
                    }
                    else
                    {
                        preliminary.Add(new MemberDecision(animal, ResidentFate.Wander, site.Index, site.Town.Name, "town abandoned -> wander"));
                    }
                }
                else
                {
                    bool keepOwn = IsNeutralOrFriendlyThirdParty(data, animal.MemberFaction, oldFaction, newFaction);
                    preliminary.Add(new MemberDecision(animal, ResidentFate.Stay, site.Index, site.Town.Name, "town livestock", KeepOwnFaction: keepOwn));
                }
            }
        }

        // Apply town cage cap for Capture decisions: named people get cages first; overflow named slip away as wanderers, overflow unnamed die.
        int cageCap = EstimateTownCages(world, data, site);
        return EnforceCageCap(preliminary, cageCap);
    }

    MemberDecision ResolveExplicit(
        World world, PopulationSystem? pop, PopulationData data, TownSite site, TownData targetVersion, int oldFaction, int newFaction,
        UnloadedMemberInfo mem, FateOverride api, List<TownSite> slaveCamps, Dictionary<int, List<TownSite>> refugesByFaction,
        Dictionary<int, int> guestCounts, int maxRefugeCap)
    {
        switch (api.Fate)
        {
            case ResidentFate.Stay:
            {
                bool keepOwn = IsNeutralOrFriendlyThirdParty(data, mem.MemberFaction, oldFaction, newFaction);
                return new MemberDecision(mem, ResidentFate.Stay, site.Index, site.Town.Name, "mod rule: stay", KeepOwnFaction: keepOwn);
            }
            case ResidentFate.Kill:
                return new MemberDecision(mem, ResidentFate.Kill, site.Index, site.Town.Name, "mod rule: kill");
            case ResidentFate.Wander:
                return new MemberDecision(mem, ResidentFate.Wander, site.Index, site.Town.Name, "mod rule: wander");
            case ResidentFate.Enslave:
            {
                var camp = PickNearestWithCapacity(slaveCamps, guestCounts, maxRefugeCap * 2) ?? slaveCamps.FirstOrDefault();
                if (camp is not null)
                    return new MemberDecision(mem, ResidentFate.Enslave, camp.Index, camp.Town.Name, "mod rule: enslaved");
                if (targetVersion.Type == TownType.SlaveCamp)
                    return new MemberDecision(mem, ResidentFate.Enslave, site.Index, site.Town.Name, "mod rule: enslaved in camp");
                return new MemberDecision(mem, ResidentFate.Capture, site.Index, site.Town.Name, "mod rule: captured (no slave camp)");
            }
            case ResidentFate.Capture:
                return new MemberDecision(mem, ResidentFate.Capture, site.Index, site.Town.Name, "mod rule: captured");
            case ResidentFate.Refuge:
            {
                if (api.RefugeTownId is { Length: > 0 } wanted
                    && FindSiteById(data, wanted) is { } target
                    && target.Index != site.Index
                    && IsUnloadedTarget(world, pop, target))
                {
                    return new MemberDecision(mem, ResidentFate.Refuge, target.Index, target.Town.Name, "mod rule: refuge");
                }

                var refuges = GetRefuges(world, pop, data, site, mem.MemberFaction, refugesByFaction);
                var picked = PickNearestWithCapacity(refuges, guestCounts, maxRefugeCap);
                return picked is not null
                    ? new MemberDecision(mem, ResidentFate.Refuge, picked.Index, picked.Town.Name, "mod rule: refuge")
                    : new MemberDecision(mem, ResidentFate.Capture, site.Index, site.Town.Name, "mod rule: no refuge, captured");
            }
            default:
                return new MemberDecision(mem, ResidentFate.Stay, site.Index, site.Town.Name, "default");
        }
    }

    MemberDecision ResolveRefugeOrCaptive(
        World world, PopulationSystem? pop, PopulationData data, TownSite site, TownData targetVersion, UnloadedMemberInfo mem, FactionProfile newProfile,
        List<TownSite> slaveCamps, Dictionary<int, List<TownSite>> refugesByFaction, Dictionary<int, int> guestCounts,
        int maxRefugeCap, string? apiRefugeTown, string baseReason)
    {
        // Arrested on sight skips refuge and goes straight to captive handling.
        if (!newProfile.CapturesOnSight(mem.RaceId, mem.HasRoboticLimbs))
        {
            var refuges = GetRefuges(world, pop, data, site, mem.MemberFaction, refugesByFaction);
            var refuge = PickRefugeWithApi(world, pop, data, site, apiRefugeTown, refuges, guestCounts, maxRefugeCap);
            if (refuge is not null)
                return new MemberDecision(mem, ResidentFate.Refuge, refuge.Index, refuge.Town.Name, $"{baseReason} -> refuge");
        }

        // Question 6: captive. Non-anti-slavery owners send captives to the nearest unloaded slave camp of their own or an ally (or the town
        // itself if the takeover turned it into a slave camp and no other unloaded camp exists).
        if (!newProfile.AntiSlavery)
        {
            if (slaveCamps.Count > 0)
            {
                var camp = PickNearestWithCapacity(slaveCamps, guestCounts, maxRefugeCap * 2) ?? slaveCamps[0];
                return new MemberDecision(mem, ResidentFate.Enslave, camp.Index, camp.Town.Name, "enslaved");
            }

            if (targetVersion.Type == TownType.SlaveCamp)
                return new MemberDecision(mem, ResidentFate.Enslave, site.Index, site.Town.Name, "enslaved in camp");
        }

        return new MemberDecision(mem, ResidentFate.Capture, site.Index, site.Town.Name, "caged in town");
    }

    static TownSite? PickRefugeWithApi(
        World world, PopulationSystem? pop, PopulationData data, TownSite origin, string? apiRefugeTown,
        List<TownSite> refuges, Dictionary<int, int> guestCounts, int cap)
    {
        if (apiRefugeTown is { Length: > 0 } wanted
            && FindSiteById(data, wanted) is { } target
            && target.Index != origin.Index
            && !target.Record.Removed
            && !IsRuinedTown(target)
            && IsUnloadedTarget(world, pop, target)
            && guestCounts.GetValueOrDefault(target.Index) < cap)
        {
            return target;
        }

        return PickNearestWithCapacity(refuges, guestCounts, cap);
    }

    static List<MemberDecision> EnforceCageCap(List<MemberDecision> decisions, int cageCap)
    {
        var captives = decisions.Select((d, idx) => (d, idx)).Where(x => x.d.Fate == ResidentFate.Capture).ToList();
        if (captives.Count <= cageCap) return decisions;

        // Named people get free cages first, then unnamed people in deterministic order.
        var prioritized = captives
            .OrderByDescending(x => x.d.Member.IsNamed)
            .ThenBy(x => x.idx)
            .ToList();

        var result = new List<MemberDecision>(decisions);
        for (int i = cageCap; i < prioritized.Count; i++)
        {
            var (dec, idx) = prioritized[i];
            result[idx] = dec.Member.IsNamed
                ? dec with { Fate = ResidentFate.Wander, Reason = "cages full (named slipped away)" }
                : dec with { Fate = ResidentFate.Kill, Reason = "cages full" };
        }

        return result;
    }

    /// <summary>
    /// Finds unloaded candidate refuge towns for a displaced member of <paramref name="memberFaction"/>: regular settlements (towns, villages,
    /// outposts, military bases) come first (own faction nearest first, then allies nearest first); slave camps and prisons are only used as a
    /// fallback when no regular friendly settlement has room. Excludes all human player/clan towns.
    /// </summary>
    public static List<TownSite> FindRefuges(World world, PopulationSystem? pop, PopulationData data, TownSite origin, int memberFaction)
    {
        var ownRegular = new List<(TownSite Site, float DistSq)>();
        var allyRegular = new List<(TownSite Site, float DistSq)>();
        var ownCampOrPrison = new List<(TownSite Site, float DistSq)>();
        var allyCampOrPrison = new List<(TownSite Site, float DistSq)>();
        var from = new Vector2(origin.Position.X, origin.Position.Z);

        foreach (var candidate in data.Sites)
        {
            if (candidate.Index == origin.Index || candidate.Record.Removed || candidate.UnknownReplacement is not null || IsRuinedTown(candidate)) continue;
            if (!IsUnloadedTarget(world, pop, candidate)) continue;

            int owner = data.FactionOfSite(candidate.Index);
            if (owner < 0 || data.IsPlayerFaction(world, owner)) continue;

            bool isOwn = owner == memberFaction;
            bool isAlly = !isOwn && memberFaction >= 0 && data.Relations.Knows(memberFaction) && data.Relations.Knows(owner)
                && data.Relations.IsAlly(memberFaction, owner);
            if (!isOwn && !isAlly) continue;

            bool isCampOrPrison = candidate.Town.Type is TownType.SlaveCamp or TownType.Prison || LooksLikeSlaveCamp(data, candidate);
            float d2 = Vector2.DistanceSquared(from, new Vector2(candidate.Position.X, candidate.Position.Z));
            if (isOwn)
                (isCampOrPrison ? ownCampOrPrison : ownRegular).Add((candidate, d2));
            else
                (isCampOrPrison ? allyCampOrPrison : allyRegular).Add((candidate, d2));
        }

        static int CompareDist((TownSite Site, float DistSq) a, (TownSite Site, float DistSq) b) =>
            a.DistSq != b.DistSq ? a.DistSq.CompareTo(b.DistSq) : a.Site.Index.CompareTo(b.Site.Index);

        ownRegular.Sort(CompareDist);
        allyRegular.Sort(CompareDist);
        ownCampOrPrison.Sort(CompareDist);
        allyCampOrPrison.Sort(CompareDist);

        var result = new List<TownSite>(ownRegular.Count + allyRegular.Count + ownCampOrPrison.Count + allyCampOrPrison.Count);
        foreach (var (s, _) in ownRegular) result.Add(s);
        foreach (var (s, _) in allyRegular) result.Add(s);
        foreach (var (s, _) in ownCampOrPrison) result.Add(s);
        foreach (var (s, _) in allyCampOrPrison) result.Add(s);
        return result;
    }

    static List<TownSite> GetRefuges(
        World world, PopulationSystem? pop, PopulationData data, TownSite origin, int memberFaction, Dictionary<int, List<TownSite>> cache)
    {
        if (!cache.TryGetValue(memberFaction, out var list))
            cache[memberFaction] = list = FindRefuges(world, pop, data, origin, memberFaction);
        return list;
    }

    static List<TownSite> FindSlaveCamps(World world, PopulationSystem? pop, PopulationData data, TownSite origin, int ownerFaction)
    {
        var camps = new List<(TownSite Site, float DistSq)>();
        var from = new Vector2(origin.Position.X, origin.Position.Z);
        foreach (var s in data.Sites)
        {
            if (s.Index == origin.Index || s.Record.Removed || s.UnknownReplacement is not null || IsRuinedTown(s)) continue;
            if (!IsUnloadedTarget(world, pop, s)) continue;

            int fac = data.FactionOfSite(s.Index);
            if (fac < 0 || data.IsPlayerFaction(world, fac)) continue;

            bool friendly = fac == ownerFaction
                || (ownerFaction >= 0 && data.Relations.Knows(ownerFaction) && data.Relations.Knows(fac)
                    && data.Relations.IsAlly(ownerFaction, fac));
            if (!friendly || !LooksLikeSlaveCamp(data, s)) continue;

            camps.Add((s, Vector2.DistanceSquared(from, new Vector2(s.Position.X, s.Position.Z))));
        }

        camps.Sort(static (a, b) => a.DistSq != b.DistSq ? a.DistSq.CompareTo(b.DistSq) : a.Site.Index.CompareTo(b.Site.Index));
        return [.. camps.Select(c => c.Site)];
    }

    static bool IsUnloadedTarget(World world, PopulationSystem? pop, TownSite site) =>
        (pop is null || pop.StatusOf(site.Index) == SiteStatus.Unloaded)
        && world.ActiveZones?.Contains(site.Zone) != true;

    static bool LooksLikeSlaveCamp(PopulationData data, TownSite site)
    {
        if (site.Town.Type == TownType.SlaveCamp) return true;
        if (site.Town.Name.Contains("Slave", StringComparison.OrdinalIgnoreCase)
            || site.Town.Name.Contains("Stone Camp", StringComparison.OrdinalIgnoreCase))
            return true;

        int fi = data.FactionOfSite(site.Index);
        var fac = fi >= 0 && fi < data.Factions.Count ? data.FactionRecord(fi) : null;
        foreach (var entry in ResidentHomes.Entries(site.Town, fac))
        {
            if (data.Db.Find(entry.Id) is not { } rec) continue;
            if (rec.GetReferences("slaves").Count > 0) return true;
        }

        return false;
    }

    static bool IsRuinedTown(TownSite site)
    {
        if (site.Town.Type == TownType.Ruins) return true;
        return site.Buildings.Count > 0 && site.Buildings.All(b => b.Destroyed);
    }

    static TownSite? PickNearestWithCapacity(List<TownSite> candidates, Dictionary<int, int> guestCounts, int cap)
    {
        foreach (var c in candidates)
        {
            if (guestCounts.GetValueOrDefault(c.Index) < cap) return c;
        }

        return null;
    }

    static TownSite? FindSiteById(PopulationData data, string idOrInstance)
    {
        foreach (var s in data.Sites)
        {
            if (string.Equals(s.InstanceId, idOrInstance, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Record.Id, idOrInstance, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Town.Name, idOrInstance, StringComparison.OrdinalIgnoreCase))
                return s;
        }

        return null;
    }

    static Dictionary<int, int> CountGuestsPerSite(World world)
    {
        var counts = new Dictionary<int, int>();
        foreach (var p in world.Platoons.All)
        {
            if (p.Guest && p.Origin >= 0 && !p.Dead)
                counts[p.Origin] = counts.GetValueOrDefault(p.Origin) + 1;
        }

        return counts;
    }

    static int EstimateTownCages(World world, PopulationData data, TownSite site)
    {
        var humanHomes = data.PlayerOwnedIn(world, site.Index);
        if (world.Fixtures.IsRegistered(site.Index))
        {
            int free = 0;
            foreach (var b in site.Buildings)
            {
                if (humanHomes.Contains(b.Key) || world.Players.Of(world.Fixtures.OwnerOf(b.Key)) is not null) continue;
                foreach (var f in world.Fixtures.OfBuilding(b.Key))
                {
                    if (f.Kind == FixtureKind.Cage && FixtureRegistry.IsFree(world.Characters, f))
                        free++;
                }
            }

            // Registered town: trust the real free-cage count even when it is 0.
            return free;
        }

        // Before registration, estimate from non-human building records (conservative default if cages are interior-only).
        int count = 0;
        var fnCache = new Dictionary<string, GameRecord?>(StringComparer.Ordinal);
        foreach (var b in site.Buildings)
        {
            if (b.Destroyed || humanHomes.Contains(b.Key)) continue;
            if (data.Db.Find(b.BuildingId) is { } rec && TownBuildings.FunctionOf(data.Db, rec, fnCache)?.GetInt("function") == TownBuildings.CageFunction)
                count++;
        }

        return Math.Max(count, 8);
    }

    static bool IsSavedDead(SavedMember m) =>
        m.Dead || (m.Medical?.Dead ?? m.Source.Medical?.Bools.GetValueOrDefault("dead") == true);

    static string RaceIdOf(GameRecord? rec)
    {
        if (rec is null) return "";
        var races = rec.GetReferences("race");
        return races.Count > 0 ? races[0].TargetStringId : "";
    }

    static string SavedRaceId(SaveCharacter sc, GameRecord? rec)
    {
        if (sc.Appearance?.References.TryGetValue("race", out var rs) == true && rs.Count > 0) return rs[0].TargetStringId;
        return RaceIdOf(rec);
    }

    bool IsAnimalCharacter(GameRecord? rec, string raceId) =>
        rec?.Type == FcsRecordType.AnimalCharacter
        || (raceId.Length > 0 && _scanner.AnimalRaces.Contains(raceId));

    bool HasRoboticLimbs(CharacterCold c, string raceId) =>
        c.Medical?.HasProsthetics == true
        || c.Race?.IsRobot == true
        || (raceId.Length > 0 && _scanner.RoboticRaces.Contains(raceId));

    bool HasRoboticLimbsSaved(SaveCharacter sc, string raceId)
    {
        if (raceId.Length > 0 && _scanner.RoboticRaces.Contains(raceId)) return true;
        if (sc.Medical is not { } med) return false;

        // Per SaveLimbs: prosthetic limb state == 2 is packed in 2-bit pairs inside Ints["limbs"], and replaced limb records sit in References["limbs"].
        if (med.Ints.TryGetValue("limbs", out int packed))
        {
            for (int k = 0; k < 4; k++)
            {
                if (((packed >> (2 * k)) & 3) == 2) return true;
            }
        }

        if (med.References.TryGetValue("limbs", out var limbRefs) && limbRefs.Count > 0) return true;
        return false;
    }

    static bool IsNeutralOrFriendlyThirdParty(PopulationData data, int memberFaction, int townOldFaction, int newFaction)
    {
        if (memberFaction < 0 || newFaction < 0) return false;
        if (memberFaction == newFaction) return true;
        if (memberFaction == townOldFaction) return false;

        // Member belongs to a third-party faction inside the town (e.g. Shinobi Thieves, Tech Hunters, Trade Ninjas):
        // neutral or allied to the new owner -> keep under their own faction.
        bool hostile = data.Relations.Knows(memberFaction) && data.Relations.Knows(newFaction)
            && data.Relations.Get(memberFaction, newFaction) <= -50;
        return !hostile;
    }

    static bool IsEnemyFighter(PopulationData data, GameRecord? rec, FundamentalType? knownClass, int memberFaction, int townOldFaction, int newFaction)
    {
        bool isEnemy = memberFaction == townOldFaction
            || (memberFaction >= 0 && newFaction >= 0 && memberFaction != newFaction
                && data.Relations.Knows(memberFaction) && data.Relations.Knows(newFaction)
                && data.Relations.Get(memberFaction, newFaction) <= -50);
        if (!isEnemy) return false;

        var cls = knownClass ?? (rec is not null ? (FundamentalType)rec.GetInt("NPC class", (int)FundamentalType.Military) : FundamentalType.None);
        return cls is FundamentalType.Military or FundamentalType.LawEnforcement or FundamentalType.Slaver;
    }
}
