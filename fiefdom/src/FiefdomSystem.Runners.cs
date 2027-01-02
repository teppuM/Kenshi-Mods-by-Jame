using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;
using Meitou.Simulation.Trading;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// The task row of the food runner's job (claimed with <c>AddJobType</c>), which its walks also run as.
    /// </summary>
    public const int RunnerRow = 7312;

    /// <summary>
    /// The food runners' line key starts with this.
    /// </summary>
    public const string RunnerLine = "runners|";

    /// <summary>
    /// Someone at work below this hunger, carrying no food, is brought a meal (above the eating break's line, so a fed worker never has to leave).
    /// </summary>
    const float BringFoodBelow = 2.2f;

    /// <summary>
    /// The most meals a runner carries on one round.
    /// </summary>
    const int MealsPerRound = 3;

    /// <summary>
    /// Ticks a porter may spend walking to a loose ground item before giving up and skipping it for a while: this much, plus
    /// <see cref="TidyTicksPerUnit"/> for every unit of distance at the start (a walk across a large town takes minutes).
    /// </summary>
    const int TidyWalkTimeoutTicks = 900;

    /// <summary>
    /// Ticks allowed per unit of distance to the item, at an unhurried walk with detours.
    /// </summary>
    const int TidyTicksPerUnit = 6;

    /// <summary>
    /// Ticks an unreachable or unplaceable ground item is skipped before porters try it again.
    /// </summary>
    const int TidySkipTicks = 1800;

    /// <summary>
    /// Horizontal reach for handing a meal to a person or picking up a loose ground item (tighter than merchant reach so porters walk up
    /// beside people instead of stopping across the yard).
    /// </summary>
    const float PorterReach = 24f;

    /// <summary>
    /// Horizontal reach for taking from or putting into a town-stock storage container.
    /// </summary>
    const float PorterBoxReach = 36f;

    /// <summary>
    /// Computes a walkable floor destination beside <paramref name="site"/> (staying in the same interior room when indoors) so workers walking to
    /// wide-footprint buildings such as an Item Furnace or large storage pallet aim at the walkable edge rather than an unwalkable center cutout.
    /// </summary>
    Vector3 FindSiteStandSpot(World world, BuildSite site, Vector3 from)
    {
        var walk = world.Walkability;
        float floorY = SafeFloorAt(walk, site.Position);
        bool indoors = SiteReach.InBuilding(site);
        float heightLimit = SiteReach.HeightLimit(door: false, inBuilding: indoors);
        Func<Vector3, bool>? inRoom = null;
        if (indoors)
        {
            string? canonParent = ResolveCanonicalParentKey(world, site);
            string? nearRoom = walk.InteriorNear(site.Position, 20f) ?? walk.InteriorNear(site.Position, 65f);
            string? roomId = nearRoom is not null && (nearRoom == site.Parent || nearRoom == canonParent) ? nearRoom : null;
            if (roomId is not null) inRoom = p => walk.InteriorNear(p, 4f) == roomId;
        }
        else if (site.Parent is null)
        {
            inRoom = p => walk.InteriorNear(p, 4f) is null;
        }

        float y0 = walk.GroundHeight(site.Position.X, site.Position.Z, floorY);
        if (walk.IsOnSurface(site.Position.X, site.Position.Z, floorY) && MathF.Abs(y0 - floorY) < heightLimit)
        {
            var center = new Vector3(site.Position.X, y0, site.Position.Z);
            if (inRoom?.Invoke(center) != false) return center;
        }

        ReadOnlySpan<float> reaches = [PorterBoxReach, 56f, 80f];
        foreach (float tryReach in reaches)
        {
            var spot = SiteReach.WorkSpot(walk, null, site, floorY, heightLimit, tryReach, from, inRoom);
            if (spot.X != site.Position.X || spot.Z != site.Position.Z) return spot;
        }
        return site.Position;
    }

    /// <summary>
    /// True when every 14-unit sample from <paramref name="at2"/> straight into <paramref name="site2"/> lies inside a contiguous navmesh obstacle
    /// cutout (allowing workers standing flush against any face of a wide building up to 80u radius to operate it without false triggers across open
    /// floor behind a separate pillar or wall).
    /// </summary>
    internal static bool TouchingSiteNavmeshCutout(IWalkability walk, Vector2 at2, Vector2 site2, float floorY)
    {
        float dist = Vector2.Distance(at2, site2);
        if (dist <= PorterBoxReach) return true;
        if (dist > 80f || walk.IsOnSurface(site2.X, site2.Y, floorY)) return false;
        Vector2 dir = (site2 - at2) / dist;
        for (float step = 14f; step < dist; step += 14f)
        {
            if (walk.IsOnSurface(at2.X + dir.X * step, at2.Y + dir.Y * step, floorY))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Whether worker <paramref name="slot"/> has arrived on <paramref name="site"/>'s floor (and room when indoors) within storage/machine reach,
    /// or flush against <paramref name="site"/>'s outer collision cutout for wide buildings such as an Item Furnace.
    /// </summary>
    bool AtSiteStandSpot(World world, int slot, BuildSite site)
    {
        var at = world.Characters.Next[slot].Position;
        var walk = world.Walkability;
        float floorY = SafeFloorAt(walk, site.Position);
        bool indoors = SiteReach.InBuilding(site);
        float heightLimit = SiteReach.HeightLimit(door: false, inBuilding: indoors);
        if (MathF.Abs(at.Y - floorY) > heightLimit && MathF.Abs(at.Y - site.Position.Y) > heightLimit)
            return false;
        if (indoors)
        {
            string? canonParent = ResolveCanonicalParentKey(world, site);
            string? nearRoom = walk.InteriorNear(site.Position, 20f) ?? walk.InteriorNear(site.Position, 65f);
            string? roomId = nearRoom is not null && (nearRoom == site.Parent || nearRoom == canonParent) ? nearRoom : null;
            if (roomId is not null && walk.InteriorNear(at, 4f) != roomId)
                return false;
        }
        else if (site.Parent is null && walk.InteriorNear(at, 4f) is not null)
        {
            return false;
        }

        Vector2 at2 = new(at.X, at.Z);
        Vector2 site2 = new(site.Position.X, site.Position.Z);
        bool walkEnded = world.Characters.Next[slot].Task != (byte)CharacterTask.GoTo;
        if (Vector2.Distance(at2, site2) <= (walkEnded ? 50f : PorterBoxReach))
            return true;
        if (TouchingSiteNavmeshCutout(walk, at2, site2, floorY))
            return true;
        var standSpot = FindSiteStandSpot(world, site, at);
        if (standSpot.X != site.Position.X || standSpot.Z != site.Position.Z)
            return Vector2.Distance(at2, new(standSpot.X, standSpot.Z)) <= (walkEnded ? 24f : 16f);
        return false;
    }

    /// <summary>
    /// Ticks a hungry person who timed out or could not take a meal is skipped so porters never loop on them.
    /// </summary>
    const int MealSkipTicks = 900;

    /// <summary>
    /// Short cooldown after directly feeding a full-pocket person while their stomach digests the bite.
    /// </summary>
    const int FedDigestTicks = 300;

    /// <summary>
    /// Ticks a planned round may sit preempted by a higher-priority job (e.g., on a custom job) before being released for other porters.
    /// </summary>
    const int PreemptedRoundTicks = 450;

    /// <summary>
    /// The porters, by lasting id, with their town's key (saved).
    /// </summary>
    readonly SortedDictionary<ulong, string> _runners = [];

    /// <summary>
    /// A porter's round: either a meal round (the town-stock box to fetch meals from, and the people to bring them to) or a ground-tidying round
    /// (the loose ground item to pick up, then the town-stock box to store it in). Not saved: after a load the job plans afresh.
    /// </summary>
    sealed class Round
    {
        public string? Box;
        public List<ulong> To = [];
        public int GroundId;
        public string? DropSourceBox;
        public int BuyShopSquadId;
        public string? BuyShopBuilding;
        public string? BuyShopName;
        public Vector3 BuyTargetPos;
        public bool PreferDropUnload;
        public string? TidyBox;
        public string? TidyRecord;
        public List<string>? TidyRecords;
        public string? SupplyBox;
        public string? SupplyRecord;
        public int PlannedUnits = 1;
        public bool Walking;
        public long WalkStarted;
        public long WalkLimit;
        public long LastActiveTick;
    }

    /// <summary>
    /// Each porter's round now, by lasting id.
    /// </summary>
    readonly Dictionary<ulong, Round> _rounds = [];

    /// <summary>
    /// Ground items skipped until a given tick (unreachable or no room left when reached). Not saved.
    /// </summary>
    readonly Dictionary<int, long> _tidySkip = [];

    /// <summary>
    /// Drop storage boxes skipped until a given tick after a timed-out walk or no room in destination boxes. Not saved.
    /// </summary>
    readonly Dictionary<string, long> _dropBoxSkip = new(StringComparer.Ordinal);

    /// <summary>
    /// Local shop squads skipped until a given tick after a timed-out walk or empty purchase attempt. Not saved.
    /// </summary>
    readonly Dictionary<int, long> _localBuySkip = [];

    sealed class LocalBuyShopCandidate
    {
        internal required Squad Squad;
        internal required Shop Shop;
        internal required string BuildingId;
        internal required string ShopName;
        internal required Vector3 Pos;
        internal required Inventory[] Grids;
        internal readonly List<ItemInstance> Matches = [];
        internal IReadOnlyDictionary<string, int>? MatchDeficits;
        internal long MatchBudget = -1;
        internal int MatchFaction = -1;
        internal int MatchTown;
    }

    readonly Dictionary<string, List<LocalBuyShopCandidate>> _localBuyShopCandidates = new(StringComparer.Ordinal);
    long _localBuyShopCandidateTick = -1;
    long _localBuyShopCandidateEpoch = -1;

    void InvalidateLocalBuyShopCache()
    {
        _localBuyShopCandidates.Clear();
        _localBuyShopCandidateTick = -1;
        _localBuyShopCandidateEpoch = -1;
    }

    /// <summary>
    /// Porters whose armory or unload rounds wait until a given tick after one failed (no room in the pack, a walk that timed out), by lasting
    /// id, so a round that cannot be done is not planned again every tick. Not saved.
    /// </summary>
    readonly Dictionary<ulong, long> _supplySkip = [];

    /// <summary>
    /// Hungry people (by lasting id) skipped until a given tick after direct feeding, a walk timeout, or an unfeedable state. Not saved.
    /// </summary>
    readonly Dictionary<ulong, long> _mealSkip = [];

    /// <summary>
    /// Food storage boxes (by site id) skipped until a given tick after a timed-out walk or empty fetch. Not saved.
    /// </summary>
    readonly Dictionary<string, long> _foodBoxSkip = new(StringComparer.Ordinal);

    /// <summary>
    /// Horizontal reach outside any finished wall gate for tidying loose ground items (such as animal skins piled outside the front gate) and
    /// butchering fallen animals.
    /// </summary>
    const float GateOuterReach = 240f;

    /// <summary>
    /// Modest perimeter buffer past <see cref="PlayerTown.Radius"/> for items or animals lying just outside unwalled town borders.
    /// </summary>
    const float TownEdgeBuffer = 120f;

    /// <summary>
    /// Maximum horizontal distance from an actual complete town building or gate that porters, butchers, and incinerators may scavenge.
    /// Keeps workers anchored to the built settlement even if a far watchtower expands the outpost radius.
    /// </summary>
    const float ScavengeBuildingReach = 450f;

    /// <summary>
    /// Buffer past non-player level sites (ruins, nests, NPC towns) that outdoor scavengers avoid unless an owned building stands right beside them.
    /// </summary>
    const float RuinExcludeBuffer = 60f;
    const float RuinOwnedOverrideReach = 220f;

    /// <summary>
    /// Horizontal safety margin around a ground item or animal: porters, butchers, and incinerators wait if an awake hostile stands within this range.
    /// </summary>
    const float OutsideThreatRange = 180f;

    /// <summary>
    /// Horizontal radius for scooping additional loose ground items of the same record from the same pile on one tidy trip.
    /// </summary>
    const float PileScoopRadius = 40f;

    /// <summary>
    /// Clears runtime-only porter and butcher skip caches on world load or reset.
    /// </summary>
    void ClearRunnersRuntime()
    {
        _tidySkip.Clear();
        _dropBoxSkip.Clear();
        _localBuySkip.Clear();
        _supplySkip.Clear();
        _mealSkip.Clear();
        _foodBoxSkip.Clear();
        _outsideThreatCache.Clear();
        _outsideThreatPool.Clear();
        _outsideThreatWorld = null;
        _outsideThreatCacheTick = -1;
        InvalidateLocalBuyShopCache();
        ClearButcherRuntime();
    }

    /// <summary>
    /// Whether <paramref name="at"/> lies inside <paramref name="town"/>'s scavengeable envelope: within its town border or gate apron, anchored
    /// within <see cref="ScavengeBuildingReach"/> of an actual non-foliage complete building/gate (when the town has any), and outside any
    /// overlapping non-player ruin, nest, or NPC town unless a complete owned building stands right beside it.
    /// </summary>
    bool InTownOrNearGate(World world, Vector3 at, PlayerTown town)
    {
        var area = AskTownArea(world, at, town);
        if (area == false) return false;
        var pos2 = new Vector2(at.X, at.Z);
        float edgeR = town.Radius + TownEdgeBuffer;
        bool inRange = area == true || Vector2.DistanceSquared(pos2, Centre(town)) <= edgeR * edgeR;
        if (!inRange)
        {
            float gateR2 = GateOuterReach * GateOuterReach;
            foreach (var gate in FinishedGates(world, town))
                if (Vector2.DistanceSquared(pos2, new(gate.Position.X, gate.Position.Z)) <= gateR2)
                {
                    inRange = true;
                    break;
                }
        }
        if (!inRange) return false;

        var sites = GetWorldIndex(world).ForTown(town.Number).CompleteSites;
        if (sites.Count > 0 && !IsCityProperty(town))
        {
            float nearestSq = float.MaxValue;
            for (int i = 0; i < sites.Count; i++)
            {
                var s = sites[i];
                float d2 = Vector2.DistanceSquared(pos2, new(s.Position.X, s.Position.Z));
                if (d2 < nearestSq) nearestSq = d2;
            }
            if (nearestSq > ScavengeBuildingReach * ScavengeBuildingReach) return false;

            if (area != true && nearestSq > RuinOwnedOverrideReach * RuinOwnedOverrideReach)
            {
                for (int i = 0; i < _data.Sites.Count; i++)
                {
                    var npc = _data.Sites[i];
                    if (_data.FactionOfSite(i) == town.Owner) continue;
                    if (!string.IsNullOrEmpty(town.SaveInstance) && string.Equals(npc.InstanceId, town.SaveInstance, StringComparison.Ordinal)) continue;
                    float nr = npc.Town.Radius;
                    if (nr <= 0f) continue;
                    float exR = nr + RuinExcludeBuffer;
                    if (Vector2.DistanceSquared(pos2, new(npc.Position.X, npc.Position.Z)) <= exR * exR)
                        return false;
                }
            }
        }
        return true;
    }

    /// <summary>
    /// Value-only snapshot of a non-town threat candidate. Holds no <see cref="CharacterCold"/> reference (characters are re-resolved from
    /// <see cref="World.Characters"/> by slot on demand) and caches <c>OutsideArea</c> lazily on first in-range query per tick.
    /// </summary>
    readonly record struct OutsideThreat(Vector3 Pos, CharacterId Id, int Slot, bool? OutsideArea);
    readonly Dictionary<int, List<OutsideThreat>> _outsideThreatCache = [];
    readonly List<List<OutsideThreat>> _outsideThreatPool = [];
    World? _outsideThreatWorld;
    long _outsideThreatCacheTick = -1;

    /// <summary>
    /// Non-town, awake, free characters in the world for <paramref name="town"/>'s owner (position, slot, <see cref="CharacterId"/>).
    /// Scanned once per (world, tick, town number) and shared by every <see cref="OutsideSpotSafe"/> call on that tick; never calls
    /// <c>AskTownArea</c> eagerly (evaluated lazily per in-range candidate in <see cref="OutsideSpotSafe"/>) and drops entries for towns
    /// not queried on later ticks via <see cref="_outsideThreatPool"/> reuse so idle towns neither accumulate cache keys nor pin characters.
    /// </summary>
    List<OutsideThreat> OutsideThreatsFor(World world, PlayerTown town)
    {
        if (!ReferenceEquals(_outsideThreatWorld, world))
        {
            _outsideThreatCache.Clear();
            _outsideThreatPool.Clear();
            _outsideThreatWorld = world;
            _outsideThreatCacheTick = world.Tick;
        }
        else if (world.Tick != _outsideThreatCacheTick)
        {
            foreach (var kv in _outsideThreatCache)
            {
                kv.Value.Clear();
                _outsideThreatPool.Add(kv.Value);
            }
            _outsideThreatCache.Clear();
            _outsideThreatCacheTick = world.Tick;
        }

        if (_outsideThreatCache.TryGetValue(town.Number, out var current))
            return current;

        List<OutsideThreat> list;
        if (_outsideThreatPool.Count > 0)
        {
            int last = _outsideThreatPool.Count - 1;
            list = _outsideThreatPool[last];
            _outsideThreatPool.RemoveAt(last);
        }
        else list = [];

        list.Clear();

        var table = world.Characters;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: false, Medical: { Dead: false, Incapacitated: false } } other || other.Faction == town.Owner)
                continue;
            var op = table.Next[s].Position;
            list.Add(new OutsideThreat(op, table.IdOf(s), s, null));
        }

        _outsideThreatCache[town.Number] = list;
        return list;
    }

    /// <summary>
    /// Whether <paramref name="at"/> is safe for an unarmed townsperson (porter, butcher, or incinerator) to walk to: blocks while the town is
    /// mustered, blocks outside the town during a recent fight cooldown, and always checks for awake hostiles within <see cref="OutsideThreatRange"/>
    /// of <paramref name="at"/> even inside the town radius.
    /// </summary>
    bool OutsideSpotSafe(World world, PlayerTown town, string key, Vector3 at)
    {
        if (_mustered.ContainsKey(key)) return false;
        if (!InTown(world, at, town) && _lastFight.TryGetValue(key, out long last) && world.Tick - last < FightOverTicks) return false;
        if (_aggro is null) return true;

        var threats = OutsideThreatsFor(world, town);
        var rels = _aggro.Relations;
        var table = world.Characters;
        var pos2 = new Vector2(at.X, at.Z);
        float r2 = OutsideThreatRange * OutsideThreatRange;
        bool spotInsideArea = AskTownArea(world, at, town) == true;
        var state = TownOf(key);
        for (int i = 0; i < threats.Count; i++)
        {
            var t = threats[i];
            if (Vector2.DistanceSquared(pos2, new Vector2(t.Pos.X, t.Pos.Z)) > r2) continue;
            if (spotInsideArea)
            {
                bool outsideArea = t.OutsideArea ?? (AskTownArea(world, t.Pos, town) == false);
                if (t.OutsideArea is null)
                {
                    t = t with { OutsideArea = outsideArea };
                    threats[i] = t;
                }
                if (outsideArea) continue;
            }
            // Re-resolve the character by slot/id without retaining CharacterCold references in the cache.
            if (t.Slot < 0 || t.Slot >= table.HighWater || !table.Next[t.Slot].Alive || table.IdOf(t.Slot) != t.Id
                || table.Cold(t.Slot) is not { IsImprisoned: false, Medical: { Dead: false, Incapacitated: false } } other
                || other.Faction == town.Owner)
                continue;
            if (HasReleaseAmnesty(other, town.Owner)) continue;
            if (Meitou.Simulation.Aggro.AggroSystem.IsEnemy(rels, town.Owner, other.Faction)
                || MarkedOnSight(state, other)
                || _foughtTown.ContainsKey(t.Id))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Whether <paramref name="data"/> is an industrial or utility automatic machine (powered automatic producer, multi-input automatic refinery
    /// such as a Bread Oven, automated mine/well/drill, rain collector, or fuel generator; excludes 1-input unpowered decorative campfires) that
    /// counts toward Porter capacity and the "no Porter" town alert.
    /// </summary>
    internal static bool IsServiceableAutomaticMachine(Meitou.Data.Gameplay.Construction.MachineData data) =>
        data.IsHauledAutomatic
        && (data.PowerOutput != 0f
            || data.Inputs.Count >= 2
            || data.Function is Meitou.Data.Gameplay.Construction.MachineData.MineFunction
                or Meitou.Data.Gameplay.Construction.MachineData.RainCollectorFunction
                or Meitou.Data.Gameplay.Construction.MachineData.GeneratorFunction);

    int CountServiceableAutomaticMachines(World world, int townNumber)
    {
        int count = 0;
        foreach (var (m, site) in GetWorldIndex(world).ForTown(townNumber).CompleteMachines)
            if (IsServiceableAutomaticMachine(m.Data) && CanQueueAutoHaulOn(m, site)) count++;
        return count;
    }

    bool HasServiceableAutomaticMachines(World world, int townNumber)
    {
        foreach (var (m, site) in GetWorldIndex(world).ForTown(townNumber).CompleteMachines)
            if (IsServiceableAutomaticMachine(m.Data) && CanQueueAutoHaulOn(m, site)) return true;
        return false;
    }

    /// <summary>
    /// How many porters a town may have: one for every five people at work or on guard (at least one), scaled up when the town runs many
    /// automatic machines so automated outposts are never starved for haulers.
    /// </summary>
    int RunnerPlaces(World world, int townNumber, string key)
    {
        int byWorkers = Math.Max(1, _residents.Count(r => r.Value.Town == key && HasRole(r.Key) && !_runners.ContainsKey(r.Key)) / 5 + 1);
        int autoCount = CountServiceableAutomaticMachines(world, townNumber);
        int byAuto = autoCount > 0 ? (autoCount + 3) / 4 : 0;
        return Math.Max(byWorkers, byAuto);
    }

    int EffectiveRunnerPlaces(World world, int townNumber, string key)
    {
        int all = RunnerPlaces(world, townNumber, key);
        return PlacesLimit(key, RunnerLine + key) is { } lim ? Math.Min(all, lim) : all;
    }

    /// <summary>
    /// Applies a porter line command; false when it is not one.
    /// </summary>
    bool ApplyRunners(World world, SettlerCommand command)
    {
        switch (command)
        {
            case AddWorker add when add.Line.StartsWith(RunnerLine, StringComparison.Ordinal):
                if (FindTownByNumber(world, add.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                ulong id = add.Character.IsNone ? FirstEligibleIdle(world, key, add.Line) : ResidentLasting(world, add.Character);
                if (id == 0 || _residents[id].Town != key || _runners.ContainsKey(id) || (add.Character.IsNone && IsGuard(id))
                    || !EligibleForLine(world, key, add.Line, id)
                    || _runners.Count(r => r.Value == key) >= EffectiveRunnerPlaces(world, town.Number, key)) return true;
                if (RefusesJobForLowWage(world, key, id, isGuard: false, isMerchant: false, automatic: false, out string? runWhy))
                {
                    if (runWhy is not null) PostFactionMessage(world, town.Owner, runWhy);
                    return true;
                }
                if (!EnsureOffGuardDuty(world, town, id)) return true;
                ClearOtherRoles(world, id);
                _runners[id] = key;
                TownOf(key).Tell(world.GameHours, $"{_residents[id].Name} is now a town porter");
                Log($"{town.Name}: {_residents[id].Name} is a porter");
                _dirty = true;
                return true;
            case RemoveWorker remove when remove.Line.StartsWith(RunnerLine, StringComparison.Ordinal):
                if (FindTownByNumber(world, remove.Town) is not { } rt || KeyOf(rt) is not { } rkey) return true;
                var last = _runners.Where(r => r.Value == rkey).Select(r => r.Key).DefaultIfEmpty(0UL).Last();
                if (last != 0) StopRunner(world, last);
                return true;
            case ClearPost clear when ResidentLasting(world, clear.Character, clear.LastingId) is var cid and not 0 && _runners.ContainsKey(cid):
                StopRunner(world, cid);
                return true;
        }
        return false;
    }

    /// <summary>
    /// Takes a porter off the line and their job off their list.
    /// </summary>
    void StopRunner(World world, ulong id)
    {
        if (!_runners.Remove(id, out var key)) return;
        _rounds.Remove(id);
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
        {
            HandInJobUniform(world, cold, key, RunnerTitleKey);
            DropRunnerJob(world, c, slot, cold);
        }
        DropGiven(world, id);
        if (_residents.TryGetValue(id, out var r)) TownOf(key).Tell(world.GameHours, $"{r.Name} is no longer a porter");
        _dirty = true;
    }

    /// <summary>
    /// Takes the runner's job off a character's list, ending its walk if it is on one.
    /// </summary>
    void DropRunnerJob(World world, CharacterId c, int slot, CharacterCold cold)
    {
        DropRow(world, slot, cold, RunnerRow);
    }

    /// <summary>
    /// Whether <paramref name="inv"/> holds any food item in its main grid or worn backpack.
    /// </summary>
    static bool HasFoodAnywhere(Inventory inv)
    {
        foreach (var i in inv.Items)
            if (i.IsFood && i.Quantity > 0) return true;
        if (inv.Backpack?.Contents is { } bag)
            foreach (var i in bag.Items)
                if (i.IsFood && i.Quantity > 0) return true;
        return false;
    }

    /// <summary>
    /// Whether <paramref name="inv"/> has room for <paramref name="item"/> in either its main grid or its worn backpack.
    /// </summary>
    static bool HasRoomForItem(Inventory inv, ItemInstance item) =>
        inv.HasRoomIn(Carried, item)
        || (inv.Backpack?.Contents is { } bag && item.Contents is null && bag.HasRoomIn("backpack_content", item));

    /// <summary>
    /// Moves up to <paramref name="units"/> of <paramref name="item"/> from <paramref name="from"/> into <paramref name="to"/>'s main grid
    /// first (when room exists), then into its worn backpack if any units remain and fit there. Returns total units moved.
    /// </summary>
    static int MoveIntoCarrier(Inventory from, ItemInstance item, int units, Inventory to)
    {
        int moved = 0;
        if (to.HasRoomIn(Carried, item))
            moved += ItemMoves.Move(from, item, units, to, Carried);
        if (moved < units && item.Quantity > 0 && item.Contents is null && to.Backpack?.Contents is { } bag
            && from.Items.Contains(item) && bag.HasRoomIn("backpack_content", item))
            moved += ItemMoves.Move(from, item, units - moved, bag, "backpack_content");
        return moved;
    }

    /// <summary>
    /// Enumerates all loose items carried in <paramref name="inv"/>'s main grid and worn backpack, paired with the inventory holding them.
    /// </summary>
    static IEnumerable<(Inventory Container, ItemInstance Item)> CarriedItems(Inventory inv)
    {
        foreach (var i in inv.Items)
            if (i.Section == Carried) yield return (inv, i);
        if (inv.Backpack?.Contents is { } bag)
            foreach (var i in bag.Items)
                if (i.Section == "backpack_content") yield return (bag, i);
    }

    static int CountFoodUnitsAnywhere(Inventory inv)
    {
        int total = 0;
        foreach (var (_, i) in CarriedItems(inv))
            if (i.IsFood && i.Charges > 0f && i.Quantity > 0) total += i.Quantity;
        return total;
    }

    /// <summary>
    /// The people of a town to bring a meal to now: its residents and guards (not robots, not an unpaid worker), in town, alive and awake, below
    /// <see cref="BringFoodBelow"/> (or turret gunners keeping a 2-meal buffer below 2.45/2.55 so Acquire Food at 2.40 never pulls them off the wall),
    /// counting food currently digesting, nobody already being brought one or on skip cooldown; sorted hungriest first (then by lasting id).
    /// </summary>
    List<ulong> NeedMeals(World world, PlayerTown town, string key, HashSet<ulong> served)
    {
        var entries = new List<(ulong Id, float Hunger)>();
        var table = world.Characters;
        foreach (var (id, r) in _residents)
        {
            if (r.Town != key || served.Contains(id)) continue;
            if (_mealSkip.TryGetValue(id, out long skipUntil) && skipUntil > world.Tick) continue;
            // Everyone of the town is served, at work or not (the runner is the town's food carrier, not only the workers'); a worker who has
            // stopped for want of pay is left to fend for themselves.
            if (_pay.GetValueOrDefault(id)?.Unpaid > 0) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false } medical, Inventory: { } inv } cold || IsRobot(cold)) continue;
            if (medical.Fed > 0) continue;
            int foodUnits = CountEdibleFoodUnitsAnywhere(cold, inv);
            bool gunner = IsTurretGunner(world, id, cold);
            bool needsMeal = gunner
                ? (foodUnits == 0 && medical.Hunger < 2.55f) || (foodUnits < 2 && medical.Hunger < 2.45f)
                : foodUnits == 0 && medical.Hunger < BringFoodBelow;
            if (!needsMeal) continue;
            var at = table.Next[slot].Position;
            if (!InTown(world, at, town)) continue;
            entries.Add((id, medical.Hunger));
        }

        // Feed hungry living prisoners held in our town's cages when there is no active, conscious, paid jailor,
        // and act as an emergency starvation backstop (< 1.45) even when a jailor is on duty.
        bool hasJailor = ActiveJailorSquad(world, key) >= 0;
        float prisonThreshold = hasJailor ? 1.45f : BringFoodBelow;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: true, InWhat: { } cageId } pc || pc.Faction == town.Owner || IsRobot(pc)) continue;
            if (pc.Medical is not { Dead: false } med || med.Fed > 0 || med.Hunger >= prisonThreshold) continue;
            if (pc.Inventory is not { } pinv || HasEdibleFoodAnywhere(pc, pinv)) continue;
            if (CageBuildingOf(world, cageId) is not { Complete: true, Destroyed: false } cageSite
                || cageSite.Owner != town.Owner || TownOf(world, cageSite) != town.Number || !CageAllowed(world, cageId)) continue;
            var cid = table.IdOf(s);
            if (!hasJailor && IsClaimedByOtherJailor(cid)) continue;
            ulong pid = world.LastingIds.GetOrGive(cid).Value;
            if (served.Contains(pid) || (_mealSkip.TryGetValue(pid, out long pSkip) && pSkip > world.Tick)) continue;
            entries.Add((pid, med.Hunger));
        }
        entries.Sort(static (a, b) =>
        {
            int cmp = a.Hunger.CompareTo(b.Hunger);
            return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
        });
        var list = new List<ulong>(entries.Count);
        for (int i = 0; i < entries.Count; i++) list.Add(entries[i].Id);
        return list;
    }

    /// <summary>
    /// Whether a loose ground item should be left alone by porters: severed limbs, world/shop slot displays, camp debris, locked or non-empty
    /// containers, items owned by another faction, or classic junk (foul or rotten food, severed parts).
    /// </summary>
    bool IsTidyJunk(GroundItem g, int playerFaction)
    {
        if (g.Slot is not null || g.Camp is not null) return true;
        if (g.OwnedBy >= 0 && g.OwnedBy != playerFaction) return true;
        var item = g.Item;
        if (item.ItemFunction == SeveredLimbFunction || item.LockedOn || item.Contents is not null) return true;
        string baseName = BaseNameOf(item.Record);
        string name = baseName.Length > 0 ? baseName : item.Name;
        return name.Contains("Foul ", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Rotten ", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Severed ", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether a storage box is a guardhouse's armory (it stands inside a building whose residents are guards).
    /// </summary>
    bool IsArmory(BuildSite site) => site.Parent is { } parent && (_rules.GetValueOrDefault(parent) & BuildingRule.Guards) != 0;

    /// <summary>
    /// Finds a complete town-stock storage container in <paramref name="town"/>, not a guardhouse's armory, that accepts <paramref name="item"/>
    /// and has room for it: specialized storage (item-limited or non-Item record type) first, then general town-stock chests. Ties break by building id.
    /// When <paramref name="allowGeneralOverflow"/> is false (the default for tidying and unloading), stops items that already have at least one
    /// dedicated town-stock container in town from spilling into general storage chests when those dedicated containers are full.
    /// </summary>
    internal string? FindTidyBox(World world, int town, ItemInstance item, Vector3? near = null, string? excludeBox = null, bool allowGeneralOverflow = false)
    {
        string? bestSpec = null, bestGen = null;
        bool hasDedicatedBox = false;
        float bestSpecD2 = float.MaxValue, bestGenD2 = float.MaxValue;
        Vector2 from2 = near is { } np ? new(np.X, np.Z) : default;
        bool useDist = near.HasValue;
        foreach (var (m, site) in GetWorldIndex(world).ForTown(town).CompleteMachines)
        {
            if (!m.Data.IsStorage || m.Closed || m.Storage is not { } stock) continue;
            if (!IsTownStock(world, site) || IsDisposalBox(site.Id)) continue;
            if (IsArmory(site)) continue;   // a guardhouse's armory holds the guard uniform only

            bool specialized = m.Data.StorageLimit.Count > 0 || m.Data.ItemTypeLimit != Meitou.Data.Fcs.FcsRecordType.Item;
            if (specialized)
            {
                if (!m.Data.Accepts(item.Record, item.Type)) continue;
                hasDedicatedBox = true;
                if (excludeBox is not null && site.Id == excludeBox) continue;
                float d2 = useDist ? Vector2.DistanceSquared(from2, new(site.Position.X, site.Position.Z)) : 0f;
                if (bestSpec is not null && (useDist ? (d2 > bestSpecD2 || (d2 == bestSpecD2 && StringComparer.Ordinal.Compare(site.Id, bestSpec) >= 0)) : StringComparer.Ordinal.Compare(site.Id, bestSpec) >= 0)) continue;
                if (!stock.HasRoomIn(Carried, item)) continue;
                bestSpec = site.Id;
                bestSpecD2 = d2;
            }
            else
            {
                if (excludeBox is not null && site.Id == excludeBox) continue;
                if (!m.Data.TakesByHand(item.Record, item.Type)) continue;
                if (bestSpec is not null || (!allowGeneralOverflow && hasDedicatedBox)) continue;
                float d2 = useDist ? Vector2.DistanceSquared(from2, new(site.Position.X, site.Position.Z)) : 0f;
                if (bestGen is not null && (useDist ? (d2 > bestGenD2 || (d2 == bestGenD2 && StringComparer.Ordinal.Compare(site.Id, bestGen) >= 0)) : StringComparer.Ordinal.Compare(site.Id, bestGen) >= 0)) continue;
                if (!stock.HasRoomIn(Carried, item)) continue;
                bestGen = site.Id;
                bestGenD2 = d2;
            }
        }
        return bestSpec ?? (!allowGeneralOverflow && hasDedicatedBox ? null : bestGen);
    }

    /// <summary>
    /// Returns true when <paramref name="box"/> is a non-specialized (general) storage container and <paramref name="town"/> already has at least
    /// one specialized, non-armory, non-disposal Town Stock container accepting <paramref name="item"/>, blocking mixed-load spillover into general
    /// storage chests.
    /// </summary>
    internal bool IsGeneralOverflowBlocked(World world, int town, Machine box, ItemInstance item)
    {
        if (IsDropBox(box.Site) || box.Data.StorageLimit.Count > 0 || box.Data.ItemTypeLimit != Meitou.Data.Fcs.FcsRecordType.Item)
            return false;
        foreach (var (m, site) in GetWorldIndex(world).ForTown(town).CompleteMachines)
        {
            if (!m.Data.IsStorage || m.Closed || m.Storage is null) continue;
            if (!IsTownStock(world, site) || IsDisposalBox(site.Id) || IsArmory(site)) continue;
            bool specialized = m.Data.StorageLimit.Count > 0 || m.Data.ItemTypeLimit != Meitou.Data.Fcs.FcsRecordType.Item;
            if (specialized && m.Data.Accepts(item.Record, item.Type)) return true;
        }
        return false;
    }

    string? FindArmoryBoxForPiece(World world, string? prevArmoryId, ItemInstance piece)
    {
        if (prevArmoryId is null || world.Buildings.Find(prevArmoryId)?.Parent is not { } parentId
            || world.Buildings.Find(parentId) is not { } houseSite) return null;
        foreach (var armory in ArmoriesOf(world, houseSite))
        {
            if (armory.Id == prevArmoryId) continue;
            if (world.Machines.Find(armory.Id) is { Closed: false } bm && BoxAcceptsWorkerItem(bm, piece))
                return armory.Id;
        }
        return null;
    }

    int RunnerWorkerOffset(string townKey, ulong runnerId)
    {
        int idx = 0;
        foreach (var (rid, rkey) in _runners)
        {
            if (rkey != townKey) continue;
            if (rid == runnerId) return idx;
            idx++;
        }
        return 0;
    }

    void OrderMealTargetsNearest(World world, Vector3 start, List<ulong> targets)
    {
        if (targets.Count <= 1) return;
        var table = world.Characters;
        var remaining = new List<ulong>(targets);
        targets.Clear();
        var cur = new Vector2(start.X, start.Z);
        while (remaining.Count > 0)
        {
            int bestIdx = 0;
            float bestD2 = float.MaxValue;
            ulong bestId = ulong.MaxValue;
            Vector2 bestPos = cur;
            for (int i = 0; i < remaining.Count; i++)
            {
                ulong tid = remaining[i];
                var c = world.LastingIds.Find(new LastingId(tid));
                float d2 = float.MaxValue;
                Vector2 p = cur;
                if (!c.IsNone && table.TryResolveNext(c, out int s))
                {
                    var pos = table.Next[s].Position;
                    p = new(pos.X, pos.Z);
                    d2 = Vector2.DistanceSquared(cur, p);
                }
                if (d2 < bestD2 || (d2 == bestD2 && tid < bestId))
                {
                    bestD2 = d2;
                    bestId = tid;
                    bestIdx = i;
                    bestPos = p;
                }
            }
            targets.Add(remaining[bestIdx]);
            remaining.RemoveAt(bestIdx);
            cur = bestPos;
        }
    }

    (BuildSite Site, Inventory Stock)? PickMealBox(World world, PlayerTown town, Vector3 from, Inventory inv)
    {
        var needs = MachineNeeds(world, town.Number);
        var from2 = new Vector2(from.X, from.Z);
        BuildSite? bestSite = null;
        Inventory? bestStock = null;
        bool bestSpare = false;
        float bestMaxCharges = -1f;
        float bestDist2 = float.MaxValue;

        Dictionary<string, int>? totals = null;
        var stocks = TownStock(world, town.Number);
        if (needs.Count > 0)
        {
            totals = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (_, st) in stocks)
                foreach (var it in st.Items)
                    if (it.IsFood && it.Charges > 0)
                        totals[it.Record] = totals.GetValueOrDefault(it.Record) + it.Quantity;
        }

        foreach (var (site, stock) in stocks)
        {
            if (_foodBoxSkip.TryGetValue(site.Id, out long bSkip) && bSkip > world.Tick) continue;
            bool hasFitting = false, hasSpare = false;
            float topCharges = -1f;
            foreach (var it in stock.Items)
            {
                if (!it.IsFood || it.Charges <= 0 || !HasRoomForItem(inv, it)) continue;
                hasFitting = true;
                bool spare = needs.Count == 0 || !needs.TryGetValue(it.Record, out int need)
                    || (totals is not null && totals.GetValueOrDefault(it.Record) > need);
                if (spare) hasSpare = true;
                if (it.Charges > topCharges) topCharges = it.Charges;
            }
            if (!hasFitting) continue;
            float d2 = Vector2.DistanceSquared(from2, new(site.Position.X, site.Position.Z));
            bool better = bestSite is null
                || (hasSpare && !bestSpare)
                || (hasSpare == bestSpare && (d2 < bestDist2 - 1f
                    || (MathF.Abs(d2 - bestDist2) <= 1f && (topCharges > bestMaxCharges
                        || (MathF.Abs(topCharges - bestMaxCharges) <= 0.01f && StringComparer.Ordinal.Compare(site.Id, bestSite.Id) < 0)))));
            if (better)
            {
                bestSite = site;
                bestStock = stock;
                bestSpare = hasSpare;
                bestMaxCharges = topCharges;
                bestDist2 = d2;
            }
        }
        return bestSite is not null && bestStock is not null ? (bestSite, bestStock) : null;
    }

    bool IsCityGroundItemSafeToSweep(World world, PlayerTown town, GroundItem g)
    {
        if (g.Slot is not null || g.Camp is not null) return false;
        if (g.OwnedBy >= 0 && g.OwnedBy != town.Owner) return false;
        string? room = world.Walkability.InteriorNear(g.Position, 4f);
        if (!string.IsNullOrEmpty(room))
        {
            // Inside a building in an NPC town: only sweep inside our own bought property, never inside NPC shops or homes.
            if (TownOf(world, room) != town.Number) return false;
        }
        return true;
    }

    int TownOf(World world, string siteId) =>
        FindSiteOrShell(world, siteId) is { } s ? TownOf(world, s) : 0;

    /// <summary>
    /// Picks the nearest loose ground item in <paramref name="town"/> (or safely outside its gates) that a porter at <paramref name="from"/> with
    /// inventory <paramref name="inv"/> can pick up and store in town stock, skipping junk, claimed items, and items on retry cooldown.
    /// </summary>
    (int GroundId, string BoxId)? FindGroundItem(World world, PlayerTown town, string key, Vector3 from, Inventory inv,
        HashSet<int> claimed, in TownIncineratorGroundFilter incFilter)
    {
        int playerFaction = town.Owner;
        bool isCity = IsCityProperty(town);
        var from2 = new Vector2(from.X, from.Z);
        int bestId = -1;
        string? bestBox = null;
        float bestDist2 = float.MaxValue;

        foreach (var g in world.GroundItems.All)
        {
            if (claimed.Contains(g.Id)) continue;
            if (_tidySkip.TryGetValue(g.Id, out long until) && until > world.Tick) continue;
            if (IsTidyJunk(g, playerFaction)) continue;
            if (isCity && !IsCityGroundItemSafeToSweep(world, town, g)) continue;
            if (!InTownOrNearGate(world, g.Position, town) || !OutsideSpotSafe(world, town, key, g.Position)) continue;
            if (incFilter.ShouldLeaveForIncinerator(g.Item)) continue;
            if (!HasRoomForItem(inv, g.Item)) continue;
            float d2 = Vector2.DistanceSquared(from2, new(g.Position.X, g.Position.Z));
            if (bestId >= 0 && (d2 > bestDist2 || (d2 == bestDist2 && g.Id >= bestId))) continue;
            if (FindTidyBox(world, town.Number, g.Item) is not { } boxId) continue;
            bestId = g.Id;
            bestBox = boxId;
            bestDist2 = d2;
        }
        return bestId >= 0 && bestBox is not null ? (bestId, bestBox) : null;
    }

    /// <summary>
    /// Picks the nearest Drop Storage container in <paramref name="town"/> holding at least one unsorted, non-locked, non-shackle item that fits
    /// in <paramref name="inv"/> and has an accepting Town Stock destination box.
    /// </summary>
    string? FindDropSortBox(World world, PlayerTown town, Vector3 from, Inventory inv, HashSet<string> claimedDropBoxes)
    {
        if (_dropBoxes.Count == 0) return null;
        var from2 = new Vector2(from.X, from.Z);
        string? bestId = null;
        float bestD2 = float.MaxValue;

        foreach (var (m, site) in GetWorldIndex(world).ForTown(town.Number).CompleteMachines)
        {
            if (!m.Data.IsStorage || m.Closed || m.Storage is not { Items.Count: > 0 } stock) continue;
            if (!IsDropBox(site.Id) || IsArmory(site) || IsDisposalBox(site.Id)) continue;
            if (claimedDropBoxes.Contains(site.Id)) continue;
            if (_dropBoxSkip.TryGetValue(site.Id, out long skipUntil) && skipUntil > world.Tick) continue;

            bool hasSortable = false;
            foreach (var it in stock.Items)
            {
                if (it.Quantity <= 0 || it.LockedOn || it.Contents is not null || Meitou.Simulation.Locks.LockSystem.IsShackles(it)) continue;
                if (!HasRoomForItem(inv, it)) continue;
                if (FindTidyBox(world, town.Number, it, site.Position) is null) continue;
                hasSortable = true;
                break;
            }
            if (!hasSortable) continue;

            float d2 = Vector2.DistanceSquared(from2, new(site.Position.X, site.Position.Z));
            if (bestId is null || d2 < bestD2 || (MathF.Abs(d2 - bestD2) < 1f && StringComparer.Ordinal.Compare(site.Id, bestId) < 0))
            {
                bestId = site.Id;
                bestD2 = d2;
            }
        }
        return bestId;
    }

    List<LocalBuyShopCandidate> LocalBuyShopCandidates(World world, PlayerTown town, TownState state)
    {
        if (_localBuyShopCandidateTick != world.Tick || _localBuyShopCandidateEpoch != _buyCacheEpoch)
        {
            _localBuyShopCandidates.Clear();
            _localBuyShopCandidateTick = world.Tick;
            _localBuyShopCandidateEpoch = _buyCacheEpoch;
        }
        if (_localBuyShopCandidates.TryGetValue(state.Key, out var cached)) return cached;

        bool isCity = IsCityProperty(town);
        int citySiteIndex = isCity ? CitySiteIndexOf(world, town.Number) : -1;
        Dictionary<string, Vector3>? hostBuildings = null;
        if (isCity && citySiteIndex >= 0 && citySiteIndex < _data.Sites.Count)
        {
            hostBuildings = new Dictionary<string, Vector3>(StringComparer.Ordinal);
            foreach (var b in _data.Sites[citySiteIndex].Buildings)
                if (!string.IsNullOrEmpty(b.InstanceId)) hostBuildings[b.InstanceId] = b.Position;
        }

        var centre = Centre(town);
        float maxMobileR = MathF.Max(town.Radius, 400f) + 350f;
        float maxMobileR2 = maxMobileR * maxMobileR;
        var table = world.Characters;
        var list = new List<LocalBuyShopCandidate>();

        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || squad.Shop is not { } shop) continue;
            if (squad.Faction < 0 || squad.Faction == town.Owner || IsHumanFaction(world, squad.Faction)) continue;
            if (IsLiveEnemy(town.Owner, squad.Faction)) continue;
            if (_aggro is not null && (_aggro.Relations.IsHostile(town.Owner, squad.Faction) || _aggro.Relations.AtWar(town.Owner, squad.Faction)))
                continue;

            string bId = shop.Building ?? squad.HomeBuilding?.InstanceId ?? "";
            bool isHostShop = isCity && ((citySiteIndex >= 0 && shop.Terms.Site == citySiteIndex)
                || (bId.Length > 0 && hostBuildings is not null && hostBuildings.ContainsKey(bId)));

            Vector3 shopPos = default;
            bool hasPos = false;
            bool anyLoaded = false, anyAwake = false;
            foreach (var m in squad.Members)
            {
                if (!table.TryResolveNext(m, out int ms) || !table.Next[ms].Alive || table.Cold(ms) is not { Medical.Dead: false } mc) continue;
                anyLoaded = true;
                if (!mc.Medical.Incapacitated && !mc.IsImprisoned && table.Next[ms].Task != (byte)CharacterTask.Sleep)
                {
                    anyAwake = true;
                    if (!hasPos) { shopPos = table.Next[ms].Position; hasPos = true; }
                }
            }
            if (anyLoaded && !anyAwake) continue;

            if (isHostShop)
            {
                if (bId.Length > 0 && (world.Fixtures.IsShut(bId) || world.Fixtures.AllDoorsLocked(bId))) continue;
                if (bId.Length > 0 && hostBuildings is not null && hostBuildings.TryGetValue(bId, out var bp))
                {
                    shopPos = bp;
                    hasPos = true;
                }
                else if (bId.Length > 0 && world.Buildings.Find(bId) is { } bs)
                {
                    shopPos = bs.Position;
                    hasPos = true;
                }
                if (!hasPos) continue;
            }
            else
            {
                // Traveling or visiting merchant squad currently inside/near the town (works in both outposts and City Properties).
                if (!anyLoaded || !hasPos) continue;
                if (Vector2.DistanceSquared(new(shopPos.X, shopPos.Z), centre) > maxMobileR2) continue;
                if (!OutsideSpotSafe(world, town, state.Key, shopPos)) continue;
            }

            var grids = _npcShopGridsScratch;
            grids.Clear();
            CollectNpcShopInventories(world, shop, grids);
            if (grids.Count == 0) continue;
            list.Add(new LocalBuyShopCandidate
            {
                Squad = squad,
                Shop = shop,
                BuildingId = isHostShop && bId.Length > 0 ? bId : "",
                ShopName = !string.IsNullOrWhiteSpace(squad.Name) ? squad.Name : "Shop",
                Pos = shopPos,
                Grids = [.. grids],
            });
        }
        return _localBuyShopCandidates[state.Key] = list;
    }

    bool LocalBuyCandidateHasAffordableDesiredItem(World world, LocalBuyShopCandidate candidate, IReadOnlyDictionary<string, int> deficits, long budget,
        int buyerFaction, Inventory? buyerInv, int townNumberForUnloadCheck)
    {
        if (!ReferenceEquals(candidate.MatchDeficits, deficits) || candidate.MatchBudget != budget
            || candidate.MatchFaction != buyerFaction || candidate.MatchTown != townNumberForUnloadCheck)
        {
            candidate.Matches.Clear();
            candidate.MatchDeficits = deficits;
            candidate.MatchBudget = budget;
            candidate.MatchFaction = buyerFaction;
            candidate.MatchTown = townNumberForUnloadCheck;
            if (budget > 0 && deficits.Count > 0)
            {
                bool wantAnyFood = deficits.TryGetValue(DesiredAnyFoodKey, out int anyFoodNeed) && anyFoodNeed > 0;
                var market = TraderMarket(world);
                for (int gi = 0; gi < candidate.Grids.Length; gi++)
                {
                    var items = candidate.Grids[gi].Items;
                    for (int ii = 0; ii < items.Count; ii++)
                    {
                        var it = items[ii];
                        if (it.Quantity <= 0 || it.LockedOn || it.Contents is not null) continue;
                        bool wanted = (deficits.TryGetValue(it.Record, out int need) && need > 0)
                            || (wantAnyFood && MatchesCollectiveFood(it));
                        if (!wanted) continue;
                        long unitPrice = ShopBuyUnitPrice(market, candidate.Shop.Terms, it, buyerFaction);
                        if (unitPrice <= 0 || unitPrice > budget) continue;
                        var sample = it.Quantity == 1 ? it : it.WithQuantity(1);
                        if (townNumberForUnloadCheck != 0 && FindPurchaseUnloadBox(world, townNumberForUnloadCheck, sample) is null) continue;
                        candidate.Matches.Add(sample);
                    }
                }
            }
        }
        if (candidate.Matches.Count == 0) return false;
        if (buyerInv is null) return true;
        for (int i = 0; i < candidate.Matches.Count; i++)
            if (HasRoomForItem(buyerInv, candidate.Matches[i])) return true;
        return false;
    }

    /// <summary>
    /// Finds the nearest open, non-hostile local shop (host NPC city shops for City Properties, or non-hostile traveling/visiting merchant squads
    /// in or near either City Properties or Player Outposts) that carries at least one affordable Desired item for <paramref name="town"/>.
    /// </summary>
    (int SquadId, string? BuildingId, string ShopName, Vector3 Pos)? FindLocalBuyShop(
        World world, PlayerTown town, TownState state, Vector3 from, Inventory inv, HashSet<int> claimedShops)
    {
        if (state.BuyingBudget <= 0 || state.DesiredGoods.Count == 0) return null;
        var deficits = ComputeDesiredDeficits(world, town, state);
        if (deficits.Count == 0) return null;

        var from2 = new Vector2(from.X, from.Z);
        (int SquadId, string? BuildingId, string ShopName, Vector3 Pos)? best = null;
        float bestD2 = float.MaxValue;

        foreach (var candidate in LocalBuyShopCandidates(world, town, state))
        {
            int squadId = candidate.Squad.Id;
            if (claimedShops.Contains(squadId)) continue;
            if (_localBuySkip.TryGetValue(squadId, out long skipUntil) && skipUntil > world.Tick) continue;
            if (!LocalBuyCandidateHasAffordableDesiredItem(world, candidate, deficits, state.BuyingBudget, town.Owner, inv, town.Number)) continue;

            float d2 = Vector2.DistanceSquared(from2, new(candidate.Pos.X, candidate.Pos.Z));
            if (best is null || d2 < bestD2 || (MathF.Abs(d2 - bestD2) < 1f && squadId < best.Value.SquadId))
            {
                best = (squadId, candidate.BuildingId.Length > 0 ? candidate.BuildingId : null, candidate.ShopName, candidate.Pos);
                bestD2 = d2;
            }
        }
        return best;
    }

    /// <summary>
    /// The serial part of the porters: gives each porter the job (they keep it day and night), plans a meal round first when anyone in town is
    /// hungry, or a drop-box sorting, ground-tidying, or local buy round.
    /// </summary>
    readonly List<(ulong Id, string Key, bool IsCustom, bool Meals, bool Tidy, bool DropSort)> _runnerStepScratch = [];

    void StepRunners(World world)
    {
        if (_runners.Count == 0 && _customJobHolders.Count == 0) return;
        InvalidateBuyCaches();
        if (_tidySkip.Count > 0)
            foreach (var (gid, until) in _tidySkip.ToList())
                if (until <= world.Tick || world.GroundItems.Find(gid) is null) _tidySkip.Remove(gid);
        if (_dropBoxSkip.Count > 0)
            foreach (var (bid, until) in _dropBoxSkip.ToList())
                if (until <= world.Tick) _dropBoxSkip.Remove(bid);
        if (_localBuySkip.Count > 0)
            foreach (var (sid, until) in _localBuySkip.ToList())
                if (until <= world.Tick) _localBuySkip.Remove(sid);
        if (_supplySkip.Count > 0)
            foreach (var (pid, until) in _supplySkip.ToList())
                if (until <= world.Tick) _supplySkip.Remove(pid);
        if (_mealSkip.Count > 0)
            foreach (var (mid, until) in _mealSkip.ToList())
                if (until <= world.Tick) _mealSkip.Remove(mid);
        if (_foodBoxSkip.Count > 0)
            foreach (var (bid, until) in _foodBoxSkip.ToList())
                if (until <= world.Tick) _foodBoxSkip.Remove(bid);

        var table = world.Characters;
        var live = new Dictionary<string, PlayerTown>(StringComparer.Ordinal);
        foreach (var (town, state) in LiveTowns(world)) live[state.Key] = town;

        var served = new HashSet<ulong>(_rounds.Values.SelectMany(r => r.To));
        var claimedGround = new HashSet<int>(_rounds.Values.Where(r => r.GroundId > 0).Select(r => r.GroundId));
        var claimedDropBoxes = new HashSet<string>(_rounds.Values.Where(r => r.DropSourceBox is not null).Select(r => r.DropSourceBox!), StringComparer.Ordinal);
        var claimedBuyShops = new HashSet<int>(_rounds.Values.Where(r => r.BuyShopSquadId > 0).Select(r => r.BuyShopSquadId));
        foreach (var ir in _incinerateRounds.Values)
            if (ir.TargetGroundId >= 0) claimedGround.Add(ir.TargetGroundId);
        var incFiltersByTown = new Dictionary<string, TownIncineratorGroundFilter>(StringComparer.Ordinal);
        TownIncineratorGroundFilter GetIncFilter(PlayerTown t, string k)
        {
            if (!incFiltersByTown.TryGetValue(k, out var f))
            {
                f = BuildTownIncineratorGroundFilter(world, t, k);
                incFiltersByTown[k] = f;
            }
            return f;
        }
        _runnerStepScratch.Clear();
        foreach (var (rid, rkey) in _runners) _runnerStepScratch.Add((rid, rkey, false, true, true, true));
        foreach (var (cid, _) in _customJobHolders)
        {
            bool meals = HasCustomDuty(cid, CustomDutyKind.DeliverMeals);
            bool tidy = HasCustomDuty(cid, CustomDutyKind.TidyItems);
            bool dropSort = tidy || (_dropBoxes.Count > 0 && (HasCustomDuty(cid, CustomDutyKind.HaulAllStorage) || HasCustomDuty(cid, CustomDutyKind.FillWorkstations)));
            if (!meals && !tidy && !dropSort) continue;
            if (_residents.TryGetValue(cid, out var cr)) _runnerStepScratch.Add((cid, cr.Town, true, meals, tidy, dropSort));
        }
        if (_runnerStepScratch.Count == 0) return;

        IReadOnlySet<LastingId>? kept = null;
        foreach (var (id, key, isCustom, canMeals, canTidy, canDropSort) in _runnerStepScratch)
        {
            if (!_residents.ContainsKey(id))
            {
                if (!isCustom) { _runners.Remove(id); DropGiven(world, id); }
                _rounds.Remove(id);
                continue;
            }
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone)
            {
                kept ??= world.LastingIds.KeptIds();
                _rounds.Remove(id);
                if (kept.Contains(new LastingId(id))) continue;
                if (!isCustom) { _runners.Remove(id); DropGiven(world, id); }
                continue;
            }
            if (!table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { Medical.Dead: false } cold || !IsHumanMember(world, cold))
            {
                if (table.TryResolveNext(c, out int s2) && table.Cold(s2) is { } gone) DropRunnerJob(world, c, s2, gone);
                if (!isCustom) { _runners.Remove(id); DropGiven(world, id); }
                _rounds.Remove(id);
                continue;
            }
            if (!live.TryGetValue(key, out var town) || IsResidentAwayCaptured(world, id, key))
            {
                if (!isCustom)
                {
                    DropRunnerJob(world, c, slot, cold);
                    DropGiven(world, id);
                }
                _rounds.Remove(id);
                continue;
            }
            bool customDropActive = isCustom && canDropSort && (
                (canTidy && CustomDutyActive(world, id, CustomDutyKind.TidyItems))
                || CustomDutyActive(world, id, CustomDutyKind.HaulAllStorage)
                || CustomDutyActive(world, id, CustomDutyKind.FillWorkstations));
            if (isCustom && !(canMeals && CustomDutyActive(world, id, CustomDutyKind.DeliverMeals))
                && !(canTidy && CustomDutyActive(world, id, CustomDutyKind.TidyItems))
                && !customDropActive)
            {
                DropRunnerJob(world, c, slot, cold);
                _rounds.Remove(id);
                continue;
            }
            SyncDutyRow(world, slot, cold, RunnerRow, active: true);
            if (!isCustom)
                SyncBuiltInPorterJobs(world, town, key, id, c, cold);
            if (cold.Inventory is not { } inv) continue;

            if (!_rounds.TryGetValue(id, out var round))
            {
                if (PayOf(id).Unpaid > 0) continue;
                if (canMeals && CanStartAssignedDuty(world, key, id, c, slot, cold, requestingCustomDuty: isCustom ? CustomDutyKind.DeliverMeals : null))
                {
                    var hungry = NeedMeals(world, town, key, served);
                    if (hungry.Count > 0)
                    {
                        int batchCap = inv.Backpack?.Contents is not null ? 6 : MealsPerRound;
                        round = new Round { To = [.. hungry.Take(batchCap)], LastActiveTick = world.Tick };
                        if (CarriedFood(id, inv) < round.To.Count)
                        {
                            var picked = PickMealBox(world, town, table.Next[slot].Position, inv);
                            if (picked is null)
                            {
                                if (CarriedFood(id, inv) == 0) round = null;
                            }
                            else
                            {
                                round.Box = picked.Value.Site.Id;
                                OrderMealTargetsNearest(world, picked.Value.Site.Position, round.To);
                            }
                        }
                        else
                        {
                            OrderMealTargetsNearest(world, table.Next[slot].Position, round.To);
                        }
                        if (round is not null)
                        {
                            if (isCustom) CancelLowerRankedDutyRounds(world, id, slot, cold, CustomDutyKind.DeliverMeals);
                            _rounds[id] = round;
                            served.UnionWith(round.To);
                            Log($"{cold.Name}: meal round to {string.Join(", ", round.To.Select(t => _residents.TryGetValue(t, out var rn) ? rn.Name : $"prisoner {t}"))}{(round.Box is { } b ? $" via {b}" : "")}");
                            if (!WakeForDuty(world, c, slot, cold, id)) DecisionSystem.Request(world, slot);
                            continue;
                        }
                    }
                }

                // Nobody needs a meal: unload carried goods, stock guard armories, sort Drop Storage boxes, tidy loose ground items, or buy local Desired stock.
                bool supplyRest = _supplySkip.ContainsKey(id);
                bool canRunTidy = canTidy && CanStartAssignedDuty(world, key, id, c, slot, cold, requestingCustomDuty: isCustom ? CustomDutyKind.TidyItems : null);
                CustomDutyKind? dropDuty = !isCustom ? null
                    : canTidy && CustomDutyActive(world, id, CustomDutyKind.TidyItems) ? CustomDutyKind.TidyItems
                    : CustomDutyActive(world, id, CustomDutyKind.HaulAllStorage) ? CustomDutyKind.HaulAllStorage
                    : CustomDutyKind.FillWorkstations;
                bool canRunDropSort = canDropSort && (!isCustom || CanStartAssignedDuty(world, key, id, c, slot, cold, requestingCustomDuty: dropDuty));
                if (!canRunTidy && !canRunDropSort) continue;

                if (!supplyRest && UnloadRound(world, town, id, inv) is { } unload)
                {
                    if (isCustom && dropDuty is { } dd) CancelLowerRankedDutyRounds(world, id, slot, cold, dd);
                    round = new Round { TidyBox = unload.Box, TidyRecord = unload.Record, LastActiveTick = world.Tick };
                    _rounds[id] = round;
                    Log($"{cold.Name}: unload round for {_data.Db.Find(unload.Record)?.Name ?? unload.Record} -> {unload.Box}");
                    if (!WakeForDuty(world, c, slot, cold, id)) DecisionSystem.Request(world, slot);
                    continue;
                }
                if (canRunTidy && !supplyRest && !IsCityProperty(town) && ArmoryNeed(world, town, TownOf(key), inv) is { } need)
                {
                    if (isCustom) CancelLowerRankedDutyRounds(world, id, slot, cold, CustomDutyKind.TidyItems);
                    round = new Round { SupplyBox = need.From, SupplyRecord = need.Record, TidyBox = need.To, TidyRecord = need.Record, PlannedUnits = need.Count, LastActiveTick = world.Tick };
                    _rounds[id] = round;
                    Log($"{cold.Name}: armory round for {_data.Db.Find(need.Record)?.Name ?? need.Record} x{need.Count}: {need.From} -> {need.To}");
                    if (!WakeForDuty(world, c, slot, cold, id)) DecisionSystem.Request(world, slot);
                    continue;
                }
                if (canRunDropSort && FindDropSortBox(world, town, table.Next[slot].Position, inv, claimedDropBoxes) is { } dropBoxId)
                {
                    if (isCustom && dropDuty is { } dd) CancelLowerRankedDutyRounds(world, id, slot, cold, dd);
                    round = new Round { DropSourceBox = dropBoxId, LastActiveTick = world.Tick };
                    _rounds[id] = round;
                    claimedDropBoxes.Add(dropBoxId);
                    Log($"{cold.Name}: drop-storage sort round from {dropBoxId}");
                    if (!WakeForDuty(world, c, slot, cold, id)) DecisionSystem.Request(world, slot);
                    continue;
                }
                if (canRunTidy)
                {
                    var incFilter = GetIncFilter(town, key);
                    if (FindGroundItem(world, town, key, table.Next[slot].Position, inv, claimedGround, in incFilter) is { } pick)
                    {
                        if (isCustom) CancelLowerRankedDutyRounds(world, id, slot, cold, CustomDutyKind.TidyItems);
                        round = new Round { GroundId = pick.GroundId, TidyBox = pick.BoxId, LastActiveTick = world.Tick };
                        _rounds[id] = round;
                        claimedGround.Add(pick.GroundId);
                        Log($"{cold.Name}: tidy round for ground item {pick.GroundId} -> {pick.BoxId}");
                        if (!WakeForDuty(world, c, slot, cold, id)) DecisionSystem.Request(world, slot);
                        continue;
                    }
                }
                if (!isCustom && !supplyRest && FindLocalBuyShop(world, town, TownOf(key), table.Next[slot].Position, inv, claimedBuyShops) is { } localShop)
                {
                    round = new Round
                    {
                        BuyShopSquadId = localShop.SquadId,
                        BuyShopBuilding = localShop.BuildingId,
                        BuyShopName = localShop.ShopName,
                        BuyTargetPos = localShop.Pos,
                        PreferDropUnload = true,
                        LastActiveTick = world.Tick,
                    };
                    _rounds[id] = round;
                    claimedBuyShops.Add(localShop.SquadId);
                    Log($"{cold.Name}: local buy round to {localShop.ShopName} (squad {localShop.SquadId})");
                    if (!WakeForDuty(world, c, slot, cold, id)) DecisionSystem.Request(world, slot);
                }
                continue;
            }

            if (!CanContinueAssignedDuty(world, key, id, c, slot, cold))
            {
                if (world.Tick - round.LastActiveTick > PreemptedRoundTicks)
                    _rounds.Remove(id);
                continue;
            }
            if (cold.OrderQueue.Front is { Row: TaskType.UseBed }) WakeForDuty(world, c, slot, cold, id);
            bool runningRunner = cold.Running is { Row: (TaskType)RunnerRow };
            bool justArrived = !runningRunner && round.Walking && table.Next[slot].Task == (byte)CharacterTask.Idle
                && cold.Running is null && !Orders.Holding(cold) && world.Tick - round.LastActiveTick <= SettlerEvery + 15;
            if (runningRunner || justArrived)
            {
                round.LastActiveTick = world.Tick;
            }
            else
            {
                // If a higher-priority duty, combat, KO, or order keeps RunnerRow preempted, release the round so other porters can serve these people.
                if (world.Tick - round.LastActiveTick > PreemptedRoundTicks)
                    _rounds.Remove(id);
                continue;
            }
            if (!round.Walking) continue;
            var at = table.Next[slot].Position;

            if (round.DropSourceBox is { } dropSrcId)
            {
                if (world.Buildings.Find(dropSrcId) is not { Complete: true, Destroyed: false } dropSite
                    || !IsDropBox(dropSrcId)
                    || world.Machines.Find(dropSrcId) is not { Closed: false, Storage: { } dropStock })
                {
                    _rounds.Remove(id);
                }
                else if (!AtSiteStandSpot(world, slot, dropSite))
                {
                    bool pathFailed = round.WalkStarted > 0 && cold.PathFailed && world.Tick > round.WalkStarted;
                    if (pathFailed || (round.WalkStarted > 0 && world.Tick - round.WalkStarted > round.WalkLimit))
                    {
                        cold.PathFailed = false;
                        _dropBoxSkip[dropSrcId] = world.Tick + TidySkipTicks;
                        Log($"{cold.Name}: walk to drop storage {dropSrcId} {(pathFailed ? "failed to find path" : "timed out")}; skipping");
                        _rounds.Remove(id);
                    }
                    else
                    {
                        if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                        {
                            round.Walking = false;
                            DecisionSystem.Request(world, slot);
                        }
                        continue;
                    }
                }
                else
                {
                    int scooped = 0;
                    string? firstRec = null;
                    string? firstDest = null;
                    for (int di = dropStock.Items.Count - 1; di >= 0; di--)
                    {
                        var it = dropStock.Items[di];
                        if (it.Quantity <= 0 || it.LockedOn || it.Contents is not null || Meitou.Simulation.Locks.LockSystem.IsShackles(it)) continue;
                        if (!HasRoomForItem(inv, it)) continue;
                        if (FindTidyBox(world, town.Number, it, at) is not { } destId) continue;
                        string rec = it.Record;
                        int moved = MoveIntoCarrier(dropStock, it, it.Quantity, inv);
                        if (moved <= 0) continue;
                        Carry(id, rec, moved);
                        round.TidyRecords ??= [];
                        if (!round.TidyRecords.Contains(rec)) round.TidyRecords.Add(rec);
                        firstRec ??= rec;
                        firstDest ??= destId;
                        scooped += moved;
                    }
                    if (scooped > 0 && firstDest is not null)
                    {
                        world.Machines.Touch();
                        round.DropSourceBox = null;
                        round.TidyBox = firstDest;
                        round.TidyRecord = firstRec;
                        round.WalkStarted = 0;
                        round.Walking = false;
                        TaskStart.End(world, slot, TaskEnd.Done);
                        DecisionSystem.Request(world, slot);
                        Log($"{cold.Name}: pulled x{scooped} unsorted item(s) from drop storage {dropSrcId} -> {firstDest}");
                    }
                    else
                    {
                        _dropBoxSkip[dropSrcId] = world.Tick + TidySkipTicks;
                        _rounds.Remove(id);
                    }
                }
            }
            else if (round.BuyShopSquadId > 0)
            {
                var shopSquad = world.Squads.Find(round.BuyShopSquadId);
                bool hostileShop = shopSquad is null || shopSquad.Dead || shopSquad.Shop is null
                    || IsLiveEnemy(town.Owner, shopSquad.Faction)
                    || (_aggro is not null && (_aggro.Relations.IsHostile(town.Owner, shopSquad.Faction) || _aggro.Relations.AtWar(town.Owner, shopSquad.Faction)));
                if (hostileShop)
                {
                    _rounds.Remove(id);
                }
                else
                {
                    string? shopBldId = !string.IsNullOrEmpty(round.BuyShopBuilding) ? round.BuyShopBuilding : null;
                    bool bldClosed = shopBldId is not null && (world.Fixtures.IsShut(shopBldId) || world.Fixtures.AllDoorsLocked(shopBldId));
                    bool anyLoaded = false, anyAwake = false;
                    Vector3 targetPos = round.BuyTargetPos;
                    BuildSite? shopSite = shopBldId is not null ? world.Buildings.Find(shopBldId) : null;
                    foreach (var m in shopSquad!.Members)
                    {
                        if (!table.TryResolveNext(m, out int ms) || !table.Next[ms].Alive || table.Cold(ms) is not { Medical.Dead: false } mc) continue;
                        anyLoaded = true;
                        if (!mc.Medical.Incapacitated && !mc.IsImprisoned && table.Next[ms].Task != (byte)CharacterTask.Sleep)
                        {
                            if (!anyAwake && shopSite is null)
                            {
                                targetPos = table.Next[ms].Position;
                                round.BuyTargetPos = targetPos;
                            }
                            anyAwake = true;
                        }
                    }

                    bool mobileInvalid = shopBldId is null
                        && (!anyLoaded || !anyAwake
                            || Vector2.Distance(new(targetPos.X, targetPos.Z), Centre(town)) > MathF.Max(town.Radius, 400f) + 450f
                            || !OutsideSpotSafe(world, town, key, targetPos));
                    if (bldClosed || (anyLoaded && !anyAwake) || mobileInvalid)
                    {
                        _localBuySkip[round.BuyShopSquadId] = world.Tick + TidySkipTicks;
                        _rounds.Remove(id);
                        continue;
                    }

                    bool arrived = shopSite is not null
                        ? AtSiteStandSpot(world, slot, shopSite) || Vector2.Distance(new(at.X, at.Z), new(targetPos.X, targetPos.Z)) <= 85f
                        : Vector2.Distance(new(at.X, at.Z), new(targetPos.X, targetPos.Z)) <= 65f;
                    if (!arrived)
                    {
                        bool pathFailed = round.WalkStarted > 0 && cold.PathFailed && world.Tick > round.WalkStarted;
                        if (pathFailed || (round.WalkStarted > 0 && world.Tick - round.WalkStarted > round.WalkLimit))
                        {
                            cold.PathFailed = false;
                            _localBuySkip[round.BuyShopSquadId] = world.Tick + TidySkipTicks;
                            Log($"{cold.Name}: local buy walk to {round.BuyShopName} {(pathFailed ? "failed to find path" : "timed out")}; skipping");
                            _rounds.Remove(id);
                        }
                        else
                        {
                            if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                            {
                                round.Walking = false;
                                DecisionSystem.Request(world, slot);
                            }
                            continue;
                        }
                    }
                    else
                    {
                        var st = TownOf(key);
                        var deficits = new Dictionary<string, int>(ComputeDesiredDeficits(world, town, st), StringComparer.Ordinal);
                        if (!ShopHasAffordableDesiredItem(world, shopSquad, deficits, st.BuyingBudget, town.Owner, inv, townNumberForUnloadCheck: town.Number))
                        {
                            _localBuySkip[round.BuyShopSquadId] = world.Tick + TidySkipTicks;
                            _rounds.Remove(id);
                            continue;
                        }
                        var boughtRecs = new List<string>();
                        var (bought, spent) = ExecuteShopPurchases(
                            world, town, st, shopSquad, round.BuyShopName ?? "Shop", town.Name, 0,
                            cold.Name, id, inv, packBags: null, deficits, trackInCarrying: true, boughtManifest: boughtRecs,
                            townNumberForUnloadCheck: town.Number);
                        if (bought > 0)
                        {
                            round.BuyShopSquadId = 0;
                            round.BuyShopBuilding = null;
                            round.TidyRecords = [.. boughtRecs.Distinct(StringComparer.Ordinal)];
                            var firstItem = CarriedItems(inv).FirstOrDefault(p => round.TidyRecords.Contains(p.Item.Record)).Item;
                            string? unloadBox = firstItem is not null ? FindPurchaseUnloadBox(world, town.Number, firstItem, at) : null;
                            st.Tell(world.GameHours, $"{cold.Name} bought {bought} desired goods locally at {round.BuyShopName} for {FiefdomView.FormatNum(spent)} cats");
                            Log($"{town.Name}: porter {cold.Name} bought {bought} desired unit(s) at {round.BuyShopName} for {spent}c -> {unloadBox ?? "carried"}");
                            if (unloadBox is not null)
                            {
                                round.TidyBox = unloadBox;
                                round.TidyRecord = firstItem!.Record;
                                round.WalkStarted = 0;
                                round.Walking = false;
                                TaskStart.End(world, slot, TaskEnd.Done);
                                DecisionSystem.Request(world, slot);
                            }
                            else
                            {
                                _rounds.Remove(id);
                            }
                        }
                        else
                        {
                            _localBuySkip[round.BuyShopSquadId] = world.Tick + TidySkipTicks;
                            _rounds.Remove(id);
                        }
                    }
                }
            }
            else if (round.GroundId > 0)
            {
                var g = world.GroundItems.Find(round.GroundId);
                if (g is null || IsTidyJunk(g, town.Owner) || (IsCityProperty(town) && !IsCityGroundItemSafeToSweep(world, town, g))
                    || !InTownOrNearGate(world, g.Position, town) || !OutsideSpotSafe(world, town, key, g.Position))
                {
                    _rounds.Remove(id);
                }
                else if (Vector2.Distance(new(at.X, at.Z), new(g.Position.X, g.Position.Z)) > PorterReach)
                {
                    bool pathFailed = round.WalkStarted > 0 && cold.PathFailed && world.Tick > round.WalkStarted;
                    if (pathFailed || (round.WalkStarted > 0 && world.Tick - round.WalkStarted > round.WalkLimit))
                    {
                        cold.PathFailed = false;
                        _tidySkip[round.GroundId] = world.Tick + TidySkipTicks;
                        Log($"{cold.Name}: tidy walk to ground item {round.GroundId} ({g.Item.Name}) {(pathFailed ? "failed to find path" : "timed out")}; skipping");
                        _rounds.Remove(id);
                    }
                    else
                    {
                        if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                        {
                            round.Walking = false;
                            DecisionSystem.Request(world, slot);
                        }
                        continue;
                    }
                }
                else if (!HasRoomForItem(inv, g.Item))
                {
                    _tidySkip[round.GroundId] = world.Tick + TidySkipTicks;
                    _rounds.Remove(id);
                }
                else
                {
                    var taken = world.GroundItems.Take(round.GroundId);
                    if (taken is not null)
                    {
                        // The add puts in as many units as fit (main grid, then worn backpack) and leaves the rest on the ground.
                        var item = taken.Item;
                        int before = item.Quantity;
                        bool all = inv.AddTo(Carried, item);
                        if (!all && item.Quantity > 0 && item.Contents is null && inv.Backpack?.Contents is { } bag)
                            all = bag.AddTo("backpack_content", item);
                        int took = all ? before : before - item.Quantity;
                        if (!all && item.Quantity > 0)
                        {
                            var r = taken.Rotation;
                            float yaw = 2 * MathF.Atan2(r.Y, r.W);
                            world.GroundItems.Place(item, taken.Position, yaw, null, taken.OwnedBy);
                        }
                        if (took > 0)
                        {
                            Carry(id, item.Record, took);
                            round.TidyRecords = [item.Record];
                        }
                        if (took > 0)
                        {
                            // Scoop up additional loose items from the same pile (including mixed records such as meat + animal skins outside a gate)
                            // so one trip clears an entire pack-load instead of walking back after a single item.
                            var pilePos = taken.Position;
                            string pileRec = item.Record;
                            float pileR2 = PileScoopRadius * PileScoopRadius;
                            var extras = new List<(int Id, bool SameRec, float D2)>();
                            var pileIncFilter = GetIncFilter(town, key);
                            foreach (var other in world.GroundItems.All)
                            {
                                if (claimedGround.Contains(other.Id)) continue;
                                if (_tidySkip.TryGetValue(other.Id, out long skipUntil) && skipUntil > world.Tick) continue;
                                if (IsTidyJunk(other, town.Owner)) continue;
                                if (IsCityProperty(town) && !IsCityGroundItemSafeToSweep(world, town, other)) continue;
                                if (pileIncFilter.ShouldLeaveForIncinerator(other.Item)) continue;
                                float d2 = Vector2.DistanceSquared(new(other.Position.X, other.Position.Z), new(pilePos.X, pilePos.Z));
                                if (d2 > pileR2) continue;
                                if (!InTownOrNearGate(world, other.Position, town) || !OutsideSpotSafe(world, town, key, other.Position)) continue;
                                if (FindTidyBox(world, town.Number, other.Item) is null) continue;
                                extras.Add((other.Id, other.Item.Record == pileRec, d2));
                            }
                            if (extras.Count > 0)
                            {
                                extras.Sort(static (a, b) =>
                                {
                                    if (a.SameRec != b.SameRec) return a.SameRec ? -1 : 1;
                                    int dc = a.D2.CompareTo(b.D2);
                                    return dc != 0 ? dc : a.Id.CompareTo(b.Id);
                                });
                                for (int ei = 0; ei < extras.Count; ei++)
                                {
                                    var extra = world.GroundItems.Find(extras[ei].Id);
                                    if (extra is null || !HasRoomForItem(inv, extra.Item)) continue;
                                    if (FindTidyBox(world, town.Number, extra.Item) is null) continue;
                                    var extraTaken = world.GroundItems.Take(extras[ei].Id);
                                    if (extraTaken is null) continue;
                                    var eitem = extraTaken.Item;
                                    int eBefore = eitem.Quantity;
                                    bool eAll = inv.AddTo(Carried, eitem);
                                    if (!eAll && eitem.Quantity > 0 && eitem.Contents is null && inv.Backpack?.Contents is { } ebag)
                                        eAll = ebag.AddTo("backpack_content", eitem);
                                    int eTook = eAll ? eBefore : eBefore - eitem.Quantity;
                                    if (!eAll && eitem.Quantity > 0)
                                    {
                                        var er = extraTaken.Rotation;
                                        float eyaw = 2 * MathF.Atan2(er.Y, er.W);
                                        world.GroundItems.Place(eitem, extraTaken.Position, eyaw, null, extraTaken.OwnedBy);
                                    }
                                    if (eTook > 0)
                                    {
                                        Carry(id, eitem.Record, eTook);
                                        round.TidyRecords ??= [];
                                        if (!round.TidyRecords.Contains(eitem.Record)) round.TidyRecords.Add(eitem.Record);
                                        took += eTook;
                                    }
                                }
                            }
                        }
                        round.TidyRecord = item.Record;
                        round.GroundId = 0;
                        round.WalkStarted = 0;
                        var carriedNow = CarriedItems(inv).FirstOrDefault(p => p.Item.Record == item.Record).Item;
                        if (carriedNow is not null) round.TidyBox = FindTidyBox(world, town.Number, carriedNow, at) ?? round.TidyBox;
                        Log($"{cold.Name}: picked up {item.Name} (total x{took}) from ground -> {round.TidyBox}");
                        if (took == 0) _rounds.Remove(id);   // the item lies again under a new id; the next round finds it
                    }
                    else _rounds.Remove(id);
                }
            }
            else if (round.SupplyBox is { } supplyId)
            {
                if (world.Buildings.Find(supplyId) is not { } site || world.Machines.Find(supplyId)?.Storage is not { } stock)
                {
                    _rounds.Remove(id);
                }
                else if (!AtSiteStandSpot(world, slot, site))
                {
                    bool pathFailed = round.WalkStarted > 0 && cold.PathFailed && world.Tick > round.WalkStarted;
                    if (pathFailed || (round.WalkStarted > 0 && world.Tick - round.WalkStarted > round.WalkLimit))
                    {
                        cold.PathFailed = false;
                        Log($"{cold.Name}: walk to town stock {supplyId} {(pathFailed ? "failed to find path" : "timed out")}; armory round dropped");
                        _supplySkip[id] = world.Tick + TidySkipTicks;
                        _rounds.Remove(id);
                    }
                    else
                    {
                        if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                        {
                            round.Walking = false;
                            DecisionSystem.Request(world, slot);
                        }
                        continue;
                    }
                }
                else
                {
                    int want = Math.Max(1, round.PlannedUnits), took = 0;
                    string? pieceName = null;
                    foreach (var piece in stock.Items.Where(i => i.Record == round.SupplyRecord).ToList())
                    {
                        if (took >= want) break;
                        if (!HasRoomForItem(inv, piece)) continue;
                        int put = MoveIntoCarrier(stock, piece, want - took, inv);
                        if (put > 0)
                        {
                            pieceName ??= piece.Name;
                            Carry(id, piece.Record, put);
                            took += put;
                        }
                    }
                    if (took > 0)
                    {
                        round.PlannedUnits = took;
                        world.Machines.Touch();
                        Log($"{cold.Name}: took {pieceName} x{took} from town stock {supplyId} for the armory {round.TidyBox}");
                        round.SupplyBox = null;
                        round.WalkStarted = 0;
                    }
                    else
                    {
                        if (stock.Items.Any(i => i.Record == round.SupplyRecord)) Log($"{cold.Name}: no room in the pack for the armory piece; armory rounds wait");
                        _supplySkip[id] = world.Tick + TidySkipTicks;
                        _rounds.Remove(id);
                    }
                }
            }
            else if (round.TidyBox is { } tidyBoxId)
            {
                if (world.Buildings.Find(tidyBoxId) is not { } site || world.Machines.Find(tidyBoxId) is not { Storage: { } stock } boxMachine)
                {
                    var carried = round.TidyRecord is { } rec
                        ? CarriedItems(inv).FirstOrDefault(p => p.Item.Record == rec && CarriedUnits(id, p.Item.Record) > 0).Item
                        : null;
                    string? alt = carried is null ? null
                        : round.SupplyRecord is not null ? FindArmoryBoxForPiece(world, tidyBoxId, carried)
                        : FindTidyBox(world, town.Number, carried, at, excludeBox: tidyBoxId);
                    if (alt is not null)
                    {
                        round.TidyBox = alt;
                        round.WalkStarted = 0;
                    }
                    else
                    {
                        _rounds.Remove(id);
                    }
                }
                else
                {
                    if (!AtSiteStandSpot(world, slot, site))
                    {
                        bool pathFailed = round.WalkStarted > 0 && cold.PathFailed && world.Tick > round.WalkStarted;
                        if (pathFailed || (round.WalkStarted > 0 && world.Tick - round.WalkStarted > round.WalkLimit))
                        {
                            // A box the porter cannot get near: the goods stay in the pack, and unload rounds wait a minute before another try.
                            cold.PathFailed = false;
                            Log($"{cold.Name}: walk to {site.Name} {tidyBoxId} {(pathFailed ? "failed to find path" : "timed out")}; round dropped");
                            _supplySkip[id] = world.Tick + TidySkipTicks;
                            _rounds.Remove(id);
                        }
                        else
                        {
                            if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                            {
                                round.Walking = false;
                                DecisionSystem.Request(world, slot);
                            }
                            continue;
                        }
                    }
                    else if (round.SupplyRecord is { } supplyRec)
                    {
                        // Armory round: deposit only SupplyRecord into armories (never spilling into non-armory town stock).
                        int moved = 0;
                        string? movedName = null;
                        foreach (var (container, piece) in CarriedItems(inv).Where(p => p.Item.Record == supplyRec).ToList())
                        {
                            int want = Math.Min(piece.Quantity, CarriedUnits(id, supplyRec));
                            if (want <= 0) break;
                            if (!BoxAcceptsWorkerItem(boxMachine, piece)) break;
                            int put = ItemMoves.Move(container, piece, want, stock, Carried);
                            if (put > 0)
                            {
                                movedName ??= piece.Name;
                                Carry(id, supplyRec, -put);
                                moved += put;
                            }
                            if (put < want) break;
                        }
                        if (moved > 0)
                        {
                            world.Machines.Touch();
                            Log($"{cold.Name}: brought {movedName} x{moved} to the armory {tidyBoxId}");
                        }
                        var rem = CarriedItems(inv).FirstOrDefault(p => p.Item.Record == supplyRec && CarriedUnits(id, supplyRec) > 0).Item;
                        if (rem is not null && FindArmoryBoxForPiece(world, tidyBoxId, rem) is { } altArm)
                        {
                            round.TidyBox = altArm;
                            round.WalkStarted = 0;
                            round.Walking = false;
                            TaskStart.End(world, slot, TaskEnd.Done);
                            DecisionSystem.Request(world, slot);
                            continue;
                        }
                        _rounds.Remove(id);
                    }
                    else
                    {
                        // Non-armory tidy/unload round: deposit all tracked _carrying records that this box accepts, then chain to the nearest box for any remaining.
                        int movedTotal = 0;
                        foreach (var (container, piece) in CarriedItems(inv).ToList())
                        {
                            int tracked = CarriedUnits(id, piece.Record);
                            if (tracked <= 0) continue;
                            if (round.TidyRecords is { Count: > 0 } recs && !recs.Contains(piece.Record)) continue;
                            if (!BoxAcceptsWorkerItem(boxMachine, piece)) continue;
                            if (!round.PreferDropUnload && IsGeneralOverflowBlocked(world, town.Number, boxMachine, piece)) continue;
                            int want = Math.Min(piece.Quantity, tracked);
                            int put = ItemMoves.Move(container, piece, want, stock, Carried);
                            if (put > 0)
                            {
                                Carry(id, piece.Record, -put);
                                movedTotal += put;
                            }
                        }
                        if (movedTotal > 0)
                        {
                            world.Machines.Touch();
                            Log($"{cold.Name}: tidied x{movedTotal} into town stock {tidyBoxId}");
                        }
                        string? nextBox = null;
                        string? nextRec = null;
                        float nextD2 = float.MaxValue;
                        foreach (var (_, rem) in CarriedItems(inv))
                        {
                            if (CarriedUnits(id, rem.Record) <= 0) continue;
                            if (round.TidyRecords is { Count: > 0 } recs && !recs.Contains(rem.Record)) continue;
                            string? candId = round.PreferDropUnload
                                ? FindPurchaseUnloadBox(world, town.Number, rem, at, excludeBox: tidyBoxId)
                                : FindTidyBox(world, town.Number, rem, at, excludeBox: tidyBoxId);
                            if (candId is null) continue;
                            if (world.Buildings.Find(candId) is not { } candSite) continue;
                            float d2 = Vector2.DistanceSquared(new(at.X, at.Z), new(candSite.Position.X, candSite.Position.Z));
                            if (d2 < nextD2 || (d2 == nextD2 && StringComparer.Ordinal.Compare(candId, nextBox) < 0))
                            {
                                nextD2 = d2;
                                nextBox = candId;
                                nextRec = rem.Record;
                            }
                        }
                        if (nextBox is not null)
                        {
                            round.TidyBox = nextBox;
                            round.TidyRecord = nextRec;
                            round.WalkStarted = 0;
                            round.Walking = false;
                            TaskStart.End(world, slot, TaskEnd.Done);
                            DecisionSystem.Request(world, slot);
                            continue;
                        }
                        _rounds.Remove(id);
                    }
                }
            }
            else if (round.Box is { } boxId)
            {
                if (world.Buildings.Find(boxId) is not { } site || world.Machines.Find(boxId)?.Storage is not { } stock)
                {
                    _rounds.Remove(id);
                }
                else if (!AtSiteStandSpot(world, slot, site))
                {
                    bool pathFailed = round.WalkStarted > 0 && cold.PathFailed && world.Tick > round.WalkStarted;
                    if (pathFailed || (round.WalkStarted > 0 && world.Tick - round.WalkStarted > round.WalkLimit))
                    {
                        cold.PathFailed = false;
                        Log($"{cold.Name}: walk to the food box {boxId} {(pathFailed ? "failed to find path" : "timed out")}; meal round dropped");
                        _foodBoxSkip[boxId] = world.Tick + TidySkipTicks;
                        _rounds.Remove(id);
                    }
                    else
                    {
                        if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                        {
                            round.Walking = false;
                            DecisionSystem.Request(world, slot);
                        }
                        continue;
                    }
                }
                else
                {
                    int want = round.To.Count - CarriedFood(id, inv), taken = 0;
                    var needs = MachineNeeds(world, town.Number);
                    Dictionary<string, int>? totals = null;
                    if (needs.Count > 0)
                    {
                        totals = new Dictionary<string, int>(StringComparer.Ordinal);
                        foreach (var (_, st) in TownStock(world, town.Number))
                            foreach (var it in st.Items)
                                if (it.IsFood && it.Charges > 0)
                                    totals[it.Record] = totals.GetValueOrDefault(it.Record) + it.Quantity;
                    }
                    // Prefer spare food above MachineNeeds, then highest runtime nutrition (Charges) so cooked meals go out first.
                    var meals = stock.Items
                        .Where(i => i.IsFood && i.Charges > 0)
                        .OrderByDescending(i => needs.Count == 0 || !needs.TryGetValue(i.Record, out int need) || (totals is not null && totals.GetValueOrDefault(i.Record) > need))
                        .ThenByDescending(i => i.Charges)
                        .ThenByDescending(i => i.MaxCharges)
                        .ToList();
                    foreach (var item in meals)
                    {
                        if (taken >= want) break;
                        if (!HasRoomForItem(inv, item)) continue;

                        int units = MoveIntoCarrier(stock, item, want - taken, inv);
                        Carry(id, item.Record, units);
                        taken += units;
                    }
                    if (taken > 0) world.Machines.Touch();
                    else _foodBoxSkip[boxId] = world.Tick + MealSkipTicks;
                    string bagNote = inv.Backpack?.Contents is { } bag && bag.Items.Count > 0 ? $" + bag: {Contents(bag, "backpack_content")}" : "";
                    Log($"{cold.Name}: took {taken} meal(s) from town stock {boxId}; carrying {Contents(inv, Carried)}{bagNote}");
                    round.Box = null;
                    round.WalkStarted = 0;
                    if (CarriedFood(id, inv) == 0) _rounds.Remove(id);
                    else OrderMealTargetsNearest(world, at, round.To);
                }
            }
            else
            {
                ulong to = round.To[0];
                var tc = world.LastingIds.Find(new LastingId(to));
                if (tc.IsNone || !table.TryResolveNext(tc, out int ts) || table.Cold(ts) is not { Inventory: { } theirs } them)
                {
                    round.To.RemoveAt(0);
                    round.WalkStarted = 0;
                    round.Walking = false;
                }
                else
                {
                    var there = table.Next[ts].Position;
                    bool reachedRecipient = them.IsImprisoned && CageBuildingOf(world, them.InWhat) is { } cageSite
                        ? AtSiteStandSpot(world, slot, cageSite)
                            || (MathF.Abs(at.Y - there.Y) <= 22f && Vector2.Distance(new(at.X, at.Z), new(there.X, there.Z)) <= 42f)
                        : Vector2.Distance(new(at.X, at.Z), new(there.X, there.Z)) <= PorterReach;
                    if (!reachedRecipient)
                    {
                        bool pathFailed = round.WalkStarted > 0 && cold.PathFailed && world.Tick > round.WalkStarted;
                        if (pathFailed || (round.WalkStarted > 0 && world.Tick - round.WalkStarted > round.WalkLimit))
                        {
                            cold.PathFailed = false;
                            _mealSkip[to] = world.Tick + MealSkipTicks;
                            Log($"{cold.Name}: walk to bring a meal to {them.Name} {(pathFailed ? "failed to find path" : "timed out")}; skipping");
                            round.To.RemoveAt(0);
                            round.WalkStarted = 0;
                            round.Walking = false;
                        }
                        else
                        {
                            // They moved on: walk to where they are now without resetting the leg timeout.
                            if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                            {
                                round.Walking = false;
                                DecisionSystem.Request(world, slot);
                            }
                            continue;
                        }
                    }
                    else
                    {
                        var mealEntry = CarriedItems(inv).FirstOrDefault(p => p.Item.IsFood && CarriedUnits(id, p.Item.Record) > 0);
                        if (mealEntry.Item is { } meal)
                        {
                            var one = meal.Quantity == 1 ? meal : meal.WithQuantity(1);
                            bool placed = false;
                            if (theirs.HasRoomIn(Carried, one))
                            {
                                if (one == meal) mealEntry.Container.Remove(meal);
                                else meal.Quantity -= 1;
                                if (theirs.AddTo(Carried, one))
                                {
                                    placed = true;
                                    Carry(id, one.Record, -1);
                                    Log($"{cold.Name}: brought {them.Name} a {one.Name} (hunger {them.Medical?.Hunger ?? 0:0.00})");
                                }
                                else
                                {
                                    if (one == meal) mealEntry.Container.Items.Add(meal);
                                    else meal.Quantity += 1;
                                }
                            }
                            if (!placed && theirs.Backpack?.Contents is { } theirBag && one.Contents is null && theirBag.HasRoomIn("backpack_content", one))
                            {
                                if (one == meal) mealEntry.Container.Remove(meal);
                                else meal.Quantity -= 1;
                                if (theirBag.AddTo("backpack_content", one))
                                {
                                    placed = true;
                                    Carry(id, one.Record, -1);
                                    Log($"{cold.Name}: put a {one.Name} into {them.Name}'s backpack (hunger {them.Medical?.Hunger ?? 0:0.00})");
                                }
                                else
                                {
                                    if (one == meal) mealEntry.Container.Items.Add(meal);
                                    else meal.Quantity += 1;
                                }
                            }
                            if (!placed)
                            {
                                if (TryFeedDirectly(world, id, cold.Name, mealEntry.Container, meal, ts, them))
                                {
                                    _mealSkip[to] = world.Tick + FedDigestTicks;
                                }
                                else
                                {
                                    _mealSkip[to] = world.Tick + MealSkipTicks;
                                    Log($"{cold.Name}: {them.Name} could not take a meal right now; skipping briefly");
                                }
                            }
                        }
                        round.To.RemoveAt(0);
                        round.WalkStarted = 0;
                    }
                }
                if (round.To.Count == 0 || CarriedFood(id, inv) == 0) _rounds.Remove(id);
            }
            round.Walking = false;
            TaskStart.End(world, slot, TaskEnd.Done);
            DecisionSystem.Request(world, slot);
        }
    }

    /// <summary>
    /// Feeds a hungry resident or prisoner directly from a porter's carried meal when their pockets and backpack are completely full (matching
    /// <see cref="FeedSystem.BiteSize"/> and <see cref="Meitou.Simulation.Bodies.MedicalState.Fed"/> digestion). Returns true when a bite was given.
    /// </summary>
    bool TryFeedDirectly(World world, ulong porterId, string porterName, Inventory mealContainer, ItemInstance meal, int targetSlot, CharacterCold them, Dictionary<string, int>? roundCarried = null)
    {
        if (IsRobot(them) || them.Medical is not { Dead: false } med || med.Hunger >= BringFoodBelow || med.Fed > 0) return false;
        if (meal.Charges <= 0) return false;

        float bite = MathF.Min(meal.Charges, FeedSystem.BiteSize);
        if (bite <= 0) return false;

        meal.Charges -= bite;
        if (meal.Charges <= 0)
        {
            if (meal.Quantity > 1)
            {
                meal.Quantity -= 1;
                meal.Charges = meal.MaxCharges;
            }
            else
            {
                mealContainer.Remove(meal);
            }
            if (roundCarried is not null)
            {
                int left = roundCarried.GetValueOrDefault(meal.Record) - 1;
                if (left <= 0) roundCarried.Remove(meal.Record);
                else roundCarried[meal.Record] = left;
            }
            else
            {
                Carry(porterId, meal.Record, -1);
            }
        }

        med.Fed = bite * 0.01f;
        var pos = world.Characters.Next[targetSlot].Position;
        world.EmitSound(SoundKind.Eat, targetSlot, pos);
        Log($"{porterName}: fed {them.Name} directly from {meal.Name} ({bite:0} nutrition, hunger {med.Hunger:0.00})");
        return true;
    }

    /// <summary>
    /// At a day change: every porter is paid two shifts' wages (they work day and night) from the player's money into their home's purse,
    /// in lasting-id order while the money lasts. One left unpaid stops working until paid; three day changes unpaid and they leave.
    /// </summary>
    void PayRunners(World world)
    {
        var table = world.Characters;
        foreach (var (id, key) in _runners.ToList())
        {
            if (!ShouldFiefdomPay(world, id)) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            long wage = WorkerShiftWageOf(key) * 2L;
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold || !IsHumanMember(world, cold)) continue;
            var pay = PayOf(id);
            if (wage <= 0) { pay.Unpaid = 0; continue; }
            string name = _residents.TryGetValue(id, out var r) ? r.Name : cold.Name;
            bool wasUnpaid = pay.Unpaid > 0;
            if (TryPayRoleWage(world, id, key, wage, pay, world.Squads.Find(cold.SquadId), out _, out bool shouldLeave))
            {
                if (wasUnpaid && pay.Unpaid == 0) TownOf(key).Tell(world.GameHours, $"{name} was paid and works as a porter again");
                continue;
            }
            if (shouldLeave)
            {
                TownOf(key).Tell(world.GameHours, pay.Unpaid == 1, $"{name} left the town: unpaid 1 day running", $"{name} left the town: unpaid {pay.Unpaid} days running");
                StopRunner(world, id);
                _pay.Remove(id);
                Evict(world, c, FiefdomTownEventKind.ResidentLeftUnpaid);
            }
            else if (StoppedUnpaid(id, pay.Unpaid)) TownOf(key).Tell(world.GameHours, $"{name} went unpaid and stopped porter work");
        }
    }

    /// <summary>
    /// A porter's unload round, when one is due: goods carried for the town (left from a round whose box was full or out of reach, or food
    /// scooped off the ground or leftover after a meal round) that a non-armory town-stock box can now take, capped to tracked
    /// <see cref="CarriedUnits"/>. Null when there is none.
    /// </summary>
    (string Box, string Record)? UnloadRound(World world, PlayerTown town, ulong id, Inventory inv)
    {
        if (!_carrying.TryGetValue(id, out var goods)) return null;
        foreach (var (record, units) in goods)
        {
            if (units <= 0) continue;
            var item = CarriedItems(inv).FirstOrDefault(p => p.Item.Record == record).Item;
            if (item is null) continue;
            if ((FindTidyBox(world, town.Number, item) ?? FindDropStorageBox(world, town.Number, item)) is { } box) return (box, record);
        }
        return null;
    }

    /// <summary>
    /// The units of town food a porter carries (in main grid or worn backpack), capped per record by <see cref="CarriedUnits"/>.
    /// </summary>
    int CarriedFood(ulong id, Inventory inv)
    {
        if (!_carrying.TryGetValue(id, out var goods) || goods.Count == 0) return 0;
        Dictionary<string, int>? byRec = null;
        foreach (var (_, item) in CarriedItems(inv))
        {
            if (item.IsFood && item.Quantity > 0 && goods.ContainsKey(item.Record))
            {
                byRec ??= new Dictionary<string, int>(StringComparer.Ordinal);
                byRec[item.Record] = byRec.GetValueOrDefault(item.Record) + item.Quantity;
            }
        }
        if (byRec is null) return 0;
        int total = 0;
        foreach (var (rec, qty) in byRec)
            total += Math.Min(qty, CarriedUnits(id, rec));
        return total;
    }

    /// <summary>
    /// Starts a porter's next walk: to a ground item or storage box on a tidy round, or to a food box or hungry person on a meal round.
    /// </summary>
    void StartRunner(World world, int slot, int k)
    {
        var table = world.Characters;
        if (table.Cold(slot) is not { LastingId.IsNone: false } cold || !_rounds.TryGetValue(cold.LastingId.Value, out var round)) return;
        var from = table.Next[slot].Position;
        Vector3 point;
        string what;
        if (round.DropSourceBox is { } dropSrc && world.Buildings.Find(dropSrc) is { } dropSrcSite)
        {
            point = FindSiteStandSpot(world, dropSrcSite, from);
            what = dropSrcSite.Name;
        }
        else if (round.BuyShopSquadId > 0)
        {
            point = !string.IsNullOrEmpty(round.BuyShopBuilding) && world.Buildings.Find(round.BuyShopBuilding) is { } buySite
                ? FindSiteStandSpot(world, buySite, from)
                : round.BuyTargetPos;
            what = round.BuyShopName ?? "local shop";
        }
        else if (round.GroundId > 0 && world.GroundItems.Find(round.GroundId) is { } ground)
        {
            point = ground.Position;
            what = ground.Item.Name;
        }
        else if (round.SupplyBox is { } supply && world.Buildings.Find(supply) is { } supplySite)
        {
            point = FindSiteStandSpot(world, supplySite, from);
            what = supplySite.Name;
        }
        else if (round.TidyBox is { } tidyBox && world.Buildings.Find(tidyBox) is { } tidySite)
        {
            point = FindSiteStandSpot(world, tidySite, from);
            what = tidySite.Name;
        }
        else if (round.Box is { } box && world.Buildings.Find(box) is { } site)
        {
            point = FindSiteStandSpot(world, site, from);
            what = site.Name;
        }
        else if (round.To.Count > 0 && world.LastingIds.Find(new LastingId(round.To[0])) is { IsNone: false } to && table.TryResolveNext(to, out int ts))
        {
            var targetCold = table.Cold(ts);
            point = targetCold is { IsImprisoned: true } && CageBuildingOf(world, targetCold.InWhat) is { } targetCage
                ? FindSiteStandSpot(world, targetCage, from)
                : table.Next[ts].Position;
            what = targetCold?.Name ?? "someone";
        }
        else return;

        cold.PathFailed = false;
        var result = TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)RunnerRow, TaskSource.Job)
        {
            Job = k, Point = point, Mode = (byte)Meitou.Simulation.Movement.SpeedMode.Free,
        });
        round.Walking = true;
        if (round.WalkStarted == 0)
        {
            round.WalkStarted = world.Tick;
            round.WalkLimit = TidyWalkTimeoutTicks + (long)(TidyTicksPerUnit * Vector2.Distance(new(from.X, from.Z), new(point.X, point.Z)));
        }
        Log($"{cold.Name}: porter walk to {what}: {result}");
    }

    /// <summary>
    /// The porter's job for the decision step: it runs while the porter has a round; otherwise the porter keeps the town's own day.
    /// </summary>
    sealed class RunnerJob(FiefdomSystem owner) : IJobSource
    {
        /// <summary>
        /// Whether the porter's job <paramref name="k"/> can run now (a pure read).
        /// </summary>
        public DecisionCheck CanRun(World world, int slot, int k)
        {
            var cold = world.Characters.Cold(slot);
            if (cold is null || cold.LastingId.IsNone) return DecisionCheck.No("no porter");
            if (cold.Running is { Row: (TaskType)RunnerRow, Source: TaskSource.Job } run && run.Job == k
                && world.Characters.Next[slot].Task == (byte)CharacterTask.GoTo) return DecisionCheck.Runs;
            return owner._rounds.ContainsKey(cold.LastingId.Value) ? DecisionCheck.Run : DecisionCheck.No("nothing to deliver or tidy");
        }

        /// <summary>
        /// Starts the porter's next walk.
        /// </summary>
        public void Start(World world, int slot, int k) => owner.StartRunner(world, slot, k);
    }
}
