using System.Numerics;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Population;

namespace VaeVictis;

/// <summary>
/// Persisted per-site version-watch state so settled towns and loop-prevention history survive save/reload without drift.
/// </summary>
public sealed record SiteWatchSnapshot(int Site, bool Settled, long LastAnswerHash, string[] Visited);

/// <summary>
/// Implements section 3 steps 1 and 2 of Vae Victis: gathers qualifying town versions from both the original town's list and the current version's
/// list, breaks ties deterministically, and prevents version loops until tested world-state answers change.
/// </summary>
public sealed class VersionChooser
{
    sealed record Candidate(
        TownData Town,
        RecordLink[] States,
        bool FromCurrentList,
        int OrderIndex);

    sealed class SiteWatch
    {
        public required HashSet<string> ReachableTowns { get; init; }
        public required string[] TestedStates { get; init; }
        public long LastAnswerHash { get; set; }
        public HashSet<string> VisitedSinceAnswerChange { get; } = new(StringComparer.Ordinal);
        public bool Settled { get; set; }
    }

    readonly Dictionary<string, (TownData Town, RecordLink[] States)[]> _entriesByTown = new(StringComparer.Ordinal);
    readonly Dictionary<int, SiteWatch> _watches = [];

    /// <summary>
    /// Faction index recorded as responsible for killing or capturing a watched leader (by leader CHARACTER record string ID).
    /// </summary>
    readonly Dictionary<string, int> _leaderResponsibleFaction = new(StringComparer.Ordinal);

    /// <summary>
    /// Records which faction brought down (killed or captured) a leader character record.
    /// </summary>
    public void RecordLeaderDown(string leaderRecordId, int responsibleFaction)
    {
        if (leaderRecordId.Length == 0 || responsibleFaction < 0) return;
        _leaderResponsibleFaction[leaderRecordId] = responsibleFaction;
    }

    /// <summary>
    /// Returns all recorded leader-down attributions for save persistence.
    /// </summary>
    public IReadOnlyDictionary<string, int> LeaderAttributions => _leaderResponsibleFaction;

    /// <summary>
    /// Restores leader-down attributions from save data.
    /// </summary>
    public void RestoreLeaderAttributions(IEnumerable<KeyValuePair<string, int>> items)
    {
        _leaderResponsibleFaction.Clear();
        foreach (var (k, v) in items)
        {
            if (k.Length > 0 && v >= 0) _leaderResponsibleFaction[k] = v;
        }
    }

    /// <summary>
    /// Returns per-site watch snapshots (settled flag, world-state answer hash, and visited version set) for save persistence.
    /// </summary>
    public IEnumerable<SiteWatchSnapshot> ExportWatchStates()
    {
        foreach (var (site, w) in _watches.OrderBy(kv => kv.Key))
        {
            if (w.VisitedSinceAnswerChange.Count > 0 || w.Settled)
                yield return new SiteWatchSnapshot(site, w.Settled, w.LastAnswerHash, [.. w.VisitedSinceAnswerChange.Order(StringComparer.Ordinal)]);
        }
    }

    /// <summary>
    /// Restores per-site watch states from save data; clears settled/visited history if world-state answers changed since the save was written.
    /// </summary>
    public void RestoreWatchStates(PopulationData data, IWorldStates states, IEnumerable<SiteWatchSnapshot> items)
    {
        foreach (var item in items)
        {
            if ((uint)item.Site >= (uint)data.Sites.Count) continue;
            var watch = EnsureWatch(data.Db, data.Sites[item.Site], states);
            bool answersMatch = item.LastAnswerHash == 0 || item.LastAnswerHash == watch.LastAnswerHash;
            watch.VisitedSinceAnswerChange.Clear();
            if (answersMatch)
            {
                foreach (string v in item.Visited) watch.VisitedSinceAnswerChange.Add(v);
                watch.Settled = item.Settled;
            }
            else
            {
                watch.Settled = false;
            }
        }
    }

    /// <summary>
    /// Hashes per-site watch states into the simulation state hash for deterministic multiplayer and save/load parity.
    /// </summary>
    public void HashWatchStates(ref StateHasher h)
    {
        var entries = ExportWatchStates().ToList();
        h.Add(entries.Count);
        foreach (var entry in entries)
        {
            h.Add(entry.Site);
            h.Add(entry.Settled);
            h.Add(entry.Visited.Length);
            foreach (string id in entry.Visited) h.Add(Rng.StableHash(id));
        }
    }

    /// <summary>
    /// Whether <paramref name="site"/> has any override entries on either its base TOWN record or its current replacement.
    /// </summary>
    public bool HasOverrides(GameDatabase db, TownSite site) =>
        EntriesOf(db, site.Record).Length > 0 || (site.Replacement is { } rep && EntriesOf(db, rep).Length > 0);

    /// <summary>
    /// Marks a town that had already changed in an existing save (before Vae Victis was installed) as settled under its current world states,
    /// so it stays untouched until a watched world state actually changes.
    /// </summary>
    public void MarkSettledExisting(GameDatabase db, TownSite site, IWorldStates states)
    {
        var watch = EnsureWatch(db, site, states);
        watch.VisitedSinceAnswerChange.Add(site.Record.Id);
        if (site.Replacement is { } rep) watch.VisitedSinceAnswerChange.Add(rep.Id);
        watch.Settled = true;
    }

    /// <summary>
    /// Evaluates whether <paramref name="site"/> should switch to a new TOWN version now, returning the chosen <see cref="TownData"/> or null if
    /// settled or no candidate qualifies.
    /// </summary>
    public TownData? ChooseVersion(World world, PopulationData data, IWorldStates states, TownSite site, bool resolveTiesAndLoops)
    {
        if (site.Record.Removed) return null;

        var db = data.Db;
        var watch = EnsureWatch(db, site, states);
        if (watch.Settled) return null;

        string currentId = site.Replacement?.Id ?? site.Record.Id;
        var candidates = GatherCandidates(db, site, states, watch, currentId, resolveTiesAndLoops);

        // 1. Check API version choice first (even when default candidates are empty).
        var ctx = new VersionChoiceContext(
            site.Index,
            site.Town.Name,
            site.InstanceId,
            site.Record.Id,
            site.Replacement?.Id,
            [.. candidates.Select(c => c.Town.Id)]);

        if (VaeVictisApi.ResolveVersionChoice(ctx) is { Length: > 0 } apiChoice)
        {
            if (apiChoice != currentId && !watch.VisitedSinceAnswerChange.Contains(apiChoice))
            {
                if (candidates.FirstOrDefault(c => c.Town.Id == apiChoice) is { } matched) return matched.Town;
                if (db.Find(apiChoice) is { Type: FcsRecordType.Town } directRec) return TownData.From(directRec);
            }
        }

        if (candidates.Count == 0)
        {
            watch.Settled = true;
            return null;
        }

        if (!resolveTiesAndLoops)
            return candidates.OrderByDescending(c => c.States.Length).ThenBy(c => c.OrderIndex).First().Town;

        // 2..6: most conditions, then follows from current, then leader-taker faction, then nearest other town, then list order.
        Candidate best = candidates[0];
        for (int i = 1; i < candidates.Count; i++)
        {
            if (CompareCandidates(data, site, candidates[i], best) < 0) best = candidates[i];
        }

        // Do not downgrade an already-active qualifying replacement to an unrelated base-list entry with fewer or equal conditions.
        if (!best.FromCurrentList && site.Replacement is { } activeRep)
        {
            var activeReqs = activeRep.WorldState
                .Where(w => db.Find(w.Id) is { Type: FcsRecordType.WorldEventState })
                .DistinctBy(w => w.Id)
                .ToArray();
            if (activeReqs.Length > 0 && activeReqs.All(w => IWorldStates.Passes(states, db, w.Id, w.V0)))
            {
                var currentAsCandidate = new Candidate(activeRep, activeReqs, FromCurrentList: true, OrderIndex: -1);
                if (CompareCandidates(data, site, currentAsCandidate, best) <= 0)
                {
                    watch.Settled = true;
                    return null;
                }
            }
        }

        return best.Town;
    }

    /// <summary>
    /// Records that <paramref name="site"/> moved from <paramref name="fromId"/> to <paramref name="toId"/> so it never loops back until its
    /// tested world states change again.
    /// </summary>
    public void NoteSwitched(GameDatabase db, TownSite site, IWorldStates states, string fromId, string toId)
    {
        var watch = EnsureWatch(db, site, states);
        watch.VisitedSinceAnswerChange.Add(fromId);
        watch.VisitedSinceAnswerChange.Add(toId);
        watch.Settled = false;
    }

    List<Candidate> GatherCandidates(
        GameDatabase db, TownSite site, IWorldStates states, SiteWatch watch, string currentId, bool includeBaseList)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<Candidate>();
        int order = 0;

        // Gather from current version's list first, then original town's list (so no mod is cut off by another mod's earlier version).
        void Collect(TownData source, bool fromCurrent)
        {
            foreach (var (town, reqs) in EntriesOf(db, source))
            {
                if (reqs.Length == 0 || town.Id == currentId) continue;
                if (watch.VisitedSinceAnswerChange.Contains(town.Id)) continue;
                if (!seen.Add(town.Id)) continue;
                if (!reqs.All(w => IWorldStates.Passes(states, db, w.Id, w.V0))) continue;

                list.Add(new Candidate(town, reqs, fromCurrent, order++));
            }
        }

        if (site.Replacement is { } rep)
        {
            Collect(rep, fromCurrent: true);
            if (includeBaseList) Collect(site.Record, fromCurrent: false);
        }
        else
        {
            Collect(site.Record, fromCurrent: true);
        }

        return list;
    }

    int CompareCandidates(PopulationData data, TownSite site, Candidate a, Candidate b)
    {
        // 2. Most matching conditions wins.
        int cmp = b.States.Length.CompareTo(a.States.Length);
        if (cmp != 0) return cmp;

        // 3. Version following from the one currently in place wins over one only on the original list.
        cmp = b.FromCurrentList.CompareTo(a.FromCurrentList);
        if (cmp != 0) return cmp;

        // 4. Version whose owner faction brought down a leader watched by its states.
        bool aTook = OwnerBroughtDownLeader(data, a);
        bool bTook = OwnerBroughtDownLeader(data, b);
        cmp = bTook.CompareTo(aTook);
        if (cmp != 0) return cmp;

        // 5. Version whose owner faction holds the nearest other town.
        float aDist = NearestOtherTownDistSq(data, site, a.Town.Faction);
        float bDist = NearestOtherTownDistSq(data, site, b.Town.Faction);
        cmp = aDist.CompareTo(bDist);
        if (cmp != 0) return cmp;

        // 6. Game's own list order.
        return a.OrderIndex.CompareTo(b.OrderIndex);
    }

    bool OwnerBroughtDownLeader(PopulationData data, Candidate c)
    {
        if (c.Town.Faction is not { Length: > 0 } facId) return false;
        int ownerIdx = data.FactionIndex(facId);
        if (ownerIdx < 0) return false;

        foreach (var stLink in c.States)
        {
            if (data.Db.Find(stLink.Id) is not { Type: FcsRecordType.WorldEventState } wsRec) continue;
            bool wantTrue = stLink.V0 != 0;

            foreach (var npcRef in wsRec.GetReferences("NPC is"))
            {
                // Positive link requiring dead (0) or imprisoned (2), OR inverted link (V0 == 0) negating "NPC is alive" (1).
                bool requiresDown = wantTrue ? npcRef.Values.Value0 is 0 or 2 : npcRef.Values.Value0 == 1;
                if (requiresDown
                    && _leaderResponsibleFaction.TryGetValue(npcRef.TargetStringId, out int killerFaction)
                    && killerFaction == ownerIdx)
                {
                    return true;
                }
            }

            foreach (var npcRef in wsRec.GetReferences("NPC is NOT"))
            {
                // Positive "NPC is NOT alive (1)" means leader is dead or imprisoned.
                bool requiresDown = wantTrue && npcRef.Values.Value0 == 1;
                if (requiresDown
                    && _leaderResponsibleFaction.TryGetValue(npcRef.TargetStringId, out int killerFaction)
                    && killerFaction == ownerIdx)
                {
                    return true;
                }
            }
        }

        return false;
    }

    static float NearestOtherTownDistSq(PopulationData data, TownSite site, string? factionId)
    {
        if (factionId is not { Length: > 0 }) return float.PositiveInfinity;
        int facIdx = data.FactionIndex(factionId);
        if (facIdx < 0) return float.PositiveInfinity;

        float best = float.PositiveInfinity;
        var origin = new Vector2(site.Position.X, site.Position.Z);
        foreach (var other in data.Sites)
        {
            if (other.Index == site.Index || other.Record.Removed) continue;
            if (data.FactionOfSite(other.Index) != facIdx) continue;

            float d2 = Vector2.DistanceSquared(origin, new Vector2(other.Position.X, other.Position.Z));
            if (d2 < best) best = d2;
        }

        return best;
    }

    SiteWatch EnsureWatch(GameDatabase db, TownSite site, IWorldStates states)
    {
        string currentTownId = site.Replacement?.Id ?? site.Record.Id;
        bool known = _watches.TryGetValue(site.Index, out var watch);
        if (known)
        {
            long hash = HashAnswers(watch!.TestedStates, states);
            if (hash != watch.LastAnswerHash)
            {
                watch.LastAnswerHash = hash;
                watch.Settled = false;
                watch.VisitedSinceAnswerChange.Clear();
            }

            if (watch.ReachableTowns.Contains(currentTownId)) return watch;
        }

        var reachable = new HashSet<string>(StringComparer.Ordinal);
        var tested = new SortedSet<string>(StringComparer.Ordinal);
        var queue = new Queue<TownData>();
        queue.Enqueue(site.Record);
        if (site.Replacement is { } rep) queue.Enqueue(rep);

        while (queue.Count > 0)
        {
            var t = queue.Dequeue();
            if (!reachable.Add(t.Id)) continue;

            foreach (var (next, reqs) in EntriesOf(db, t))
            {
                foreach (var r in reqs) tested.Add(r.Id);
                queue.Enqueue(next);
            }
        }

        var testedArr = tested.ToArray();
        var fresh = new SiteWatch
        {
            ReachableTowns = reachable,
            TestedStates = testedArr,
            LastAnswerHash = HashAnswers(testedArr, states),
            Settled = false,
        };
        if (known)
        {
            foreach (string v in watch!.VisitedSinceAnswerChange) fresh.VisitedSinceAnswerChange.Add(v);
        }

        _watches[site.Index] = fresh;
        return fresh;
    }

    (TownData Town, RecordLink[] States)[] EntriesOf(GameDatabase db, TownData town)
    {
        if (_entriesByTown.TryGetValue(town.Id, out var cached)) return cached;

        var list = new List<(TownData, RecordLink[])>();
        foreach (var link in town.OverrideTown)
        {
            if (db.Find(link.Id) is not { Type: FcsRecordType.Town } rec) continue;
            var td = TownData.From(rec);
            var reqs = td.WorldState
                .Where(w => db.Find(w.Id) is { Type: FcsRecordType.WorldEventState })
                .DistinctBy(w => w.Id)
                .ToArray();
            list.Add((td, reqs));
        }

        cached = [.. list];
        _entriesByTown[town.Id] = cached;
        return cached;
    }

    static long HashAnswers(string[] tested, IWorldStates states)
    {
        var h = new StateHasher();
        foreach (string id in tested) h.Add(states.IsTrue(id));
        return (long)h.Value;
    }
}
